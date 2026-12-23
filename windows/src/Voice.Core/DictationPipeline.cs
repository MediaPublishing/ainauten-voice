using System.Threading.Channels;

namespace AInauten.Voice;

/// <summary>One dictation. Recognition and text optimisation run while the person is still speaking.
/// Audio is only kept in memory.</summary>
public sealed class DictationPipeline : IAsyncDisposable
{
    private const int FrameSize = 512;
    private const int CoreSamples = 14 * Audio.Rate;
    private const int OverlapSamples = Audio.Rate / 2;
    private const int MaximumBacklog = 4;

    private readonly ISpeechEngine speech;
    private readonly ITextFormatter? formatter;
    private readonly TextStyle style;
    private readonly DictionaryMatcher dictionary;
    private readonly StreamingDictionary streaming;
    private readonly IReadOnlyList<string> languages;
    private readonly TimeSpan formattingBudget;
    private readonly CancellationTokenSource session = new();
    private readonly CancellationTokenSource formatting;
    private readonly Channel<float[]> incoming = Channel.CreateUnbounded<float[]>();
    private readonly Channel<string> sections = Channel.CreateUnbounded<string>();
    private readonly List<float> samples = [];
    private readonly List<string> raw = [];
    private readonly List<FormattingWindow.Section> rendered = [];
    private readonly Task recognition;
    private readonly Task optimisation;
    private IReadOnlyList<Seams.Word> previous = [];
    private int committed;
    private long appended;
    private bool originalRequested;
    private bool fallback;

    public Guid Id { get; } = Guid.NewGuid();

    public DictationPipeline(ISpeechEngine speech, ITextFormatter? formatter, TextStyle style, IEnumerable<DictionaryEntry> entries,
        IReadOnlyList<string> languages, TimeSpan? formattingBudget = null)
    {
        this.speech = speech;
        this.formatter = style == TextStyle.Original ? null : formatter;
        this.style = style;
        this.languages = languages;
        this.formattingBudget = formattingBudget ?? TimeSpan.FromSeconds(25);
        dictionary = new(entries);
        streaming = new(dictionary);
        formatting = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        recognition = Task.Run(RecogniseAsync);
        optimisation = Task.Run(OptimiseAsync);
    }

    /// <summary>Returns false once the time limit is reached.</summary>
    public bool Append(float[] chunk)
    {
        if (Interlocked.Add(ref appended, chunk.Length) > (long)Audio.MaximumDictationSeconds * Audio.Rate) return false;
        for (var i = 0; i < chunk.Length; i++) if (!float.IsFinite(chunk[i])) chunk[i] = 0;
        return incoming.Writer.TryWrite(chunk);
    }

    /// <summary>Skips the optimisation. Recognition still finishes normally.</summary>
    public void RequestOriginal() { originalRequested = true; formatting.Cancel(); }
    public void Cancel() => session.Cancel();

    public async Task<DictationResult> FinishAsync()
    {
        incoming.Writer.TryComplete();
        try { await recognition; }
        catch (OperationCanceledException) { throw; }
        catch (Exception error)
        {
            session.Token.ThrowIfCancellationRequested();
            var partial = Original();
            if (partial.Length == 0) throw;
            throw new PartialDictationException(new(Id, partial, partial, false, Seconds, false), error);
        }
        if (!originalRequested) formatting.CancelAfter(formattingBudget);
        await optimisation;
        session.Token.ThrowIfCancellationRequested();
        var original = Original();
        var text = originalRequested || formatter is null
            ? dictionary.Replace(original)
            : ParagraphLayout.Apply(ParagraphLayout.Join(rendered.Select(x => x.Output)), style);
        return new(Id, text, original, style != TextStyle.Original && (fallback || originalRequested), Seconds);
    }

    private double Seconds => (double)samples.Count / Audio.Rate;
    private string Original() => string.Join(' ', raw.Where(x => x.Length > 0)).Trim();

    private async Task RecogniseAsync()
    {
        var cancel = session.Token;
        try
        {
            await speech.PrepareAsync(cancel);
            using var activity = speech.CreateActivityDetector();
            var scanned = 0;
            await foreach (var chunk in incoming.Reader.ReadAllAsync(cancel))
            {
                samples.AddRange(chunk);
                while (scanned + FrameSize <= samples.Count)
                {
                    var ended = activity.Accept([.. samples.GetRange(scanned, FrameSize)]);
                    scanned += FrameSize;
                    if (scanned - committed >= CoreSamples + OverlapSamples)
                        await RecogniseSectionAsync(committed + CoreSamples, committed + CoreSamples + OverlapSamples, cancel);
                    else if (ended && scanned - committed >= Math.Max(Audio.MinimumSamples, speech.MinimumNaturalSegmentSamples))
                        await RecogniseSectionAsync(scanned, scanned, cancel);
                }
            }
            if (samples.Count < Audio.MinimumSamples) throw new SpeechTooShortException();
            if (committed < samples.Count) await RecogniseSectionAsync(samples.Count, samples.Count, cancel);
            Queue(streaming.Flush());
        }
        finally { sections.Writer.TryComplete(); }
    }

    private async Task RecogniseSectionAsync(int commitEnd, int audioEnd, CancellationToken cancel)
    {
        var start = Math.Max(0, committed - OverlapSamples);
        // A very short rest is recognised together with more of the audio before it.
        if (audioEnd - start < Audio.Rate) start = Math.Max(0, audioEnd - Audio.Rate);
        var section = await speech.TranscribeAsync([.. samples.GetRange(start, audioEnd - start)], languages, (double)start / Audio.Rate, cancel);
        var upper = commitEnd == audioEnd ? double.MaxValue : (double)commitEnd / Audio.Rate;
        var selection = Seams.Select(section, (double)committed / Audio.Rate, upper, previous);
        previous = selection.Window;
        committed = commitEnd;
        if (selection.Words.Count == 0) return;
        raw.Add(selection.Text);
        Queue(streaming.Process(selection.Text + " "));
    }

    private void Queue(string text) { if (!string.IsNullOrWhiteSpace(text)) sections.Writer.TryWrite(text); }

    private async Task OptimiseAsync()
    {
        var ready = false;
        if (formatter is not null)
        {
            try { await formatter.PrepareAsync(formatting.Token); ready = true; }
            catch (Exception) { fallback = true; }
        }
        await foreach (var text in sections.Reader.ReadAllAsync())
        {
            if (session.IsCancellationRequested) return;
            if (!ready || formatting.IsCancellationRequested || sections.Reader.Count >= MaximumBacklog)
            {
                fallback |= formatter is not null;
                rendered.Add(new(text, text, false));
                continue;
            }
            try
            {
                var window = rendered.Count > 0 ? FormattingWindow.Continue(rendered[^1], text) : null;
                var input = window?.Input ?? text;
                var before = window is null ? rendered.Select(x => x.Output) : rendered.SkipLast(1).Select(x => x.Output).Append(window.PrefixOutput);
                var vocabulary = dictionary.Vocabulary(input);
                var output = await formatter!.FormatAsync(input, style, Sentences.LastTwo(string.Join(' ', before)), vocabulary, formatting.Token);
                output = FormattingRules.Validate(output, input, vocabulary);
                if (window is not null)
                {
                    rendered.RemoveAt(rendered.Count - 1);
                    if (!string.IsNullOrWhiteSpace(window.PrefixInput)) rendered.Add(new(window.PrefixInput, window.PrefixOutput, true));
                }
                rendered.Add(new(input, output, true));
            }
            catch (Exception)
            {
                // The recognised text is always a complete, safe result.
                fallback = true;
                rendered.Add(new(text, text, false));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        session.Cancel();
        incoming.Writer.TryComplete();
        try { await Task.WhenAll(recognition, optimisation); } catch (Exception) { }
        samples.Clear();
        formatting.Dispose();
        session.Dispose();
    }
}
