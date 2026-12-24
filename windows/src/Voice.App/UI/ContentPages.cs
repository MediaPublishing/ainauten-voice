using AInauten.Voice.App.Platform;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace AInauten.Voice.App.UI;

internal static class HistoryRows
{
    public static string Day(DateTimeOffset date) => (DateTime.Today - date.LocalDateTime.Date).Days switch
    {
        0 => L10n.T("Heute", "Today"), 1 => L10n.T("Gestern", "Yesterday"), _ => date.LocalDateTime.ToString("D", L10n.Culture),
    };

    public static Control Build(PageView owner, AppModel app, IReadOnlyList<HistoryEntry> entries, bool trash, bool full)
    {
        var column = new StackPanel();
        string? day = null;
        foreach (var entry in entries)
        {
            if (Day(entry.Created) is var name && name != day) { day = name; column.Children.Add(Ui.Text(name, 12, Palette.Muted, FontWeight.SemiBold).With(x => x.Margin = new(0, column.Children.Count == 0 ? 0 : 18, 0, 4))); }
            else column.Children.Add(Ui.Line());
            void Change(Action action) { action(); app.RaiseHistoryChanged(); owner.Refresh(); }
            var state = entry.IsComplete ? entry.Delivery switch
            {
                DeliveryStatus.Confirmed => L10n.T("eingefügt", "inserted"), DeliveryStatus.Uncertain => L10n.T("gesendet", "sent"), _ => L10n.T("nicht eingefügt", "not inserted"),
            } : L10n.T("unvollständig", "incomplete");
            var text = Ui.Column(4, Ui.Text(entry.Text, lines: full ? 0 : 3), Ui.Muted($"{entry.Created.LocalDateTime:t} · {entry.AppName ?? L10n.T("Andere App", "Other app")} · {Ui.StyleName(entry.Style)} · {state}", 11));
            var actions = trash
                ? Ui.Row(0, Ui.IconButton(Icons.RotateCcw, L10n.T("Wiederherstellen", "Restore"), () => Change(() => app.History.SetDeleted(entry.Id, false))))
                : Ui.Row(0, Ui.IconButton(Icons.Star, entry.Favorite ? L10n.T("Favorit entfernen", "Remove favourite") : L10n.T("Als Favorit merken", "Add to favourites"), () => Change(() => app.History.SetFavorite(entry.Id, !entry.Favorite)), entry.Favorite ? Palette.Accent : Palette.Muted, entry.Favorite),
                    Ui.IconButton(Icons.Copy, L10n.T("Text kopieren", "Copy text"), () => app.Copy(entry.Text), Palette.Muted),
                    full ? Ui.IconButton(Icons.Trash2, L10n.T("In den Papierkorb", "Move to trash"), () => Change(() => app.History.SetDeleted(entry.Id, true)), Palette.Muted) : null);
            column.Children.Add(Ui.Split(text, actions).With(x => { x.Margin = new(0, 10); actions.VerticalAlignment = VerticalAlignment.Top; }));
        }
        return column;
    }
}

internal sealed class OverviewPage(AppModel app, MainWindow window) : PageView(app, window)
{
    public override void Refresh()
    {
        var (icon, color, status) = App.Engine switch
        {
            EngineState.Ready when App.Settings.ShortcutsPaused => (Icons.CircleStop, Palette.Warn, L10n.T("Tastenkürzel sind pausiert", "Shortcuts are paused")),
            EngineState.Ready => (Icons.CircleCheck, Palette.Good, L10n.T("Bereit zum Diktieren", "Ready to dictate")),
            EngineState.Loading => (Icons.LoaderCircle, Palette.Muted, L10n.T("Spracherkennung wird geladen", "Loading speech recognition")),
            EngineState.Failed => (Icons.TriangleAlert, Palette.Warn, App.EngineError),
            _ => (Icons.Download, Palette.Accent, L10n.T("Die Sprachmodelle fehlen noch", "The speech models are missing")),
        };
        var state = Ui.Row(10, Ui.Icon(icon, 15, color), Ui.Text(status, 13, weight: FontWeight.Medium));
        var shortcut = new Border { Child = Ui.Text(App.Settings.Shortcuts.Hold[0].Label, 12), Padding = new(12, 4), CornerRadius = new(5) }.Brush(Border.BackgroundProperty, Palette.Surface);
        var main = new StackPanel { Spacing = 12 };
        var usage = new StackPanel { Spacing = 4, Margin = new(24, 0, 0, 0) };
        try
        {
            var page = App.History.Page(new(), 5);
            main.Children.Add(Ui.Split(Ui.Heading(L10n.T("Letzte Diktate", "Recent dictations")), Ui.Link(L10n.T("Alle anzeigen", "Show all"), () => Main.Navigate(Page.History))));
            main.Children.Add(page.Total > 0 ? HistoryRows.Build(this, App, page.Entries, false, false)
                : Ui.Card(Ui.Column(6, Ui.Text(L10n.T("Noch kein Diktat", "No dictation yet"), weight: FontWeight.SemiBold),
                    Ui.Muted(L10n.T($"Klicke in ein Textfeld, halte {App.Settings.Shortcuts.Hold[0].Label} gedrückt und sprich. Beim Loslassen steht der Text am Cursor. Zweimal kurz drücken nimmt freihändig auf.",
                        $"Click into a text field, hold {App.Settings.Shortcuts.Hold[0].Label} and speak. When you let go, the text appears at the cursor. Press twice quickly to record hands-free.")))));
            var numbers = App.History.Statistics();
            void Number(string value, string label) => usage.Children.Add(Ui.Column(0, Ui.Text(value, 26, weight: FontWeight.Bold), Ui.Muted(label)).With(x => x.Margin = new(0, 8)));
            usage.Children.Add(Ui.Caption(L10n.T("Deine Nutzung", "Your usage")));
            Number(Ui.Count(numbers.Words), L10n.T("erkannte Wörter", "recognised words"));
            Number(numbers.WordsPerMinute is { } speed ? Ui.Count((int)Math.Round(speed)) : "–", L10n.T("Wörter / Minute", "Words / minute"));
            Number(Ui.Duration(numbers.Duration), L10n.T("Aufnahmezeit", "Recording time"));
            usage.Children.Add(Ui.Muted(L10n.T($"{Ui.Count(numbers.Dictations)} Diktate · {numbers.ActiveDays} aktive Tage", $"{Ui.Count(numbers.Dictations)} dictations · {numbers.ActiveDays} active days")));
            usage.Children.Add(Ui.Link(L10n.T("Statistik ansehen", "View statistics"), () => Main.Navigate(Page.Statistics)));
        }
        catch (Exception error) { main.Children.Add(Ui.Text(L10n.Describe(error), color: Palette.Warn)); }
        var grid = new Grid { ColumnDefinitions = new("*,Auto,190") };
        var line = new Border { Width = 1, Margin = new(24, 0, 0, 0) }.Brush(Border.BackgroundProperty, Palette.Line);
        Grid.SetColumn(line, 1); Grid.SetColumn(usage, 2);
        grid.Children.Add(main); grid.Children.Add(line); grid.Children.Add(usage);
        Content = Ui.Column(20, Ui.Split(state, shortcut),
            App.Engine == EngineState.MissingModels || !App.Settings.OnboardingComplete ? Ui.Card(Ui.Split(Ui.Column(2, Ui.Text(L10n.T("Einrichtung abschließen", "Finish setup"), weight: FontWeight.SemiBold), Ui.Muted(L10n.T("Modelle laden, Mikrofon prüfen und ein Probediktat sprechen.", "Download models, check the microphone and try a dictation."))),
                Ui.Button(L10n.T("Zur Einrichtung", "Go to setup"), () => Main.Navigate(Page.Setup), primary: true))) : null,
            App.ProfileRecovered ? Ui.Text(L10n.T("Die Einstellungsdatei war beschädigt und wurde beiseitegelegt. Verlauf und Zwischenablage sind deshalb ausgeschaltet.", "The settings file was damaged and has been set aside. History and clipboard are therefore off."), color: Palette.Warn) : null,
            grid);
    }
}

internal sealed class HistoryPage : PageView
{
    private readonly ContentControl list = new();
    private string search = "";
    private int range, view, limit = 50;

    public HistoryPage(AppModel app, MainWindow window) : base(app, window)
    {
        void Set(Action change) { change(); limit = 50; Refresh(); }
        var box = Ui.Input("", L10n.T("Verlauf durchsuchen", "Search history"), Ui.Delayed(x => Set(() => search = x)), Icons.Search);
        var filters = Ui.Row(8,
            Ui.Choice([(0, L10n.T("Gesamter Zeitraum", "All time")), (1, L10n.T("Heute", "Today")), (7, L10n.T("Letzte 7 Tage", "Last 7 days")), (30, L10n.T("Letzte 30 Tage", "Last 30 days"))], 0, x => Set(() => range = x), 170),
            Ui.Choice([(0, L10n.T("Alle Diktate", "All dictations")), (1, L10n.T("Favoriten", "Favourites")), (2, L10n.T("Papierkorb", "Trash"))], 0, x => Set(() => view = x), 150));
        Content = Ui.Column(16, box, Ui.Split(filters, Ui.Button(L10n.T("Exportieren", "Export"), Export, Icons.Upload)), list);
    }
    public override void Refresh()
    {
        try
        {
            var since = range == 0 ? (DateTimeOffset?)null : DateTime.Today.AddDays(1 - range);
            var page = App.History.Page(new(search, since, view == 1, view == 2), limit);
            list.Content = page.Total == 0
                ? Ui.Muted(!App.Settings.HistoryEnabled && search == "" ? L10n.T("Der Verlauf ist ausgeschaltet. Unter Datenschutz schaltest du ihn ein.", "History is off. Turn it on under Privacy.") : L10n.T("Keine Einträge gefunden.", "No entries found."), 13)
                : Ui.Column(12, Ui.Muted(L10n.T($"{Ui.Count(page.Total)} Einträge", $"{Ui.Count(page.Total)} entries")), HistoryRows.Build(this, App, page.Entries, view == 2, true),
                    page.Total > page.Entries.Count ? Ui.Button(L10n.T("Mehr laden", "Load more"), () => { limit += 50; Refresh(); }) : null);
        }
        catch (Exception error) { list.Content = Ui.Text(L10n.Describe(error), color: Palette.Warn); }
    }
    private async void Export()
    {
        if (await Ui.SaveFile(this, $"AInauten-Voice-{DateTime.Now:yyyy-MM-dd}.json") is not { } path) return;
        try { App.History.Export(path, true); App.Show(NoticeKind.Success, L10n.T("Verlauf exportiert", "History exported")); }
        catch (Exception error) { App.Show(NoticeKind.Warning, L10n.Describe(error)); }
    }
}

internal sealed class StatisticsPage(AppModel app, MainWindow window) : PageView(app, window)
{
    private int range;
    public override void Refresh()
    {
        try
        {
            var x = App.History.Statistics(range == 0 ? null : DateTime.Today.AddDays(1 - range));
            Control Tile(string value, string label) => Ui.Card(Ui.Column(2, Ui.Text(value, 24, weight: FontWeight.Bold), Ui.Muted(label))).With(y => y.MinWidth = 150);
            var chart = new Grid { ColumnDefinitions = new(string.Join(',', Enumerable.Repeat("*", 14))), ColumnSpacing = 6, Height = 170 };
            var peak = Math.Max(1, x.Days.Max(y => y.Words));
            for (var i = 0; i < 14; i++)
            {
                var day = x.Days[i];
                var bar = new Border { Height = day.Words == 0 ? 2 : Math.Max(4, 125.0 * day.Words / peak), CornerRadius = new(3, 3, 0, 0), VerticalAlignment = VerticalAlignment.Bottom, MaxWidth = 34 }.Brush(Border.BackgroundProperty, day.Words == 0 ? Palette.Line : Palette.Accent);
                bar.HorizontalAlignment = HorizontalAlignment.Stretch;
                var cell = new Grid { RowDefinitions = new("*,Auto"), Background = Brushes.Transparent };
                var label = Ui.Muted(day.Date.ToString("d.M.", L10n.Culture), 10).With(y => { y.HorizontalAlignment = HorizontalAlignment.Center; y.TextWrapping = TextWrapping.NoWrap; y.Margin = new(0, 6, 0, 0); });
                Grid.SetRow(label, 1); Grid.SetColumn(cell, i);
                cell.Children.Add(bar); cell.Children.Add(label);
                ToolTip.SetTip(cell, L10n.T($"{day.Date:d}: {day.Words} Wörter in {day.Dictations} Diktaten", $"{day.Date:d}: {day.Words} words in {day.Dictations} dictations"));
                chart.Children.Add(cell);
            }
            var apps = new StackPanel { Spacing = 10 };
            foreach (var entry in x.Apps.Take(8))
                apps.Children.Add(Ui.Column(4, Ui.Split(Ui.Text(entry.Name), Ui.Muted(L10n.T($"{Ui.Count(entry.Words)} Wörter", $"{Ui.Count(entry.Words)} words"))), Ui.Progress((double)entry.Words / Math.Max(1, x.Apps[0].Words))));
            Content = Ui.Column(24,
                Ui.Choice([(0, L10n.T("Gesamter Zeitraum", "All time")), (7, L10n.T("Letzte 7 Tage", "Last 7 days")), (30, L10n.T("Letzte 30 Tage", "Last 30 days"))], range, y => { range = y; Refresh(); }),
                Ui.Wrap(Tile(Ui.Count(x.Words), L10n.T("Wörter", "Words")), Tile(x.WordsPerMinute is { } speed ? Ui.Count((int)Math.Round(speed)) : "–", L10n.T("Wörter / Minute", "Words / minute")), Tile(Ui.Duration(x.Duration), L10n.T("Aufnahmezeit", "Recording time")),
                    Tile(Ui.Count(x.Dictations), L10n.T("Diktate", "Dictations")), Tile(Ui.Count(x.Streak), L10n.T("Tage in Folge", "Day streak"))),
                Ui.Column(12, Ui.Heading(L10n.T("Wörter der letzten 14 Tage", "Words in the last 14 days")), chart),
                x.Apps.Count > 0 ? Ui.Column(12, Ui.Heading("Apps"), apps) : null,
                Ui.Muted(L10n.T("Berechnet aus deinem lokalen Verlauf. Gelöschte und unvollständige Diktate zählen nicht mit.", "Calculated from your local history. Deleted and incomplete dictations do not count.")));
        }
        catch (Exception error) { Content = Ui.Text(L10n.Describe(error), color: Palette.Warn); }
    }
}

internal sealed class DictionaryPage : PageView
{
    private readonly ContentControl list = new(), editor = new(), message = new();
    private string search = "";
    private int filter, shown = 100;
    private DictionaryEntry? edited;

    public DictionaryPage(AppModel app, MainWindow window) : base(app, window)
    {
        Content = Ui.Column(16,
            Ui.Muted(L10n.T("Eigennamen und Fachbegriffe, die richtig geschrieben werden sollen. Mit einer Ersetzung wird aus dem gesprochenen Ausdruck ein anderer Text.", "Names and terms that should be spelled correctly. A replacement turns the spoken phrase into other text."), 13),
            Ui.Split(Ui.Input("", L10n.T("Wörterbuch durchsuchen", "Search dictionary"), Ui.Delayed(x => { search = x; Refresh(); }), Icons.Search),
                Ui.Row(8, Ui.Choice([(0, L10n.T("Alle", "All")), (1, L10n.T("Wörter", "Words")), (2, L10n.T("Ersetzungen", "Replacements"))], 0, x => { filter = x; Refresh(); }, 140),
                    Ui.Button(L10n.T("CSV importieren", "Import CSV"), ImportCsv, Icons.Download), Ui.Button(L10n.T("Neu", "New"), () => Edit(null), Icons.Plus, true)), 8),
            editor, message, list);
    }

    public override void Refresh()
    {
        var key = Words.SearchKey(search.Trim());
        var entries = App.Profile.Dictionary.Where(x => (filter == 0 || (x.Replacement is null) == (filter == 1)) && (key == "" || Words.SearchKey(x.Phrase + "\n" + x.Replacement).Contains(key, StringComparison.Ordinal)))
            .OrderBy(x => x.Phrase, StringComparer.Create(L10n.Culture, true)).ToList();
        var column = new StackPanel();
        foreach (var entry in entries.Take(shown))
        {
            if (column.Children.Count > 0) column.Children.Add(Ui.Line());
            column.Children.Add(Ui.Split(Ui.Text(entry.Replacement is null ? entry.Phrase : $"{entry.Phrase}  →  {entry.Replacement}", lines: 2),
                Ui.Row(0, Ui.IconButton(Icons.Pencil, L10n.T("Bearbeiten", "Edit"), () => Edit(entry), Palette.Muted), Ui.IconButton(Icons.Trash2, L10n.T("Entfernen", "Remove"), () => Remove(entry), Palette.Muted))).With(x => x.Margin = new(0, 5)));
        }
        list.Content = Ui.Column(10, Ui.Muted(L10n.T($"{Ui.Count(entries.Count)} Einträge", $"{Ui.Count(entries.Count)} entries")), column,
            entries.Count > shown ? Ui.Button(L10n.T("Mehr anzeigen", "Show more"), () => { shown += 100; Refresh(); }) : null);
    }

    private void Edit(DictionaryEntry? entry)
    {
        var phrase = Ui.Input(entry?.Phrase ?? "", L10n.T("Wort oder Ausdruck", "Word or phrase"), _ => { });
        var replacement = Ui.Input(entry?.Replacement ?? "", L10n.T("Ersetzen durch (optional)", "Replace with (optional)"), _ => { });
        phrase.MaxLength = 255; replacement.MaxLength = DictionaryEntry.MaximumReplacementLength; replacement.AcceptsReturn = true;
        var error = new ContentControl();
        void SaveEntry()
        {
            var word = phrase.Text?.Trim() ?? "";
            if (word.Length == 0) { error.Content = Ui.Text(L10n.T("Gib ein Wort ein.", "Enter a word."), color: Palette.Warn); return; }
            if (App.Profile.Dictionary.Any(x => x != entry && string.Equals(x.Phrase, word, StringComparison.CurrentCultureIgnoreCase))) { error.Content = Ui.Text(L10n.T("Dieses Wort gibt es schon.", "This word already exists."), color: Palette.Warn); return; }
            if (entry is null && App.Profile.Dictionary.Count >= 10_000) { error.Content = Ui.Text(L10n.T("Das Wörterbuch fasst höchstens 10.000 Einträge.", "The dictionary holds at most 10,000 entries."), color: Palette.Warn); return; }
            var target = entry ?? new();
            target.Phrase = word;
            target.Replacement = string.IsNullOrWhiteSpace(replacement.Text) ? null : replacement.Text.Trim();
            target.ManuallyModified = true;
            if (entry is null) App.Profile.Dictionary.Add(target);
            editor.Content = null;
            App.Save();
        }
        edited = entry;
        editor.Content = Ui.Card(Ui.Column(10, phrase, replacement, error, Ui.Row(8, Ui.Button(L10n.T("Speichern", "Save"), SaveEntry, primary: true).With(x => x.IsDefault = true), Ui.Button(L10n.T("Abbrechen", "Cancel"), () => editor.Content = null))));
        phrase.AttachedToVisualTree += (_, _) => phrase.Focus();
    }

    private void Remove(DictionaryEntry entry)
    {
        App.Profile.Dictionary.Remove(entry);
        if (edited == entry) { edited = null; editor.Content = null; }
        App.Save();
        message.Content = Ui.Row(12, Ui.Text(L10n.T($"„{entry.Phrase}“ entfernt.", $"“{entry.Phrase}” removed."), lines: 1), Ui.Link(L10n.T("Rückgängig", "Undo"), () => { App.Profile.Dictionary.Add(entry); message.Content = null; App.Save(); }));
    }

    private async void ImportCsv()
    {
        if ((await Ui.OpenFiles(this, "CSV", false, ".csv", ".txt")).FirstOrDefault() is not { } path) return;
        try
        {
            if (new FileInfo(path).Length > ProfileStore.MaximumBytes) throw new VoiceException("Die Datei ist zu groß.", "The file is too large.");
            var (entries, skipped) = DictionaryCsv.Parse(await File.ReadAllTextAsync(path));
            var known = App.Profile.Dictionary.Select(x => x.Phrase).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
            var added = entries.Where(x => known.Add(x.Phrase)).ToList();
            if (App.Profile.Dictionary.Count + added.Count > 10_000) throw new VoiceException("Das Wörterbuch fasst höchstens 10.000 Einträge.", "The dictionary holds at most 10,000 entries.");
            App.Profile.Dictionary.AddRange(added);
            App.Save();
            message.Content = Ui.Row(12, Ui.Text(L10n.T($"{added.Count} Einträge importiert, {skipped + entries.Count - added.Count} übersprungen.", $"{added.Count} entries imported, {skipped + entries.Count - added.Count} skipped.")),
                Ui.Link(L10n.T("Rückgängig", "Undo"), () => { App.Profile.Dictionary.RemoveAll(added.Contains); message.Content = null; App.Save(); }));
        }
        catch (Exception error) { message.Content = Ui.Text(L10n.Describe(error), color: Palette.Warn); }
    }
}

internal sealed class StylePage(AppModel app, MainWindow window) : PageView(app, window)
{
    private static readonly (TextStyle Style, string Icon)[] Cards = [(TextStyle.Cleaned, Icons.Sparkles), (TextStyle.Email, Icons.Mail), (TextStyle.Chat, Icons.MessageCircle), (TextStyle.Original, Icons.Mic)];
    private static string Detail(TextStyle style) => style switch
    {
        TextStyle.Original => L10n.T("Genau wie erkannt, ohne Textmodell.", "Exactly as recognised, without the text model."),
        TextStyle.Cleaned => L10n.T("Satzzeichen, Großschreibung und Absätze. Fülllaute fallen weg.", "Punctuation, capitals and paragraphs. Filler sounds are removed."),
        TextStyle.Email => L10n.T("Wie Optimiert, mit Absätzen für Anrede und Gruß.", "Like Polished, with paragraphs for greeting and sign-off."),
        _ => L10n.T("Kurz und locker, ohne Punkt am Ende.", "Short and casual, without a final full stop."),
    };
    public override void Refresh()
    {
        var cards = new WrapPanel { ItemSpacing = 12, LineSpacing = 12 };
        foreach (var (style, icon) in Cards)
        {
            var selected = App.Settings.DefaultStyle == style;
            var button = new Button
            {
                Width = 300, Padding = new(16), CornerRadius = new(8), BorderThickness = new(selected ? 2 : 1), HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = Ui.Column(6, Ui.Row(8, Ui.Icon(icon, 16), Ui.Text(Ui.StyleName(style), 14, weight: FontWeight.SemiBold), selected ? Ui.Icon(Icons.Check, 13, Palette.Accent) : null), Ui.Muted(Detail(style))),
            }.Brush(BackgroundProperty, Palette.Background).Brush(BorderBrushProperty, selected ? Palette.Accent : Palette.Line);
            Avalonia.Automation.AutomationProperties.SetName(button, Ui.StyleName(style));
            button.Click += (_, _) => { App.Settings.DefaultStyle = style; App.Save(); };
            cards.Children.Add(button);
        }
        var apps = new StackPanel { Spacing = 8 };
        foreach (var (name, style) in App.Settings.AppStyles.OrderBy(x => x.Key))
            apps.Children.Add(Ui.Split(Ui.Text(name), Ui.Row(8, Ui.Choice([.. Ui.Styles.Select(x => (x, Ui.StyleName(x)))], style, x => { App.Settings.AppStyles[name] = x; App.Save(); }, 150),
                Ui.IconButton(Icons.X, L10n.T("Entfernen", "Remove"), () => { App.Settings.AppStyles.Remove(name); App.Save(); }, Palette.Muted))));
        Content = Ui.Column(24,
            Ui.Column(12, Ui.Heading(L10n.T("Standardstil", "Default style")), cards),
            Ui.Setting(L10n.T("Für alle Apps festlegen", "Use one style everywhere"), L10n.T("Übergeht die Zuordnung pro App, bis du wieder „Automatisch“ wählst.", "Overrides the per-app choice until you select “Automatic” again."),
                Ui.Choice<TextStyle?>([(null, L10n.T("Automatisch", "Automatic")), .. Ui.Styles.Select(x => ((TextStyle?)x, Ui.StyleName(x)))], App.Settings.ManualStyle, x => { App.Settings.ManualStyle = x; App.Save(); })),
            Ui.Column(12, Ui.Split(Ui.Heading(L10n.T("Stil pro App", "Style per app")), Ui.Button(L10n.T("App hinzufügen", "Add app"), AddApp, Icons.Plus)),
                App.Settings.AppStyles.Count == 0 ? Ui.Muted(L10n.T("Zum Beispiel E-Mail für Outlook und Chat für Slack.", "For example Email for Outlook and Chat for Slack.")) : apps),
            Ui.Card(Ui.Row(10, Ui.Icon(Icons.Shield, 15, Palette.Muted), Ui.Muted(L10n.T("Das Textmodell darf nur Schreibweise und Zeichensetzung ändern. Ändert es ein Wort, bekommst du den erkannten Text.", "The text model may only change spelling of capitals and punctuation. If it changes a word, you get the recognised text.")))));
    }
    private void AddApp()
    {
        var menu = new ContextMenu();
        foreach (var name in AppAudio.CandidateFiles().Except(App.Settings.AppStyles.Keys))
            menu.Items.Add(new MenuItem { Header = name }.With(x => x.Click += (_, _) => { App.Settings.AppStyles[name] = TextStyle.Cleaned; App.Save(); }));
        menu.Items.Add(new MenuItem { Header = L10n.T("Programm auswählen …", "Choose program …") }.With(x => x.Click += async (_, _) =>
        {
            if ((await Ui.OpenFiles(this, L10n.T("Programm", "Program"), false, ".exe")).FirstOrDefault() is { } path) { App.Settings.AppStyles.TryAdd(Path.GetFileName(path).ToLowerInvariant(), TextStyle.Cleaned); App.Save(); }
        }));
        menu.Open(this);
    }
}

internal sealed class MeetingsPage(AppModel app, MainWindow window) : PageView(app, window)
{
    private bool consent;
    private uint? process;
    private string search = "";
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); App.Meeting.Changed += Refresh; }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); App.Meeting.Changed -= Refresh; }
    private MeetingPhase? built;

    public override void Refresh()
    {
        var x = App.Meeting;
        // Rebuilding on every notice would interrupt typing in the title and search fields.
        if (x.Phase == built && x.Phase == MeetingPhase.Done) return;
        built = x.Phase;
        Content = x.Phase switch { MeetingPhase.Recording => Recording(), MeetingPhase.Processing => Processing(), MeetingPhase.Done => Done(), _ => Setup() };
    }
    private Control? Message() => App.Meeting.Message == "" ? null : Ui.Text(App.Meeting.Message, color: Palette.Warn);

    private Control Setup()
    {
        var check = new CheckBox { IsChecked = consent, Content = Ui.Text(L10n.T("Alle Beteiligten wissen von der Aufnahme und sind einverstanden.", "Everyone involved knows about the recording and agrees.")) };
        var start = Ui.Button(L10n.T("Aufnahme starten", "Start recording"), () => _ = App.Meeting.StartAsync(process), Icons.Mic, true, consent);
        check.IsCheckedChanged += (_, _) => start.IsEnabled = consent = check.IsChecked == true;
        List<(uint?, string)> sources = [(null, L10n.T("Nur Mikrofon", "Microphone only")), .. OperatingSystem.IsWindows() ? AppAudio.Candidates().Select(y => ((uint?)y.Id, L10n.T($"Mikrofon und {y.Name}", $"Microphone and {y.Name}"))) : []];
        if (sources.All(y => y.Item1 != process)) process = null;
        return Ui.Column(20,
            Ui.Muted(L10n.T("Nimm ein Gespräch auf oder wähle eine Datei. Du bekommst ein durchsuchbares Transkript mit wörtlichen Fundstellen für Beschlüsse und Aufgaben.", "Record a conversation or choose a file. You get a searchable transcript with literal excerpts for decisions and tasks."), 13),
            Message(),
            Ui.Card(Ui.Column(16, Ui.Heading(L10n.T("Neue Aufnahme", "New recording")),
                Ui.Setting(L10n.T("Tonquelle", "Sound source"), L10n.T("Der Ton anderer Apps wird nicht aufgenommen. Höchstens 90 Minuten.", "Sound of other apps is not recorded. 90 minutes at most."), Ui.Choice(sources, process, y => process = y, 260)),
                check, start.With(y => y.HorizontalAlignment = HorizontalAlignment.Left))),
            Ui.Card(Ui.Setting(L10n.T("Vorhandene Aufnahme auswerten", "Transcribe an existing recording"), L10n.T("Audio oder Video bis 90 Minuten.", "Audio or video up to 90 minutes."),
                Ui.Button(L10n.T("Datei auswählen", "Choose file"), async () => { if ((await Ui.OpenFiles(this, "Audio/Video", false, MediaFile.Extensions)).FirstOrDefault() is { } path) await App.Meeting.ImportAsync(path); }, Icons.FolderOpen))),
            Ui.Muted(L10n.T("Meetings landen nicht im Verlauf. Wenn du die App beendest, ohne zu exportieren, ist das Transkript weg.", "Meetings are not added to the history. If you quit without exporting, the transcript is gone.")));
    }
    private Control Recording() => Ui.Card(Ui.Column(16, Ui.Row(12, Ui.Icon(Icons.Mic, 20, Palette.Accent), Ui.Text(MeetingNotes.Timestamp((int)App.Meeting.Elapsed.TotalSeconds), 28, weight: FontWeight.Bold)),
        Ui.Muted(App.Meeting.RecordsApp ? L10n.T("Mikrofon und App-Ton werden aufgenommen", "Recording microphone and app sound") : L10n.T("Mikrofon wird aufgenommen", "Recording microphone")),
        Ui.Row(8, Ui.Button(L10n.T("Beenden und auswerten", "Stop and transcribe"), () => _ = App.Meeting.StopAsync(), Icons.Square, true), Ui.Button(L10n.T("Verwerfen", "Discard"), Discard))));
    private async void Discard() { if (await Ui.Confirm(this, L10n.T("Aufnahme verwerfen?", "Discard recording?"), L10n.T("Sie lässt sich nicht wiederherstellen.", "It cannot be restored."), L10n.T("Verwerfen", "Discard"))) App.Meeting.Cancel(); }
    private Control Processing() => Ui.Card(Ui.Column(14, Ui.Heading(L10n.T("Transkript wird erstellt", "Creating transcript")), Ui.Progress(App.Meeting.Progress), Ui.Muted($"{App.Meeting.Progress:P0}"), Ui.Button(L10n.T("Abbrechen", "Cancel"), Discard)));

    private Control Done()
    {
        var notes = App.Meeting.Notes!;
        var transcript = new ContentControl();
        void Fill() => transcript.Content = Rows(notes.Matching(search));
        Control Rows(IReadOnlyList<MeetingSegment> rows)
        {
            var column = new StackPanel { Spacing = 10 };
            foreach (var row in rows)
            {
                var line = new Grid { ColumnDefinitions = new("120,*") };
                var text = Ui.Text(row.Text); Grid.SetColumn(text, 1);
                line.Children.Add(Ui.Muted($"{MeetingNotes.Timestamp(row.Start)} · {MeetingNotes.SourceName(row.Source)}")); line.Children.Add(text);
                column.Children.Add(line);
            }
            return rows.Count == 0 ? Ui.Muted(L10n.T("Nichts gefunden.", "Nothing found.")) : column;
        }
        Control? Section(string title, IReadOnlyList<MeetingSegment> rows) => rows.Count == 0 ? null : Ui.Column(10, Ui.Heading(title), Rows(rows));
        Fill();
        return Ui.Column(22, Message(),
            Ui.Split(Ui.Input(App.Meeting.Title, L10n.T("Titel", "Title"), x => App.Meeting.Title = x), Ui.Row(8, Ui.Button(L10n.T("Als Markdown sichern", "Save as Markdown"), Export, Icons.Download, true),
                Ui.Button(L10n.T("Neu", "New"), async () => { if (await Ui.Confirm(this, L10n.T("Transkript verwerfen?", "Discard transcript?"), L10n.T("Es wird nicht gespeichert, wenn du es nicht exportiert hast.", "It is not saved unless you exported it."), L10n.T("Verwerfen", "Discard"))) App.Meeting.Clear(); }))),
            Section(L10n.T("Überblick", "Highlights"), notes.Highlights), Section(L10n.T("Mögliche Beschlüsse", "Possible decisions"), notes.Decisions), Section(L10n.T("Mögliche Aufgaben", "Possible tasks"), notes.Tasks),
            Ui.Column(10, Ui.Heading(L10n.T("Transkript", "Transcript")), Ui.Input(search, L10n.T("Transkript durchsuchen", "Search transcript"), Ui.Delayed(x => { search = x; Fill(); }), Icons.Search), transcript),
            Ui.Muted(L10n.T("Beschlüsse und Aufgaben sind wörtliche Sätze, die an festen Formulierungen erkannt wurden. Bitte prüfen.", "Decisions and tasks are literal sentences found by fixed phrases. Please check them.")));
    }
    private async void Export()
    {
        var name = string.Concat(App.Meeting.Title.Split(Path.GetInvalidFileNameChars())).Trim(' ', '.');
        if (name == "") name = "Meeting";
        if (await Ui.SaveFile(this, name + ".md") is not { } path) return;
        try { AtomicFile.Write(path, System.Text.Encoding.UTF8.GetBytes(App.Meeting.Notes!.Markdown(App.Meeting.Title))); App.Meeting.Exported = true; App.Show(NoticeKind.Success, L10n.T("Gespeichert", "Saved")); }
        catch (Exception error) { App.Show(NoticeKind.Warning, L10n.Describe(error)); }
    }
}

internal sealed class AudioFilePage(AppModel app, MainWindow window) : PageView(app, window)
{
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); App.Files.Changed += Refresh; App.Files.Progressed += Move; }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); App.Files.Changed -= Refresh; App.Files.Progressed -= Move; }
    private (FileJob Job, ProgressBar Bar)? running;
    /// <summary>Rebuilding the page for every step would interrupt a click or a selection.</summary>
    private void Move(FileJob job) { if (running is { } x && x.Job == job) x.Bar.Value = job.Progress; }
    public override void Refresh()
    {
        var drop = new Border
        {
            Padding = new(24), CornerRadius = new(8), BorderThickness = new(1),
            Child = Ui.Column(10, Ui.Icon(Icons.Upload, 22, Palette.Muted), Ui.Text(L10n.T("Dateien hierher ziehen", "Drop files here"), 14, weight: FontWeight.SemiBold).With(x => x.HorizontalAlignment = HorizontalAlignment.Center),
                Ui.Muted(L10n.T("Audio oder Video, je Datei bis 20 Minuten, bis zu 32 Dateien", "Audio or video, up to 20 minutes per file, up to 32 files")).With(x => x.HorizontalAlignment = HorizontalAlignment.Center),
                Ui.Button(L10n.T("Dateien auswählen", "Choose files"), async () => App.Files.Add(await Ui.OpenFiles(this, "Audio/Video", true, MediaFile.Extensions)), Icons.FolderOpen, true).With(x => x.HorizontalAlignment = HorizontalAlignment.Center)),
        }.Brush(Border.BorderBrushProperty, Palette.Line).Brush(Border.BackgroundProperty, Palette.Surface);
        DragDrop.SetAllowDrop(drop, true);
        drop.AddHandler(DragDrop.DropEvent, (_, e) => App.Files.Add(e.DataTransfer.TryGetFiles()?.Select(x => x.TryGetLocalPath()).OfType<string>() ?? []));
        var jobs = new StackPanel { Spacing = 12 };
        running = null;
        foreach (var job in App.Files.Jobs)
        {
            var bar = job.State == FileJobState.Running ? Ui.Progress(job.Progress) : null;
            if (bar is not null) running = (job, bar);
            jobs.Children.Add(Ui.Split(Ui.Column(4, Ui.Text(job.Name, lines: 1), job.State switch
            {
                FileJobState.Running => bar!, FileJobState.Failed => Ui.Text(job.Message, 12, Palette.Warn), _ => Ui.Muted(L10n.T("Wartet", "Waiting")),
            }), Ui.IconButton(Icons.X, L10n.T("Entfernen", "Remove"), () => App.Files.Remove(job), Palette.Muted)));
        }
        Control history;
        try
        {
            var column = new StackPanel();
            foreach (var entry in App.FileHistory.Entries())
            {
                if (column.Children.Count > 0) column.Children.Add(Ui.Line());
                var available = entry.Source is not null && File.Exists(entry.Source);
                column.Children.Add(Ui.Column(6, Ui.Split(Ui.Column(0, Ui.Text(entry.Name, weight: FontWeight.SemiBold, lines: 1), Ui.Muted(entry.Created.LocalDateTime.ToString("g", L10n.Culture), 11)), Ui.Row(0,
                        available ? Ui.IconButton(Icons.FolderOpen, L10n.T("Original zeigen", "Show original"), () => Shell.ShowInFolder(entry.Source!), Palette.Muted) : null,
                        Ui.IconButton(Icons.Copy, L10n.T("Text kopieren", "Copy text"), () => App.Copy(entry.Text), Palette.Muted),
                        Ui.IconButton(Icons.Download, L10n.T("Als TXT sichern", "Save as TXT"), () => SaveText(entry), Palette.Muted),
                        Ui.IconButton(Icons.Trash2, L10n.T("Text entfernen", "Remove text"), async () => { if (await Ui.Confirm(this, L10n.T("Text entfernen?", "Remove text?"), L10n.T("Die Originaldatei bleibt erhalten.", "The original file is kept."), L10n.T("Entfernen", "Remove"))) { App.FileHistory.Remove(entry.Id); Refresh(); } }, Palette.Muted))),
                    new SelectableTextBlock { Text = entry.Text, FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxLines = 12, TextTrimming = TextTrimming.CharacterEllipsis }.Brush(TextBlock.ForegroundProperty, Palette.Text)).With(x => x.Margin = new(0, 12)));
            }
            history = column.Children.Count == 0 ? Ui.Muted(L10n.T("Noch keine Datei verarbeitet.", "No file processed yet.")) : column;
        }
        catch (Exception error) { history = Ui.Text(L10n.Describe(error), color: Palette.Warn); }
        Content = Ui.Column(24, drop, App.Files.Jobs.Count > 0 ? Ui.Column(12, Ui.Heading(L10n.T("Warteschlange", "Queue")), jobs) : null, Ui.Column(6, Ui.Heading(L10n.T("Fertige Texte", "Finished texts")), history));
    }
    private async void SaveText(AudioFileEntry entry)
    {
        if (await Ui.SaveFile(this, Path.GetFileNameWithoutExtension(entry.Name) + ".txt") is not { } path) return;
        try { AtomicFile.Write(path, System.Text.Encoding.UTF8.GetBytes(entry.Text)); App.Show(NoticeKind.Success, L10n.T("Gespeichert", "Saved")); }
        catch (Exception error) { App.Show(NoticeKind.Warning, L10n.Describe(error)); }
    }
}

internal sealed class HelpPage(AppModel app, MainWindow window) : PageView(app, window)
{
    private Control? content;
    private FeedbackForm? feedback;
    public override void Refresh() { Content = content ??= Build(); feedback!.Refresh(); }
    private Control Build()
    {
        var hold = App.Settings.Shortcuts.Hold[0].Label;
        static Control Topic(string title, string text) => Ui.Column(4, Ui.Text(title, 14, weight: FontWeight.SemiBold), Ui.Text(text, color: Palette.Muted));
        feedback = new(App);
        return Ui.Column(22,
            feedback,
            Ui.Line(),
            Topic(L10n.T("Diktieren", "Dictate"), L10n.T($"Klicke in ein Textfeld, halte {hold} gedrückt und sprich. Beim Loslassen wird der Text eingefügt. Zweimal kurz drücken nimmt freihändig auf, ein weiterer Druck beendet. Esc bricht ab.", $"Click into a text field, hold {hold} and speak. The text is inserted when you let go. Press twice quickly to record hands-free, press again to stop. Esc cancels.")),
            Topic(L10n.T("Der Text wurde nicht eingefügt", "The text was not inserted"), L10n.T("Wechselst du während der Verarbeitung das Fenster, fügt die App nichts ein. Ein kleines Fenster zeigt dir den Text zum Kopieren. Programme, die als Administrator laufen, nehmen von anderen Apps keine Eingaben an.", "If you switch windows during processing, the app inserts nothing. A small window shows the text so you can copy it. Programs that run as administrator do not accept input from other apps.")),
            Topic(L10n.T("Das Mikrofon reagiert nicht", "The microphone does not respond"), L10n.T("Prüfe in den Windows-Einstellungen unter Datenschutz und Sicherheit › Mikrofon, ob Desktop-Apps zugreifen dürfen.", "In Windows Settings under Privacy & security › Microphone, check that desktop apps have access.")),
            Ui.Row(8, Ui.Button(L10n.T("Mikrofon-Einstellungen", "Microphone settings"), Shell.OpenMicrophoneSettings, Icons.ExternalLink), Ui.Button(L10n.T("Einrichtung öffnen", "Open setup"), () => Main.Navigate(Page.Setup))),
            Topic(L10n.T("Die Textoptimierung ist langsam", "Text optimisation is slow"), L10n.T("Ohne passende Grafikkarte rechnet der Prozessor. Wähle den Stil „Original“, dann steht der Text sofort da.", "Without a suitable graphics card the processor does the work. Choose the style “Original” to get the text immediately.")));
    }
}

/// <summary>Writes to the private inbox of the AInauten team. The text is kept in the model, so changing pages loses nothing.</summary>
internal sealed class FeedbackForm : UserControl
{
    private readonly AppModel app;
    private readonly FeedbackModel model;
    private readonly TextBlock preview = Ui.Text("", 12), hint = Ui.Text("", 12, Palette.Warn), result = Ui.Text("");
    private readonly Button send, save;
    private readonly TextBox description, contact;
    private readonly ComboBox kind;
    private readonly Control fields;
    private readonly Button open;
    private int generation;

    public FeedbackForm(AppModel app)
    {
        this.app = app;
        model = app.Feedback;
        generation = model.Generation;
        preview.FontFamily = new("Cascadia Mono, Consolas, monospace");
        kind = Ui.Choice([(false, L10n.T("Feedback oder Idee", "Feedback or idea")), (true, L10n.T("Fehler", "Problem"))], model.IsProblem, x => { if (x == model.IsProblem) return; model.IsProblem = x; model.Edited(); });
        description = Ui.Input(model.Description, L10n.T("Was möchtest du uns sagen?", "What would you like to tell us?"), x => { if (x == model.Description) return; model.Description = x; model.Edited(); });
        description.AcceptsReturn = true; description.TextWrapping = TextWrapping.Wrap; description.MinHeight = 110; description.MaxHeight = 260; description.VerticalContentAlignment = VerticalAlignment.Top;
        contact = Ui.Input(model.Contact, L10n.T("E-Mail für Rückfragen (freiwillig)", "Email for questions (optional)"), x => { if (x == model.Contact) return; model.Contact = x; model.Edited(); });
        send = Ui.Button(L10n.T("Senden", "Send"), () => _ = model.SendAsync(), primary: true);
        save = Ui.Button(L10n.T("Lokal speichern", "Save locally"), Save);
        open = Ui.Button(L10n.T("Feedback schreiben", "Write feedback"), () => { model.Open = true; app.Notify(); description.Focus(); }, primary: true);
        fields = Ui.Column(12, kind, description, contact,
            Ui.Muted(L10n.T("Schreibe bitte keine Diktate, Passwörter oder vertraulichen Inhalte hinein.", "Please do not include dictations, passwords or confidential content.")),
            new Expander { Header = Ui.Text(L10n.T("Alle Daten ansehen, die gesendet werden", "View all data that will be sent")), Content = preview, HorizontalAlignment = HorizontalAlignment.Stretch },
            Ui.Muted(L10n.T("Empfänger ist das AInauten-Team über Cloudflare. Dein Text und deine E-Mail werden dort nach 30 Tagen gelöscht, Sicherungskopien können weitere 30 Tage bestehen. Technische Angaben ohne deinen Text landen zusätzlich in einer privaten Fehlerliste auf GitHub.",
                "The AInauten team receives this through Cloudflare. Your text and email are deleted there after 30 days, backups can remain for another 30 days. Technical details without your text are also kept in a private issue list on GitHub.")),
            hint,
            Ui.Row(8, send, save, Ui.Button(L10n.T("Abbrechen", "Cancel"), model.Cancel)));
        Content = Ui.Column(12, Ui.Heading(L10n.T("Feedback senden", "Send feedback")),
            Ui.Text(L10n.T("Schreib uns direkt aus der App, was fehlt, stört oder gut funktioniert. Es wird erst etwas gesendet, wenn du auf Senden klickst.", "Tell us straight from the app what is missing, annoying or working well. Nothing is sent until you click Send."), color: Palette.Muted),
            open, fields, result);
        Refresh();
    }

    public void Refresh()
    {
        if (generation != model.Generation)
        {
            generation = model.Generation;
            description.Text = model.Description; contact.Text = model.Contact; kind.SelectedIndex = model.IsProblem ? 1 : 0;
        }
        open.IsVisible = !model.Open;
        fields.IsVisible = model.Open;
        preview.Text = model.Report.ToJson();
        hint.Text = model.Problem;
        hint.IsVisible = model.Problem.Length > 0;
        kind.IsEnabled = description.IsEnabled = contact.IsEnabled = !model.Sending;
        send.IsEnabled = save.IsEnabled = model.Complete && !model.Sending;
        result.Text = model.Result;
        result.IsVisible = model.Result.Length > 0;
    }
    private async void Save()
    {
        var report = model.Report;
        if (await Ui.SaveFile(this, $"AInauten-Voice-Feedback-{report.ReportID[..8]}.json") is not { } path) return;
        try { await System.IO.File.WriteAllTextAsync(path, report.ToJson()); app.Show(NoticeKind.Success, L10n.T("Gespeichert. Es wurde nichts gesendet.", "Saved. Nothing was sent.")); }
        catch (Exception error) { app.Show(NoticeKind.Warning, L10n.Describe(error)); }
    }
}
