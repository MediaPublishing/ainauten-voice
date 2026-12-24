using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using AInauten.Voice;
using AInauten.Voice.App;
using AInauten.Voice.App.Platform;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

// Drives the real app on a real Windows desktop: shortcut, recording, recognition, optimisation and insertion into Notepad.
// Usage: <folder with german.wav from make-speech.py> [screenshot folder]. AINAUTEN_VOICE_DATA must point to a folder with the models.
var speech = args[0];
var shots = args.Length > 1 ? args[1] : null;
var failures = 0;
if (shots is not null) Directory.CreateDirectory(shots);

void Check(string name, bool passed, string detail = "") { if (!passed) failures++; Console.WriteLine($"[{(passed ? "ok" : "FAILED")}] {name} {detail}"); }
void Try(string name, Func<(bool, string)> work)
{
    try { var (passed, detail) = work(); Check(name, passed, detail); } catch (Exception error) { Check(name, false, error.ToString()); }
}
void Screenshot(string name)
{
    if (shots is null) return;
    var size = System.Windows.Forms.Screen.PrimaryScreen!.Bounds.Size;
    using var image = new Bitmap(size.Width, size.Height);
    using (var graphics = Graphics.FromImage(image)) graphics.CopyFromScreen(0, 0, 0, 0, size);
    image.Save(Path.Combine(shots, name + ".jpg"), ImageFormat.Jpeg);
}
static void Press(int key, bool up) { var input = Native.Key(key, up); input.Keyboard.Extra = 0; Native.Send(input); Thread.Sleep(30); }
static string? Text() => Automation.FocusedText()?.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\0');
static string? Clipboard()
{
    string? text = null;
    var thread = new Thread(() => text = System.Windows.Forms.Clipboard.GetText());
    thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
    return text;
}
static Process Notepad()
{
    var process = Process.Start("notepad.exe")!;
    for (var i = 0; i < 50 && Automation.Capture()?.App != "notepad.exe"; i++) Thread.Sleep(200);
    Thread.Sleep(500);
    return process;
}

new Thread(() =>
{
    Thread.Sleep(TimeSpan.FromMinutes(8));
    Screenshot("timeout");
    Console.WriteLine("[FAILED] The check did not finish within 8 minutes.");
    Environment.Exit(1);
}) { IsBackground = true }.Start();

Try("DPAPI", () => { var x = new ProtectedSecrets(); x.Write("check", "geheim"); var value = x.Read("check"); x.Write("check", null); return (value == "geheim" && x.Read("check") is null, ""); });
Try("autostart", () => { Shell.StartsWithWindows = true; var on = Shell.StartsWithWindows; Shell.StartsWithWindows = false; return (on && !Shell.StartsWithWindows, ""); });
Try("recycle bin", () => { var file = Path.Combine(Path.GetTempPath(), "voice-check.txt"); File.WriteAllText(file, "x"); Shell.Recycle(file); return (!File.Exists(file), ""); });
Try("media decoding", () => { var samples = MediaFile.Decode(Path.Combine(speech, "german.wav"), 60, default); return (samples.Length > 8 * Audio.Rate && samples.Max() is > 0.05f and <= 1.01f, $"{samples.Length / (double)Audio.Rate:0.0} s, peak {samples.Max():0.00}"); });

var notepad = Notepad();
Try("insert through the clipboard", () =>
{
    WindowsClipboard.SetText("vorher", false);
    var target = Automation.Capture();
    var outcome = Insertion.InsertAsync("Grüße aus Zürich 👋\nZweite Zeile. ", target, true).Result;
    return (outcome.Status == DeliveryStatus.Confirmed && Clipboard() == "vorher" && Text() == "Grüße aus Zürich 👋\nZweite Zeile. ", $"{target} {outcome} clipboard '{Clipboard()}' text '{Text()}'");
});
Try("insert by typing", () =>
{
    var outcome = Insertion.InsertAsync("Getippt: äöüß €\nEnde.", Automation.Capture(), false).Result;
    return (outcome.Status == DeliveryStatus.Confirmed && Text()?.EndsWith("Getippt: äöüß €\nEnde.") == true, $"{outcome} text '{Text()}'");
});
Try("clipboard keeps privacy marks and pictures", () =>
{
    var marker = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    var marked = "not set";
    var data = new System.Windows.Forms.DataObject();
    data.SetText("geheim");
    var sta = new Thread(() =>
    {
        using var screen = Graphics.FromHwnd(0);
        var handle = screen.GetHdc();
        using var stream = new MemoryStream();
        using (var picture = new Metafile(stream, handle, EmfType.EmfOnly)) using (var canvas = Graphics.FromImage(picture)) canvas.DrawLine(Pens.Black, 0, 0, 50, 50);
        screen.ReleaseHdc(handle);
        System.Windows.Forms.Clipboard.SetDataObject(data, true);
        if (Native.OpenClipboard(0))
        {
            // Programs set this mark with no data or with one byte. Windows does not accept every empty block.
            foreach (var (flags, size) in new (uint, nuint)[] { (2, 0), (0x40, 0), (2, 1) })
                if (Native.SetClipboardData(marker, Native.GlobalAlloc(flags, size)) != 0) { marked = $"{flags}/{size}"; break; }
            using var again = new Metafile(new MemoryStream(stream.ToArray()));
            Native.SetClipboardData(14, again.GetHenhmetafile());
            Native.CloseClipboard();
        }
    });
    sta.SetApartmentState(ApartmentState.STA); sta.Start(); sta.Join();
    var before = WindowsClipboard.Save();
    var own = WindowsClipboard.SetText("dazwischen", true);
    if (before is not null && own is { } sequence) WindowsClipboard.Restore(before, sequence);
    var after = WindowsClipboard.Save();
    string Names(WindowsClipboard.Backup? x) => x is null ? "none" : string.Join(' ', x.Formats.Select(y => $"{y.Format}:{y.Data.Length}"));
    return (before is not null && after is not null && before.Formats.Any(x => x.Format == 14) && before.Formats.Any(x => x.Format == marker)
        && before.Formats.Select(x => x.Format).All(x => after.Formats.Any(y => y.Format == x)) && Clipboard() == "geheim", $"marker {marker} {marked} before {Names(before)} after {Names(after)}");
});
Try("no insertion after the focus moved", () =>
{
    var target = Automation.Capture();
    var second = Notepad();
    var outcome = Insertion.InsertAsync("darf nicht erscheinen", target, true).Result;
    var text = Text();
    second.Kill();
    return (outcome.Status == DeliveryStatus.NotAttempted && text == "", $"{outcome} text '{text}'");
});
Try("app sound", () =>
{
    var count = 0L;
    using (var recorder = new AppAudio((uint)notepad.Id)) { recorder.Samples += x => Interlocked.Add(ref count, x.Length); recorder.Start(); Thread.Sleep(1000); }
    return (count > Audio.Rate / 2, $"{count} samples");
});
try { notepad.Kill(); } catch (InvalidOperationException) { }

Microphones.Substitute = () => new Playback(MediaFile.Decode(Path.Combine(speech, "german.wav"), 60, default));
var thread = new Thread(() => AppRunner.Run());
thread.SetApartmentState(ApartmentState.STA);
thread.Start();
AppModel? model = null;
for (var i = 0; i < 300; i++)
{
    Thread.Sleep(500);
    model = (Avalonia.Application.Current as VoiceApp)?.Model;
    if (model is { Engine: EngineState.Ready, FormatterStatus.Length: > 0 } && !model.FormatterStatus.Contains("geladen") && !model.FormatterStatus.Contains("Loading")) break;
}
Check("app starts and loads the models", model is { Engine: EngineState.Ready }, $"{model?.Engine} {model?.EngineError} {model?.FormatterStatus}");
Check("shortcuts are active", model?.ShortcutsWork == true);
Screenshot("app");

if (model is not null)
{
    notepad = Notepad();
    async Task<string?> Dictate(string name, Action start, Action stop)
    {
        start();
        await Task.Delay(3000);
        Check(name + ": recording", model.IsRecording);
        Screenshot(name);
        await Task.Delay(8000);
        var before = model.Recent.Count;
        stop();
        for (var i = 0; i < 200 && (model.IsRecording || model.ProcessingCount > 0 || model.Recent.Count == before); i++) await Task.Delay(200);
        var result = model.Recent.FirstOrDefault();
        Check(name + ": inserted", result?.Outcome.Status == DeliveryStatus.Confirmed, $"{result?.Outcome} '{result?.Result.Text}'");
        Check(name + ": wording", result?.Result.Text.Contains("neuen Entwurf") == true && Text()?.Contains(result.Result.Text) == true, $"notepad '{Text()}'");
        return result?.Result.Text;
    }
    await Dictate("hold", () => { Press(0xA2, false); Press(0xA4, false); Press(0x20, false); Press(0x20, true); }, () => { Press(0xA4, true); Press(0xA2, true); });
    void Tap() { Press(0xA2, false); Press(0xA4, false); Press(0x20, false); Press(0x20, true); Press(0xA4, true); Press(0xA2, true); }
    await Dictate("hands-free", () => { Tap(); Tap(); }, Tap);

    Press(0xA2, false); Press(0xA4, false); Press(0x20, false);
    await Task.Delay(1500);
    Press(0x1B, false); Press(0x1B, true); Press(0x20, true); Press(0xA4, true); Press(0xA2, true);
    await Task.Delay(1000);
    Check("Esc discards the recording", !model.IsRecording && model.ProcessingCount == 0 && model.Recent.Count == 2);
    Check("history has both dictations", model.History.Page(new()).Total == 2);

    // Another window takes the focus while the text is processed: nothing may be inserted, the recovery window appears.
    Press(0xA2, false); Press(0xA4, false); Press(0x20, false);
    await Task.Delay(4000);
    var second = Notepad();
    Press(0x20, true); Press(0xA4, true); Press(0xA2, true);
    for (var i = 0; i < 200 && model.Recent.Count < 3; i++) await Task.Delay(200);
    await Task.Delay(500);
    Screenshot("recovery");
    Check("focus change keeps the text", model.Recent.FirstOrDefault() is { Outcome.Status: DeliveryStatus.NotAttempted } kept && Clipboard()?.ReplaceLineEndings("\n") == kept.Result.Text, $"{model.Recent.FirstOrDefault()?.Outcome}");
    second.Kill();
    notepad.Kill();
    Console.WriteLine($"working set {Process.GetCurrentProcess().WorkingSet64 >> 20} MB");
    Dispatcher.UIThread.Post(VoiceApp.Quit);
    Check("app quits", thread.Join(10000));
}
Console.WriteLine(failures == 0 ? "ALL WINDOWS CHECKS PASSED" : $"{failures} WINDOWS CHECKS FAILED");
Environment.Exit(failures);

internal static class AppRunner
{
    public static void Run() => AInauten.Voice.App.Program.BuildApp().StartWithClassicDesktopLifetime([], ShutdownMode.OnExplicitShutdown);
}

/// <summary>Plays a file in real time, followed by silence.</summary>
internal sealed class Playback(float[] samples) : IRecorder
{
    private System.Threading.Timer? timer;
    private int position;
    public event Action<float[]>? Samples;
    public event Action<Exception?>? Stopped;
    public void Start() => timer = new(_ =>
    {
        const int chunk = Audio.Rate / 20;
        var at = Interlocked.Add(ref position, chunk) - chunk;
        var data = new float[chunk];
        if (at < samples.Length) samples.AsSpan(at, Math.Min(chunk, samples.Length - at)).CopyTo(data);
        Samples?.Invoke(data);
    }, null, 0, 50);
    public void Dispose() { timer?.Dispose(); Stopped?.Invoke(null); }
}
