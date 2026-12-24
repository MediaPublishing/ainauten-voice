namespace AInauten.Voice;

/// <summary>Assigns every recognised word of overlapping windows to exactly one of them.</summary>
public static class Seams
{
    public sealed record Word(TranscriptWord Value, bool Committed, double OwnershipTime);
    public sealed record Selection(IReadOnlyList<TranscriptWord> Words, IReadOnlyList<Word> Window)
    {
        public string Text => string.Join(' ', Words.Select(x => x.Text));
    }

    public static Selection Select(Transcript section, double lower, double upper, IReadOnlyList<Word> previous)
    {
        var matches = Match(previous, section.Words, lower);
        var selected = new List<TranscriptWord>();
        var window = new List<Word>();
        var lastCommitted = previous.Where(x => x.Committed).Select(x => x.Value.End).DefaultIfEmpty(double.MinValue).Max();
        for (var i = 0; i < section.Words.Count; i++)
        {
            var word = section.Words[i];
            var time = word.Midpoint;
            var include = time >= lower && time < upper;
            var committed = time < lower;
            if (matches.TryGetValue(i, out var index))
            {
                // Two passes can place the same word on different sides of the cut. The earlier window owns it.
                var prior = previous[index];
                time = prior.OwnershipTime;
                include = !prior.Committed && time >= lower && time < upper;
                committed = prior.Committed;
            }
            // The earlier window placed this word behind the cut, or heard only its beginning; now it starts before the cut.
            // Nothing committed covers this moment, so without this rule the word would be lost.
            else if (committed && time >= lower - 1 && time > lastCommitted + 0.05) include = true;
            if (include) { selected.Add(word); committed = true; }
            window.Add(new(word, committed, time));
        }
        return new(selected, window);
    }

    private static Dictionary<int, int> Match(IReadOnlyList<Word> previous, IReadOnlyList<TranscriptWord> current, double boundary)
    {
        static string Key(string text) => new([.. text.Normalize().ToLowerInvariant().Where(char.IsLetterOrDigit)]);
        var before = Enumerable.Range(0, previous.Count).Where(i => Math.Abs(previous[i].Value.Midpoint - boundary) <= 1).ToList();
        var after = Enumerable.Range(0, current.Count).Where(i => Math.Abs(current[i].Midpoint - boundary) <= 1).ToList();
        var result = new Dictionary<int, int>();
        if (before.Count == 0 || after.Count == 0) return result;
        var scores = new double[before.Count + 1, after.Count + 1];
        var moves = new byte[before.Count + 1, after.Count + 1];
        for (var r = 1; r <= before.Count; r++)
            for (var c = 1; c <= after.Count; c++)
            {
                (scores[r, c], moves[r, c]) = scores[r, c - 1] > scores[r - 1, c] ? (scores[r, c - 1], (byte)2) : (scores[r - 1, c], (byte)1);
                TranscriptWord prior = previous[before[r - 1]].Value, next = current[after[c - 1]];
                var drift = Math.Abs(prior.Midpoint - next.Midpoint);
                if (drift > 0.5 || Key(prior.Text) is not { Length: > 0 } key || key != Key(next.Text)) continue;
                var score = scores[r - 1, c - 1] + 2 - drift / 0.5;
                if (score > scores[r, c]) (scores[r, c], moves[r, c]) = (score, 3);
            }
        for (int r = before.Count, c = after.Count; r > 0 && c > 0;)
            switch (moves[r, c])
            {
                case 3: result[after[--c]] = before[--r]; break;
                case 2: c--; break;
                default: r--; break;
            }
        if (result.Count == 1)
        {
            // A single match without time overlap can be a deliberate repetition.
            var (next, prior) = (current[result.First().Key], previous[result.First().Value]);
            if (prior.Committed && Math.Min(prior.Value.End, next.End) <= Math.Max(prior.Value.Start, next.Start)) result.Clear();
        }
        return result;
    }
}

public static class AudioBlocks
{
    public readonly record struct Block(int AudioStart, int AudioEnd, int CommitStart, int CommitEnd);

    /// <summary>Cuts long recordings near quiet moments. Every sample belongs to one block; the context is read only.</summary>
    public static List<Block> Plan(ReadOnlySpan<float> samples, int coreSeconds, int contextSeconds)
    {
        const int frame = 1280;
        int core = coreSeconds * Audio.Rate, context = contextSeconds * Audio.Rate, radius = 5 * Audio.Rate;
        var blocks = new List<Block>();
        for (var start = 0; start < samples.Length;)
        {
            var target = Math.Min(samples.Length, start + core);
            var end = target;
            if (target < samples.Length)
            {
                var lower = Math.Max(start + core / 2, target - radius);
                var upper = Math.Min(samples.Length - 2 * frame, target + radius);
                var best = (Energy: double.MaxValue, Distance: int.MaxValue);
                for (var cut = (lower / frame + 1) * frame; cut <= upper; cut += frame)
                {
                    var energy = Rms(samples.Slice(cut - 2 * frame, 4 * frame));
                    // The nearest quiet moment wins; without one, the quietest place is still better than a fixed cut.
                    var candidate = (Energy: energy < 0.002 ? 0 : energy, Distance: Math.Abs(cut - target));
                    if (candidate.CompareTo(best) < 0) { best = candidate; end = cut; }
                }
            }
            blocks.Add(new(Math.Max(0, start - context), Math.Min(samples.Length, end + context), start, end));
            start = end;
        }
        return blocks;
    }

    public static double Rms(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (var x in samples) sum += x * x;
        return samples.Length == 0 ? 0 : Math.Sqrt(sum / samples.Length);
    }
}

/// <summary>Recognition of complete recordings: files and meetings. No text model is involved.</summary>
public static class LongTranscription
{
    public static async Task<List<TranscriptWord>> RunAsync(float[] samples, ISpeechEngine speech, IReadOnlyList<string> languages, Action<double> progress, CancellationToken cancel)
    {
        await speech.PrepareAsync(cancel);
        var words = new List<TranscriptWord>();
        IReadOnlyList<Seams.Word> previous = [];
        Exception? failure = null;
        var recognised = false;
        foreach (var block in AudioBlocks.Plan(samples, 25, 2))
        {
            cancel.ThrowIfCancellationRequested();
            if (Audible(samples, block) is var (start, end))
            {
                var pcm = samples[start..end];
                Transcript section;
                try
                {
                    section = pcm.Length < Audio.MinimumSamples ? Transcript.Empty : await speech.TranscribeAsync(pcm, languages, (double)start / Audio.Rate, cancel);
                    recognised = true;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // One bad section must not throw away a whole meeting. The gap stays visible in the text.
                    failure = error;
                    words.Add(new(L10n.T("[Abschnitt nicht erkannt]", "[section not recognised]"), (double)block.CommitStart / Audio.Rate, (double)block.CommitEnd / Audio.Rate));
                    previous = [];
                    progress((double)block.CommitEnd / samples.Length);
                    continue;
                }
                // The last block also owns a time stamp that was rounded beyond its end.
                var upper = block.CommitEnd == samples.Length ? double.MaxValue : (double)block.CommitEnd / Audio.Rate;
                var selection = Seams.Select(section, (double)block.CommitStart / Audio.Rate, upper, previous);
                words.AddRange(selection.Words);
                previous = selection.Window;
            }
            else previous = [];
            progress((double)block.CommitEnd / samples.Length);
        }
        return failure is not null && !recognised ? throw failure : words;
    }

    /// <summary>Skips digital silence at the edges and keeps half a second around soft speech.</summary>
    private static (int, int)? Audible(float[] samples, AudioBlocks.Block block)
    {
        int first = block.CommitStart, last = block.CommitEnd - 1;
        while (first <= last && Math.Abs(samples[first]) < 0.0001f) first++;
        if (first > last) return null;
        while (Math.Abs(samples[last]) < 0.0001f) last--;
        const int padding = Audio.Rate / 2;
        return (first - padding <= block.CommitStart ? block.AudioStart : first - padding,
                last + 1 + padding >= block.CommitEnd ? block.AudioEnd : last + 1 + padding);
    }
}
