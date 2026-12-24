using System.Diagnostics;
using LLama;
using LLama.Common;
using LLama.Native;

namespace AInauten.Voice;

/// <summary>Embedded llama.cpp with one model. No server process and no network access.</summary>
public sealed class LocalFormatter(string modelPath, Func<bool> useGpu) : ITextFormatter, IDisposable
{
    private const string Instruction = """
        Du bearbeitest ausschließlich den aktuellen Diktatabschnitt. Ändere ausschließlich Großschreibung, Satzzeichen und Absatzumbrüche. Entferne nur eindeutige Fülllaute wie äh oder ähm. Alle anderen Wörter müssen exakt in derselben Reihenfolge bleiben: keine Korrektur, Übersetzung, Zusammenfassung oder neuen Wörter. Behalte die Sprache des Diktats bei. Kontext ist nur zum Verständnis: gib ihn niemals erneut aus. Antworte nur mit dem bearbeiteten Abschnitt.
        Beachte die deutsche Groß-/Kleinschreibung: Satzanfänge, Nomen und tatsächliche Eigennamen groß; gewöhnliche Bindewörter, Pronomen, Adjektive und Adverbien im Satz klein. Schreibe die persönliche Anrede du, dir, dich und dein im Satz immer klein. Erhalte die Höflichkeitsanrede Sie. Satzzeichen der Erkennung können bloße Sprechpausen sein: verbinde grammatisch zusammengehörige Satzfragmente, entferne dafür falsche Punkte und setze passende Kommas. Erhalte echte vollständige Sätze und Fragen. Ein Nebensatz mit indem, was, weil oder wenn gehört zum Hauptsatz. Trenne aufgezählte Begriffe mit Kommas. Setze bei einem Themenwechsel einen Absatz, in längeren Erklärungen etwa nach drei bis vier vollständigen Sätzen. Ein Abschnittsende ist nicht automatisch ein Satzende.
        Beispiele: einen Neuen Mac → einen neuen Mac; Über Nacht auf Am Laufen → über Nacht auf am Laufen; MIT dem Team → mit dem Team. Eigennamen bleiben erhalten: Frau Klein, OpenAI, am MIT.
        """;
    private const int ContextSize = 4096;
    private const int BatchSize = 512;
    private const int DraftWords = 12;
    private static readonly Lock NativeGate = new();
    private static bool nativeConfigured;

    private readonly SemaphoreSlim gate = new(1, 1);
    private LLamaWeights? weights;
    private LLamaContext? context;
    private int prefixLength;
    private bool disposed;
    /// <summary>True when layers run on a graphics card.</summary>
    public bool OnGpu { get; private set; }
    public TimeSpan LastDuration { get; private set; }

    /// <summary>The native library can be chosen once per process, before any model call.</summary>
    private static void ConfigureNative(bool gpu)
    {
        lock (NativeGate)
        {
            if (nativeConfigured) return;
            nativeConfigured = true;
            NativeLibraryConfig.All.WithCuda(false).WithVulkan(gpu).WithAutoFallback(true).WithLogCallback((_, _) => { });
        }
    }

    public async Task PrepareAsync(CancellationToken cancel)
    {
        await gate.WaitAsync(cancel);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (context is not null) return;
            if (!File.Exists(modelPath)) throw new VoiceException("Das Modell für die Textoptimierung fehlt.", "The text optimisation model is missing.");
            await Task.Run(() =>
            {
                var gpu = useGpu();
                ConfigureNative(gpu);
                try { Load(gpu ? 99 : 0); }
                catch (Exception) when (gpu) { Unload(); Load(0); }
            }, cancel);
        }
        finally { gate.Release(); }
    }

    private void Load(int gpuLayers)
    {
        var threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        var parameters = new ModelParams(modelPath)
        {
            ContextSize = ContextSize, BatchSize = BatchSize, UBatchSize = 256, GpuLayerCount = gpuLayers, Threads = threads, BatchThreads = threads,
        };
        weights = LLamaWeights.LoadFromFile(parameters);
        context = weights.CreateContext(parameters);
        OnGpu = gpuLayers > 0 && NativeApi.llama_supports_gpu_offload();
        // The instruction is identical for every section. It stays in the model memory and is evaluated only once.
        var prefix = context.Tokenize("<|im_start|>system\n" + Instruction + "<|im_end|>\n<|im_start|>user\n", false, true);
        Evaluate(prefix, 0, TimeSpan.FromMinutes(3), Stopwatch.StartNew(), CancellationToken.None);
        prefixLength = prefix.Length;
    }

    private void Unload()
    {
        context?.Dispose(); context = null;
        weights?.Dispose(); weights = null;
    }

    public async Task<string> FormatAsync(string text, TextStyle style, string previous, IReadOnlyList<string> vocabulary, CancellationToken cancel)
    {
        if (style == TextStyle.Original || string.IsNullOrWhiteSpace(text)) return text;
        text = FormattingRules.NormalizeSpacing(text);
        if (!FormattingRules.NeedsModel(text, style)) return text;
        await gate.WaitAsync(cancel);
        try
        {
            if (context is null) throw new VoiceException("Die Textoptimierung ist nicht bereit.", "Text optimisation is not ready.");
            var watch = Stopwatch.StartNew();
            var output = await Task.Run(() => Generate(text, style, previous, vocabulary, watch, cancel), cancel);
            LastDuration = watch.Elapsed;
            return ParagraphLayout.Apply(FormattingRules.Validate(output, text, vocabulary), style);
        }
        finally { gate.Release(); }
    }

    private string Generate(string text, TextStyle style, string previous, IReadOnlyList<string> vocabulary, Stopwatch watch, CancellationToken cancel)
    {
        var limit = TimeSpan.FromSeconds(OnGpu ? 8 : 20);
        var slots = FormattingRules.Slots(text, vocabulary);
        var constraint = new WordingConstraint(slots);
        // Several short "sentences" are often breathing pauses. Show the same words without those full stops.
        var shown = Sentences.Split(text).Count > 1
            ? string.Concat(slots.Select(x => x.Variants[0] + (x.Separator.StartsWith('.') ? " " : x.Separator))).Trim()
            : text.Trim();
        var kind = style switch { TextStyle.Email => "Absätze für eine E-Mail", TextStyle.Chat => "kurze Chat-Absätze", _ => "lesbare Sätze" };
        var prompt = $"Stil: {kind}.\nWortschatzhinweise, keine zwingende Großschreibung: {string.Join(", ", vocabulary.Take(32))}\nVorherige Sätze, nur Kontext: {Clean(previous)}\nAktueller Abschnitt:\n{Clean(shown)}<|im_end|>\n<|im_start|>assistant\n";
        var tokens = context!.Tokenize(prompt, false, true);
        var maximum = Math.Min(1024, text.Length / 2 + 96);
        if (prefixLength + tokens.Length + maximum + DraftWords * 6 >= ContextSize) throw FormattingRules.Rejected();
        var native = context.NativeHandle;
        native.MemorySequenceRemove(LLamaSeqId.Zero, prefixLength, -1);
        var position = prefixLength;
        var row = Evaluate(tokens, position, limit, watch, cancel);
        position += tokens.Length;

        var output = new List<byte>();
        for (var step = 0; step < maximum; step++)
        {
            cancel.ThrowIfCancellationRequested();
            // One step can add a whole draft, so the room is checked in tokens.
            if (watch.Elapsed > limit || position + 42 >= ContextSize) throw TimedOut();
            if (Choose(native.GetLogitsIth(row), constraint) is not { } chosen) return System.Text.Encoding.UTF8.GetString([.. output]);
            Append(chosen);
            // The result is almost always the recognised text. Check several of its tokens in one pass and keep those the model agrees with.
            var draft = context.Tokenize(constraint.Remainder(DraftWords), false, false);
            var batch = new LLamaBatch();
            batch.Add(chosen, position, LLamaSeqId.Zero, true);
            for (var i = 0; i < Math.Min(draft.Length, 40); i++) batch.Add(draft[i], position + 1 + i, LLamaSeqId.Zero, true);
            if (context.Decode(batch) != DecodeResult.Ok) throw TimedOut();
            position++;
            row = 0;
            for (var i = 0; i < batch.TokenCount - 1; i++)
            {
                if (Choose(native.GetLogitsIth(row), constraint) is not { } expected || expected != draft[i]) break;
                Append(expected);
                position++;
                row++;
            }
            native.MemorySequenceRemove(LLamaSeqId.Zero, position, -1);
        }
        throw TimedOut();

        void Append(LLamaToken token)
        {
            var piece = Piece(token);
            constraint.Advance(piece);
            output.AddRange(piece);
        }
    }

    /// <summary>Most likely token that keeps the wording. Null when the model ends a complete section.</summary>
    private LLamaToken? Choose(Span<float> logits, WordingConstraint constraint)
    {
        var vocabulary = context!.Vocab;
        var end = vocabulary.EOT ?? vocabulary.EOS;
        // Usually one of the first candidates fits. The full scan is the slow, complete path.
        for (var limit = 32; ; limit = logits.Length)
        {
            foreach (var index in Best(logits, limit))
            {
                var token = (LLamaToken)index;
                if (token == end || token == vocabulary.EOS) { if (constraint.Complete) return null; continue; }
                if (constraint.Accepts(Piece(token))) return token;
            }
            if (limit == logits.Length) return constraint.Complete ? null : throw FormattingRules.Rejected();
        }
    }

    private static int[] Best(Span<float> logits, int count)
    {
        if (count >= logits.Length)
        {
            var values = logits.ToArray();
            var all = Enumerable.Range(0, values.Length).ToArray();
            Array.Sort(values, all);
            Array.Reverse(all);
            return all;
        }
        var queue = new PriorityQueue<int, float>(count + 1);
        for (var i = 0; i < logits.Length; i++)
        {
            if (queue.Count < count) queue.Enqueue(i, logits[i]);
            else if (queue.TryPeek(out _, out var lowest) && logits[i] > lowest) queue.EnqueueDequeue(i, logits[i]);
        }
        var result = new int[queue.Count];
        for (var i = result.Length - 1; i >= 0; i--) result[i] = queue.Dequeue();
        return result;
    }

    private byte[] Piece(LLamaToken token)
    {
        Span<byte> buffer = stackalloc byte[256];
        var length = (int)weights!.NativeHandle.TokenToSpan(token, buffer, 0, false);
        return length <= buffer.Length ? buffer[..length].ToArray() : [];
    }

    /// <summary>Returns the row of the last token in the final batch, where the next logits are.</summary>
    private int Evaluate(LLamaToken[] tokens, int start, TimeSpan limit, Stopwatch watch, CancellationToken cancel)
    {
        var row = 0;
        for (var offset = 0; offset < tokens.Length; offset += BatchSize)
        {
            cancel.ThrowIfCancellationRequested();
            if (watch.Elapsed > limit) throw TimedOut();
            var batch = new LLamaBatch();
            var end = Math.Min(tokens.Length, offset + BatchSize);
            for (var i = offset; i < end; i++) row = batch.Add(tokens[i], start + i, LLamaSeqId.Zero, i == tokens.Length - 1);
            if (context!.Decode(batch) != DecodeResult.Ok) throw TimedOut();
        }
        return row;
    }

    /// <summary>Dictated text must not be read as control tokens of the chat format.</summary>
    private static string Clean(string text) => text.Replace("<|", "< |");
    private static VoiceException TimedOut() => new("Die Textoptimierung hat zu lange gedauert.", "Text optimisation took too long.");

    public void Dispose()
    {
        gate.Wait();
        disposed = true;
        Unload();
        gate.Release();
    }
}
