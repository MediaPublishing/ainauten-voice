using System.Text.RegularExpressions;
using SherpaOnnx;
using Whisper.net;

namespace AInauten.Voice;

/// <summary>Silero voice activity detection, used only to find pauses.</summary>
internal sealed class SileroActivity : IActivityDetector
{
    private readonly VoiceActivityDetector detector;
    private bool speaking;
    public SileroActivity(string model)
    {
        var config = new VadModelConfig { SampleRate = Audio.Rate, NumThreads = 1 };
        config.SileroVad.Model = model;
        config.SileroVad.Threshold = 0.5f;
        config.SileroVad.MinSilenceDuration = 0.5f;
        config.SileroVad.MinSpeechDuration = 0.2f;
        config.SileroVad.MaxSpeechDuration = 60;
        config.SileroVad.WindowSize = 512;
        detector = new(config, 65);
    }
    public bool Accept(float[] frame)
    {
        detector.AcceptWaveform(frame);
        while (!detector.IsEmpty()) detector.Pop();
        var now = detector.IsSpeechDetected();
        var ended = speaking && !now;
        speaking = now;
        return ended;
    }
    public void Dispose() => detector.Dispose();
}

/// <summary>NVIDIA Parakeet v3 through sherpa-onnx, on the processor.</summary>
public sealed class ParakeetEngine(string folder, string activityModel, WhisperEngine? recovery) : ISpeechEngine, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private OfflineRecognizer? recognizer;
    public int MinimumNaturalSegmentSamples => 0;
    public IActivityDetector CreateActivityDetector() => new SileroActivity(activityModel);

    public async Task PrepareAsync(CancellationToken cancel)
    {
        await gate.WaitAsync(cancel);
        try
        {
            if (recognizer is not null) return;
            // The native library ends the process when a file is missing, so check first.
            string[] files = ["encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt"];
            if (files.Any(x => !File.Exists(Path.Combine(folder, x))) || !File.Exists(activityModel))
                throw new VoiceException("Das Modell für die Spracherkennung fehlt.", "The speech recognition model is missing.");
            await Task.Run(() =>
            {
                var config = new OfflineRecognizerConfig { DecodingMethod = "greedy_search" };
                config.FeatConfig.SampleRate = Audio.Rate;
                config.FeatConfig.FeatureDim = 80;
                config.ModelConfig.Transducer.Encoder = Path.Combine(folder, files[0]);
                config.ModelConfig.Transducer.Decoder = Path.Combine(folder, files[1]);
                config.ModelConfig.Transducer.Joiner = Path.Combine(folder, files[2]);
                config.ModelConfig.Tokens = Path.Combine(folder, files[3]);
                config.ModelConfig.ModelType = "nemo_transducer";
                config.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
                config.ModelConfig.Provider = "cpu";
                var candidate = new OfflineRecognizer(config);
                Decode(candidate, new float[Audio.Rate], 0);
                recognizer = candidate;
            }, cancel);
        }
        finally { gate.Release(); }
    }

    public async Task<Transcript> TranscribeAsync(float[] samples, IReadOnlyList<string> languages, double offset, CancellationToken cancel)
    {
        if (samples.Length < Audio.MinimumSamples) throw new SpeechTooShortException();
        Transcript result;
        await gate.WaitAsync(cancel);
        try
        {
            if (recognizer is null) throw new VoiceException("Die Spracherkennung ist nicht bereit.", "Speech recognition is not ready.");
            result = await Task.Run(() => Decode(recognizer, samples, offset), cancel);
        }
        finally { gate.Release(); }
        if (recovery is null || !recovery.Installed || !LanguageGuess.Contradicts(result.Text, languages)) return result;
        // Parakeet picks the language itself. When it clearly picked one that is not selected, a second model checks the audio.
        Transcript second;
        try { second = await recovery.TranscribeAsync(samples, languages, offset, cancel); }
        catch (Exception error) when (error is not OperationCanceledException) { return result; }
        return second.Words.Count == 0 || LanguageGuess.Contradicts(second.Text, languages) ? result : second;
    }

    private static Transcript Decode(OfflineRecognizer recognizer, float[] samples, double offset)
    {
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(Audio.Rate, samples);
        recognizer.Decode(stream);
        var result = stream.Result;
        return FromTokens(result.Tokens ?? [], result.Timestamps ?? [], result.Durations ?? [], offset);
    }

    internal static Transcript FromTokens(string[] tokens, float[] times, float[] durations, double offset)
    {
        var words = new List<TranscriptWord>();
        string text = "";
        double start = 0, end = 0;
        void Flush() { if (text.Length > 0) words.Add(new(text, offset + start, offset + end)); text = ""; }
        for (var i = 0; i < Math.Min(tokens.Length, times.Length); i++)
        {
            var token = tokens[i].Replace('▁', ' ');
            if (token.Length == 0 || token.StartsWith('<') && token.EndsWith('>')) continue;
            if (char.IsWhiteSpace(token[0])) Flush();
            var piece = token.Trim();
            if (piece.Length == 0) continue;
            if (text.Length == 0) start = times[i];
            text += piece;
            end = times[i] + (i < durations.Length && durations[i] > 0 ? durations[i] : 0.08);
        }
        Flush();
        return new(string.Join(' ', words.Select(x => x.Text)), words);
    }

    public void Dispose() { gate.Wait(); recognizer?.Dispose(); recognizer = null; gate.Release(); }
}

/// <summary>whisper.cpp for the Swiss German beta (large-v3) and as the language check (small).</summary>
public sealed class WhisperEngine(string model, string activityModel, bool swissGerman) : ISpeechEngine, IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private WhisperFactory? factory;
    public bool Installed => File.Exists(model);
    /// <summary>Whisper needs more context than one short phrase.</summary>
    public int MinimumNaturalSegmentSamples => 8 * Audio.Rate;
    public IActivityDetector CreateActivityDetector() => new SileroActivity(activityModel);

    public async Task PrepareAsync(CancellationToken cancel)
    {
        await gate.WaitAsync(cancel);
        try
        {
            if (factory is not null) return;
            if (!Installed || !File.Exists(activityModel)) throw new VoiceException("Das Zusatzmodell für Schweizerdeutsch fehlt.", "The additional Swiss German model is missing.");
            factory = await Task.Run(() => WhisperFactory.FromPath(model), cancel);
        }
        finally { gate.Release(); }
    }

    public async Task<Transcript> TranscribeAsync(float[] samples, IReadOnlyList<string> languages, double offset, CancellationToken cancel)
    {
        if (samples.Length < Audio.MinimumSamples) throw new SpeechTooShortException();
        await PrepareAsync(cancel);
        await gate.WaitAsync(cancel);
        try
        {
            var builder = factory!.CreateBuilder().WithNoContext().WithTokenTimestamps().WithThreads(Math.Clamp(Environment.ProcessorCount / 2, 1, 8));
            builder = swissGerman ? builder.WithLanguage("de") : languages.Count == 1 ? builder.WithLanguage(languages[0]) : builder.WithLanguageDetection();
            await using var processor = builder.Build();
            var words = new List<TranscriptWord>();
            await foreach (var segment in processor.ProcessAsync(samples, cancel))
            {
                if (segment.NoSpeechProbability > 0.8f && segment.Probability < 0.4f) continue;
                words.AddRange(Split(segment, offset, (double)samples.Length / Audio.Rate));
            }
            var text = string.Join(' ', words.Select(x => x.Text));
            if (Loops(text)) throw new VoiceException("Die Erkennung hat sich wiederholt. Bitte sprich den Abschnitt noch einmal.", "Recognition repeated itself. Please say that part again.");
            return new(text, words);
        }
        finally { gate.Release(); }
    }

    /// <summary>Token times can be missing for multi-byte pieces, so words are spread over the segment in proportion to their length.</summary>
    private static IEnumerable<TranscriptWord> Split(SegmentData segment, double offset, double duration)
    {
        var words = Regex.Split(segment.Text.Trim(), @"\s+").Where(x => x.Length > 0).ToList();
        if (words.Count == 0 || Regex.IsMatch(segment.Text.Trim(), @"^[\[(*♪].*[\])*♪]$")) yield break;
        double start = Math.Min(segment.Start.TotalSeconds, duration), end = Math.Clamp(segment.End.TotalSeconds, start, duration);
        double total = words.Sum(x => x.Length + 1), position = 0;
        foreach (var word in words)
        {
            var from = start + (end - start) * position / total;
            position += word.Length + 1;
            yield return new(word, offset + from, offset + start + (end - start) * position / total);
        }
    }

    /// <summary>A phrase of six or more words four times in a row is a decoder loop, not speech.</summary>
    internal static bool Loops(string text)
    {
        var words = Words.Sequence(text);
        for (var length = 6; length <= Math.Min(20, words.Count / 4); length++)
            for (var start = 0; start + length * 4 <= words.Count; start++)
                if (Enumerable.Range(1, 3).All(n => words.GetRange(start, length).SequenceEqual(words.GetRange(start + n * length, length)))) return true;
        return false;
    }

    public void Dispose() { gate.Wait(); factory?.Dispose(); factory = null; gate.Release(); }
}
