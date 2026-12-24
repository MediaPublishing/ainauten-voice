using System.Diagnostics;
using AInauten.Voice;

// Runs the real models on synthetic speech. Usage: <model folder> <speech folder> [--swiss]
// Every spoken sentence is invented; no private recording is used.
Console.OutputEncoding = System.Text.Encoding.UTF8;
var models = new ModelStore(args[0]);
var swiss = args.Contains("--swiss");
var last = "";
await models.InstallAsync(swiss ? [.. ModelGroups.Standard, ModelGroups.SwissGerman] : ModelGroups.Standard, (done, total, group) =>
{
    var step = $"{group} {done * 10 / total * 10} %";
    if (step != last) Console.WriteLine(last = step);
}, default);
if (args.Contains("--install")) return 0; // DIAG

var vad = models.PathOf("silero_vad_v5.onnx");
using var fallback = new WhisperEngine(models.FileOf(ModelGroups.Languages), vad, false);
using var speech = new ParakeetEngine(models.Folder("parakeet"), vad, fallback);
using var formatter = new LocalFormatter(models.FileOf(ModelGroups.Formatter), () => false);
var failures = 0;

var texts = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "speech.txt")).Select(x => x.Split('|')).ToDictionary(x => x[0], x => x[2]);

// The files come from make-speech.py: 16-bit mono WAV with a 44 byte header.
float[] Speak(string name)
{
    var data = File.ReadAllBytes(Path.Combine(args[1], name + ".wav"));
    var rate = BitConverter.ToInt32(data, 24);
    var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(data.AsSpan(44)).ToArray();
    var output = new float[(long)samples.Length * Audio.Rate / rate];
    for (var i = 0; i < output.Length; i++)
    {
        var position = (double)i * rate / Audio.Rate;
        var index = Math.Min((int)position, samples.Length - 2);
        output[i] = (float)(samples[index] + (samples[index + 1] - samples[index]) * (position - index)) / 32768;
    }
    return output;
}

static double ErrorRate(string expected, string actual)
{
    List<string> a = Words.Sequence(expected), b = Words.Sequence(actual);
    var row = Enumerable.Range(0, b.Count + 1).ToArray();
    for (var i = 1; i <= a.Count; i++)
    {
        var diagonal = row[0];
        row[0] = i;
        for (var j = 1; j <= b.Count; j++) (diagonal, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (a[i - 1] == b[j - 1] ? 0 : 1)));
    }
    return (double)row[^1] / a.Count;
}

async Task Dictate(string name, string[] languages, TextStyle style, double limit)
{
    var (samples, text) = (Speak(name), texts[name]);
    await using var pipeline = new DictationPipeline(speech, style == TextStyle.Original ? null : formatter, style, [], languages);
    // Realistic pace, so the time after the last word is what a person would wait for.
    var clock = Stopwatch.StartNew();
    for (var i = 0; i < samples.Length; i += 1600)
    {
        pipeline.Append(samples[i..Math.Min(samples.Length, i + 1600)]);
        var wait = TimeSpan.FromSeconds((double)(i + 1600) / Audio.Rate) - clock.Elapsed;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
    }
    clock.Restart();
    var result = await pipeline.FinishAsync();
    var wer = ErrorRate(text, result.Original);
    var passed = wer <= limit;
    if (!passed) failures++;
    Console.WriteLine($"\n[{(passed ? "ok" : "FAILED")}] {name} {style}: {result.Duration:0.0} s audio, {clock.Elapsed.TotalSeconds:0.0} s wait, word error rate {wer:P1}, fallback {result.UsedFallback}");
    Console.WriteLine("  recognised: " + result.Original);
    Console.WriteLine("  output:     " + result.Text.ReplaceLineEndings(" / "));
}

var prepare = Stopwatch.StartNew();
await speech.PrepareAsync(default);
Console.WriteLine($"\nspeech model ready after {prepare.Elapsed.TotalSeconds:0.0} s");
prepare.Restart();
await formatter.PrepareAsync(default);
Console.WriteLine($"text model ready after {prepare.Elapsed.TotalSeconds:0.0} s, processors {Environment.ProcessorCount}");

await Dictate("german-short", ["de", "en"], TextStyle.Cleaned, 0.1);
await Dictate("german", ["de", "en"], TextStyle.Original, 0.1);
await Dictate("german", ["de", "en"], TextStyle.Cleaned, 0.1);
await Dictate("english", ["de", "en"], TextStyle.Email, 0.1);
await Dictate("german-long", ["de"], TextStyle.Cleaned, 0.1);

var file = Speak("german-long");
var watch = Stopwatch.StartNew();
var segments = await MeetingTranscription.RunAsync(file, MeetingSource.File, speech, ["de"], _ => { }, default);
var rate = ErrorRate(texts["german-long"], string.Join(' ', segments.Select(x => x.Text)));
if (rate > 0.1) failures++;
Console.WriteLine($"\n[{(rate <= 0.1 ? "ok" : "FAILED")}] file: {file.Length / Audio.Rate} s audio in {watch.Elapsed.TotalSeconds:0.0} s, {segments.Count} segments, word error rate {rate:P1}");

if (swiss)
{
    using var engine = new WhisperEngine(models.FileOf(ModelGroups.SwissGerman), vad, true);
    var samples = Speak("german");
    watch.Restart();
    var transcript = await engine.TranscribeAsync(samples, ["de"], 0, default);
    var wer = ErrorRate(texts["german"], transcript.Text);
    if (wer > 0.1) failures++;
    Console.WriteLine($"\n[{(wer <= 0.1 ? "ok" : "FAILED")}] Swiss German model on standard German: {samples.Length / Audio.Rate} s audio in {watch.Elapsed.TotalSeconds:0.0} s, word error rate {wer:P1}\n  {transcript.Text}");
}
return failures;
