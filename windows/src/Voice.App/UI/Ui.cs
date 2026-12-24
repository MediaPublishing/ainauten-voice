using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AInauten.Voice.App.UI;

/// <summary>Small building blocks shared by all pages.</summary>
internal static class Ui
{
    public static T With<T>(this T control, Action<T> setup) { setup(control); return control; }
    public static T Brush<T>(this T control, AvaloniaProperty property, string key) where T : AvaloniaObject
    {
        control[!property] = new DynamicResourceExtension(key);
        return control;
    }

    public static TextBlock Text(string text, double size = 13, string color = Palette.Text, FontWeight weight = FontWeight.Normal, int lines = 0) =>
        new TextBlock { Text = text, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap, MaxLines = lines, TextTrimming = lines > 0 ? TextTrimming.CharacterEllipsis : TextTrimming.None, LineHeight = Math.Round(size * 1.4) }
            .Brush(TextBlock.ForegroundProperty, color);
    public static TextBlock Muted(string text, double size = 12) => Text(text, size, Palette.Muted);
    public static TextBlock Heading(string text) => Text(text, 17, weight: FontWeight.SemiBold);
    public static TextBlock Caption(string text) => Text(text.ToUpper(L10n.Culture), 11, Palette.Muted, FontWeight.SemiBold);

    public static Avalonia.Controls.Shapes.Path Icon(string data, double size = 16, string color = Palette.Text, bool filled = false)
    {
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse(data), Width = size, Height = size, Stretch = Stretch.Uniform, StrokeThickness = 1.5,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center,
        }.Brush(Shape.StrokeProperty, color);
        return filled ? path.Brush(Shape.FillProperty, color) : path;
    }

    public static StackPanel Column(double spacing, params IEnumerable<Control?> children) => Fill(new() { Spacing = spacing }, children);
    public static StackPanel Row(double spacing, params IEnumerable<Control?> children) => Fill(new() { Spacing = spacing, Orientation = Orientation.Horizontal }, children);
    /// <summary>Takes a control out of its old panel first, so pages can keep a control with its state when they rebuild.</summary>
    private static StackPanel Fill(StackPanel panel, IEnumerable<Control?> children)
    {
        foreach (var child in children)
        {
            if (child is null) continue;
            (child.Parent as Panel)?.Children.Remove(child);
            panel.Children.Add(child);
        }
        return panel;
    }
    public static WrapPanel Wrap(params IEnumerable<Control?> children)
    {
        var panel = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        foreach (var child in children) if (child is not null) panel.Children.Add(child);
        return panel;
    }
    /// <summary>First control fills the width, the second keeps its size at the right.</summary>
    public static Grid Split(Control left, Control right, double gap = 16)
    {
        var grid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = gap };
        left.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(right, 1);
        grid.Children.Add(left); grid.Children.Add(right);
        return grid;
    }
    public static Border Line() => new Border { Height = 1 }.Brush(Border.BackgroundProperty, Palette.Line);
    public static Border Card(Control child, double padding = 16) => new Border { Child = child, Padding = new(padding), CornerRadius = new(8) }.Brush(Border.BackgroundProperty, Palette.Surface);

    public static Button Button(string label, Action click, string? icon = null, bool primary = false, bool enabled = true)
    {
        var button = new Button { IsEnabled = enabled, Padding = new(14, 7), CornerRadius = new(6) };
        var text = new TextBlock { Text = label, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        if (primary) button.Classes.Add("accent");
        if (icon is null) button.Content = text;
        else
        {
            var path = Icon(icon, 14);
            // The theme colours the content, not the button itself.
            path[!Shape.StrokeProperty] = path[!Avalonia.Controls.Documents.TextElement.ForegroundProperty];
            button.Content = Row(8, path, text);
        }
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }
    public static Button Link(string label, Action click)
    {
        var button = new Button { Content = Text(label, 13, Palette.Accent), Background = Brushes.Transparent, BorderThickness = new(0), Padding = new(0, 2) };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }
    public static Button IconButton(string icon, string name, Action click, string color = Palette.Text, bool filled = false)
    {
        var button = new Button { Content = Icon(icon, 15, color, filled), Background = Brushes.Transparent, BorderThickness = new(0), Padding = new(6), CornerRadius = new(6) };
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>One setting: title and explanation at the left, the control at the right.</summary>
    public static Control Setting(string title, string? detail, Control control)
    {
        AutomationProperties.SetName(control, title);
        return Split(Column(2, Text(title, 13, weight: FontWeight.Medium), detail is null ? null : Muted(detail)), control, 24);
    }
    public static ToggleSwitch Switch(bool value, Action<bool> changed, bool enabled = true)
    {
        var control = new ToggleSwitch { IsChecked = value, IsEnabled = enabled, OnContent = "", OffContent = "", MinWidth = 0 };
        control.IsCheckedChanged += (_, _) => changed(control.IsChecked == true);
        return control;
    }
    public static ComboBox Choice<T>(IReadOnlyList<(T Value, string Label)> options, T selected, Action<T> changed, double width = 220)
    {
        var index = Enumerable.Range(0, options.Count).FirstOrDefault(i => EqualityComparer<T>.Default.Equals(options[i].Value, selected), 0);
        var box = new ComboBox { ItemsSource = options.Select(x => x.Label).ToList(), SelectedIndex = index, Width = width };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) changed(options[box.SelectedIndex].Value); };
        return box;
    }
    public static TextBox Input(string text, string placeholder, Action<string> changed, string? icon = null)
    {
        var box = new TextBox { Text = text, Watermark = placeholder, MinHeight = 34, VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(box, placeholder);
        if (icon is not null) box.InnerLeftContent = Icon(icon, 14, Palette.Muted).With(x => x.Margin = new(10, 0, 0, 0));
        box.TextChanged += (_, _) => changed(box.Text ?? "");
        return box;
    }

    /// <summary>Waits until typing pauses.</summary>
    public static Action<string> Delayed(Action<string> action)
    {
        IDisposable? timer = null;
        return x => { timer?.Dispose(); timer = DispatcherTimer.RunOnce(() => action(x), TimeSpan.FromMilliseconds(250)); };
    }

    public static ProgressBar Progress(double value) => new() { Minimum = 0, Maximum = 1, Value = value, Height = 6, MinWidth = 100, CornerRadius = new(3) };

    public static async Task<IReadOnlyList<string>> OpenFiles(Control owner, string title, bool many, params string[] extensions)
    {
        var files = await TopLevel.GetTopLevel(owner)!.StorageProvider.OpenFilePickerAsync(new()
        {
            Title = title, AllowMultiple = many, FileTypeFilter = [new(title) { Patterns = [.. extensions.Select(x => "*" + x)] }],
        });
        return [.. files.Select(x => x.TryGetLocalPath()).OfType<string>()];
    }
    public static async Task<string?> SaveFile(Control owner, string name)
    {
        var extension = System.IO.Path.GetExtension(name);
        var file = await TopLevel.GetTopLevel(owner)!.StorageProvider.SaveFilePickerAsync(new() { SuggestedFileName = name, DefaultExtension = extension.TrimStart('.'), FileTypeChoices = [new(extension.TrimStart('.').ToUpperInvariant()) { Patterns = ["*" + extension] }] });
        return file?.TryGetLocalPath();
    }

    /// <summary>A question with one confirming action. Closing the window means no.</summary>
    public static async Task<bool> Confirm(Control owner, string title, string text, string action)
    {
        var window = new Window { Title = title, Width = 440, SizeToContent = SizeToContent.Height, CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        window.Brush(Window.BackgroundProperty, Palette.Background);
        window.Content = Column(16, Heading(title), Text(text),
            Row(8, Button(action, () => window.Close(true), primary: true), Button(L10n.T("Abbrechen", "Cancel"), () => window.Close(false)).With(x => x.IsCancel = true)).With(x => x.HorizontalAlignment = HorizontalAlignment.Right))
            .With(x => x.Margin = new(24));
        return await window.ShowDialog<bool>((Window)TopLevel.GetTopLevel(owner)!);
    }

    public static string StyleName(TextStyle style) => style switch
    {
        TextStyle.Original => "Original",
        TextStyle.Cleaned => L10n.T("Optimiert", "Polished"),
        TextStyle.Email => L10n.T("E-Mail", "Email"),
        _ => "Chat",
    };
    public static readonly TextStyle[] Styles = [TextStyle.Cleaned, TextStyle.Email, TextStyle.Chat, TextStyle.Original];
    public static string Duration(double seconds)
    {
        // Rounded first, so that 59.7 minutes become one hour and not 60 minutes.
        var (whole, minutes) = ((int)Math.Round(seconds), (int)Math.Round(seconds / 60));
        return whole < 60 ? L10n.T($"{whole} Sek.", $"{whole} sec") : minutes < 60 ? L10n.T($"{minutes} Min.", $"{minutes} min")
            : L10n.T($"{minutes / 60} Std. {minutes % 60} Min.", $"{minutes / 60} h {minutes % 60} min");
    }
    public static string Bytes(long bytes) => bytes >= 1e9 ? (bytes / 1e9).ToString("0.0", L10n.Culture) + " GB" : (bytes / 1e6).ToString("0", L10n.Culture) + " MB";
    public static string Count(int value) => value.ToString("N0", L10n.Culture);
}
