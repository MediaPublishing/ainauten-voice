using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace AInauten.Voice;

public sealed record ModelFile(string Path, string Url, string Sha256, long Size, string Group);
public sealed record ModelManifest(int Version, IReadOnlyList<ModelFile> Files)
{
    public static ModelManifest Bundled()
    {
        using var stream = typeof(ModelManifest).Assembly.GetManifestResourceStream("model-manifest.json")!;
        return JsonSerializer.Deserialize<ModelManifest>(stream, ProfileStore.Json)!;
    }
}

public static class ModelGroups
{
    public const string Speech = "speech", Formatter = "formatter", Languages = "languages", SwissGerman = "swiss-german";
    public static readonly string[] Standard = [Speech, Languages, Formatter];
}

/// <summary>Downloads models with resume and checks every file against its pinned SHA-256.</summary>
public sealed class ModelStore(string root, ModelManifest? manifest = null, HttpMessageHandler? handler = null)
{
    private readonly ModelManifest manifest = manifest ?? ModelManifest.Bundled();
    private readonly HttpClient client = new(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.None }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly SemaphoreSlim gate = new(1, 1);

    public string Folder(string name) => Path.Combine(root, name);
    public string PathOf(string relative) => Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    public string FileOf(string group) => PathOf(manifest.Files.First(x => x.Group == group).Path);
    public long Size(params IEnumerable<string> groups) => Files(groups).Sum(x => x.Size);
    private List<ModelFile> Files(IEnumerable<string> groups) => [.. manifest.Files.Where(x => groups.Contains(x.Group))];

    /// <summary>Quick check by size and the mark that a full verification left behind.</summary>
    public bool Installed(params IEnumerable<string> groups) => Files(groups).All(x =>
        new FileInfo(PathOf(x.Path)) is { Exists: true } file && file.Length == x.Size && Marked(x));
    private bool Marked(ModelFile file)
    {
        try { return File.ReadAllText(PathOf(file.Path) + ".verified") == file.Sha256; } catch (IOException) { return false; }
    }

    public async Task InstallAsync(IEnumerable<string> groups, Action<long, long, string> progress, CancellationToken cancel)
    {
        await gate.WaitAsync(cancel);
        try
        {
            var files = Files(groups);
            Directory.CreateDirectory(root);
            long total = files.Sum(x => x.Size), completed = 0;
            var needed = files.Sum(x => Math.Max(0, x.Size - Math.Max(Length(PathOf(x.Path)), Length(PathOf(x.Path) + ".partial"))));
            if (needed > 0 && FreeSpace(root) < needed + (512L << 20))
                throw new VoiceException($"Nicht genug Speicherplatz. Bitte mindestens {(needed + (512L << 20)) / 1e9:0.0} GB freimachen.", $"Not enough disk space. Please free at least {(needed + (512L << 20)) / 1e9:0.0} GB.");
            foreach (var file in files)
            {
                var target = PathOf(file.Path);
                var start = completed;
                if (!(Length(target) == file.Size && Marked(file)))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    var candidate = Length(target) == file.Size ? target : await DownloadAsync(file, target + ".partial", x => progress(start + x, total, file.Group), cancel);
                    if (await HashAsync(candidate, cancel) != file.Sha256)
                    {
                        File.Delete(candidate);
                        throw new VoiceException("Die Prüfsumme stimmt nicht. Bitte starte den Download erneut.", "The checksum does not match. Please start the download again.");
                    }
                    if (candidate != target) File.Move(candidate, target, true);
                    AtomicFile.Write(target + ".verified", System.Text.Encoding.ASCII.GetBytes(file.Sha256));
                }
                completed += file.Size;
                progress(completed, total, file.Group);
            }
        }
        finally { gate.Release(); }
    }

    private async Task<string> DownloadAsync(ModelFile file, string partial, Action<long> progress, CancellationToken cancel)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                if (output.Length > file.Size) output.SetLength(0);
                if (output.Length == file.Size) return partial;
                using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
                if (output.Length > 0) request.Headers.Range = new RangeHeaderValue(output.Length, null);
                using var response = await Limited(x => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, x), cancel);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != output.Length) output.SetLength(0);
                output.Position = output.Length;
                await using var input = await response.Content.ReadAsStreamAsync(cancel);
                var buffer = new byte[1 << 20];
                while (true)
                {
                    var read = await Limited(x => input.ReadAsync(buffer, x).AsTask(), cancel);
                    if (read == 0) break;
                    if (output.Length + read > file.Size) throw new HttpRequestException("too large");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                    progress(output.Length);
                }
                if (output.Length == file.Size) return partial;
                throw new HttpRequestException("incomplete");
            }
            catch (Exception error) when (error is HttpRequestException or IOException && attempt < 4 && !cancel.IsCancellationRequested)
            {
                // Large downloads continue from the last byte after a short network failure.
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), cancel);
            }
        }
    }

    /// <summary>A server that stops answering counts as a network failure, not as a cancelled download.</summary>
    private static async Task<T> Limited<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancel)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        stall.CancelAfter(TimeSpan.FromSeconds(60));
        try { return await work(stall.Token); }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new HttpRequestException("stalled"); }
    }

    /// <summary>Unknown for network folders. The download then simply fails when the disk is full.</summary>
    private static long FreeSpace(string folder)
    {
        try { return new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace; }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return long.MaxValue; }
    }

    public void Remove(string group)
    {
        foreach (var file in Files([group]))
            foreach (var suffix in new[] { "", ".verified", ".partial" }) File.Delete(PathOf(file.Path) + suffix);
    }

    private static long Length(string path) => new FileInfo(path) is { Exists: true } x ? x.Length : 0;
    private static async Task<string> HashAsync(string path, CancellationToken cancel)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
    }
}
