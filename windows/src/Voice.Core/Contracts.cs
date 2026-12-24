using System.Text.Json.Serialization;

namespace AInauten.Voice;

[JsonConverter(typeof(JsonStringEnumConverter<TextStyle>))]
public enum TextStyle { Original, Cleaned, Email, Chat }

[JsonConverter(typeof(JsonStringEnumConverter<DeliveryStatus>))]
public enum DeliveryStatus { Confirmed, Uncertain, Failed, NotAttempted }

/// <summary>InputWasSubmitted: the text was sent once. That is no proof that the target accepted it.</summary>
public sealed record DeliveryOutcome(DeliveryStatus Status, string Reason = "", bool InputWasSubmitted = false)
{
    /// <summary>Text that may already be in the target must not open a second copy over it.</summary>
    public bool ShouldShowRecovery => Status != DeliveryStatus.Confirmed && !(Status == DeliveryStatus.Uncertain && InputWasSubmitted);
}

public sealed record TranscriptWord(string Text, double Start, double End)
{
    public double Midpoint => (Start + End) / 2;
}

public sealed record Transcript(string Text, IReadOnlyList<TranscriptWord> Words)
{
    public static readonly Transcript Empty = new("", []);
}

public sealed record DictationResult(Guid Id, string Text, string Original, bool UsedFallback, double Duration, bool IsComplete = true);

/// <summary>A user-facing error. Both texts are written by us, never copied from user content.</summary>
public class VoiceException(string german, string english) : Exception(english)
{
    public string Localized => L10n.T(german, Message);
}

public sealed class SpeechTooShortException() : VoiceException(
    "Der Audioabschnitt war zu kurz. Halte dein Tastenkürzel beim Sprechen etwas länger gedrückt.",
    "The recording was too short. Hold your shortcut a little longer while you speak.");

/// <summary>Recognition failed later on; the text up to that point is kept for recovery and never inserted.</summary>
public sealed class PartialDictationException(DictationResult result, Exception inner) : Exception(inner.Message, inner)
{
    public DictationResult Result { get; } = result;
}

/// <summary>All audio is 16 kHz mono float PCM. Offsets are in seconds.</summary>
public interface ISpeechEngine
{
    Task PrepareAsync(CancellationToken cancel);
    Task<Transcript> TranscribeAsync(float[] samples, IReadOnlyList<string> languages, double offset, CancellationToken cancel);
    /// <summary>Shortest section that may be cut at a natural pause.</summary>
    int MinimumNaturalSegmentSamples { get; }
    IActivityDetector CreateActivityDetector();
}

public interface IActivityDetector : IDisposable
{
    /// <summary>Feeds one frame and reports whether an utterance ended in it.</summary>
    bool Accept(float[] frame);
}

public interface ITextFormatter
{
    Task PrepareAsync(CancellationToken cancel);
    Task<string> FormatAsync(string text, TextStyle style, string context, IReadOnlyList<string> vocabulary, CancellationToken cancel);
}

public static class Audio
{
    public const int Rate = 16_000;
    public const int MaximumDictationSeconds = 20 * 60;
    public const int MaximumMeetingSeconds = 90 * 60;
    public const int MinimumSamples = 4_800;
}

public static class L10n
{
    public static bool German { get; set; } = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "de";
    public static string T(string german, string english) => German ? german : english;
    public static System.Globalization.CultureInfo Culture => System.Globalization.CultureInfo.GetCultureInfo(German ? "de-DE" : "en-GB");
    public static string Describe(Exception error) => error switch
    {
        VoiceException known => known.Localized,
        PartialDictationException partial => T("Das Diktat ist unvollständig. ", "The dictation is incomplete. ") + Describe(partial.InnerException!),
        UnauthorizedAccessException => T("Windows hat den Zugriff verweigert.", "Windows denied access."),
        HttpRequestException => T("Keine Verbindung. Prüfe dein Internet und versuche es erneut.", "No connection. Check your internet and try again."),
        IOException => T("Eine Datei konnte nicht gelesen oder geschrieben werden.", "A file could not be read or written."),
        _ => T("Das hat nicht geklappt. Versuche es erneut.", "That did not work. Please try again."),
    };
}
