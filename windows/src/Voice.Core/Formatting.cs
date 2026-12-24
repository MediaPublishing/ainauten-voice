using System.Text;
using System.Text.RegularExpressions;

namespace AInauten.Voice;

/// <summary>What the text model may do: change capitals, punctuation and paragraphs, and drop filler sounds.
/// Everything else is rejected and the recognised text is used instead.</summary>
public static partial class FormattingRules
{
    public static readonly HashSet<string> Fillers = ["äh", "ähm", "öh", "öhm", "ehm", "uh", "uhm", "um", "erm", "hmm", "mhm"];
    /// <summary>"um" is an ordinary German word, so only unambiguous sounds may disappear.</summary>
    private static readonly HashSet<string> Removable = ["äh", "ähm", "öh", "öhm", "ehm", "uh", "uhm", "erm", "hmm"];
    private static readonly char[] Edges = ".,!?;:()[]{}\"„“”".ToCharArray();
    /// <summary>Only these may change around a word. Brackets, quotes and symbols belong to the wording.</summary>
    private static readonly char[] SentenceMarks = ".,!?;:".ToCharArray();
    private static readonly HashSet<string> Relatives = ["was", "welcher", "welche", "welches", "welchen", "welchem", "indem", "dass"];
    private static readonly string[] Extensions = ["md", "json", "txt", "csv", "pdf", "html", "js", "ts", "py", "cs", "app", "exe", "sqlite", "swift"];

    [GeneratedRegex(@"\S+")] private static partial Regex Token();
    [GeneratedRegex(@"(?<=[\p{L}\p{M}])(?:([.!?,;:]+)(?=\p{Lu})|([!?,;:]+)(?=[\p{L}\p{M}]))")] private static partial Regex GluedPunctuation();
    [GeneratedRegex(@"^[a-z0-9-]+(?:\.[a-z0-9-]+)*\.[a-z]{2,6}$")] private static partial Regex Domain();
    [GeneratedRegex(@"https?://\S+|www\.\S+|[\w.+-]+@[\w.-]+\.\p{L}{2,}|(?<![\p{L}\p{N}])[-−+]?\d+(?:[.,:/-]\d+)*|\b(?:nicht|kein(?:e|en|er|es|em)?|nie|niemals|ohne|not|no|never|without|cannot|can't|don't|doesn't|isn't)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Protected();

    private static string[] Split(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
    private static bool IsLiteral(string word) => word.Contains("://") || word.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
        || word.Any(c => c is '@' or '.' or '\\' or '"' or '/' or '_' or '=') || word.Any(char.IsDigit) || !word.Any(char.IsLetter);

    /// <summary>Adds the missing space in "fertig.Dann" but leaves addresses, versions and code alone.</summary>
    public static string NormalizeSpacing(string text) => Token().Replace(text, match =>
    {
        var bare = match.Value.Trim(Edges);
        var extension = bare.Split('.')[^1].ToLowerInvariant();
        if (bare.Contains("://") || bare.StartsWith("www.", StringComparison.OrdinalIgnoreCase) || bare.IndexOfAny(['@', '/', '\\', '=', '_', '"']) >= 0
            || bare.Any(char.IsDigit) || bare.Contains('.') && Extensions.Contains(extension) || Domain().IsMatch(bare)) return match.Value;
        return GluedPunctuation().Replace(match.Value, "$1$2 ");
    });

    /// <summary>The spoken words in order, without sentence punctuation.</summary>
    public static List<string> Atoms(string text, int maximum = 256)
    {
        var atoms = Split(NormalizeSpacing(text)).Select(x => x.Trim(Edges)).Where(x => x.Length > 0).ToList();
        if (atoms.Count == 0 || atoms.Count > maximum || atoms.Any(x => x.Any(char.IsControl))) throw Rejected();
        return atoms;
    }

    internal sealed record Slot(IReadOnlyList<string> Variants, string Separator, bool CommaRequired);

    /// <summary>Per word: allowed spellings, the separator used by recognition, and whether a comma must follow.</summary>
    internal static List<Slot> Slots(string text, IReadOnlyList<string> vocabulary)
    {
        var tokens = Split(NormalizeSpacing(text));
        var words = tokens.Select(x => x.Trim(SentenceMarks)).ToList();
        var kept = Enumerable.Range(0, tokens.Length).Where(i => words[i].Length > 0).ToList();
        if (kept.Count is 0 or > 256) throw Rejected();
        var spoken = kept.Where(i => !Removable.Contains(words[i].ToLowerInvariant()) || vocabulary.Any(v => v.Contains(words[i], StringComparison.OrdinalIgnoreCase))).ToList();
        if (spoken.Count >= Math.Max(1, kept.Count * 7 / 10)) kept = spoken;
        var slots = new List<Slot>();
        for (var k = 0; k < kept.Count; k++)
        {
            var word = words[kept[k]];
            var trailing = tokens[kept[k]][(tokens[kept[k]].LastIndexOf(word, StringComparison.Ordinal) + word.Length)..];
            var mark = trailing.Length > 0 && ".,!?;:".Contains(trailing[0]) ? trailing[..1] : "";
            var next = k + 1 < kept.Count ? words[kept[k + 1]].Trim(Edges).ToLowerInvariant() : null;
            var variants = new List<string> { word };
            if (!IsLiteral(word))
            {
                variants.Add(word.ToLowerInvariant());
                var first = word.TakeWhile(x => !char.IsLetter(x)).Count();
                variants.Add(word[..first] + char.ToUpperInvariant(word[first]) + word[(first + 1)..]);
                variants.Add(word[..first] + char.ToUpperInvariant(word[first]) + word[(first + 1)..].ToLowerInvariant());
            }
            slots.Add(new([.. variants.Distinct()], next is null ? mark : mark + " ", next is not null && mark == "," && Relatives.Contains(next)));
        }
        return slots;
    }

    private static readonly HashSet<string> FunctionWords = [.. ("das dass du dir dich dein deine deinen deiner deinem deines einige einigen einiger einigem einiges mit ohne und oder aber für von zu in auf an aus bei als wenn weil ob denn auch noch nur so wie es ist sind war wird werden ich wir ihr er man etwas diese dieser diesem diesen dieses").Split(' ')];

    /// <summary>Recognition already returns punctuated text. A single clean sentence needs no model run.</summary>
    public static bool NeedsModel(string text, TextStyle style)
    {
        if (style == TextStyle.Original) return false;
        if (style == TextStyle.Email) return true;
        var trimmed = text.Trim();
        var bare = trimmed.Trim('"', '“', '”', '„', '’', '»', ')', ']');
        if (bare.Length == 0) return false;
        var words = Words.Sequence(trimmed);
        if (words.Count > 25 || trimmed.Contains('\n') || words.Any(x => Fillers.Contains(x) && x != "um")) return true;
        if (!(char.IsUpper(bare[0]) || char.IsDigit(bare[0])) || !".!?".Contains(bare[^1])) return true;
        if (Sentences.Split(trimmed).Count > 1) return true;
        var tokens = Split(trimmed);
        for (var i = 1; i < tokens.Length; i++)
        {
            var word = tokens[i].Trim(Edges);
            // "Ich war da. dann ging ich": a breathing pause became a full stop.
            if (word.Length > 0 && char.IsLower(word[0]) && ".!?".Contains(tokens[i - 1][^1]) && !Sentences.EndsWithAbbreviation(tokens[i - 1])) return true;
            if (word.Length > 1 && char.IsUpper(word[0]) && FunctionWords.Contains(word.ToLowerInvariant()) && !".!?:\"“”„".Contains(tokens[i - 1][^1])
                && !(word == "MIT" && tokens[i - 1].ToLowerInvariant() is "am" or "vom" or "beim" or "das" or "zum")) return true;
        }
        return false;
    }

    private static List<string> ProtectedLiterals(string text) =>
        [.. Protected().Matches(text).Select(x => x.Value.ToLowerInvariant().Trim('.', ',', ';', '!', '?')).Order(StringComparer.Ordinal)];

    /// <summary>Quotes, brackets, currency and other symbols in order. Only ordinary punctuation and dashes may change.</summary>
    private static IEnumerable<char> Symbols(string text) => text.Where(x => "\"„“”«»()[]{}%&@#*/\\_§".Contains(x)
        || char.GetUnicodeCategory(x) is System.Globalization.UnicodeCategory.CurrencySymbol or System.Globalization.UnicodeCategory.MathSymbol or System.Globalization.UnicodeCategory.OtherSymbol);

    private static List<string> PlainWords(string text)
    {
        var words = Regex.Split(text.ToLowerInvariant().Normalize(), @"[^\p{L}\p{N}]+").Where(x => x.Length > 0).ToList();
        return words;
    }

    public static string Validate(string output, string original, IReadOnlyList<string> vocabulary)
    {
        var result = output.Trim();
        if (result.Length == 0 || result.Contains("<|") || result.Contains("<think>")
            || !ProtectedLiterals(result).SequenceEqual(ProtectedLiterals(original))
            || !Symbols(result).SequenceEqual(Symbols(original))
            || vocabulary.Any(x => original.Contains(x, StringComparison.OrdinalIgnoreCase) && !result.Contains(x, StringComparison.OrdinalIgnoreCase))
            || !PlainWords(result).Where(x => !Removable.Contains(x)).SequenceEqual(PlainWords(original).Where(x => !Removable.Contains(x))))
            throw Rejected();
        return result;
    }

    internal static VoiceException Rejected() => new("Die Textoptimierung hätte den Wortlaut verändert.", "Text optimisation would have changed the wording.");
}

/// <summary>Reopens the end of the previous section, so a sentence cut by a breathing pause can be joined again.</summary>
public static class FormattingWindow
{
    public sealed record Section(string Input, string Output, bool Formatted);
    public sealed record Window(string PrefixInput, string PrefixOutput, string Input);

    public static Window? Continue(Section previous, string next, int maximumWords = 80)
    {
        if (!previous.Formatted || previous.Output.IndexOfAny(['[', ']', '{', '}', '<', '>', '`', '"', '„', '“', '”']) >= 0) return null;
        next = FormattingRules.NormalizeSpacing(next).Trim();
        var input = FormattingRules.NormalizeSpacing(previous.Input);
        if (LanguageGuess.Detect(input) is { } before && LanguageGuess.Detect(next) is { } after && before != after) return null;
        List<string> added, spoken, written;
        try
        {
            added = FormattingRules.Atoms(next);
            spoken = FormattingRules.Atoms(input, 8192);
            written = [.. WithoutDashes(previous.Output)];
        }
        catch (VoiceException) { return null; }
        var available = maximumWords - added.Count;
        if (available <= 0) return null;
        var ranges = Sentences.Split(previous.Output);
        if (spoken.Count <= available && ranges.Count <= 2) return new("", "", input.Trim() + " " + next);
        foreach (var range in ranges.TakeLast(2))
        {
            var start = range.Start.Value;
            if (start == 0) continue;
            int tail;
            try { tail = WithoutDashes(previous.Output[start..]).Count(); } catch (VoiceException) { continue; }
            if (tail > available) continue;
            var keep = written.Count - tail;
            // Find the same boundary in the recognised text; filler sounds may exist only there.
            int matched = 0, position = 0;
            foreach (Match token in Regex.Matches(input, @"\S+"))
            {
                if (matched == keep) { position = token.Index; break; }
                var word = FormattingRules.Atoms(token.Value + " x")[0];
                if (string.Equals(word, written[matched], StringComparison.OrdinalIgnoreCase)) matched++;
                else if (word != "-" && !FormattingRules.Fillers.Contains(word.ToLowerInvariant())) return null;
            }
            if (matched == keep && position > 0) return new(input[..position], previous.Output[..start], input[position..].Trim() + " " + next);
        }
        return null;
    }
    private static IEnumerable<string> WithoutDashes(string text) => FormattingRules.Atoms(text, 8192).Where(x => x != "-");
}

/// <summary>Byte-level check of generated text against the allowed spellings and separators.</summary>
internal sealed class WordingConstraint
{
    private enum Kind : byte { Word, Gap, Suffix, Done }
    private readonly record struct State(Kind Kind, int Index, int Alternative, int Position);
    private static readonly byte[][] Gaps = [.. new[] { " ", ", ", "; ", ": ", ". ", "! ", "? ", "\n\n", ".\n\n", "!\n\n", "?\n\n", ":\n\n" }.Select(Encoding.UTF8.GetBytes)];
    private static readonly byte[][] Suffixes = [.. new[] { "", ".", "!", "?" }.Select(Encoding.UTF8.GetBytes)];
    private static readonly int CommaGap = 1;
    private readonly List<FormattingRules.Slot> slots;
    private readonly byte[][][] variants;
    private List<State> states = [];

    public WordingConstraint(List<FormattingRules.Slot> slots)
    {
        this.slots = slots;
        variants = [.. slots.Select(x => x.Variants.Select(Encoding.UTF8.GetBytes).ToArray())];
        for (var i = 0; i < variants[0].Length; i++) Add(states, new(Kind.Word, 0, i, 0));
    }

    public bool Complete => states.Any(x => x.Kind == Kind.Done);
    public bool Accepts(ReadOnlySpan<byte> piece) => piece.Length > 0 && Step(piece).Count > 0;
    public void Advance(ReadOnlySpan<byte> piece) => states = Step(piece);

    private List<State> Step(ReadOnlySpan<byte> piece)
    {
        var current = states;
        foreach (var value in piece)
        {
            var next = new List<State>();
            foreach (var state in current)
            {
                if (state.Kind == Kind.Done) continue;
                if (Bytes(state)[state.Position] == value) Add(next, state with { Position = state.Position + 1 });
            }
            current = next;
            if (current.Count == 0) break;
        }
        return current;
    }

    private byte[] Bytes(State state) => state.Kind switch
    {
        Kind.Word => variants[state.Index][state.Alternative],
        Kind.Gap => Gaps[state.Alternative],
        _ => Suffixes[state.Alternative],
    };

    private void Add(List<State> target, State state)
    {
        if (state.Kind == Kind.Done || state.Position < Bytes(state).Length) { if (!target.Contains(state)) target.Add(state); return; }
        switch (state.Kind)
        {
            case Kind.Word when state.Index == slots.Count - 1:
                for (var i = 0; i < Suffixes.Length; i++) Add(target, new(Kind.Suffix, state.Index, i, 0));
                break;
            case Kind.Word:
                for (var i = 0; i < Gaps.Length; i++)
                    if (!slots[state.Index].CommaRequired || i == CommaGap) target.Add(new(Kind.Gap, state.Index, i, 0));
                break;
            case Kind.Gap:
                for (var i = 0; i < variants[state.Index + 1].Length; i++) Add(target, new(Kind.Word, state.Index + 1, i, 0));
                break;
            case Kind.Suffix:
                Add(target, new(Kind.Done, state.Index, 0, 0));
                break;
        }
    }

    /// <summary>The recognised text from the current position on: the likeliest continuation, used as a draft.</summary>
    public string Remainder(int maximumWords)
    {
        var state = states.OrderBy(x => x.Alternative).First();
        var text = new StringBuilder();
        int next;
        switch (state.Kind)
        {
            case Kind.Word:
                text.Append(Decode(variants[state.Index][state.Alternative], state.Position)).Append(slots[state.Index].Separator);
                next = state.Index + 1;
                break;
            case Kind.Gap:
                text.Append(state.Position == 0 ? slots[state.Index].Separator : Decode(Gaps[state.Alternative], state.Position));
                next = state.Index + 1;
                break;
            case Kind.Suffix: return state.Position == 0 ? slots[^1].Separator : "";
            default: return "";
        }
        for (var i = next; i < Math.Min(slots.Count, next + maximumWords); i++) text.Append(slots[i].Variants[0]).Append(slots[i].Separator);
        return text.ToString();
    }
    private static string Decode(byte[] bytes, int from) => from >= bytes.Length ? "" : Encoding.UTF8.GetString(bytes, from, bytes.Length - from);
}
