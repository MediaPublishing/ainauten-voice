using AInauten.Voice.App.Platform;
using AInauten.Voice.App.UI;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Velopack;

namespace AInauten.Voice.App;

internal static class Program
{
    private const string InstanceName = "AInautenVoice.Instance", ShowName = "AInautenVoice.Show";
    public static EventWaitHandle? ShowRequest { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        // Installs, updates and removals start the app briefly with special arguments; Velopack handles them and exits.
        VelopackApp.Build().OnBeforeUninstallFastCallback(_ => Shell.StartsWithWindows = false).Run();
        using var instance = new Mutex(true, InstanceName, out var first);
        ShowRequest = new(false, EventResetMode.AutoReset, ShowName);
        if (!first) { ShowRequest.Set(); return 0; }
        var result = BuildApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        GC.KeepAlive(instance);
        return result;
    }
    public static AppBuilder BuildApp() => AppBuilder.Configure<VoiceApp>().UsePlatformDetect().WithInterFont();
}

internal sealed class VoiceApp : Application
{
    private AppModel? model;
    internal AppModel? Model => model;
    private MainWindow? window;

    public override void Initialize()
    {
        Name = "AInauten Voice";
        var accent = Color.Parse("#1F63E0");
        Styles.Add(new FluentTheme { Palettes = { [ThemeVariant.Light] = new() { Accent = accent }, [ThemeVariant.Dark] = new() { Accent = accent } } });
        Palette.Install(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Clicks start work that can fail, for example when Windows opens no file dialog. That must not end a running recording.
            Dispatcher.UIThread.UnhandledException += (_, e) => { e.Handled = true; model?.Show(NoticeKind.Warning, L10n.Describe(e.Exception)); };
            model = new();
            _ = new Pill(model);
            _ = new RecoveryWindow(model);
            BuildTray();
            model.OpenRequested += () => Open(null);
            desktop.Exit += (_, _) => model.Shutdown();
            desktop.ShutdownRequested += (_, _) => { if (window is not null) window.HidesOnClose = false; };
            if (!desktop.Args!.Contains("--tray") && !model.Settings.TrayOnly || !model.Settings.OnboardingComplete) Open(model.Settings.OnboardingComplete ? null : Page.Setup);
            new Thread(() => { while (Program.ShowRequest?.WaitOne() == true) Dispatcher.UIThread.Post(() => Open(null)); }) { IsBackground = true }.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private void Open(Page? page)
    {
        window ??= new(model!) { HidesOnClose = true };
        if (page is { } x) window.Navigate(x);
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void BuildTray()
    {
        var tray = new TrayIcon { Icon = new(AssetLoader.Open(new("avares://AInautenVoice/Assets/icon.png"))), ToolTipText = "AInauten Voice" };
        tray.Clicked += (_, _) => Open(null);
        void Menu()
        {
            NativeMenuItem Item(string label, Action click) { var item = new NativeMenuItem(label); item.Click += (_, _) => click(); return item; }
            tray.Menu = new()
            {
                Items =
                {
                    Item(L10n.T("AInauten Voice öffnen", "Open AInauten Voice"), () => Open(null)),
                    Item(L10n.T("Letztes Diktat kopieren", "Copy last dictation"), model!.CopyLast),
                    Item(model.Settings.ShortcutsPaused ? L10n.T("Tastenkürzel fortsetzen", "Resume shortcuts") : L10n.T("Tastenkürzel pausieren", "Pause shortcuts"), () => { model.Settings.ShortcutsPaused = !model.Settings.ShortcutsPaused; model.Save(); }),
                    new NativeMenuItemSeparator(),
                    Item(L10n.T("Einstellungen", "Settings"), () => Open(Page.Dictation)),
                    Item(L10n.T("Beenden", "Quit"), () => _ = QuitAsync()),
                },
            };
        }
        var state = (model!.Settings.ShortcutsPaused, L10n.German);
        Menu();
        model.Changed += () => { if (state != (state = (model.Settings.ShortcutsPaused, L10n.German))) Menu(); };
        TrayIcon.SetIcons(this, [tray]);
    }

    /// <summary>Asks first when a meeting, a file or a dictation would be lost.</summary>
    public async Task QuitAsync(Action? beforeExit = null)
    {
        if (model!.Meeting.Unsaved || model.Files.Busy || model.IsRecording || model.ProcessingCount > 0)
        {
            Open(null);
            if (!await Ui.Confirm(window!, L10n.T("Trotzdem beenden?", "Quit anyway?"), model.Meeting.Unsaved
                    ? L10n.T("Dein Meeting ist noch nicht exportiert. Beim Beenden gehen Aufnahme und Transkript verloren.", "Your meeting has not been exported. Quitting discards the recording and the transcript.")
                    : L10n.T("Es läuft noch eine Aufnahme oder Auswertung. Sie geht beim Beenden verloren.", "A recording or transcription is still running. Quitting discards it."),
                L10n.T("Verwerfen und beenden", "Discard and quit"))) return;
        }
        beforeExit?.Invoke();
        Quit();
    }

    public static void Quit() => (Current!.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
}
