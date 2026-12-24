namespace AInauten.Voice.Tests;

public class TextTests
{
    private static DictionaryMatcher Matcher(params (string, string?)[] entries) => new(entries.Select(x => new DictionaryEntry { Phrase = x.Item1, Replacement = x.Item2 }));

    [Fact]
    public void Dictionary_respects_word_boundaries_and_addresses()
    {
        var matcher = Matcher(("ai", "AI"), ("nauti", "Nauti"), ("MIT", null), ("OpenAI", null));
        Assert.Equal("AI und Nauti mit OpenAI, aber nicht Mai", matcher.Replace("ai und nauti mit openai, aber nicht Mai"));
        Assert.Equal("Schreib an nauti@example.com", matcher.Replace("Schreib an nauti@example.com"));
    }

    [Fact]
    public void Streaming_dictionary_finds_split_phrases()
    {
        var streaming = new StreamingDictionary(Matcher(("neue york", "New York"), ("york", "Yorck")));
        var output = streaming.Process("Ich fliege nach neue ") + streaming.Process("york und dann nach york zurück ") + streaming.Flush();
        Assert.Equal("Ich fliege nach New York und dann nach Yorck zurück ", output);
    }

    [Fact]
    public void Csv_supports_german_excel_files()
    {
        var (entries, skipped) = DictionaryCsv.Parse("\uFEFFWort;Ersetzung\r\nnauti;Nauti\r\n\"a;b\";\"sagt \"\"ja\"\"\"\r\nnauti;x\r\n");
        Assert.Equal(1, skipped);
        Assert.Equal(["nauti", "a;b"], entries.Select(x => x.Phrase));
        Assert.Equal("sagt \"ja\"", entries[1].Replacement);
        Assert.Throws<VoiceException>(() => DictionaryCsv.Parse("foo,bar\n1,2"));
        Assert.Throws<VoiceException>(() => DictionaryCsv.Parse("word\n\"offen"));
    }

    [Theory]
    [InlineData("Hallo, das ist ein Test.", "hallo das ist ein test", true)]
    [InlineData("Das ist ein Test.", "äh das ist ein test", true)]
    [InlineData("Das ist kein Test.", "das ist ein test", false)]
    [InlineData("Das ist ein Test. Viele Grüße", "das ist ein test", false)]
    [InlineData("Wir treffen uns um 14 Uhr.", "wir treffen uns um 15 uhr", false)]
    [InlineData("Stand 2026 ist gut.", "(Stand 2026) ist gut", false)]
    [InlineData("Der Verlust beträgt 50 €.", "der Verlust beträgt -50 €", false)]
    [InlineData("Der Preis beträgt 50.", "der Preis beträgt 50 €", false)]
    [InlineData("Er sagt „Hallo“.", "er sagt „Hallo“", true)]
    [InlineData("Von 10 % auf 20 %.", "von 10 % auf 20 %", true)]
    public void Only_unchanged_wording_is_accepted(string output, string original, bool accepted)
    {
        if (accepted) Assert.Equal(output, FormattingRules.Validate(output, original, []));
        else Assert.ThrowsAny<VoiceException>(() => FormattingRules.Validate(output, original, []));
    }

    [Fact]
    public void Constraint_allows_formatting_but_no_other_words()
    {
        static bool Accepts(string original, string output)
        {
            var constraint = new WordingConstraint(FormattingRules.Slots(original, []));
            foreach (var b in System.Text.Encoding.UTF8.GetBytes(output))
            {
                if (!constraint.Accepts([b])) return false;
                constraint.Advance([b]);
            }
            return constraint.Complete;
        }
        Assert.True(Accepts("hallo das ist schön", "Hallo, das ist schön."));
        Assert.True(Accepts("äh hallo du", "Hallo du"));
        Assert.True(Accepts("der wert (stand 2026) ist \"gut\"", "Der Wert (Stand 2026) ist \"gut\"."));
        Assert.False(Accepts("der wert (stand 2026)", "Der Wert Stand 2026"));
        Assert.False(Accepts("minus -50 €", "Minus 50 €"));
        Assert.False(Accepts("rufe foo() auf", "Rufe foo auf"));
        Assert.False(Accepts("hallo das ist schön", "Hallo, das war schön."));
        Assert.False(Accepts("hallo das ist schön", "Hallo, das ist"));
    }

    [Fact]
    public void Language_guess_only_contradicts_clear_cases()
    {
        Assert.True(LanguageGuess.Contradicts("this is what we have to do with the new project and that is all", ["de"]));
        Assert.False(LanguageGuess.Contradicts("das ist was wir mit dem neuen Projekt machen und das ist alles", ["de"]));
        Assert.False(LanguageGuess.Contradicts("okay", ["de"]));
    }

    [Fact]
    public void Meeting_notes_are_literal()
    {
        var notes = new MeetingNotes([
            new(0, MeetingSource.Microphone, "Willkommen zu unserem kurzen Gespräch über den Start. Wir haben beschlossen den Start zu verschieben."),
            new(65, MeetingSource.App, "Ich schicke dir morgen die Liste. Vielleicht schicke ich dir auch das Bild. Aufgabe: Text prüfen und freigeben."),
        ]);
        Assert.Equal("Wir haben beschlossen den Start zu verschieben.", Assert.Single(notes.Decisions).Text);
        Assert.Equal(2, notes.Tasks.Count);
        Assert.Contains(notes.Highlights, x => x.Text.StartsWith("Willkommen"));
        Assert.Single(notes.Matching("LISTE"));
        Assert.Equal("1:01:05", MeetingNotes.Timestamp(3665));
        var unsafeNotes = new MeetingNotes([new(0, MeetingSource.File, "Siehe [Link](http://x) <b>hier</b>\n# Titel")]);
        Assert.DoesNotContain("<b>", unsafeNotes.Markdown("# A"));
        Assert.Contains(@"\[Link\]", unsafeNotes.Markdown("A"));
    }

    [Fact]
    public void Meeting_segments_break_at_pauses()
    {
        var segments = MeetingTranscription.Segments([new("Hallo.", 1, 1.5), new("Na", 5, 5.2), new("gut", 5.3, 5.6)], MeetingSource.File);
        Assert.Equal([(1, "Hallo."), (5, "Na gut")], segments.Select(x => (x.Start, x.Text)));
    }

    [Theory]
    [InlineData("Ich war da. dann ging ich.", true)]
    [InlineData("Wir treffen uns z.B. morgen.", false)]
    [InlineData("Am 3. oder 4. Mai passt es.", false)]
    public void Full_stop_before_a_small_letter_needs_the_model(string text, bool expected) => Assert.Equal(expected, FormattingRules.NeedsModel(text, TextStyle.Cleaned));

    [Fact]
    public void Dash_in_the_previous_section_does_not_repeat_words()
    {
        var before = "Das war der erste lange Satz von heute Morgen hier. Und das ist gut.";
        var window = FormattingWindow.Continue(new(before, "Das war der erste lange Satz von heute Morgen hier. Und das - ist gut.", true), "weil es stimmt", 10);
        Assert.NotNull(window);
        Assert.Equal("Und das ist gut. weil es stimmt", window.Input);
        Assert.Equal("Das war der erste lange Satz von heute Morgen hier. ", window.PrefixInput);
    }

    [Fact]
    public void Vocabulary_names_the_written_form()
    {
        var matcher = new DictionaryMatcher([new() { Phrase = "voice app", Replacement = "die Voice App" }]);
        Assert.Equal(["die Voice App"], matcher.Vocabulary("Starte die Voice App"));
    }
}
