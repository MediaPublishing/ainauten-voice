using AInauten.Voice.App.Platform;
using AInauten.Voice.App.UI;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Styling;

namespace AInauten.Voice.App.Tests;

/// <summary>Opens every page with invented example data. Set VOICE_SCREENSHOTS to a folder to keep the pictures.</summary>
public sealed class PageTests : IDisposable
{
    private static readonly HeadlessUnitTestSession Session = HeadlessUnitTestSession.StartNew(typeof(Setup));
    private readonly string data = Directory.CreateTempSubdirectory("voice-app").FullName;

    private sealed class Setup
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<VoiceApp>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).WithInterFont();
    }

    public PageTests() => Environment.SetEnvironmentVariable("AINAUTEN_VOICE_DATA", data);
    public void Dispose() => Directory.Delete(data, true);

    private static AppModel Example(bool german)
    {
        var app = new AppModel(false);
        L10n.German = german;
        app.Settings.AppStyles["outlook.exe"] = TextStyle.Email;
        app.Settings.AppStyles["slack.exe"] = TextStyle.Chat;
        app.Settings.OnboardingComplete = true;
        app.Profile.Dictionary.AddRange([new() { Phrase = "Nauti" }, new() { Phrase = "OpenAI" }, new() { Phrase = "mfg", Replacement = "Mit freundlichen Grüßen" }]);
        (string Text, string App, double Hours, bool Favorite)[] rows =
        [
            ("Vielen Dank für die Rückmeldung.\n\nDer überarbeitete Entwurf ist fertig. Bitte prüfe die Zahlen und gib mir bis morgen Bescheid.", "Outlook", 0.1, false),
            ("Erstelle eine kurze Übersicht: Was wurde umgesetzt, was ist noch offen und welcher nächste Schritt hilft uns am meisten?", "Editor", 0.2, true),
            ("Bitte verschiebe den Termin auf Donnerstag. Die Uhrzeit bleibt gleich.", "Slack", 26, false),
            ("Thanks for the update. Please send the final draft tomorrow, including the revised figures.", "Outlook", 50, true),
            ("Die Bilder für die nächste Ausgabe sind freigegeben.", "Slack", 75, false),
        ];
        foreach (var (text, name, hours, favorite) in rows)
            app.History.Insert(new(Guid.NewGuid(), DateTimeOffset.Now.AddHours(-hours), text, text, Words.Count(text) / 2.2, TextStyle.Cleaned, name.ToLowerInvariant() + ".exe", name, false, true, DeliveryStatus.Confirmed, favorite));
        app.FileHistory.Insert(new(Guid.NewGuid(), "Beispiel-Interview.mp3", "Das ist ein erfundener Beispieltext aus einer Audiodatei.", DateTimeOffset.Now, null));
        app.Meeting.Preview(new([
            new(0, MeetingSource.Microphone, "Willkommen zu unserem kurzen Gespräch über den geplanten Start der neuen Webseite."),
            new(42, MeetingSource.App, "Wir haben beschlossen, die Startseite zuerst zu überarbeiten. Ich schicke dir morgen die fertige Liste."),
            new(95, MeetingSource.Microphone, "Danach testen wir zwei Varianten mit echten Besuchern und schauen uns die Ergebnisse gemeinsam an."),
        ]), "Beispielgespräch");
        return app;
    }

    private static void Capture(Window window, string name, AppModel? app = null)
    {
        window.Show();
        window.CaptureRenderedFrame();
        // Every page must survive a refresh while it is open.
        app?.Notify();
        window.CaptureRenderedFrame();
        var frame = window.CaptureRenderedFrame()!;
        Assert.True(frame.PixelSize.Width > 0);
        if (Environment.GetEnvironmentVariable("VOICE_SCREENSHOTS") is { Length: > 0 } folder) { Directory.CreateDirectory(folder); frame.Save(Path.Combine(folder, name + ".png")); }
        window.Close();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public Task Every_page_opens(bool german, bool dark) => Session.Dispatch(() =>
    {
        Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var app = Example(german);
        foreach (var page in Enum.GetValues<Page>())
        {
            var window = new MainWindow(app) { Footnote = german ? "Oberflächenvorschau · Beispieldaten, keine Nutzungswerte" : "Interface preview · example data, not real usage" };
            window.Navigate(page);
            Capture(window, $"{(german ? "de" : "en")}-{page}".ToLowerInvariant(), app);
        }
        app.Meeting.Clear();
        var empty = new MainWindow(app) { MinWidth = 700, Width = 700 };
        empty.Navigate(Page.Meetings);
        Capture(empty, $"{(german ? "de" : "en")}-meeting-setup");
        app.History.Dispose();
        return true;
    }, default);

    [Fact]
    public Task Recovery_window_shows_the_text() => Session.Dispatch(() =>
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
        var app = Example(true);
        var item = new RecentResult(new(Guid.NewGuid(), "Bitte verschiebe den Termin auf Donnerstag.", "", false, 3), new(DeliveryStatus.NotAttempted, "Das Textfeld ist nicht mehr aktiv."), DateTime.Now);
        app.Recent.AddRange([item, item]);
        var window = new RecoveryWindow(app);
        window.Build(item, null, null);
        Assert.Contains(window.GetLogicalDescendants().OfType<Button>(), x => x.Content is TextBlock { Text: "Kopieren" });
        Assert.DoesNotContain(window.GetLogicalDescendants().OfType<TextBlock>(), x => x.Text?.StartsWith("Kopiert.") == true);
        window.Build(item, true, () => { });
        Capture(window, "recovery");
        app.Show(NoticeKind.Warning, "Lade zuerst die Sprachmodelle.");
        var pill = new Pill(app);
        pill.Refresh();
        Capture(pill, "pill-notice");
        Assert.Contains(pill.GetLogicalDescendants().OfType<Avalonia.Controls.Shapes.Path>(), x => x.Stroke?.ToString() == "#fff0ae55");
        app.History.Dispose();
        return true;
    }, default);

    [Fact]
    public void Typed_text_is_never_cut_inside_an_emoji()
    {
        var text = "Grüße 👋👋👋\r\nEnde 👋";
        var pieces = Insertion.Pieces(text, 4).ToList();
        Assert.Equal(text.ReplaceLineEndings("\n"), string.Concat(pieces));
        Assert.All(pieces, x => Assert.False(char.IsHighSurrogate(x[^1])));
    }

    [Theory]
    [InlineData(59.7, "1 Min.")]
    [InlineData(3599, "1 Std. 0 Min.")]
    [InlineData(7170, "2 Std. 0 Min.")]
    public void Durations_round_to_whole_units(double seconds, string expected) { L10n.German = true; Assert.Equal(expected, Ui.Duration(seconds)); }

    [Theory]
    [InlineData("Hallo ", "Hallo Guten\r\nTag.", "Guten\nTag.", true)]
    [InlineData("Guten Tag.", "Guten Tag.", "Guten Tag.", false)]
    [InlineData("Guten Tag.", "Guten Tag. Guten Tag.", "Guten Tag.", true)]
    [InlineData("", "Guten", "Guten Tag.", false)]
    public void Insertion_is_confirmed_only_by_new_text(string before, string after, string text, bool expected) => Assert.Equal(expected, Insertion.Confirms(before, after, text));
}
