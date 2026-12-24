namespace AInauten.Voice.Tests;

/// <summary>Speaks one fixed word per second, wherever the audio is cut.</summary>
internal sealed class FakeSpeech(int words, int failAfter = int.MaxValue, bool pauses = false) : ISpeechEngine
{
    private int calls;
    public int MinimumNaturalSegmentSamples => 0;
    public List<(double Offset, int Samples)> Calls { get; } = [];
    public Task PrepareAsync(CancellationToken cancel) => Task.CompletedTask;
    public Task<Transcript> TranscribeAsync(float[] samples, IReadOnlyList<string> languages, double offset, CancellationToken cancel)
    {
        if (calls++ >= failAfter) throw new VoiceException("kaputt", "broken");
        Calls.Add((offset, samples.Length));
        var end = offset + (double)samples.Length / Audio.Rate;
        var found = Enumerable.Range(0, words).Select(i => new TranscriptWord("wort" + i, i + 0.3, i + 0.7))
            .Where(x => x.Start >= offset - 0.01 && x.End <= end + 0.01).ToList();
        return Task.FromResult(new Transcript(string.Join(' ', found.Select(x => x.Text)), found));
    }
    public IActivityDetector CreateActivityDetector() => new Activity(pauses);
    private sealed class Activity(bool pauses) : IActivityDetector
    {
        private int frames;
        public bool Accept(float[] frame) => pauses && ++frames % 125 == 0;
        public void Dispose() { }
    }
}

internal sealed class FakeFormatter(Func<string, string> work, Exception? prepare = null) : ITextFormatter
{
    public Task PrepareAsync(CancellationToken cancel) => prepare is null ? Task.CompletedTask : Task.FromException(prepare);
    public async Task<string> FormatAsync(string text, TextStyle style, string context, IReadOnlyList<string> vocabulary, CancellationToken cancel)
    {
        await Task.Yield();
        cancel.ThrowIfCancellationRequested();
        return work(text);
    }
}

public class PipelineTests
{
    private static async Task<DictationResult> Run(ISpeechEngine speech, int seconds, ITextFormatter? formatter = null, TextStyle style = TextStyle.Original, params DictionaryEntry[] entries)
    {
        await using var pipeline = new DictationPipeline(speech, formatter, style, entries, ["de"]);
        for (var i = 0; i < seconds * 10; i++) Assert.True(pipeline.Append(new float[1600]));
        return await pipeline.FinishAsync();
    }
    private static string Expected(int words) => string.Join(' ', Enumerable.Range(0, words).Select(i => "wort" + i));

    [Theory]
    [InlineData(1, false)]
    [InlineData(13, false)]
    [InlineData(15, false)]
    [InlineData(61, false)]
    [InlineData(61, true)]
    public async Task Every_word_appears_exactly_once(int seconds, bool pauses)
    {
        var result = await Run(new FakeSpeech(seconds, pauses: pauses), seconds);
        Assert.Equal(Expected(seconds), result.Text);
        Assert.Equal(seconds, result.Duration, 3);
        Assert.False(result.UsedFallback);
    }

    [Fact]
    public async Task Too_short_audio_is_reported() => await Assert.ThrowsAsync<SpeechTooShortException>(async () =>
    {
        await using var pipeline = new DictationPipeline(new FakeSpeech(1), null, TextStyle.Original, [], ["de"]);
        pipeline.Append(new float[1000]);
        await pipeline.FinishAsync();
    });

    [Fact]
    public async Task Failure_keeps_the_recognised_part()
    {
        var error = await Assert.ThrowsAsync<PartialDictationException>(() => Run(new FakeSpeech(40, failAfter: 1), 40));
        Assert.False(error.Result.IsComplete);
        Assert.StartsWith("wort0 wort1", error.Result.Text);
    }

    [Fact]
    public async Task Formatter_result_is_used_and_dictionary_applied()
    {
        var result = await Run(new FakeSpeech(3), 3, new FakeFormatter(x => char.ToUpperInvariant(x[0]) + x[1..] + "."), TextStyle.Cleaned, new DictionaryEntry { Phrase = "wort1", Replacement = "Nauti" });
        Assert.Equal("Wort0 Nauti wort2.", result.Text);
        Assert.Equal("wort0 wort1 wort2", result.Original);
        Assert.False(result.UsedFallback);
    }

    [Fact]
    public async Task Changed_wording_falls_back_to_the_recognised_text()
    {
        var result = await Run(new FakeSpeech(3), 3, new FakeFormatter(_ => "Etwas ganz anderes."), TextStyle.Cleaned);
        Assert.Contains("wort0 wort1 wort2", result.Text);
        Assert.True(result.UsedFallback);
    }

    [Fact]
    public async Task Missing_text_model_still_returns_text()
    {
        var result = await Run(new FakeSpeech(20), 20, new FakeFormatter(x => x, new InvalidOperationException()), TextStyle.Cleaned);
        Assert.Equal(20, Words.Count(result.Text));
        Assert.True(result.UsedFallback);
    }

    [Fact]
    public async Task Original_can_be_requested_while_processing()
    {
        await using var pipeline = new DictationPipeline(new FakeSpeech(3), new FakeFormatter(x => x + "."), TextStyle.Email, [], ["de"]);
        pipeline.Append(new float[3 * Audio.Rate]);
        pipeline.RequestOriginal();
        Assert.Equal("wort0 wort1 wort2", (await pipeline.FinishAsync()).Text);
    }

    [Fact]
    public async Task Cancel_ends_with_cancellation()
    {
        await using var pipeline = new DictationPipeline(new FakeSpeech(3), null, TextStyle.Original, [], ["de"]);
        pipeline.Append(new float[3 * Audio.Rate]);
        pipeline.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(pipeline.FinishAsync);
    }

    [Fact]
    public async Task Long_recordings_keep_every_word_and_skip_silence()
    {
        var samples = Enumerable.Range(0, 130 * Audio.Rate).Select(i => 0.1f * MathF.Sin(i * 0.05f)).ToArray();
        var speech = new FakeSpeech(130);
        var words = await LongTranscription.RunAsync(samples, speech, ["de"], _ => { }, default);
        Assert.Equal(Expected(130), string.Join(' ', words.Select(x => x.Text)));
        speech.Calls.Clear();
        await LongTranscription.RunAsync(new float[130 * Audio.Rate], speech, ["de"], _ => { }, default);
        Assert.Empty(speech.Calls);
    }

    [Fact]
    public async Task One_bad_section_does_not_lose_the_whole_recording()
    {
        var samples = Enumerable.Range(0, 130 * Audio.Rate).Select(i => 0.1f * MathF.Sin(i * 0.05f)).ToArray();
        var words = await LongTranscription.RunAsync(samples, new FakeSpeech(130, failAfter: 2), ["de"], _ => { }, default);
        Assert.Contains(words, x => x.Text == "wort5");
        Assert.Contains(words, x => x.Text is "[Abschnitt nicht erkannt]" or "[section not recognised]");
        await Assert.ThrowsAsync<VoiceException>(() => LongTranscription.RunAsync(samples, new FakeSpeech(130, failAfter: 0), ["de"], _ => { }, default));
    }

    [Fact]
    public void Words_at_a_cut_are_neither_lost_nor_doubled()
    {
        // First pass: "Monat" is cut off and lies behind the cut at 14 s. Second pass: it starts slightly earlier.
        var first = Seams.Select(new("", [new("den", 13, 13.2), new("kommenden", 13.3, 13.8), new("Mo", 14.05, 14.2)]), 0, 14, []);
        var second = Seams.Select(new("", [new("menden", 13.5, 13.8), new("Monat.", 13.85, 14.1), new("Der", 14.6, 14.8)]), 14, 28, first.Window);
        Assert.Equal("den kommenden", first.Text);
        Assert.Equal("Monat. Der", second.Text);
    }

    [Fact]
    public void Blocks_cover_every_sample_once()
    {
        var samples = Enumerable.Range(0, 200 * Audio.Rate).Select(i => i / Audio.Rate % 7 == 0 ? 0f : 0.2f).ToArray();
        var blocks = AudioBlocks.Plan(samples, 25, 2);
        Assert.Equal(0, blocks[0].CommitStart);
        Assert.Equal(samples.Length, blocks[^1].CommitEnd);
        Assert.All(blocks.Zip(blocks.Skip(1)), x => Assert.Equal(x.First.CommitEnd, x.Second.CommitStart));
        Assert.All(blocks.SkipLast(1), x => Assert.Equal(0f, samples[x.CommitEnd]));
    }

    [Fact]
    public void Tokens_become_words_with_times()
    {
        var result = ParakeetEngine.FromTokens(["▁Hal", "lo", "▁Welt", "."], [0.1f, 0.3f, 0.6f, 0.9f], [], 10);
        Assert.Equal("Hallo Welt.", result.Text);
        Assert.Equal(10.1, result.Words[0].Start, 3);
        Assert.Equal(10.6, result.Words[1].Start, 3);
    }

    [Fact]
    public void Decoder_loops_are_detected()
    {
        Assert.True(WhisperEngine.Loops(string.Concat(Enumerable.Repeat("das ist ein ganz normaler satz ", 5))));
        Assert.False(WhisperEngine.Loops("ja ja ja ja ja ja ja das ist sehr sehr sehr gut und wir machen weiter"));
    }

    [Fact]
    public async Task Queue_keeps_order_and_survives_failures()
    {
        var queue = new DictationQueue();
        var order = new List<int>();
        var first = queue.Enqueue(1, async () => { await Task.Delay(50); order.Add(1); throw new InvalidOperationException(); });
        var second = queue.Enqueue(1, () => { order.Add(2); return Task.CompletedTask; });
        await second;
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Equal([1, 2], order);
        Assert.Equal(0, queue.Waiting);
    }
}
