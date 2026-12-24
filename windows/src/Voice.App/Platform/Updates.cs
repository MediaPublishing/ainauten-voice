using System.Net.Http.Headers;
using System.Text.Json;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace AInauten.Voice.App.Platform;

/// <summary>Reads only Windows releases. The repository also publishes the Mac app, under other tags.</summary>
internal sealed class WindowsReleases() : GithubSource(Repository, null, false)
{
    public const string Repository = "https://github.com/MediaPublishing/ainauten-voice";
    private const string TagPrefix = "windows-v";
    protected override async Task<GithubRelease[]> GetReleases(bool includePrereleases)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AInautenVoice", "1"));
        client.DefaultRequestHeaders.Accept.Add(new("application/vnd.github+json"));
        // Many Mac releases can lie in front of the newest Windows release.
        for (var page = 1; ; page++)
        {
            using var json = JsonDocument.Parse(await client.GetStringAsync($"https://api.github.com/repos/MediaPublishing/ainauten-voice/releases?per_page=100&page={page}"));
            var found = Windows(json.RootElement);
            if (found.Length > 0 || page == 5 || json.RootElement.GetArrayLength() < 100) return found;
        }
    }
    private static GithubRelease[] Windows(JsonElement releases) =>
        [.. releases.EnumerateArray()
            .Where(x => x.GetProperty("tag_name").GetString()!.StartsWith(TagPrefix, StringComparison.Ordinal) && !x.GetProperty("draft").GetBoolean() && !x.GetProperty("prerelease").GetBoolean())
            .Select(x => new GithubRelease
            {
                Name = x.GetProperty("name").GetString(),
                PublishedAt = x.GetProperty("published_at").GetDateTime(),
                Assets = [.. x.GetProperty("assets").EnumerateArray().Select(y => new GithubReleaseAsset
                {
                    Name = y.GetProperty("name").GetString(), Url = y.GetProperty("url").GetString(),
                    BrowserDownloadUrl = y.GetProperty("browser_download_url").GetString(), ContentType = y.GetProperty("content_type").GetString(),
                })],
            })
            .OrderByDescending(x => x.PublishedAt)];
}

internal sealed class Updates
{
    private readonly UpdateManager? manager = VelopackLocator.IsCurrentSet ? new(new WindowsReleases()) : null;
    private UpdateInfo? found;
    private bool applying;
    public bool Installed => manager?.IsInstalled == true;
    public string Version => manager?.CurrentVersion?.ToString() ?? typeof(Updates).Assembly.GetName().Version!.ToString(3);
    public string? Ready { get; private set; }

    /// <summary>Downloads a newer version, if there is one. Velopack checks the hash of every package.</summary>
    public async Task<string?> CheckAsync()
    {
        if (!Installed) return null;
        found = await manager!.CheckForUpdatesAsync();
        if (found is null) return null;
        await manager.DownloadUpdatesAsync(found);
        return Ready = found.TargetFullRelease.Version.ToString();
    }
    public void ApplyOnExit() { if (Ready is not null && !applying) manager!.WaitExitThenApplyUpdates(found!.TargetFullRelease, silent: true, restart: false); }
    public void ApplyAndRestart()
    {
        if (Ready is null) return;
        manager!.WaitExitThenApplyUpdates(found!.TargetFullRelease, silent: true, restart: true);
        applying = true; // the exit that follows must not start a second updater
    }
}
