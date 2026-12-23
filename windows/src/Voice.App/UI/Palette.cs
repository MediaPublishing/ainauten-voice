using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace AInauten.Voice.App.UI;

internal static class Palette
{
    public const string Background = "VoiceBackground", Sidebar = "VoiceSidebar", Text = "VoiceText", Muted = "VoiceMuted", Line = "VoiceLine",
        Surface = "VoiceSurface", Selected = "VoiceSelected", Accent = "VoiceAccent", Good = "VoiceGood", Warn = "VoiceWarn";

    public static void Install(Application app)
    {
        static ResourceDictionary Colors(params (string Key, string Color)[] colors)
        {
            var result = new ResourceDictionary();
            foreach (var (key, color) in colors) result[key] = new SolidColorBrush(Color.Parse(color));
            return result;
        }
        app.Resources.ThemeDictionaries[ThemeVariant.Light] = Colors((Background, "#FFFFFF"), (Sidebar, "#FAFAFA"), (Text, "#1F2023"), (Muted, "#6A6D74"), (Line, "#E3E4E8"),
            (Surface, "#F4F5F7"), (Selected, "#E4EBFF"), (Accent, "#1F63E0"), (Good, "#1B8743"), (Warn, "#A65A00"), ("ButtonBackground", "#E9EAEE"), ("ButtonBackgroundPointerOver", "#DDDFE5"), ("ButtonBackgroundPressed", "#D0D3DA"));
        app.Resources.ThemeDictionaries[ThemeVariant.Dark] = Colors((Background, "#1E1F22"), (Sidebar, "#18191B"), (Text, "#F0F1F3"), (Muted, "#A3A7B0"), (Line, "#36383D"),
            (Surface, "#292A2E"), (Selected, "#2A3A63"), (Accent, "#7FA8FF"), (Good, "#5CCB85"), (Warn, "#F0AE55"), ("ButtonBackground", "#3A3C42"), ("ButtonBackgroundPointerOver", "#474A51"), ("ButtonBackgroundPressed", "#2F3136"));
    }
}
