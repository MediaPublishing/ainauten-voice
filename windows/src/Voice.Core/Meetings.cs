using System.Text;
using System.Text.RegularExpressions;

namespace AInauten.Voice;

public enum MeetingSource { Microphone, App, File }
public sealed record MeetingSegment(int Start, MeetingSource Source, string Text);

/// <summary>Literal excerpts of a transcript, chosen by fixed phrases. No model invents a summary.</summary>
public sealed partial class MeetingNotes
{
    private enum Kind { None, Task, Decision }
    private static readonly HashSet<string> Uncertain = ["nicht", "nie", "kein", "keine", "keinen", "keiner", "vielleicht", "falls", "wenn", "würde", "könnte", "nichts",
        "no", "not", "never", "nothing", "maybe", "if", "unless", "might", "would", "could"];
    private static readonly string[] DecisionStarts = ["wir haben beschlossen ", "wir haben entschieden ", "wir einigen uns auf ", "wir beschließen ", "we decided ", "we have decided ", "we agreed to ", "we agreed on "];
    private static readonly string[] TaskStarts = ["ich übernehme ", "ich kümmere mich um ", "ich schicke ", "ich sende ", "ich erstelle ", "i will send ", "i will prepare ", "i will take care of ", "i ll send ", "i ll prepare "];

    public IReadOnlyList<MeetingSegment> Segments { get; }
    public IReadOnlyList<MeetingSegment> Highlights { get; }
    public IReadOnlyList<MeetingSegment> Tasks { get; }
    public IReadOnlyList<MeetingSegment> Decisions { get; }

    public MeetingNotes(IEnumerable<MeetingSegment> segments)
    {
        Segments = [.. segments.OrderBy(x => x.Start)];
        var candidates = new List<(MeetingSegment Quote, Kind Kind, int Score)>();
        List<MeetingSegment> tasks = [], decisions = [];
        var seen = new HashSet<string>();
        foreach (var segment in Segments)
            foreach (var range in Sentences.Split(segment.Text))
            {
                var excerpt = segment.Text[range].Trim();
                if (excerpt.Length == 0 || !seen.Add(excerpt.ToLowerInvariant())) continue;
                var words = WordPattern().Matches(excerpt.ToLowerInvariant().Replace('’', '\'').Replace("n't", " not")).Select(x => x.Value).ToList();
                var kind = Classify(excerpt, words);
                var quote = segment with { Text = excerpt };
                if (kind == Kind.Task) tasks.Add(quote);
                if (kind == Kind.Decision) decisions.Add(quote);
                if ((kind != Kind.None || words.Count >= 5) && excerpt.Length <= 320) candidates.Add((quote, kind, (kind == Kind.None ? 0 : 20) + Math.Min(words.Count, 15)));
            }
        Tasks = tasks;
        Decisions = decisions;
        // One quote per part of the conversation, so a long introduction cannot crowd out the end.
        var parts = Math.Min(5, candidates.Count);
        Highlights = [.. Enumerable.Range(0, parts)
            .Select(x => candidates[(x * candidates.Count / parts)..((x + 1) * candidates.Count / parts)].MaxBy(y => y.Score))
            .Where(x => x.Kind == Kind.None).Select(x => x.Quote)];
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();

    private static Kind Classify(string sentence, List<string> words)
    {
        if (sentence.Contains('?') || words.Count < 3 || words.Any(Uncertain.Contains)) return Kind.None;
        var label = sentence.Contains(':') ? sentence[..sentence.IndexOf(':')].Trim().ToLowerInvariant() : "";
        if (label is "beschluss" or "entscheidung" or "decision") return Kind.Decision;
        if (label is "aufgabe" or "nächster schritt" or "to-do" or "todo" or "action item" or "next step") return Kind.Task;
        var key = string.Join(' ', words);
        return DecisionStarts.Any(x => key.StartsWith(x, StringComparison.Ordinal)) ? Kind.Decision
            : TaskStarts.Any(x => key.StartsWith(x, StringComparison.Ordinal)) ? Kind.Task : Kind.None;
    }

    public IReadOnlyList<MeetingSegment> Matching(string query)
    {
        var term = Words.SearchKey(query.Trim());
        return term.Length == 0 ? Segments : [.. Segments.Where(x => Words.SearchKey(x.Text).Contains(term, StringComparison.Ordinal))];
    }

    public static string Timestamp(int seconds) => seconds < 3600 ? $"{seconds / 60:00}:{seconds % 60:00}" : $"{seconds / 3600}:{seconds / 60 % 60:00}:{seconds % 60:00}";
    public static string SourceName(MeetingSource source) => source switch
    {
        MeetingSource.Microphone => L10n.T("Mikrofon", "Microphone"),
        MeetingSource.App => L10n.T("App-Ton", "App audio"),
        _ => L10n.T("Datei", "File"),
    };

    public string Markdown(string title)
    {
        var output = new StringBuilder("# ").Append(Plain(title) is { Length: > 0 } heading ? heading : "Meeting").Append('\n');
        void Section(string label, IReadOnlyList<MeetingSegment> entries)
        {
            if (entries.Count == 0) return;
            output.Append("\n## ").Append(label).Append("\n\n");
            foreach (var x in entries) output.Append($"- {Timestamp(x.Start)} · **{SourceName(x.Source)}** · {Plain(x.Text)}\n");
        }
        Section(L10n.T("Überblick", "Highlights"), Highlights);
        Section(L10n.T("Mögliche Beschlüsse", "Possible decisions"), Decisions);
        Section(L10n.T("Mögliche Aufgaben", "Possible tasks"), Tasks);
        Section(L10n.T("Transkript", "Transcript"), Segments);
        return output.ToString();
    }

    /// <summary>Speech must not create headings, links, remote images or HTML.</summary>
    private static string Plain(string text) => Regex.Replace(Regex.Replace(text.Trim(), @"\s+", " ")
        .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;"), @"[\\\[\]*_`~|]", @"\$0");
}

public static class MeetingTranscription
{
    /// <summary>Turns recognised words into readable segments that start at real speech times.</summary>
    public static async Task<List<MeetingSegment>> RunAsync(float[] samples, MeetingSource source, ISpeechEngine speech, IReadOnlyList<string> languages, Action<double> progress, CancellationToken cancel)
    {
        if (samples.Length > Audio.MaximumMeetingSeconds * Audio.Rate)
            throw new VoiceException("Die Aufnahme ist länger als 90 Minuten.", "The recording is longer than 90 minutes.");
        return Segments(await LongTranscription.RunAsync(samples, speech, languages, progress, cancel), source);
    }

    internal static List<MeetingSegment> Segments(IReadOnlyList<TranscriptWord> words, MeetingSource source)
    {
        var result = new List<MeetingSegment>();
        var current = new List<TranscriptWord>();
        void Flush()
        {
            if (current.Count > 0) result.Add(new((int)current[0].Start, source, string.Join(' ', current.Select(x => x.Text))));
            current.Clear();
        }
        foreach (var word in words)
        {
            if (current.Count > 0)
            {
                var sentence = current[^1].Text[^1] is '.' or '!' or '?';
                var length = word.Start - current[0].Start;
                if (word.Start - current[^1].End >= 2 || sentence && length >= 12 || length >= 45) Flush();
            }
            current.Add(word);
        }
        Flush();
        return result;
    }
}
