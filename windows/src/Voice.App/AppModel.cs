using AInauten.Voice.App.Platform;
using Avalonia.Threading;

namespace AInauten.Voice.App;

internal enum EngineState { MissingModels, Loading, Ready, Failed }
internal enum NoticeKind { Info, Success, Warning }
internal sealed record Notice(NoticeKind Kind, string Text, DateTime Until);
internal sealed record RecentResult(DictationResult Result, DeliveryOutcome Outcome, DateTime Time);

/// <summary>State of the app. Everything here runs on the interface thread unless noted.</summary>
internal sealed class AppModel
{
    private readonly ProfileStore store = new(AppPaths.Settings);
    private readonly DictationQueue queue = new();
    private readonly MediaPause media = new();
    private readonly Hotkeys? hotkeys;
    private readonly List<DictationPipeline> processing = [];
    private Recording? recording;
    private bool starting;
    private bool stopRequested;
    private bool handsFreeRequested;
    private bool cancelRequested;
    private CancellationTokenSource? download;

    public Profile Profile { get; private set; }
    public Settings Settings => Profile.Settings;
    public bool ProfileRecovered { get; }
    public HistoryStore History { get; } = new(AppPaths.History);
    public AudioFileHistory FileHistory { get; } = new(AppPaths.AudioFiles);
    public ISecretStore Secrets { get; } = OperatingSystem.IsWindows() ? new ProtectedSecrets() : new NoSecrets();
    public ModelStore Models { get; } = new(AppPaths.Models);
    public Updates Updates { get; } = new();
    public MeetingModel Meeting { get; }
    public FileQueue Files { get; }
    public FeedbackModel Feedback { get; internal set; }

    public EngineState Engine { get; private set; }
    public string EngineError { get; private set; } = "";
    public string FormatterStatus { get; private set; } = "";
    public (long Done, long Total, string Group)? Download { get; private set; }
    public string DownloadError { get; private set; } = "";
    public bool ShortcutsWork { get; }
    public bool GpuDisabledAfterCrash { get; }
    public string UpdateStatus { get; private set; } = "";
    public Notice? Notice { get; private set; }
    /// <summary>The last five results, only in memory.</summary>
    public List<RecentResult> Recent { get; } = [];
    public PracticeState Practice { get; } = new();

    public bool IsRecording => recording is not null || starting;
    public bool IsHandsFree => recording?.HandsFree ?? false;
    public bool IsPractice => recording?.Practice ?? false;
    public int ProcessingCount => processing.Count;
    public TimeSpan RecordingTime => recording is { } x ? DateTime.UtcNow - x.Started : TimeSpan.Zero;

    public event Action? Changed;
    public event Action? HistoryChanged;
    public event Action<float[]>? Levels;
    public event Action<RecentResult>? RecoveryNeeded;
    public event Action? OpenRequested;

    private ParakeetEngine? parakeet;
    private WhisperEngine? languages;
    private WhisperEngine? swiss;
    private LocalFormatter? formatter;

    private sealed class NoSecrets : ISecretStore { public string? Read(string name) => null; public void Write(string name, string? value) { } }
    private sealed class Recording
    {
        public required IRecorder Recorder;
        public readonly List<float[]> Early = [];
        public DictationPipeline? Pipeline;
        public FocusTarget? Target;
        public TextStyle Style;
        public bool HandsFree, Practice, Full;
        public long Samples;
        public DateTime Started = DateTime.UtcNow;
        public readonly PracticePause Pause = new();
        public readonly SpectrumMeter Meter = new();
    }

    public AppModel(bool background = true)
    {
        (Profile, ProfileRecovered) = store.Load();
        L10n.German = (Settings.InterfaceLanguage ?? System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName) == "de";
        Meeting = new(this);
        Files = new(this);
        Feedback = new(this);
        if (ProfileRecovered) Feedback.Remember("settings", "settings_load_failed");
        if (!background) return;
        if (File.Exists(AppPaths.GpuMarker))
        {
            // The last start ended while the graphics card was being tried.
            GpuDisabledAfterCrash = true;
            Settings.UseGpu = false;
            File.Delete(AppPaths.GpuMarker);
            Save();
        }
        hotkeys = new(x => Dispatcher.UIThread.Post(() => OnGesture(x)));
        ShortcutsWork = hotkeys.Active;
        ApplyShortcuts();
        // Posted, because awaits return to this thread only once the interface loop runs.
        Dispatcher.UIThread.Post(() => _ = LoadEnginesAsync());
        DispatcherTimer.Run(() => { _ = CheckForUpdatesAsync(false); return true; }, TimeSpan.FromHours(12));
        DispatcherTimer.RunOnce(() => _ = CheckForUpdatesAsync(false), TimeSpan.FromSeconds(20));
    }

    public void Save()
    {
        try { store.Save(Profile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or VoiceException) { Show(NoticeKind.Warning, L10n.T("Die Einstellungen konnten nicht gespeichert werden.", "The settings could not be saved.")); }
        ApplyShortcuts();
        Changed?.Invoke();
    }
    public void Notify() => Changed?.Invoke();
    private void ApplyShortcuts() => hotkeys?.Configure(Settings.Shortcuts, !Settings.ShortcutsPaused);
    public void RecordShortcut(Action<Shortcut, bool>? target) => hotkeys?.Record(target is null ? null : (x, done) => Dispatcher.UIThread.Post(() => target(x, done)));

    public void Show(NoticeKind kind, string text, double seconds = 4)
    {
        Notice = new(kind, text, DateTime.UtcNow.AddSeconds(seconds));
        Changed?.Invoke();
        var mine = Notice;
        DispatcherTimer.RunOnce(() => { if (Notice == mine) { Notice = null; Changed?.Invoke(); } }, TimeSpan.FromSeconds(seconds));
    }

    // MARK: Models

    public string[] RequiredGroups => Settings.SwissGerman ? [.. ModelGroups.Standard, ModelGroups.SwissGerman] : ModelGroups.Standard;
    public ISpeechEngine? Speech => Settings.SwissGerman ? swiss : parakeet;

    public async Task LoadEnginesAsync()
    {
        if (!Models.Installed(ModelGroups.Speech)) { Engine = EngineState.MissingModels; Changed?.Invoke(); return; }
        Engine = EngineState.Loading;
        Changed?.Invoke();
        try
        {
            var vad = Models.PathOf("silero_vad_v5.onnx");
            languages ??= new(Models.FileOf(ModelGroups.Languages), vad, false);
            parakeet ??= new(Models.Folder("parakeet"), vad, languages);
            await parakeet.PrepareAsync(default);
            if (Settings.SwissGerman && Models.Installed(ModelGroups.SwissGerman))
            {
                swiss ??= new(Models.FileOf(ModelGroups.SwissGerman), vad, true);
                await swiss.PrepareAsync(default);
            }
            else if (Settings.SwissGerman) { Settings.SwissGerman = false; Save(); }
            Engine = EngineState.Ready;
        }
        catch (Exception error) { Engine = EngineState.Failed; EngineError = L10n.Describe(error); Feedback.Remember("models", "model_load_failed"); }
        Changed?.Invoke();
        if (Engine == EngineState.Ready) await LoadFormatterAsync();
    }

    /// <summary>Dictation works before the text model is ready; those texts stay as recognised.</summary>
    private async Task LoadFormatterAsync()
    {
        if (formatter is not null || !Models.Installed(ModelGroups.Formatter)) return;
        FormatterStatus = L10n.T("Textoptimierung wird geladen", "Loading text optimisation");
        Changed?.Invoke();
        try
        {
            if (Settings.UseGpu) AtomicFile.Write(AppPaths.GpuMarker, []);
            formatter = new(Models.FileOf(ModelGroups.Formatter), () => Settings.UseGpu);
            await formatter.PrepareAsync(default);
            FormatterStatus = formatter.OnGpu ? L10n.T("Textoptimierung läuft auf der Grafikkarte", "Text optimisation runs on the graphics card") : L10n.T("Textoptimierung läuft auf dem Prozessor", "Text optimisation runs on the processor");
        }
        catch (Exception error) { formatter?.Dispose(); formatter = null; FormatterStatus = L10n.Describe(error); Feedback.Remember("models", "model_load_failed"); }
        finally { File.Delete(AppPaths.GpuMarker); }
        Changed?.Invoke();
    }

    public async Task DownloadModelsAsync(params string[] groups)
    {
        if (download is not null) return;
        using var cancel = download = new();
        DownloadError = "";
        Download = (0, Models.Size(groups), groups[0]);
        Changed?.Invoke();
        try
        {
            var shown = 0L;
            await Task.Run(() => Models.InstallAsync(groups, (done, total, group) =>
            {
                var now = Environment.TickCount64;
                if (now - shown < 250 && done < total) return;
                shown = now;
                Dispatcher.UIThread.Post(() => { if (download is not null) { Download = (done, total, group); Changed?.Invoke(); } });
            }, cancel.Token));
            if (groups.Contains(ModelGroups.SwissGerman)) { Settings.SwissGerman = true; Save(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { DownloadError = L10n.Describe(error); }
        download = null;
        Download = null;
        await LoadEnginesAsync();
    }
    public void CancelDownload() => download?.Cancel();

    /// <summary>The model file must not disappear while something still uses it.</summary>
    public bool SpeechBusy => IsRecording || processing.Count > 0 || Files.Busy || Meeting.Phase is MeetingPhase.Recording or MeetingPhase.Processing;

    public async Task DisableSwissGermanAsync(bool removeModel)
    {
        if (removeModel && SpeechBusy) { Show(NoticeKind.Warning, L10n.T("Es läuft noch eine Aufnahme oder Auswertung. Entferne das Modell danach.", "A recording or transcription is still running. Remove the model afterwards.")); return; }
        Settings.SwissGerman = false;
        Save();
        if (!removeModel) return;
        var engine = swiss;
        swiss = null;
        try { await Task.Run(() => { engine?.Dispose(); Models.Remove(ModelGroups.SwissGerman); }); }
        catch (Exception error) { Show(NoticeKind.Warning, L10n.Describe(error)); }
        Changed?.Invoke();
    }

    private ITextFormatter? FormatterFor() => Settings.CloudEnabled ? new CloudFormatter(Settings.CloudEndpoint, Settings.CloudModel, Secrets) : formatter;

    // MARK: Dictation

    private void OnGesture(Gesture gesture)
    {
        switch (gesture)
        {
            case Gesture.Start: _ = StartAsync(false); break;
            case Gesture.HandsFree: if (recording is not null) { recording.HandsFree = true; Changed?.Invoke(); } else if (starting) handsFreeRequested = true; else _ = StartAsync(true); break;
            case Gesture.Stop: _ = StopAsync(true); break;
            case Gesture.Cancel: Cancel(); break;
            case Gesture.CopyLast: CopyLast(); break;
            case Gesture.PasteLast: _ = PasteLastAsync(); break;
        }
    }

    public async Task StartAsync(bool handsFree, bool practice = false)
    {
        if (IsRecording) return;
        if (Engine != EngineState.Ready)
        {
            hotkeys?.Reset();
            Show(NoticeKind.Warning, Engine switch
            {
                EngineState.Loading => L10n.T("Die Spracherkennung wird noch geladen.", "Speech recognition is still loading."),
                EngineState.Failed => EngineError,
                _ => L10n.T("Lade zuerst die Sprachmodelle.", "Download the speech models first."),
            });
            if (Engine != EngineState.Loading) OpenRequested?.Invoke();
            return;
        }
        if (!queue.HasCapacity) { hotkeys?.Reset(); Show(NoticeKind.Warning, L10n.T("Es warten schon viele Aufnahmen. Einen Moment bitte.", "Many recordings are waiting already. One moment please.")); return; }
        starting = true;
        if (hotkeys is not null) hotkeys.CancelEnabled = true;
        stopRequested = cancelRequested = handsFreeRequested = false;
        Recording? current = null;
        try
        {
            var device = Settings.MicrophoneId;
            var target = practice ? null : Task.Run(() => Automation.Capture());
            var recorder = await Task.Run(() => Microphones.Open(device));
            current = new() { Recorder = recorder, HandsFree = handsFree, Practice = practice };
            recorder.Samples += x => OnSamples(current, x);
            recorder.Stopped += error => Dispatcher.UIThread.Post(() => { if (recording == current && error is not null) _ = StopAsync(); });
            await Task.Run(recorder.Start);
            current.HandsFree |= handsFreeRequested; // the second tap came while the microphone was starting
            recording = current;
            starting = false;
            if (cancelRequested) { Cancel(); return; }
            if (Settings.PauseMedia) _ = media.PauseAsync();
            if (practice) Practice.Begin();
            Changed?.Invoke();
            if (target is not null) current.Target = await target;
            if (recording != current) return; // cancelled in the meantime
            current.Style = Settings.StyleFor(current.Target?.App);
            var pipeline = new DictationPipeline(Speech!, FormatterFor(), current.Style, Profile.Dictionary, Settings.Languages);
            lock (current)
            {
                foreach (var chunk in current.Early) pipeline.Append(chunk);
                current.Early.Clear();
                current.Pipeline = pipeline;
            }
            if (stopRequested && recording == current) await StopAsync(true);
        }
        catch (Exception error)
        {
            current?.Recorder.Dispose();
            recording = null;
            starting = false;
            hotkeys?.Reset();
            AfterRecording();
            var explained = Microphones.Explain(error);
            if (practice) Practice.Fail(L10n.Describe(explained));
            Show(NoticeKind.Warning, L10n.Describe(explained), 6);
            if (explained is MicrophoneDeniedException) OpenRequested?.Invoke();
        }
    }

    /// <summary>Runs on the audio thread.</summary>
    private void OnSamples(Recording current, float[] samples)
    {
        lock (current)
        {
            current.Samples += samples.Length;
            if (current.Pipeline is null) current.Early.Add((float[])samples.Clone());
            else if (!current.Full && !current.Pipeline.Append((float[])samples.Clone())) { current.Full = true; Dispatcher.UIThread.Post(() => _ = StopAsync()); }
        }
        var levels = current.Meter.Levels(samples);
        Dispatcher.UIThread.Post(() =>
        {
            if (recording != current) return;
            Levels?.Invoke(levels);
            if (current.Practice && current.Pause.ShouldStop(levels.Max(), RecordingTime.TotalSeconds)) _ = StopAsync();
        });
    }

    /// <param name="shortcut">False when a button, the time limit or a lost microphone ends the recording. The shortcut must then start a new one.</param>
    public async Task StopAsync(bool shortcut = false)
    {
        if (recording is not { } current) { stopRequested = starting; return; }
        if (!shortcut) hotkeys?.Reset();
        if (current.Pipeline is not { } pipeline) { stopRequested = true; return; }
        recording = null;
        processing.Add(pipeline);
        // The last syllable is still on its way through the sound driver.
        await Task.Delay(120);
        try { await Task.Run(current.Recorder.Dispose); } catch (Exception) { }
        if (current.Practice) Practice.Process();
        AfterRecording();
        await queue.Enqueue(current.Samples, () => Dispatcher.UIThread.InvokeAsync(() => FinishAsync(current, pipeline)));
    }

    private void AfterRecording()
    {
        if (!IsRecording) _ = media.ResumeAsync();
        if (hotkeys is not null) hotkeys.CancelEnabled = IsRecording || processing.Count > 0;
        Changed?.Invoke();
    }

    public void Cancel()
    {
        hotkeys?.Reset();
        cancelRequested = starting;
        if (recording is { } current)
        {
            recording = null;
            if (current.Practice) Practice.Cancel();
            _ = Task.Run(async () => { current.Recorder.Dispose(); if (current.Pipeline is { } x) await x.DisposeAsync(); });
            AfterRecording();
            Show(NoticeKind.Info, L10n.T("Verworfen", "Discarded"), 1.5);
        }
        else if (processing.LastOrDefault() is { } last) last.Cancel();
    }
    public void UseOriginal() => processing.FirstOrDefault()?.RequestOriginal();

    private async Task FinishAsync(Recording current, DictationPipeline pipeline)
    {
        try
        {
            var result = await Task.Run(pipeline.FinishAsync);
            if (string.IsNullOrWhiteSpace(result.Text))
            {
                var text = L10n.T("Keine Sprache erkannt.", "No speech recognised.");
                if (current.Practice) Practice.Fail(text); else Show(NoticeKind.Warning, text);
                return;
            }
            if (current.Practice)
            {
                Practice.Finish(result);
                Settings.PracticeCompleted = true;
                Save();
                return;
            }
            DeliveryOutcome outcome;
            try { outcome = await Insertion.InsertAsync(result.Text, current.Target, Settings.ClipboardInsertion); }
            catch (Exception error) { outcome = new(DeliveryStatus.Failed, L10n.Describe(error)); }
            Remember(result, outcome, current);
            if (outcome.ShouldShowRecovery) return;
            Show(outcome.Status == DeliveryStatus.Confirmed ? NoticeKind.Success : NoticeKind.Info, outcome.Status == DeliveryStatus.Confirmed ? L10n.T("Eingefügt", "Inserted") : L10n.T("Gesendet", "Sent"), 1.5);
        }
        catch (OperationCanceledException) { if (current.Practice) Practice.Cancel(); Show(NoticeKind.Info, L10n.T("Abgebrochen", "Cancelled"), 1.5); }
        catch (PartialDictationException partial) when (!current.Practice)
        {
            // An incomplete text is never inserted.
            Feedback.Remember("recognition", "processing_failed");
            Remember(partial.Result, new(DeliveryStatus.NotAttempted, L10n.Describe(partial)), current);
        }
        catch (Exception error)
        {
            Feedback.Remember("recognition", "processing_failed");
            if (current.Practice) Practice.Fail(L10n.Describe(error));
            Show(NoticeKind.Warning, L10n.Describe(error));
        }
        finally
        {
            processing.Remove(pipeline);
            await pipeline.DisposeAsync();
            AfterRecording();
        }
    }

    private void Remember(DictationResult result, DeliveryOutcome outcome, Recording current)
    {
        var item = new RecentResult(result, outcome, DateTime.Now);
        Recent.Insert(0, item);
        if (Recent.Count > 5) Recent.RemoveAt(5);
        if (Settings.HistoryEnabled)
            try
            {
                History.Insert(new(result.Id, DateTimeOffset.Now, result.Text, result.Original, result.Duration, current.Style, current.Target?.App, current.Target?.AppName, result.UsedFallback, result.IsComplete, outcome.Status));
                HistoryChanged?.Invoke();
            }
            catch (Exception) { Show(NoticeKind.Warning, L10n.T("Der Verlauf konnte nicht gespeichert werden.", "The history could not be saved.")); }
        if (outcome.ShouldShowRecovery) RecoveryNeeded?.Invoke(item);
    }

    public void RaiseHistoryChanged() => HistoryChanged?.Invoke();

    private string? LastText()
    {
        if (Recent.Count > 0) return Recent[0].Result.Text;
        try { return Settings.HistoryEnabled ? History.Page(new(), 1).Entries.FirstOrDefault()?.Text : null; } catch (Exception) { return null; }
    }
    public void CopyLast()
    {
        if (LastText() is not { } text) { Show(NoticeKind.Info, L10n.T("Es gibt noch kein Diktat.", "There is no dictation yet.")); return; }
        Copy(text);
    }
    /// <summary>For every copy button: says "Copied" only when Windows took the text.</summary>
    public void Copy(string text)
    {
        if (WindowsClipboard.SetText(text, false) is not null) Show(NoticeKind.Success, L10n.T("Kopiert", "Copied"), 1.5);
        else Show(NoticeKind.Warning, L10n.T("Kopieren hat nicht geklappt. Eine andere App blockiert die Zwischenablage.", "Copying did not work. Another app is blocking the clipboard."));
    }
    private async Task PasteLastAsync()
    {
        if (LastText() is not { } text) { Show(NoticeKind.Info, L10n.T("Es gibt noch kein Diktat.", "There is no dictation yet.")); return; }
        var target = await Task.Run(() => Automation.Capture());
        var outcome = await Insertion.InsertAsync(text, target, Settings.ClipboardInsertion);
        if (outcome.ShouldShowRecovery) Show(NoticeKind.Warning, outcome.Reason);
    }

    // MARK: Updates

    public async Task CheckForUpdatesAsync(bool manual)
    {
        if (!manual && !Settings.AutomaticUpdates) return;
        if (!Updates.Installed) { if (manual) { UpdateStatus = L10n.T("Updates funktionieren nur in der installierten App.", "Updates only work in the installed app."); Changed?.Invoke(); } return; }
        try
        {
            if (manual) { UpdateStatus = L10n.T("Suche nach Updates …", "Checking for updates …"); Changed?.Invoke(); }
            var version = await Updates.CheckAsync();
            UpdateStatus = version is null ? L10n.T("Du hast die neueste Version.", "You have the latest version.") : L10n.T($"Version {version} ist geladen und wird beim Beenden installiert.", $"Version {version} is downloaded and will be installed when you quit.");
        }
        catch (Exception error) { UpdateStatus = L10n.Describe(error); if (manual) Feedback.Remember("updates", "update_failed"); }
        Changed?.Invoke();
    }

    // MARK: Wispr import

    public ImportResult ImportWispr(ImportPreview preview)
    {
        // Checked on a copy first, so an import that does not fit changes nothing.
        var candidate = ProfileStore.Copy(Profile);
        var result = WisprImport.Apply(preview, candidate);
        ProfileStore.Validate(candidate);
        store.SaveUndo(Profile);
        Profile = candidate;
        Save();
        return result;
    }
    public bool CanUndoImport => store.CanUndoImport;
    public void UndoImport() { store.UndoImport(Profile); Save(); }
    public void ReplaceProfile(Profile profile) { Profile = profile; Save(); }

    public void Shutdown()
    {
        hotkeys?.Dispose();
        recording?.Recorder.Dispose();
        Task.Run(media.ResumeAsync).Wait(1000);
        Meeting.Dispose();
        // Also without automatic updates: whatever is downloaded here was requested by hand.
        try { Updates.ApplyOnExit(); } catch (Exception) { }
        // Quitting while the text model loads is no graphics card failure.
        try { File.Delete(AppPaths.GpuMarker); } catch (Exception) { }
        History.Dispose();
    }
}

internal enum PracticePhase { Idle, Recording, Processing, Done, Failed }
internal sealed class PracticeState
{
    public PracticePhase Phase { get; private set; }
    public DictationResult? Result { get; private set; }
    public string Message { get; private set; } = "";
    public bool Active => Phase is PracticePhase.Recording or PracticePhase.Processing;
    public void Begin() { Phase = PracticePhase.Recording; Result = null; Message = ""; }
    public void Process() => Phase = PracticePhase.Processing;
    public void Finish(DictationResult result) { Phase = PracticePhase.Done; Result = result; }
    public void Fail(string message) { Phase = PracticePhase.Failed; Message = message; }
    public void Cancel() => Phase = PracticePhase.Idle;
}
