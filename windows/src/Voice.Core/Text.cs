using System.Text;
using System.Text.RegularExpressions;

namespace AInauten.Voice;

public static partial class Words
{
    [GeneratedRegex(@"[\p{L}\p{N}]+(?:['’\-][\p{L}\p{N}]+)*")]
    private static partial Regex Expression();
    public static int Count(string text) => Expression().Count(text);

    /// <summary>Lower-case word sequence for comparisons. Apostrophes stay part of the word.</summary>
    public static List<string> Sequence(string text)
    {
        var result = new List<string>();
        var word = new StringBuilder();
        foreach (var c in text.Normalize().ToLowerInvariant().Replace('’', '\''))
        {
            if (char.IsLetterOrDigit(c) || c == '\'') word.Append(c);
            else if (word.Length > 0) { result.Add(word.ToString()); word.Clear(); }
        }
        if (word.Length > 0) result.Add(word.ToString());
        return result;
    }

    /// <summary>Case- and accent-insensitive key for the history search.</summary>
    public static string SearchKey(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant().Replace("ß", "ss").Normalize(NormalizationForm.FormD))
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark) result.Append(c);
        return result.ToString().Normalize();
    }
}

public static class Sentences
{
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "z", "b", "d", "h", "u", "a", "o", "ä", "s", "v", "i", "dr", "prof", "nr", "bzw", "ca", "etc", "evtl", "ggf", "inkl", "max", "min", "mio", "mrd",
        "str", "tel", "usw", "vgl", "zb", "abs", "art", "st", "mr", "mrs", "ms", "vs", "e", "g", "no", "jr", "sr", "inc", "ltd", "approx",
    };

    /// <summary>Consecutive ranges that together cover the text completely.</summary>
    public static List<Range> Split(string text)
    {
        var result = new List<Range>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var newline = text[i] == '\n' && i + 1 < text.Length && text[i + 1] == '\n';
            if (!newline && !".!?…".Contains(text[i])) continue;
            var end = i + 1;
            while (end < text.Length && ".!?…\"“”’»)]\n".Contains(text[end])) end++;
            if (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end - 1] != '\n') { i = end - 1; continue; }
            if (text[i] == '.' && end == i + 1 && IsAbbreviation(text, i, end)) continue;
            while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
            if (!string.IsNullOrWhiteSpace(text[start..end])) result.Add(start..end);
            start = end;
            i = end - 1;
        }
        if (start < text.Length) result.Add(start..text.Length);
        return result;
    }

    internal static bool EndsWithAbbreviation(string token)
    {
        var word = token.TrimEnd('.').TrimStart('(', '"', '„', '“');
        return token.EndsWith('.') && (word.Length <= 1 || word.Contains('.') || word.All(char.IsDigit) || Abbreviations.Contains(word));
    }

    private static bool IsAbbreviation(string text, int dot, int end)
    {
        var begin = dot;
        while (begin > 0 && char.IsLetterOrDigit(text[begin - 1])) begin--;
        var word = text[begin..dot];
        var next = end;
        while (next < text.Length && char.IsWhiteSpace(text[next])) next++;
        if (next >= text.Length) return false;
        if (char.IsLower(text[next])) return true;
        if (Abbreviations.Contains(word)) return true;
        // "3. Oktober": an ordinal, unless the number ends a longer statement such as a year.
        return word.Length is 1 or 2 && word.All(char.IsDigit) && char.IsLetter(text[next]);
    }

    public static string LastTwo(string text)
    {
        var ranges = Split(text);
        var tail = ranges.Count == 0 ? "" : text[ranges[Math.Max(0, ranges.Count - 2)].Start..].Trim();
        return tail.Length > 1200 ? tail[^1200..] : tail;
    }
}

/// <summary>Whitespace only. No words are added and no model runs here.</summary>
public static class ParagraphLayout
{
    public static string Join(IEnumerable<string> sections)
    {
        var result = new StringBuilder();
        var breakBefore = false;
        foreach (var section in sections)
        {
            var text = section.Trim();
            if (text.Length == 0) continue;
            if (result.Length > 0) result.Append(breakBefore || section.StartsWith('\n') ? "\n\n" : " ");
            result.Append(text);
            breakBefore = section.EndsWith('\n');
        }
        return result.ToString();
    }

    public static string Apply(string text, TextStyle style)
    {
        if (style == TextStyle.Original) return text;
        if (text.Contains("\n\n")) return string.Join("\n\n", text.Split("\n\n").Select(x => Apply(x, style)));
        if (text.Contains('\n') || text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length < 70) return text;
        var ranges = Sentences.Split(text);
        if (ranges.Count < 4) return text;
        var threshold = style == TextStyle.Chat ? 35 : 55;
        var result = new StringBuilder();
        int words = 0, sentences = 0;
        for (var i = 0; i < ranges.Count; i++)
        {
            var sentence = text[ranges[i]].Trim();
            if (result.Length > 0 && result[^1] != '\n') result.Append(' ');
            result.Append(sentence);
            words += sentence.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (++sentences >= 3 && words >= threshold && i < ranges.Count - 2) { result.Append("\n\n"); words = sentences = 0; }
        }
        return result.ToString();
    }
}

/// <summary>A deliberately cautious guess from very common words. Short or mixed text yields null.</summary>
public static class LanguageGuess
{
    private static readonly Dictionary<string, HashSet<string>> Common = new()
    {
        ["de"] = Set("der die das und ist nicht ich wir sie es ein eine einen mit auf für von zu den dem im in auch noch aber wie wenn dass wird sind haben hat war bei oder nur so an als aus"),
        ["en"] = Set("the and is not i we you it a an of to in that this with for on are be have has was at or but if as can will would from they he she our your"),
        ["fr"] = Set("le la les et est pas je nous vous il elle un une des du de que qui dans pour sur avec ce cette sont mais ou au aux par plus"),
        ["es"] = Set("el la los las y es no yo nosotros un una de del que en para por con se su lo como más pero este esta son al muy"),
        ["it"] = Set("il lo la gli le e è non io noi un una di del della che in per con si su come più ma questo questa sono al anche"),
        ["nl"] = Set("de het een en is niet ik we wij je van op te dat die in voor met zijn aan er maar ook als om bij naar"),
        ["pt"] = Set("o a os as e é não eu nós um uma de do da que em para por com se no na como mais mas este esta são ao"),
        ["pl"] = Set("i w nie na się z do to że jest jak ale o po co tak za od przez dla czy są tego ten"),
        ["sv"] = Set("och är inte jag vi det en ett att som på för med av till den har om men var så"),
        ["da"] = Set("og er ikke jeg vi det en et at som på for med af til den har om men var så"),
        ["cs"] = Set("a je ne já my to v na se že s z do o jak ale pro jsem jsou by po"),
    };
    private static HashSet<string> Set(string words) => [.. words.Split(' ')];

    public static string? Detect(string text)
    {
        var clean = Regex.Replace(text, @"https?://\S+|www\.\S+|\S+@\S+|`[^`]+`", " ");
        var cyrillic = clean.Count(c => c is >= '\u0400' and <= '\u052F');
        var greek = clean.Count(c => c is >= '\u0370' and <= '\u03FF');
        if (cyrillic >= 3 && cyrillic * 2 > clean.Count(char.IsLetter)) return "cyrillic";
        if (greek >= 3 && greek * 2 > clean.Count(char.IsLetter)) return "el";
        var words = Words.Sequence(clean);
        if (words.Count < 5) return null;
        var scores = Common.Select(x => (Language: x.Key, Hits: words.Count(x.Value.Contains))).OrderByDescending(x => x.Hits).ToList();
        var (best, second) = (scores[0], scores[1]);
        return best.Hits >= 3 && best.Hits * 5 >= words.Count && best.Hits >= second.Hits + 2 && best.Hits * 2 >= second.Hits * 3 ? best.Language : null;
    }

    /// <summary>True only with clear evidence that recognition used a language the person did not select.</summary>
    public static bool Contradicts(string text, IReadOnlyList<string> selected)
    {
        if (selected.Count == 0 || Detect(text) is not { } found) return false;
        return found == "cyrillic" ? !selected.Any(x => x is "ru" or "uk" or "bg") : !selected.Contains(found);
    }
}
