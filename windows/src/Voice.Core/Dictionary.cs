using System.Text;
using System.Text.RegularExpressions;

namespace AInauten.Voice;

/// <summary>Applies replacements and distinctive spellings. Ordinary vocabulary is a hint only,
/// so "Klein" in the dictionary never capitalises the adjective "klein".</summary>
public sealed partial class DictionaryMatcher
{
    [GeneratedRegex(@"(?:https?://|www\.)\S+|[\w.+-]+@[\w.-]+\.\p{L}{2,}|\b[a-z0-9-]+(?:\.[a-z0-9-]+)*\.(?:com|de|ch|at|net|org|io|ai|app|dev|eu|info)\b(?:/\S*)?|[^\s<>""()]+\.(?:md|json|txt|csv|pdf|html|js|ts|py|cs|exe|dll|docx|xlsx|pptx|sqlite|toml)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Literals();

    private sealed record Rule(DictionaryEntry Entry, Regex Expression, bool ForcesSpelling);
    private readonly List<Rule> rules = [];
    public int LongestPhrase { get; }
    public bool IsEmpty => rules.Count == 0;

    public DictionaryMatcher(IEnumerable<DictionaryEntry> entries)
    {
        foreach (var entry in entries.Where(x => x.Phrase.Length > 0).OrderByDescending(x => x.Phrase.Length).ThenBy(x => x.Id, StringComparer.Ordinal))
        {
            // Without a replacement, an acronym must not turn "mit", "it" or "us" into MIT, IT or US.
            var acronym = entry.Replacement is null && entry.Phrase == entry.Phrase.ToUpperInvariant() && entry.Phrase != entry.Phrase.ToLowerInvariant();
            var options = RegexOptions.CultureInvariant | (acronym ? RegexOptions.None : RegexOptions.IgnoreCase);
            var expression = new Regex(@"(?<![\p{L}\p{N}\p{M}_])" + Regex.Escape(entry.Phrase) + @"(?![\p{L}\p{N}\p{M}_])", options);
            var distinctive = Regex.IsMatch(entry.Phrase, @"\p{L}+") && Regex.Matches(entry.Phrase, @"\p{L}+")
                .Any(word => word.Value.Any(char.IsLower) && word.Value.Skip(1).Any(char.IsUpper));
            rules.Add(new(entry, expression, entry.Replacement is not null || distinctive));
            LongestPhrase = Math.Max(LongestPhrase, entry.Phrase.Length);
        }
    }

    public string Replace(string text)
    {
        if (IsEmpty) return text;
        var literals = Literals().Matches(text).ToList();
        var matches = new List<(int Start, int Length, string Text)>();
        foreach (var rule in rules.Where(x => x.ForcesSpelling))
            foreach (Match match in rule.Expression.Matches(text))
                if (Allowed(match, rule.Entry, literals) && !matches.Any(x => x.Start < match.Index + match.Length && match.Index < x.Start + x.Length))
                    matches.Add((match.Index, match.Length, rule.Entry.Replacement ?? rule.Entry.Phrase));
        var output = new StringBuilder(text);
        foreach (var match in matches.OrderByDescending(x => x.Start)) output.Remove(match.Start, match.Length).Insert(match.Start, match.Text);
        return output.ToString();
    }

    public IReadOnlyList<string> Vocabulary(string text, int limit = 32)
    {
        var literals = Literals().Matches(text).ToList();
        var result = new List<string>();
        foreach (var rule in rules)
        {
            if (result.Count >= limit) break;
            if (rule.Expression.Matches(text).FirstOrDefault(x => Allowed(x, rule.Entry, literals)) is { } match)
                // The text already contains the replacement, so the hint must name that spelling and not the spoken form.
                result.Add(rule.Entry.Replacement is { Length: <= 80 } written ? written : rule.ForcesSpelling && rule.Entry.Replacement is null ? rule.Entry.Phrase : match.Value);
        }
        return result;
    }

    /// <summary>A rule may replace a complete address or file name, never a part of one.</summary>
    private static bool Allowed(Match match, DictionaryEntry entry, List<Match> literals) => literals.All(literal =>
        match.Index >= literal.Index + literal.Length || literal.Index >= match.Index + match.Length
        || entry.Replacement is not null && match.Index <= literal.Index && match.Index + match.Length >= literal.Index + literal.Length);
}

/// <summary>Holds back enough text that a phrase split between two sections is still found.</summary>
public sealed partial class StreamingDictionary(DictionaryMatcher matcher)
{
    private string pending = "";
    public string Process(string section)
    {
        pending += section;
        if (matcher.IsEmpty) return Flush();
        var cut = Math.Max(0, pending.Length - matcher.LongestPhrase - 1);
        // Cut only at whitespace, and never inside a phrase that already matches.
        while (cut > 0 && !char.IsWhiteSpace(pending[cut - 1])) cut--;
        if (cut == 0) return "";
        var ready = pending[..cut];
        // A phrase that starts before the cut and continues behind it moves the cut to its start.
        if (matcher.Replace(ready) + matcher.Replace(pending[cut..]) != matcher.Replace(pending)) return "";
        pending = pending[cut..];
        return matcher.Replace(ready);
    }
    public string Flush() { var rest = matcher.Replace(pending); pending = ""; return rest; }
}

public static class DictionaryCsv
{
    public static (List<DictionaryEntry> Entries, int Skipped) Parse(string text)
    {
        text = text.TrimStart('\uFEFF');
        var firstLine = text.Split('\n')[0];
        var delimiter = firstLine.Count(x => x == ';') > firstLine.Count(x => x == ',') ? ';' : ',';
        var rows = Rows(text, delimiter);
        if (rows.Count == 0) throw Error("Die CSV-Datei ist leer.", "The CSV file is empty.");
        var header = rows[0].Select(x => x.Trim().ToLowerInvariant()).ToList();
        var phrase = header.FindIndex(x => x is "word" or "phrase" or "wort" or "ausdruck" or "original" or "source");
        var replacement = header.FindIndex(x => x is "replacement" or "replace_with" or "replacewith" or "ersetzung" or "ersetzen durch" or "target");
        if (phrase < 0) throw Error("Die CSV-Datei braucht eine Kopfzeile mit „word“, „phrase“ oder „Wort“.", "The CSV file needs a header with “word” or “phrase”.");
        var entries = new List<DictionaryEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = 0;
        foreach (var row in rows.Skip(1))
        {
            if (row.Count != header.Count) throw Error("Eine Zeile hat eine abweichende Spaltenzahl. Es wurde nichts importiert.", "A row has a different number of columns. Nothing was imported.");
            var word = row[phrase].Trim();
            var target = replacement < 0 ? null : row[replacement].Trim() is { Length: > 0 } value ? value : null;
            if (word.Length is 0 or > 255 || (target?.Length ?? 0) > DictionaryEntry.MaximumReplacementLength || !seen.Add(word.Normalize())) { skipped++; continue; }
            entries.Add(new() { Phrase = word, Replacement = target, ManuallyModified = true });
        }
        return (entries, skipped);
    }

    private static List<List<string>> Rows(string text, char delimiter)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false, closed = false;
        void Commit()
        {
            row.Add(field.ToString()); field.Clear(); closed = false;
            if (row.Any(x => !string.IsNullOrWhiteSpace(x))) rows.Add(row);
            row = [];
            if (rows.Count > 100_001) throw Error("Die CSV-Datei hat zu viele Einträge.", "The CSV file has too many entries.");
        }
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else { quoted = false; closed = true; }
            }
            else if (c == delimiter) { row.Add(field.ToString()); field.Clear(); closed = false; }
            else if (c is '\n' or '\r') { Commit(); if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++; }
            else if (c == '"' && field.Length == 0 && !closed) quoted = true;
            else if (closed || c == '"') throw Error("Die CSV-Datei enthält ungültige Anführungszeichen.", "The CSV file contains invalid quotation marks.");
            else field.Append(c);
        }
        if (quoted) throw Error("Ein Textfeld in der CSV-Datei ist nicht geschlossen.", "A text field in the CSV file is not closed.");
        if (field.Length > 0 || row.Count > 0 || closed) Commit();
        return rows;
    }
    private static VoiceException Error(string german, string english) => new(german, english);
}
