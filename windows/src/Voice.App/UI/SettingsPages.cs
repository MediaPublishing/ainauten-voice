using AInauten.Voice.App.Platform;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AInauten.Voice.App.UI;

/// <summary>Records and lists the combinations for one action.</summary>
internal sealed class ShortcutEditor : ContentControl
{
    private readonly AppModel app;
    private readonly List<Shortcut> shortcuts;
    private readonly int minimum;
    private string? prompt;
    private bool recording;
    private Window? window;
    private IDisposable? limit;

    public ShortcutEditor(AppModel app, List<Shortcut> shortcuts, int minimum = 0) { this.app = app; this.shortcuts = shortcuts; this.minimum = minimum; Build(); }

    private void Build()
    {
        var row = Ui.Wrap(shortcuts.Select(x => (Control)new Border
        {
            CornerRadius = new(5), Padding = new(10, 2, 4, 2),
            Child = Ui.Row(4, Ui.Text(x.Label, 12).With(y => y.VerticalAlignment = VerticalAlignment.Center),
                shortcuts.Count > minimum ? Ui.IconButton(Icons.X, L10n.T($"{x.Label} entfernen", $"Remove {x.Label}"), () => { shortcuts.Remove(x); app.Save(); Build(); }, Palette.Muted) : null),
        }.Brush(Border.BackgroundProperty, Palette.Surface)));
        row.Children.Add(recording ? Ui.Button(L10n.T("Abbrechen", "Cancel"), Stop) : Ui.Button(minimum == 1 && shortcuts.Count == 1 ? L10n.T("Ändern", "Change") : L10n.T("Hinzufügen", "Add"), Record));
        Content = Ui.Column(4, row, prompt is null ? null : Ui.Text(prompt, 12, recording ? Palette.Accent : Palette.Warn));
    }

    private void Record()
    {
        recording = true;
        prompt = L10n.T("Drücke jetzt die Tastenkombination", "Press the shortcut now");
        Build();
        // While recording, no key reaches any app. That must end when the window is closed or nobody presses anything.
        window = TopLevel.GetTopLevel(this) as Window;
        if (window is not null) window.Deactivated += Deactivated;
        limit = DispatcherTimer.RunOnce(Stop, TimeSpan.FromSeconds(15));
        app.RecordShortcut((shortcut, complete) =>
        {
            if (!recording) return;
            if (!complete) { prompt = shortcut.Label + " …"; Build(); return; }
            End();
            var taken = app.Settings.Shortcuts.All().Any(x => x == shortcut);
            prompt = shortcut.Problem() ?? (taken && !shortcuts.Contains(shortcut) ? L10n.T($"{shortcut.Label} ist schon für eine andere Aktion vergeben.", $"{shortcut.Label} is already used for another action.") : null);
            if (prompt is null && !taken)
            {
                if (minimum == 1 && shortcuts.Count == 1) shortcuts.Clear();
                shortcuts.Add(shortcut);
                app.Save();
            }
            Build();
        });
    }
    private void End()
    {
        app.RecordShortcut(null);
        recording = false;
        limit?.Dispose();
        if (window is not null) window.Deactivated -= Deactivated;
        window = null;
    }
    private void Deactivated(object? sender, EventArgs e) => Stop();
    private void Stop() { End(); prompt = null; Build(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); if (recording) Stop(); }
}

/// <summary>Pages whose controls keep their own state are built once.</summary>
internal abstract class StaticPage(AppModel app, MainWindow window) : PageView(app, window)
{
    private bool built;
    public override void Refresh() { if (!built) { built = true; Content = Build(); } }
    protected abstract Control Build();
    protected void Rebuild() => Content = Build();
}

internal sealed class DictationPage(AppModel app, MainWindow window) : StaticPage(app, window)
{
    private ToggleSwitch? pause;
    /// <summary>The tray menu can pause the shortcuts too.</summary>
    public override void Refresh() { base.Refresh(); if (pause is not null) pause.IsChecked = App.Settings.ShortcutsPaused; }
    protected override Control Build()
    {
        var x = App.Settings;
        List<(string?, string)> microphones = [(null, L10n.T("Windows-Standard", "Windows default")), .. OperatingSystem.IsWindows() ? Microphones.List().Select(y => ((string?)y.Id, y.Name)) : []];
        if (x.MicrophoneId is { } chosen && microphones.All(y => y.Item1 != chosen)) microphones.Add((chosen, L10n.T("Gewähltes Mikrofon (nicht verbunden)", "Chosen microphone (not connected)")));
        Control Keys(string title, string? detail, List<Shortcut> list, int minimum = 0) => Ui.Column(6, Ui.Text(title, weight: FontWeight.Medium), detail is null ? null : Ui.Muted(detail), new ShortcutEditor(App, list, minimum));
        return Ui.Column(22,
            Ui.Heading(L10n.T("Tastenkürzel", "Shortcuts")),
            App.ShortcutsWork || !OperatingSystem.IsWindows() ? null : Ui.Text(L10n.T("Windows hat die Tastenkürzel nicht freigegeben. Starte die App neu.", "Windows did not allow the shortcuts. Restart the app."), color: Palette.Warn),
            Keys(L10n.T("Halten zum Sprechen", "Hold to talk"), L10n.T("Zweimal kurz drücken nimmt freihändig auf.", "Press twice quickly to record hands-free."), x.Shortcuts.Hold, 1),
            Keys(L10n.T("Freihändig starten und beenden", "Start and stop hands-free"), L10n.T("Einmal drücken startet, noch einmal beendet.", "Press once to start, again to stop."), x.Shortcuts.HandsFree),
            Keys(L10n.T("Abbrechen", "Cancel"), L10n.T("Esc funktioniert während der Aufnahme immer.", "Esc always works while recording."), x.Shortcuts.Cancel),
            Keys(L10n.T("Letztes Diktat kopieren", "Copy last dictation"), null, x.Shortcuts.CopyLast),
            Keys(L10n.T("Letztes Diktat einfügen", "Paste last dictation"), null, x.Shortcuts.PasteLast),
            Ui.Setting(L10n.T("Tastenkürzel pausieren", "Pause shortcuts"), null, pause = Ui.Switch(x.ShortcutsPaused, y => { if (x.ShortcutsPaused == y) return; x.ShortcutsPaused = y; App.Save(); })),
            Ui.Line(), Ui.Heading(L10n.T("Sprache", "Language")),
            Ui.Muted(L10n.T("Wähle nur Sprachen, die du wirklich sprichst. Das macht die Erkennung sicherer.", "Select only the languages you speak. This makes recognition more reliable.")),
            new LanguagePicker(App),
            Ui.Line(), Ui.Heading(L10n.T("Aufnahme und Einfügen", "Recording and insertion")),
            Ui.Setting(L10n.T("Mikrofon", "Microphone"), null, Ui.Choice(microphones, x.MicrophoneId, y => { x.MicrophoneId = y; App.Save(); }, 280)),
            Ui.Setting(L10n.T("Medien beim Diktieren pausieren", "Pause media while dictating"), L10n.T("Hält Musik und Videos an und setzt sie danach fort.", "Pauses music and videos and resumes them afterwards."), Ui.Switch(x.PauseMedia, y => { x.PauseMedia = y; App.Save(); })),
            Ui.Setting(L10n.T("Über die Zwischenablage einfügen", "Insert through the clipboard"), L10n.T("Schneller bei langen Texten. Der vorherige Inhalt wird danach wiederhergestellt. Ausgeschaltet tippt die App den Text ein.", "Faster for long texts. The previous content is restored afterwards. When off, the app types the text."), Ui.Switch(x.ClipboardInsertion, y => { x.ClipboardInsertion = y; App.Save(); })),
            Ui.Setting(L10n.T("Grafikkarte für die Textoptimierung", "Graphics card for text optimisation"), App.GpuDisabledAfterCrash ? L10n.T("Ausgeschaltet, weil der letzte Start damit abgebrochen ist. Wirkt nach einem Neustart der App.", "Turned off because the last start failed with it. Takes effect after restarting the app.") : L10n.T("Deutlich schneller, wenn deine Grafikkarte genug Speicher hat. Wirkt nach einem Neustart der App.", "Much faster if your graphics card has enough memory. Takes effect after restarting the app."),
                Ui.Switch(x.UseGpu, y => { x.UseGpu = y; App.Save(); })),
            Ui.Line(), Ui.Heading("App"),
            Ui.Setting(L10n.T("Mit Windows starten", "Start with Windows"), null, Ui.Switch(OperatingSystem.IsWindows() && Shell.StartsWithWindows, y => Shell.StartsWithWindows = y)),
            Ui.Setting(L10n.T("Nur im Infobereich starten", "Start in the notification area only"), L10n.T("Öffnet beim Start kein Fenster.", "Does not open a window at startup."), Ui.Switch(x.TrayOnly, y => { x.TrayOnly = y; App.Save(); })),
            Ui.Setting(L10n.T("Sprache der App", "App language"), null, Ui.Choice<string?>([(null, L10n.T("Wie Windows", "Same as Windows")), ("de", "Deutsch"), ("en", "English")], x.InterfaceLanguage, y =>
            {
                x.InterfaceLanguage = y;
                L10n.German = (y ?? System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName) == "de";
                App.Save();
                Main.Navigate(Page.Dictation);
            })));
    }
}

internal sealed class LanguagePicker : ContentControl
{
    private static readonly string[] Codes = "de en bg da et fi fr el it hr lv lt mt nl pl pt ro ru sk sl es sv cs uk hu".Split(' ');
    private readonly AppModel app;
    private Action build = () => { };
    private List<string> shown = [];
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); app.Changed += Update; Update(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); app.Changed -= Update; }
    /// <summary>An import can change the languages.</summary>
    private void Update() { if (!shown.SequenceEqual(app.Settings.Languages)) build(); }
    public LanguagePicker(AppModel app)
    {
        this.app = app;
        void Build()
        {
            shown = [.. app.Settings.Languages];
            Content = Ui.Wrap(Codes.Select(code =>
            {
                var selected = app.Settings.Languages.Contains(code);
                var name = L10n.Culture.TwoLetterISOLanguageName == "de" ? German(code) : System.Globalization.CultureInfo.GetCultureInfo(code).EnglishName;
                var chip = new Button { Content = Ui.Row(6, selected ? Ui.Icon(Icons.Check, 11, Palette.Accent) : null, Ui.Text(name, 12)), Padding = new(12, 5), CornerRadius = new(14), BorderThickness = new(1) }
                    .Brush(BackgroundProperty, selected ? Palette.Selected : Palette.Background).Brush(BorderBrushProperty, selected ? Palette.Accent : Palette.Line);
                Avalonia.Automation.AutomationProperties.SetName(chip, name + (selected ? L10n.T(", ausgewählt", ", selected") : ""));
                chip.Click += (_, _) =>
                {
                    if (selected && app.Settings.Languages.Distinct().Count() == 1) return;
                    app.Settings.Languages.RemoveAll(x => x == code);
                    if (!selected) app.Settings.Languages.Add(code);
                    app.Save();
                };
                return (Control)chip;
            }));
        }
        build = Build;
        Build();
    }
    /// <summary>Written out, because the names must not depend on the language of Windows.</summary>
    private static string German(string code) => code switch
    {
        "de" => "Deutsch", "en" => "Englisch", "bg" => "Bulgarisch", "da" => "Dänisch", "et" => "Estnisch", "fi" => "Finnisch", "fr" => "Französisch", "el" => "Griechisch",
        "it" => "Italienisch", "hr" => "Kroatisch", "lv" => "Lettisch", "lt" => "Litauisch", "mt" => "Maltesisch", "nl" => "Niederländisch", "pl" => "Polnisch", "pt" => "Portugiesisch",
        "ro" => "Rumänisch", "ru" => "Russisch", "sk" => "Slowakisch", "sl" => "Slowenisch", "es" => "Spanisch", "sv" => "Schwedisch", "cs" => "Tschechisch", "uk" => "Ukrainisch", _ => "Ungarisch",
    };
}

internal sealed class SetupPage(AppModel app, MainWindow window) : PageView(app, window)
{
    private Control? wispr, languages;
    public override void Refresh()
    {
        var number = 0;
        Control Step(string title, bool done, Control body)
        {
            number++;
            return Ui.Card(Ui.Column(12, Ui.Row(10,
            new Border { Width = 24, Height = 24, CornerRadius = new(12), Child = done ? Ui.Icon(Icons.Check, 12, Palette.Good).With(x => x.HorizontalAlignment = HorizontalAlignment.Center) : Ui.Text(number.ToString(), 12, weight: FontWeight.SemiBold).With(x => { x.HorizontalAlignment = HorizontalAlignment.Center; x.VerticalAlignment = VerticalAlignment.Center; }) }.Brush(Border.BackgroundProperty, Palette.Background),
            Ui.Text(title, 15, weight: FontWeight.SemiBold)), body));
        }
        var installed = App.Models.Installed(ModelGroups.Standard);
        var practiced = App.Settings.PracticeCompleted;
        Content = Ui.Column(16,
            Step(L10n.T("Sprachmodelle laden", "Download the speech models"), installed, Models(installed)),
            WisprImport.DefaultFolder is { Length: > 0 } && new WisprImport(WisprImport.DefaultFolder).Available ? Step(L10n.T("Aus Wispr Flow übernehmen (optional)", "Import from Wispr Flow (optional)"), App.CanUndoImport, wispr ??= new WisprPanel(App)) : null,
            Step(L10n.T("Deine Sprachen", "Your languages"), true, languages ??= new LanguagePicker(App)),
            Step(L10n.T("Mikrofon erlauben", "Allow the microphone"), practiced, Ui.Column(10, Ui.Muted(L10n.T("Windows fragt Desktop-Apps nicht einzeln. Der Zugriff muss unter Datenschutz und Sicherheit › Mikrofon für Desktop-Apps eingeschaltet sein.", "Windows does not ask for each desktop app. Access must be turned on for desktop apps under Privacy & security › Microphone.")),
                Ui.Button(L10n.T("Windows-Einstellungen öffnen", "Open Windows Settings"), Shell.OpenMicrophoneSettings, Icons.ExternalLink).With(x => x.HorizontalAlignment = HorizontalAlignment.Left))),
            Step(L10n.T("Probediktat", "Practice dictation"), practiced, Practice()),
            installed && practiced && !App.Settings.OnboardingComplete ? Ui.Button(L10n.T("Einrichtung abschließen", "Finish setup"), () => { App.Settings.OnboardingComplete = true; App.Save(); Main.Navigate(Page.Overview); }, Icons.Check, true) : null);
    }

    private Control Models(bool installed)
    {
        if (App.Download is { } x)
            return Ui.Column(10, Ui.Progress((double)x.Done / Math.Max(1, x.Total)), Ui.Muted(L10n.T($"{Ui.Bytes(x.Done)} von {Ui.Bytes(x.Total)}", $"{Ui.Bytes(x.Done)} of {Ui.Bytes(x.Total)}")), Ui.Button(L10n.T("Anhalten", "Pause"), App.CancelDownload).With(y => y.HorizontalAlignment = HorizontalAlignment.Left));
        if (installed)
            return Ui.Column(4, Ui.Text(App.Engine switch { EngineState.Ready => L10n.T("Die Spracherkennung ist bereit.", "Speech recognition is ready."), EngineState.Loading => L10n.T("Die Spracherkennung wird geladen.", "Speech recognition is loading."), _ => App.EngineError }), App.Settings.CloudEnabled ? Ui.Muted(L10n.T("Die Textoptimierung läuft über deinen Cloud-Dienst.", "Text optimisation uses your cloud service.")) : App.FormatterStatus == "" ? null : Ui.Muted(App.FormatterStatus));
        return Ui.Column(10, Ui.Muted(L10n.T($"Einmaliger Download von {Ui.Bytes(App.Models.Size(ModelGroups.Standard))}. Danach arbeitet die App ohne Internet. Ein unterbrochener Download wird fortgesetzt.", $"One download of {Ui.Bytes(App.Models.Size(ModelGroups.Standard))}. After that the app works offline. An interrupted download continues where it stopped.")),
            App.DownloadError == "" ? null : Ui.Text(App.DownloadError, color: Palette.Warn),
            Ui.Button(L10n.T("Modelle laden", "Download models"), () => _ = App.DownloadModelsAsync(ModelGroups.Standard), Icons.Download, true).With(y => y.HorizontalAlignment = HorizontalAlignment.Left));
    }

    private Control Practice()
    {
        var x = App.Practice;
        var button = x.Phase switch
        {
            PracticePhase.Recording => Ui.Button(L10n.T("Fertig", "Done"), () => _ = App.StopAsync(), Icons.Square, true),
            PracticePhase.Processing => Ui.Button(L10n.T("Wird erkannt …", "Recognising …"), () => { }, enabled: false),
            _ => Ui.Button(L10n.T("Probediktat starten", "Start practice"), () => _ = App.StartAsync(true, true), Icons.Mic, true, App.Engine == EngineState.Ready && !App.IsRecording),
        };
        return Ui.Column(10, Ui.Muted(x.Phase == PracticePhase.Recording ? L10n.T("Sprich jetzt einen ganzen Satz. Nach einer Pause geht es automatisch weiter.", "Say a full sentence now. It continues automatically after a pause.") : L10n.T("Sprich einen Satz. Der Text wird nur hier angezeigt.", "Say one sentence. The text is only shown here.")),
            button.With(y => y.HorizontalAlignment = HorizontalAlignment.Left),
            x.Phase == PracticePhase.Failed ? Ui.Text(x.Message, color: Palette.Warn) : null,
            x.Result is { } result ? Ui.Column(6, Ui.Caption(L10n.T("Erkannt", "Recognised")), Ui.Text(result.Original), Ui.Caption(L10n.T("Ergebnis", "Result")), Ui.Text(result.Text, 14, weight: FontWeight.Medium),
                Ui.Muted(L10n.T($"Zum Einfügen: In ein Textfeld klicken und {App.Settings.Shortcuts.Hold[0].Label} halten.", $"To insert: click into a text field and hold {App.Settings.Shortcuts.Hold[0].Label}."))) : null);
    }
}

internal sealed class WisprPanel : ContentControl
{
    private readonly AppModel app;
    public WisprPanel(AppModel app) { this.app = app; Start(null); }
    private static Button Left(Button x) => x.With(y => y.HorizontalAlignment = HorizontalAlignment.Left);

    private void Start(string? message) => Content = Ui.Column(10,
        Ui.Muted(L10n.T("Übernimmt Wörterbuch, Sprachen, Tastenkürzel und Stile. Wispr Flow wird dabei nur gelesen und bleibt unverändert.", "Imports dictionary, languages, shortcuts and styles. Wispr Flow is only read and stays unchanged.")),
        message is null ? null : Ui.Text(message),
        Ui.Row(8, Ui.Button(L10n.T("Vorschau anzeigen", "Show preview"), Preview, Icons.Search, true),
            app.CanUndoImport ? Ui.Button(L10n.T("Import rückgängig machen", "Undo import"), () => { try { app.UndoImport(); Start(L10n.T("Der Import wurde rückgängig gemacht.", "The import was undone.")); } catch (Exception error) { Start(L10n.Describe(error)); } }, Icons.Undo2) : null));

    private async void Preview()
    {
        ImportPreview preview;
        try { preview = await Task.Run(new WisprImport(WisprImport.DefaultFolder).Preview); }
        catch (Exception error) { Start(L10n.Describe(error)); return; }
        Control? Line(string label, string? value) => string.IsNullOrEmpty(value) ? null : Ui.Split(Ui.Text(label), Ui.Text(value, weight: FontWeight.Medium));
        Content = Ui.Column(8,
            Line(L10n.T("Wörter", "Words"), Ui.Count(preview.Words)), Line(L10n.T("Ersetzungen", "Replacements"), Ui.Count(preview.Replacements)),
            Line(L10n.T("Sprachen", "Languages"), string.Join(", ", preview.Languages)), Line(L10n.T("Tastenkürzel", "Shortcut"), preview.Shortcuts?.Hold[0].Label),
            Line(L10n.T("Standardstil", "Default style"), preview.DefaultStyle is { } style ? Ui.StyleName(style) : null), Line(L10n.T("Stile pro App", "Styles per app"), preview.AppStyles.Count == 0 ? null : preview.AppStyles.Count.ToString()),
            preview.Snippets + preview.Invalid + preview.UnsupportedShortcuts > 0 ? Ui.Muted(L10n.T($"Nicht übernommen: {preview.Snippets} Textbausteine, {preview.Invalid} ungültige Einträge, {preview.UnsupportedShortcuts} Kürzel.", $"Not imported: {preview.Snippets} snippets, {preview.Invalid} invalid entries, {preview.UnsupportedShortcuts} shortcuts.")) : null,
            Ui.Row(8, Ui.Button(L10n.T("Übernehmen", "Import"), () =>
            {
                try { var x = app.ImportWispr(preview); Start(L10n.T($"{x.Imported} Einträge neu, {x.Updated} aktualisiert, {x.Preserved} eigene Änderungen behalten. Beende Wispr Flow, damit nicht beide Apps auf dasselbe Kürzel reagieren.", $"{x.Imported} entries added, {x.Updated} updated, {x.Preserved} of your changes kept. Quit Wispr Flow so that both apps do not react to the same shortcut.")); }
                catch (Exception error) { Start(L10n.Describe(error)); }
            }, primary: true), Ui.Button(L10n.T("Abbrechen", "Cancel"), () => Start(null))));
    }
}

internal sealed class WisprPage(AppModel app, MainWindow window) : StaticPage(app, window)
{
    protected override Control Build() => new WisprImport(WisprImport.DefaultFolder).Available ? new WisprPanel(App)
        : Ui.Text(L10n.T("Auf diesem PC wurden keine Wispr-Flow-Daten gefunden.", "No Wispr Flow data was found on this PC."), color: Palette.Muted);
}

internal sealed class PrivacyPage(AppModel app, MainWindow window) : StaticPage(app, window)
{
    protected override Control Build()
    {
        var x = App.Settings;
        return Ui.Column(22,
            Ui.Card(Ui.Column(6, Ui.Text(L10n.T("Audio verlässt deinen PC nie", "Audio never leaves your PC"), 14, weight: FontWeight.SemiBold),
                Ui.Muted(L10n.T("Die Erkennung läuft immer lokal, die Textoptimierung auch, solange du unten keinen Cloud-Dienst einschaltest. Aufnahmen bleiben nur im Arbeitsspeicher und werden nach der Verarbeitung verworfen. Internet braucht die App sonst nur für den Modell-Download, die Suche nach Updates und Feedback, das du selbst abschickst.", "Recognition always runs locally, and so does text optimisation unless you turn on a cloud service below. Recordings stay in memory and are discarded after processing. Otherwise the app only uses the internet to download models, to check for updates and for feedback you send yourself.")))),
            Ui.Heading(L10n.T("Verlauf", "History")),
            Ui.Setting(L10n.T("Diktate im Verlauf speichern", "Save dictations to the history"), L10n.T("Nur Text, nur auf diesem PC. Vorhandene Einträge bleiben beim Ausschalten erhalten.", "Text only, only on this PC. Existing entries are kept when you turn this off."), Ui.Switch(x.HistoryEnabled, y => { x.HistoryEnabled = y; App.Save(); })),
            Ui.Setting(L10n.T("Verlauf zurücksetzen", "Reset history"), L10n.T("Verschiebt die Verlaufsdatei in den Windows-Papierkorb.", "Moves the history file to the Windows recycle bin."), Ui.Button(L10n.T("Zurücksetzen", "Reset"), async () =>
            {
                if (!await Ui.Confirm(this, L10n.T("Verlauf zurücksetzen?", "Reset history?"), L10n.T("Du kannst die Datei aus dem Windows-Papierkorb zurückholen.", "You can restore the file from the Windows recycle bin."), L10n.T("Zurücksetzen", "Reset"))) return;
                try { App.History.Reset(Shell.Recycle); App.Recent.Clear(); App.RaiseHistoryChanged(); App.Show(NoticeKind.Success, L10n.T("Verlauf zurückgesetzt", "History reset")); } catch (Exception error) { App.Show(NoticeKind.Warning, L10n.Describe(error)); }
            })),
            Ui.Line(), Ui.Heading(L10n.T("Textoptimierung in der Cloud", "Text optimisation in the cloud")), new CloudPanel(App),
            Ui.Line(), Ui.Heading(L10n.T("Einstellungen sichern", "Back up settings")),
            Ui.Row(8, Ui.Button(L10n.T("Exportieren", "Export"), async () => { if (await Ui.SaveFile(this, "AInauten-Voice.json") is { } path) try { ProfileStore.Export(App.Profile, path); App.Show(NoticeKind.Success, L10n.T("Gespeichert", "Saved")); } catch (Exception error) { App.Show(NoticeKind.Warning, L10n.Describe(error)); } }, Icons.Upload),
                Ui.Button(L10n.T("Importieren", "Import"), async () =>
                {
                    if ((await Ui.OpenFiles(this, L10n.T("Einstellungen", "Settings"), false, ".json")).FirstOrDefault() is not { } path) return;
                    try
                    {
                        var profile = ProfileStore.Import(path);
                        if (await Ui.Confirm(this, L10n.T("Einstellungen ersetzen?", "Replace settings?"), L10n.T($"Wörterbuch ({profile.Dictionary.Count} Einträge) und Einstellungen werden ersetzt.", $"Dictionary ({profile.Dictionary.Count} entries) and settings will be replaced."), L10n.T("Ersetzen", "Replace"))) { App.ReplaceProfile(profile); Rebuild(); }
                    }
                    catch (Exception) { App.Show(NoticeKind.Warning, L10n.T("Diese Datei enthält keine gültigen Einstellungen.", "This file does not contain valid settings.")); }
                }, Icons.Download), Ui.Button(L10n.T("Datenordner öffnen", "Open data folder"), () => Shell.Open(AppPaths.Data), Icons.FolderOpen)));
    }
}

internal sealed class CloudPanel : ContentControl
{
    private static string Host(string address) => Uri.TryCreate(address, UriKind.Absolute, out var url) ? url.Host : address;
    public CloudPanel(AppModel app)
    {
        var x = app.Settings;
        var endpoint = Ui.Input(x.CloudEndpoint, L10n.T("Adresse (OpenAI-kompatibel)", "Address (OpenAI compatible)"), _ => { });
        var model = Ui.Input(x.CloudModel, L10n.T("Modell", "Model"), _ => { });
        var key = Ui.Input("", app.Secrets.Read(CloudRecipient.Key) is null ? L10n.T("API-Schlüssel", "API key") : L10n.T("API-Schlüssel ist gespeichert", "API key is saved"), _ => { });
        key.PasswordChar = '•';
        var error = new ContentControl();
        void Build() => Content = Ui.Column(12,
            x.CloudEnabled ? Ui.Text(L10n.T($"Eingeschaltet: Jeder Diktattext geht an {Host(x.CloudEndpoint)}.", $"On: every dictation text goes to {Host(x.CloudEndpoint)}."), color: Palette.Warn) : Ui.Text(L10n.T("Ausgeschaltet", "Off")),
            Ui.Muted(L10n.T("Auf Wunsch schickt die App den erkannten Text (nie Audio) an einen Dienst deiner Wahl, mit deinem eigenen Schlüssel. Der Dienst bekommt dann Diktat, kurzen Kontext und passende Wörterbucheinträge.", "If you want, the app sends the recognised text (never audio) to a service of your choice, with your own key. The service then receives the dictation, short context and matching dictionary entries.")),
            endpoint, model, key, error,
            Ui.Row(8, x.CloudEnabled ? Ui.Button(L10n.T("Cloud ausschalten", "Turn cloud off"), () => { x.CloudEnabled = false; CloudRecipient.Revoke(app.Secrets); app.Save(); Build(); }, primary: true)
                : Ui.Button(L10n.T("Diesem Dienst Text senden", "Send text to this service"), async () =>
                {
                    try
                    {
                        var address = CloudRecipient.Normalize(endpoint.Text ?? "");
                        if (string.IsNullOrWhiteSpace(key.Text) && app.Secrets.Read(CloudRecipient.Key) is null || string.IsNullOrWhiteSpace(model.Text)) throw new VoiceException("API-Schlüssel und Modell fehlen.", "API key and model are missing.");
                        if (!await Ui.Confirm(this, L10n.T("Text an diesen Dienst senden?", "Send text to this service?"), L10n.T($"Ab jetzt geht jeder Diktattext an {new Uri(address).Host}. Audio bleibt lokal.", $"From now on every dictation text goes to {new Uri(address).Host}. Audio stays local."), L10n.T("Erlauben", "Allow"))) return;
                        if (!string.IsNullOrWhiteSpace(key.Text)) app.Secrets.Write(CloudRecipient.Key, key.Text.Trim());
                        CloudRecipient.Approve(app.Secrets, address);
                        (x.CloudEndpoint, x.CloudModel, x.CloudEnabled) = (address, model.Text!.Trim(), true);
                        key.Text = "";
                        error.Content = null;
                        app.Save();
                    }
                    catch (Exception problem) { error.Content = Ui.Text(L10n.Describe(problem), color: Palette.Warn); }
                    Build();
                }),
                Ui.Button(L10n.T("Schlüssel löschen", "Delete key"), () => { app.Secrets.Write(CloudRecipient.Key, null); CloudRecipient.Revoke(app.Secrets); x.CloudEnabled = false; app.Save(); Build(); })));
        Build();
    }
}

internal sealed class UpdatesPage(AppModel app, MainWindow window) : PageView(app, window)
{
    public override void Refresh() => Content = Ui.Column(20,
        Ui.Text(L10n.T($"Installierte Version: {App.Updates.Version}", $"Installed version: {App.Updates.Version}"), 14, weight: FontWeight.SemiBold),
        Ui.Setting(L10n.T("Automatisch aktualisieren", "Update automatically"), L10n.T("Sucht zweimal am Tag bei GitHub nach einer neuen Version und installiert sie beim Beenden.", "Checks GitHub twice a day for a new version and installs it when you quit."), Ui.Switch(App.Settings.AutomaticUpdates, x => { App.Settings.AutomaticUpdates = x; App.Save(); })),
        App.UpdateStatus == "" ? null : Ui.Text(App.UpdateStatus),
        Ui.Row(8, App.Updates.Ready is null ? Ui.Button(L10n.T("Jetzt suchen", "Check now"), () => _ = App.CheckForUpdatesAsync(true), Icons.RefreshCw)
            : Ui.Button(L10n.T("Installieren und neu starten", "Install and restart"), () => _ = ((VoiceApp)Application.Current!).QuitAsync(App.Updates.ApplyAndRestart), Icons.RefreshCw, true),
            Ui.Button(L10n.T("Versionshinweise", "Release notes"), () => Shell.Open(WindowsReleases.Repository + "/releases"), Icons.ExternalLink), Ui.Button(L10n.T("Lizenzen", "Licences"), () => Shell.Open(Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt")), Icons.FileText)));
}

internal sealed class BetaPage(AppModel app, MainWindow window) : PageView(app, window)
{
    private async void Remove()
    {
        if (await Ui.Confirm(this, L10n.T("Zusatzmodell entfernen?", "Remove additional model?"), L10n.T("Für Schweizerdeutsch musst du es danach neu laden.", "You will have to download it again for Swiss German."), L10n.T("Entfernen", "Remove"))) await App.DisableSwissGermanAsync(true);
    }
    public override void Refresh()
    {
        var installed = App.Models.Installed(ModelGroups.SwissGerman);
        Content = Ui.Card(Ui.Column(12, Ui.Heading(L10n.T("Schweizerdeutsch", "Swiss German")),
            Ui.Muted(L10n.T($"Versteht Mundart und schreibt Hochdeutsch. Braucht ein Zusatzmodell ({Ui.Bytes(App.Models.Size(ModelGroups.SwissGerman))}). Die Erkennung dauert deutlich länger als die normale.", $"Understands Swiss German and writes Standard German. Needs an additional model ({Ui.Bytes(App.Models.Size(ModelGroups.SwissGerman))}). Recognition takes much longer than the normal one.")),
            App.Download is { } x ? Ui.Column(8, Ui.Progress((double)x.Done / Math.Max(1, x.Total)), Ui.Button(L10n.T("Anhalten", "Pause"), App.CancelDownload).With(y => y.HorizontalAlignment = HorizontalAlignment.Left)) : null,
            App.DownloadError == "" ? null : Ui.Text(App.DownloadError, color: Palette.Warn),
            App.Download is not null ? null : installed
                ? Ui.Column(12, Ui.Setting(L10n.T("Schweizerdeutsch erkennen", "Recognise Swiss German"), null, Ui.Switch(App.Settings.SwissGerman, y => { if (y == App.Settings.SwissGerman) return; if (y) { App.Settings.SwissGerman = true; App.Save(); _ = App.LoadEnginesAsync(); } else _ = App.DisableSwissGermanAsync(false); })), Ui.Link(L10n.T("Zusatzmodell entfernen", "Remove additional model"), Remove))
                : Ui.Button(L10n.T("Zusatzmodell laden", "Download additional model"), () => _ = App.DownloadModelsAsync(ModelGroups.SwissGerman), Icons.Download, true).With(y => y.HorizontalAlignment = HorizontalAlignment.Left)));
    }
}
