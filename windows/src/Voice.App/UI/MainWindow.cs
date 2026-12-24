using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace AInauten.Voice.App.UI;

internal enum Page { Overview, Meetings, AudioFile, History, Statistics, Dictionary, Style, Help, Dictation, Setup, Wispr, Privacy, Updates, Beta }

/// <summary>A page builds its content on demand and listens only while it is visible.</summary>
internal abstract class PageView(AppModel app, MainWindow window) : UserControl
{
    protected AppModel App { get; } = app;
    protected MainWindow Main { get; } = window;
    public virtual void Refresh() { }
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); App.Changed += Refresh; Refresh(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); App.Changed -= Refresh; }
}

internal sealed class MainWindow : Window
{
    private static readonly Page[] SettingsPages = [Page.Dictation, Page.Setup, Page.Wispr, Page.Privacy, Page.Updates, Page.Beta];
    private readonly AppModel app;
    private readonly StackPanel navigation = new() { Spacing = 4 };
    private readonly StackPanel settings = new() { Spacing = 2 };
    private readonly ContentControl content = new();
    private readonly TextBlock title;
    private readonly ScrollViewer scroll;
    private bool settingsOpen;
    public Page Current { get; private set; }
    /// <summary>Set for screenshots with example data.</summary>
    public string? Footnote { get; init; }
    public bool HidesOnClose { get; set; }

    public MainWindow(AppModel app)
    {
        this.app = app;
        Title = "AInauten Voice";
        Width = 1120; Height = 800; MinWidth = 700; MinHeight = 420;
        if (Screens.Primary is { } screen)
        {
            Width = Math.Clamp(screen.WorkingArea.Width / screen.Scaling - 40, MinWidth, Width);
            Height = Math.Clamp(screen.WorkingArea.Height / screen.Scaling - 60, MinHeight, Height);
        }
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = new(AssetLoader.Open(new("avares://AInautenVoice/Assets/icon.png")));
        this.Brush(BackgroundProperty, Palette.Background);
        title = Ui.Text("", 28, weight: FontWeight.Bold);
        AutomationProperties.SetHeadingLevel(title, 1);
        scroll = new() { Content = new StackPanel { Margin = new(28, 24, 28, 28), MaxWidth = 980, HorizontalAlignment = HorizontalAlignment.Stretch }.With(x =>
        {
            x.Children.Add(title);
            x.Children.Add(content.With(y => y.Margin = new(0, 20, 0, 0)));
        }) };
        var brand = Ui.Row(10, new Image { Source = new Bitmap(AssetLoader.Open(new("avares://AInautenVoice/Assets/icon.png"))), Width = 28, Height = 28 },
            Ui.Text("AInauten Voice", 15, weight: FontWeight.SemiBold).With(x => x.VerticalAlignment = VerticalAlignment.Center));
        var foot = Ui.Column(8, settings,
            Ui.Row(8, Ui.Icon(Icons.Lock, 11, Palette.Muted), Ui.Muted(L10n.T("Audio bleibt auf deinem PC", "Audio stays on your PC"), 11)).With(x => x.Margin = new(10, 6, 0, 0)),
            Ui.Muted("Version " + app.Updates.Version, 11).With(x => x.Margin = new(10, 0, 0, 0)));
        var side = new Border
        {
            Padding = new(16, 22, 16, 16),
            Child = new DockPanel().With(x =>
            {
                DockPanel.SetDock(brand, Dock.Top); DockPanel.SetDock(foot, Dock.Bottom);
                x.Children.Add(brand); x.Children.Add(foot);
                x.Children.Add(new ScrollViewer { Content = navigation, Margin = new(0, 24, 0, 8) });
            }),
        }.Brush(Border.BackgroundProperty, Palette.Sidebar);
        var line = new Border { Width = 1 }.Brush(Border.BackgroundProperty, Palette.Line);
        var grid = new Grid { ColumnDefinitions = new("212,Auto,*") };
        Grid.SetColumn(line, 1); Grid.SetColumn(scroll, 2);
        grid.Children.Add(side); grid.Children.Add(line); grid.Children.Add(scroll);
        Content = grid;
        Navigate(Page.Overview);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        // Closing the window keeps the shortcuts working. The tray icon quits the app.
        if (HidesOnClose && e.CloseReason == WindowCloseReason.WindowClosing) { e.Cancel = true; Hide(); }
    }

    public static string PageName(Page page) => page switch
    {
        Page.Overview => L10n.T("Übersicht", "Overview"), Page.Meetings => "Meetings", Page.AudioFile => L10n.T("Audiodatei", "Audio file"),
        Page.History => L10n.T("Verlauf", "History"), Page.Statistics => L10n.T("Statistik", "Statistics"), Page.Dictionary => L10n.T("Wörterbuch", "Dictionary"),
        Page.Style => L10n.T("Text & Stil", "Text & style"), Page.Help => L10n.T("Hilfe & Feedback", "Help & feedback"), Page.Dictation => L10n.T("Diktieren", "Dictation"),
        Page.Setup => L10n.T("Einrichtung", "Setup"), Page.Wispr => "Wispr Flow", Page.Privacy => L10n.T("Datenschutz", "Privacy"), Page.Updates => "Updates", _ => "Beta",
    };
    private static string IconFor(Page page) => page switch
    {
        Page.Overview => Icons.AudioLines, Page.Meetings => Icons.Users, Page.AudioFile => Icons.FileText, Page.History => Icons.History, Page.Statistics => Icons.ChartColumn,
        Page.Dictionary => Icons.BookA, Page.Style => Icons.AlignLeft, _ => Icons.CircleHelp,
    };

    public void Navigate(Page page)
    {
        Current = page;
        if (SettingsPages.Contains(page)) settingsOpen = true;
        BuildNavigation();
        title.Text = PageName(page);
        Control view = page switch
        {
            Page.Overview => new OverviewPage(app, this), Page.Meetings => new MeetingsPage(app, this), Page.AudioFile => new AudioFilePage(app, this), Page.History => new HistoryPage(app, this),
            Page.Statistics => new StatisticsPage(app, this), Page.Dictionary => new DictionaryPage(app, this), Page.Style => new StylePage(app, this), Page.Help => new HelpPage(app, this),
            Page.Dictation => new DictationPage(app, this), Page.Setup => new SetupPage(app, this), Page.Wispr => new WisprPage(app, this), Page.Privacy => new PrivacyPage(app, this),
            Page.Updates => new UpdatesPage(app, this), _ => new BetaPage(app, this),
        };
        content.Content = Footnote is null ? view : Ui.Column(24, view, Ui.Muted(Footnote, 11));
        scroll.Offset = default;
    }

    private void BuildNavigation()
    {
        Button Item(string label, string? icon, bool selected, Action click, string? trailing = null)
        {
            var row = new Grid { ColumnDefinitions = new("Auto,*,Auto") };
            if (icon is not null) row.Children.Add(Ui.Icon(icon, 15).With(x => x.Margin = new(0, 0, 10, 0)));
            var text = Ui.Text(label, 13, weight: selected ? FontWeight.SemiBold : FontWeight.Normal);
            Grid.SetColumn(text, 1); row.Children.Add(text);
            if (trailing is not null) { var arrow = Ui.Icon(trailing, 11, Palette.Muted); Grid.SetColumn(arrow, 2); row.Children.Add(arrow); }
            var button = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new(icon is null ? 35 : 10, 7, 10, 7), CornerRadius = new(6), BorderThickness = new(0), Background = Brushes.Transparent };
            if (selected) button.Brush(BackgroundProperty, Palette.Selected);
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) => click();
            return button;
        }
        navigation.Children.Clear();
        foreach (var page in Enum.GetValues<Page>().Except(SettingsPages)) navigation.Children.Add(Item(PageName(page), IconFor(page), page == Current, () => Navigate(page)));
        settings.Children.Clear();
        settings.Children.Add(Item(L10n.T("Einstellungen", "Settings"), Icons.Settings, false, () => { settingsOpen = !settingsOpen; BuildNavigation(); }, settingsOpen ? Icons.ChevronDown : Icons.ChevronRight));
        if (settingsOpen) foreach (var page in SettingsPages) settings.Children.Add(Item(PageName(page), null, page == Current, () => Navigate(page)));
    }
}
