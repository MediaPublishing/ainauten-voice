using System.Diagnostics;
using AInauten.Voice.App.Platform;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AInauten.Voice.App.UI;

/// <summary>A small window above all apps that never takes the keyboard focus.</summary>
internal abstract class FloatingWindow : Window
{
    protected FloatingWindow()
    {
        SystemDecorations = SystemDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        ShowInTaskbar = false; ShowActivated = false; Topmost = true; CanResize = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Opened += (_, _) =>
        {
            // WS_EX_NOACTIVATE and WS_EX_TOOLWINDOW: clicks work, but the target app keeps the focus.
            if (OperatingSystem.IsWindows() && TryGetPlatformHandle() is { } handle) Native.SetWindowLongPtr(handle.Handle, -20, Native.GetWindowLongPtr(handle.Handle, -20) | 0x08000000 | 0x80);
            Place();
        };
        SizeChanged += (_, _) => Place();
    }
    private void Place()
    {
        // On the monitor with the app that is being used.
        var active = OperatingSystem.IsWindows() && Native.GetWindowRect(Native.GetForegroundWindow(), out var x) ? Screens.ScreenFromPoint(new((x.Left + x.Right) / 2, (x.Top + x.Bottom) / 2)) : null;
        if ((active ?? Screens.Primary) is not { } screen) return;
        var area = screen.WorkingArea;
        Position = new(area.X + (area.Width - (int)(Bounds.Width * screen.Scaling)) / 2, area.Bottom - (int)((Bounds.Height + 28) * screen.Scaling));
    }
}

/// <summary>Recording and processing display. Hidden while nothing happens.</summary>
internal sealed class Pill : FloatingWindow
{
    private static readonly IBrush White = Brushes.White, Quiet = new SolidColorBrush(Color.FromRgb(170, 174, 182)), Dark = new SolidColorBrush(Color.FromRgb(27, 29, 33));
    private readonly AppModel app;
    private readonly Bars bars = new() { Width = 62, Height = 22 };
    private readonly TextBlock time = new() { Foreground = Quiet, FontSize = 12, Width = 34, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border shell = new() { Background = Dark, CornerRadius = new(22), Padding = new(12, 6), Margin = new(12), BoxShadow = BoxShadows.Parse("0 3 12 0 #55000000") };
    private string shown = "";
    private readonly DispatcherTimer clock;

    public Pill(AppModel app)
    {
        this.app = app;
        Title = "AInauten Voice";
        // Always dark, so its icons take the light colours of the dark theme.
        RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
        Content = shell;
        app.Levels += bars.Show;
        app.Changed += Refresh;
        clock = new(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => time.Text = MeetingNotes.Timestamp((int)app.RecordingTime.TotalSeconds));
        clock.Stop();
    }

    private static Button Action(string icon, string name, Action click)
    {
        var button = Ui.IconButton(icon, name, click);
        button.Focusable = false;
        return button;
    }
    private static TextBlock Label(string text) => new() { Text = text, Foreground = White, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 420, TextWrapping = TextWrapping.Wrap };

    public void Refresh()
    {
        var (state, content) = (app.IsRecording, app.Notice, app.ProcessingCount) switch
        {
            (true, _, _) => ("recording" + app.IsHandsFree, () => (Control)Ui.Row(8, bars, time,
                app.IsHandsFree ? Action(Icons.Square, L10n.T("Aufnahme beenden", "Stop recording"), () => _ = app.StopAsync()) : null,
                Action(Icons.X, L10n.T("Aufnahme verwerfen", "Discard recording"), app.Cancel))),
            (_, { } notice, _) => ("notice" + notice.Text, () => (Control)Ui.Row(10, Ui.Icon(notice.Kind switch { NoticeKind.Success => Icons.Check, NoticeKind.Warning => Icons.TriangleAlert, _ => Icons.Info }, 14, notice.Kind switch { NoticeKind.Success => Palette.Good, NoticeKind.Warning => Palette.Warn, _ => Palette.Text }), Label(notice.Text)).With(x => x.Margin = new(4, 5))),
            (_, _, > 0) => ("processing" + app.ProcessingCount, () => (Control)Ui.Row(8, new ProgressBar { IsIndeterminate = true, Width = 48, MinWidth = 48, Height = 4, Foreground = White, VerticalAlignment = VerticalAlignment.Center },
                Label(app.ProcessingCount > 1 ? L10n.T($"{app.ProcessingCount} Diktate werden verarbeitet", $"Processing {app.ProcessingCount} dictations") : L10n.T("Wird verarbeitet", "Processing")),
                Action(Icons.Mic, L10n.T("Erkannten Text sofort verwenden", "Use the recognised text now"), app.UseOriginal), Action(Icons.X, L10n.T("Abbrechen", "Cancel"), app.Cancel))),
            _ => ("", (Func<Control>?)null),
        };
        if (state == shown) return;
        shown = state;
        clock.IsEnabled = app.IsRecording;
        if (content is null) { Hide(); return; }
        shell.Child = null;
        (bars.Parent as Panel)?.Children.Remove(bars);
        (time.Parent as Panel)?.Children.Remove(time);
        if (app.IsRecording) { bars.Clear(); time.Text = "00:00"; }
        shell.Child = content();
        if (!IsVisible) Show();
    }

    /// <summary>Nine bars that follow the frequencies of the voice.</summary>
    private sealed class Bars : Control
    {
        private readonly double[] levels = new double[SpectrumMeter.Bands];
        public Bars() => AutomationProperties.SetName(this, L10n.T("Aufnahme läuft", "Recording"));
        public void Clear() { Array.Clear(levels); InvalidateVisual(); }
        public void Show(float[] values)
        {
            for (var i = 0; i < levels.Length; i++) levels[i] = values[i] > levels[i] ? values[i] : levels[i] * 0.7 + values[i] * 0.3;
            InvalidateVisual();
        }
        public override void Render(DrawingContext context)
        {
            var step = Bounds.Width / levels.Length;
            for (var i = 0; i < levels.Length; i++)
            {
                var height = 3 + levels[i] * (Bounds.Height - 3);
                context.DrawRectangle(White, null, new RoundedRect(new Rect(i * step + step / 2 - 1.5, (Bounds.Height - height) / 2, 3, height), 1.5));
            }
        }
    }
}

/// <summary>Appears when a text could not be inserted. The window closes by itself.
/// The text is copied at once only when the person lets the app use the clipboard; otherwise a click copies it.</summary>
internal sealed class RecoveryWindow : FloatingWindow
{
    private double seconds = 5;
    private readonly AppModel app;
    private readonly StackPanel body = new() { Spacing = 12 };
    private readonly ProgressBar countdown = new() { Minimum = 0, Maximum = 1, Height = 3, MinHeight = 3 };
    private readonly DispatcherTimer timer;
    private TimeSpan remaining;
    private long last;
    private bool hovered;

    public RecoveryWindow(AppModel app)
    {
        this.app = app;
        Title = L10n.T("Text nicht eingefügt", "Text not inserted");
        Content = new Border { Width = 420, Margin = new(12), Padding = new(18), CornerRadius = new(12), Child = body, BorderThickness = new(1), BoxShadow = BoxShadows.Parse("0 4 18 0 #44000000") }
            .Brush(Border.BackgroundProperty, Palette.Background).Brush(Border.BorderBrushProperty, Palette.Line);
        PointerEntered += (_, _) => hovered = true;
        PointerExited += (_, _) => hovered = false;
        timer = new(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) => Tick());
        timer.Stop();
        app.RecoveryNeeded += Present;
    }

    private void Tick()
    {
        var now = Stopwatch.GetTimestamp();
        if (!hovered) remaining -= Stopwatch.GetElapsedTime(last, now);
        last = now;
        countdown.Value = remaining.TotalSeconds / seconds;
        if (remaining <= TimeSpan.Zero) Dismiss();
    }
    private void Dismiss() { timer.Stop(); hovered = false; Hide(); }

    public void Present(RecentResult item)
    {
        if (app.Settings.ClipboardInsertion && item.Result.IsComplete && OperatingSystem.IsWindows())
        {
            // Temporary: nobody asked for this copy, so it stays out of the clipboard history and the cloud clipboard.
            var previous = WindowsClipboard.Save();
            var sequence = WindowsClipboard.SetText(item.Result.Text, true);
            Build(item, sequence is not null, previous is { } backup && sequence is { } own ? () => { WindowsClipboard.Restore(backup, own); Dismiss(); } : null);
            seconds = 5;
        }
        else { Build(item, null, null); seconds = 10; }
        remaining = TimeSpan.FromSeconds(seconds);
        last = Stopwatch.GetTimestamp();
        timer.Start();
        if (!IsVisible) Show();
    }

    /// <param name="copied">Null when nobody tried yet.</param>
    internal void Build(RecentResult item, bool? copied, Action? undo)
    {
        body.Children.Clear();
        body.Children.Add(Ui.Split(Ui.Text(item.Result.IsComplete ? L10n.T("Text nicht eingefügt", "Text not inserted") : L10n.T("Diktat unvollständig", "Dictation incomplete"), 15, weight: FontWeight.SemiBold), Ui.IconButton(Icons.X, L10n.T("Schließen", "Close"), Dismiss, Palette.Muted)));
        body.Children.Add(Ui.Muted(item.Outcome.Reason));
        body.Children.Add(Ui.Card(Ui.Text(item.Result.Text, lines: 6), 12));
        var state = copied switch
        {
            true => Ui.Row(8, Ui.Icon(Icons.Check, 13, Palette.Good), Ui.Text(L10n.T("Kopiert. Füge ihn mit Strg + V ein.", "Copied. Paste it with Ctrl + V."), 12)),
            false => Ui.Row(8, Ui.Icon(Icons.TriangleAlert, 13, Palette.Warn), Ui.Text(L10n.T("Kopieren hat nicht geklappt.", "Copying did not work."), 12)),
            null => Ui.Row(8),
        };
        body.Children.Add(Ui.Split(state, undo is not null ? Ui.Link(L10n.T("Rückgängig", "Undo"), undo)
            : copied == true ? Ui.Row(0) : Ui.Button(L10n.T("Kopieren", "Copy"), () => Build(item, WindowsClipboard.SetText(item.Result.Text, false) is not null, null))));
        if (app.Recent.Count > 1)
            body.Children.Add(Ui.Link(L10n.T("Letzte Diktate", "Recent dictations"), () =>
            {
                body.Children.RemoveAt(body.Children.Count - 2);
                foreach (var other in app.Recent.Skip(1)) body.Children.Insert(body.Children.Count - 1, Ui.Split(Ui.Text(other.Result.Text, 12, lines: 1), Ui.IconButton(Icons.Copy, L10n.T("Kopieren", "Copy"), () => app.Copy(other.Result.Text), Palette.Muted)));
            }));
        body.Children.Add(countdown);
    }
}
