namespace AInauten.Voice;

/// <summary>Only the practice dictation stops by itself after a pause.</summary>
public sealed class PracticePause
{
    private double? lastVoice;
    public bool ShouldStop(float level, double elapsed)
    {
        if (level >= 0.07f) lastVoice = elapsed;
        return elapsed >= 15 || elapsed >= 3 && lastVoice is { } voice && elapsed - voice >= 2;
    }
}

/// <summary>Runs finished recordings one after another, so a new dictation can start while the previous one is processed.</summary>
public sealed class DictationQueue
{
    /// <summary>768 MB of waiting audio, measured as 16 kHz float samples.</summary>
    public const long MaximumSamples = 768L * 1024 * 1024 / sizeof(float);
    private readonly Lock gate = new();
    private Task tail = Task.CompletedTask;
    private int waiting;
    private long samples;
    public int Waiting => Volatile.Read(ref waiting);
    public bool HasCapacity => Interlocked.Read(ref samples) < MaximumSamples;

    public Task Enqueue(long sampleCount, Func<Task> work)
    {
        Interlocked.Increment(ref waiting);
        Interlocked.Add(ref samples, sampleCount);
        lock (gate) return tail = Run(tail);

        async Task Run(Task previous)
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            try { await work(); }
            finally { Interlocked.Decrement(ref waiting); Interlocked.Add(ref samples, -sampleCount); }
        }
    }
}
