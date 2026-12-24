using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace AInauten.Voice.App.Platform;

internal static class AppPaths
{
    /// <summary>Not the installation folder: an update or uninstall must leave settings and models alone.</summary>
    public static string Data { get; } = Environment.GetEnvironmentVariable("AINAUTEN_VOICE_DATA") is { Length: > 0 } custom ? custom
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AInauten Voice Data");
    public static string Settings => Path.Combine(Data, "settings.json");
    public static string History => Path.Combine(Data, "history.sqlite");
    public static string AudioFiles => Path.Combine(Data, "audio-files.json");
    public static string Models => Path.Combine(Data, "Models");
    public static string GpuMarker => Path.Combine(Data, "gpu-test.running");
}

/// <summary>Encrypted with DPAPI for the signed-in Windows account.</summary>
internal sealed class ProtectedSecrets : ISecretStore
{
    private static string PathOf(string name) => Path.Combine(AppPaths.Data, name + ".protected");
    public string? Read(string name)
    {
        try { return File.Exists(PathOf(name)) ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(PathOf(name)), null, DataProtectionScope.CurrentUser)) : null; }
        catch (CryptographicException) { return null; }
    }
    public void Write(string name, string? value)
    {
        if (string.IsNullOrEmpty(value)) { if (File.Exists(PathOf(name))) File.Delete(PathOf(name)); }
        else AtomicFile.Write(PathOf(name), ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }
}

internal static class Shell
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "AInauten Voice";

    public static bool StartsWithWindows
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(RunKey); return key?.GetValue(RunName) is string; }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" --tray");
            else key.DeleteValue(RunName, false);
        }
    }

    public static void Open(string target) => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
    public static void ShowInFolder(string path) => Process.Start("explorer.exe", $"/select,\"{path}\"")?.Dispose();
    public static void OpenMicrophoneSettings() => Open("ms-settings:privacy-microphone");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOperation { public nint Window; public uint Function; public string From; public string? To; public ushort Flags; public int Aborted; public nint Mappings; public string? Title; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHFileOperationW(ref FileOperation operation);

    public static void Recycle(string path)
    {
        // Delete, silent, no confirmation, allow undo (recycle bin).
        var operation = new FileOperation { Function = 3, From = path + "\0\0", Flags = 0x40 | 0x10 | 0x4 | 0x400 };
        if (SHFileOperationW(ref operation) != 0 || operation.Aborted != 0) throw new IOException();
    }
}

/// <summary>Pauses only what is playing now, and resumes exactly that.</summary>
internal sealed class MediaPause
{
#if WINDOWS
    private readonly List<Windows.Media.Control.GlobalSystemMediaTransportControlsSession> paused = [];
    // A short recording can end while the pause is still on its way. Resuming then waits for it.
    private readonly SemaphoreSlim gate = new(1, 1);
    public async Task PauseAsync()
    {
        await gate.WaitAsync();
        try
        {
            var manager = await Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            foreach (var session in manager.GetSessions())
                if (session.GetPlaybackInfo()?.PlaybackStatus == Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing && await session.TryPauseAsync())
                    paused.Add(session);
        }
        catch (Exception) { }
        finally { gate.Release(); }
    }
    public async Task ResumeAsync()
    {
        await gate.WaitAsync();
        foreach (var session in paused)
            try
            {
                if (session.GetPlaybackInfo()?.PlaybackStatus == Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused) await session.TryPlayAsync();
            }
            catch (Exception) { }
        paused.Clear();
        gate.Release();
    }
#else
    public Task PauseAsync() => Task.CompletedTask;
    public Task ResumeAsync() => Task.CompletedTask;
#endif
}
