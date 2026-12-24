using System.Collections.ObjectModel;
using AInauten.Voice.App.Platform;
using Avalonia.Threading;

namespace AInauten.Voice.App;

internal enum MeetingPhase { Setup, Recording, Processing, Done }

/// <summary>One meeting at a time. Audio and notes stay in memory; only an export writes a file.</summary>
internal sealed class MeetingModel(AppModel app) : IDisposable
{
    private readonly List<float> microphone = [];
    private readonly List<float> appSound = [];
    private readonly List<IRecorder> recorders = [];
    private CancellationTokenSource? work;
    private DateTime started;
    private bool starting;
    private DispatcherTimer? clock;

    public MeetingPhase Phase { get; private set; }
    public double Progress { get; private set; }
    public string Message { get; private set; } = "";
    public string Title { get; set; } = "";
    public MeetingNotes? Notes { get; private set; }
    public bool RecordsApp { get; private set; }
    /// <summary>Quitting now would lose a recording or a transcript that was not exported.</summary>
    public bool Unsaved => Phase is MeetingPhase.Recording or MeetingPhase.Processing || Phase == MeetingPhase.Done && !Exported;
    public bool Exported { get; set; }
    public TimeSpan Elapsed => DateTime.UtcNow - started;
    public event Action? Changed;

    private bool Ready()
    {
        if (app.Engine == EngineState.Ready && app.Speech is not null) return true;
        Message = L10n.T("Lade zuerst die Sprachmodelle.", "Download the speech models first.");
        Changed?.Invoke();
        return false;
    }

    public async Task StartAsync(uint? process)
    {
        if (starting || Phase is MeetingPhase.Recording or MeetingPhase.Processing || !Ready()) return;
        starting = true;
        Message = "";
        microphone.Clear(); appSound.Clear();
        try
        {
            var device = app.Settings.MicrophoneId;
            recorders.Add(await Task.Run(() => Microphones.Open(device)));
            if (process is { } id) recorders.Add(new AppAudio(id));
            RecordsApp = process is not null;
            Collect(recorders[0], microphone);
            if (RecordsApp) Collect(recorders[1], appSound);
            // The app source goes first, because it takes longer to start.
            foreach (var recorder in Enumerable.Reverse(recorders)) await Task.Run(recorder.Start);
            started = DateTime.UtcNow;
            Phase = MeetingPhase.Recording;
            clock = new(TimeSpan.FromSeconds(1), DispatcherPriority.Normal, (_, _) =>
            {
                if (Elapsed.TotalSeconds >= Audio.MaximumMeetingSeconds) _ = StopAsync(); else Changed?.Invoke();
            });
            clock.Start();
        }
        catch (Exception error) { Release(); Message = L10n.Describe(Microphones.Explain(error)); }
        starting = false;
        Changed?.Invoke();
    }

    private void Collect(IRecorder recorder, List<float> target)
    {
        recorder.Samples += x => { lock (target) if (target.Count < Audio.MaximumMeetingSeconds * Audio.Rate) target.AddRange(x); };
        recorder.Stopped += error => { if (error is not null) Dispatcher.UIThread.Post(() => { if (Phase == MeetingPhase.Recording) { Message = L10n.T("Eine Tonquelle wurde getrennt. Die Aufnahme bis dahin wird ausgewertet.", "A sound source was disconnected. The recording so far is being processed."); _ = StopAsync(); } }); };
    }
    private void Release() { clock?.Stop(); foreach (var x in recorders) x.Dispose(); recorders.Clear(); }

    public async Task StopAsync()
    {
        if (Phase != MeetingPhase.Recording) return;
        Phase = MeetingPhase.Processing;
        Progress = 0;
        Changed?.Invoke();
        await Task.Run(Release);
        float[] first, second;
        lock (microphone) { first = [.. microphone]; microphone.Clear(); microphone.TrimExcess(); }
        lock (appSound) { second = [.. appSound]; appSound.Clear(); appSound.TrimExcess(); }
        await TranscribeAsync(RecordsApp ? [(first, MeetingSource.Microphone), (second, MeetingSource.App)] : [(first, MeetingSource.Microphone)]);
    }

    public async Task ImportAsync(string path)
    {
        if (starting || Phase is MeetingPhase.Recording or MeetingPhase.Processing || !Ready()) return;
        Phase = MeetingPhase.Processing;
        Progress = 0;
        Message = "";
        Title = Path.GetFileNameWithoutExtension(path);
        Changed?.Invoke();
        try { await TranscribeAsync([(await Task.Run(() => MediaFile.Decode(path, Audio.MaximumMeetingSeconds, default)), MeetingSource.File)]); }
        catch (Exception error) { Phase = MeetingPhase.Setup; Message = L10n.Describe(error); Changed?.Invoke(); }
    }

    private async Task TranscribeAsync(List<(float[] Samples, MeetingSource Source)> tracks)
    {
        using var cancel = work = new();
        try
        {
            var segments = new List<MeetingSegment>();
            for (var i = 0; i < tracks.Count; i++)
            {
                var (samples, source) = tracks[i];
                var index = i;
                segments.AddRange(await Task.Run(() => MeetingTranscription.RunAsync(samples, source, app.Speech!, app.Settings.Languages,
                    x => Dispatcher.UIThread.Post(() => { Progress = (index + x) / tracks.Count; Changed?.Invoke(); }), cancel.Token)));
            }
            if (segments.Count == 0) throw new VoiceException("Es wurde keine Sprache erkannt.", "No speech was recognised.");
            Notes = new(segments);
            Exported = false;
            Phase = MeetingPhase.Done;
        }
        catch (OperationCanceledException) { Phase = MeetingPhase.Setup; Message = L10n.T("Abgebrochen. Die Aufnahme wurde verworfen.", "Cancelled. The recording was discarded."); }
        catch (Exception error) { Phase = MeetingPhase.Setup; Message = L10n.Describe(error); }
        work = null;
        Changed?.Invoke();
    }

    public void Cancel()
    {
        if (Phase == MeetingPhase.Recording) { Release(); lock (microphone) microphone.Clear(); lock (appSound) appSound.Clear(); Phase = MeetingPhase.Setup; Message = L10n.T("Die Aufnahme wurde verworfen.", "The recording was discarded."); Changed?.Invoke(); }
        else work?.Cancel();
    }
    public void Clear() { Notes = null; Title = ""; Message = ""; Phase = MeetingPhase.Setup; Changed?.Invoke(); }
    internal void Preview(MeetingNotes notes, string title) { Notes = notes; Title = title; Phase = MeetingPhase.Done; }
    public void Dispose() { work?.Cancel(); Release(); }
}

internal enum FileJobState { Waiting, Running, Done, Failed }
internal sealed class FileJob(string path)
{
    public string Path { get; } = path;
    public string Name => System.IO.Path.GetFileName(Path);
    public FileJobState State { get; set; }
    public double Progress { get; set; }
    public string Message { get; set; } = "";
    public CancellationTokenSource Cancel { get; } = new();
}

internal sealed class FileQueue(AppModel app)
{
    private const int Limit = 32, MaximumSeconds = 20 * 60;
    private bool running;
    public bool Busy => running;
    public ObservableCollection<FileJob> Jobs { get; } = [];
    public event Action? Changed;
    /// <summary>Only the progress of one file moved.</summary>
    public event Action<FileJob>? Progressed;

    public void Add(IEnumerable<string> paths)
    {
        var pending = Jobs.Where(x => x.State is FileJobState.Waiting or FileJobState.Running).Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths.Select(Path.GetFullPath))
        {
            if (pending.Count >= Limit) { app.Show(NoticeKind.Warning, L10n.T("Es passen höchstens 32 Dateien in die Warteschlange.", "The queue holds at most 32 files.")); break; }
            if (File.Exists(path) && MediaFile.Extensions.Contains(Path.GetExtension(path).ToLowerInvariant()) && pending.Add(path)) Jobs.Add(new(path));
        }
        Changed?.Invoke();
        if (!running) _ = RunAsync();
    }

    private async Task RunAsync()
    {
        running = true;
        while (Jobs.FirstOrDefault(x => x.State == FileJobState.Waiting) is { } job)
        {
            job.State = FileJobState.Running;
            Changed?.Invoke();
            try
            {
                if (app.Engine != EngineState.Ready || app.Speech is not { } speech) throw new VoiceException("Lade zuerst die Sprachmodelle.", "Download the speech models first.");
                var languages = app.Settings.Languages;
                var words = await Task.Run(async () => await LongTranscription.RunAsync(MediaFile.Decode(job.Path, MaximumSeconds, job.Cancel.Token), speech, languages,
                    x => Dispatcher.UIThread.Post(() => { job.Progress = x; Progressed?.Invoke(job); }), job.Cancel.Token));
                var text = new DictionaryMatcher(app.Profile.Dictionary).Replace(ParagraphLayout.Apply(string.Join(' ', words.Select(x => x.Text)), TextStyle.Cleaned));
                if (text.Length == 0) throw new VoiceException("In dieser Datei wurde keine Sprache erkannt.", "No speech was recognised in this file.");
                app.FileHistory.Insert(new(Guid.NewGuid(), job.Name, text, DateTimeOffset.Now, job.Path));
                job.State = FileJobState.Done;
                Jobs.Remove(job);
            }
            catch (OperationCanceledException) { Jobs.Remove(job); }
            catch (Exception error) { job.State = FileJobState.Failed; job.Message = L10n.Describe(error); }
            Changed?.Invoke();
        }
        running = false;
    }

    public void Remove(FileJob job)
    {
        job.Cancel.Cancel();
        if (job.State != FileJobState.Running) Jobs.Remove(job);
        Changed?.Invoke();
    }
}
