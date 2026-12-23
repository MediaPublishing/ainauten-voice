using System.Diagnostics;
using AInauten.Voice;
using SherpaOnnx;

// Runs the real models on synthetic speech. Usage: <model folder> <voice folder> [--swiss]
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

var vad = models.PathOf("silero_vad_v5.onnx");
using var fallback = new WhisperEngine(models.FileOf(ModelGroups.Languages), vad, false);
using var speech = new ParakeetEngine(models.Folder("parakeet"), vad, fallback);
using var formatter = new LocalFormatter(models.FileOf(ModelGroups.Formatter), () => false);
var failures = 0;

float[] Speak(string voice, string text)
{
    var folder = Directory.GetDirectories(args[1], $"*{voice}*").Single();
    var config = new OfflineTtsConfig();
    config.Model.Vits.Model = Directory.GetFiles(folder, "*.onnx").Single();
    config.Model.Vits.Tokens = Path.Combine(folder, "tokens.txt");
    config.Model.Vits.DataDir = Path.Combine(folder, "espeak-ng-data");
    config.Model.NumThreads = 2;
    using var tts = new OfflineTts(config);
    var audio = tts.Generate(text, 1.0f, 0);
    var (samples, rate) = (audio.Samples, audio.SampleRate);
    var output = new float[(long)samples.Length * Audio.Rate / rate];
    for (var i = 0; i < output.Length; i++)
    {
        var position = (double)i * rate / Audio.Rate;
        var index = Math.Min((int)position, samples.Length - 2);
        output[i] = (float)(samples[index] + (samples[index + 1] - samples[index]) * (position - index));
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

async Task Dictate(string name, string voice, string text, string[] languages, TextStyle style, double limit)
{
    var samples = Speak(voice, text);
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
    Console.WriteLine($"\n[{(passed ? "ok" : "FAILED")}] {name}: {result.Duration:0.0} s audio, {clock.Elapsed.TotalSeconds:0.0} s wait, word error rate {wer:P1}, fallback {result.UsedFallback}");
    Console.WriteLine("  recognised: " + result.Original);
    Console.WriteLine("  output:     " + result.Text.ReplaceLineEndings(" / "));
}

var prepare = Stopwatch.StartNew();
await speech.PrepareAsync(default);
Console.WriteLine($"\nspeech model ready after {prepare.Elapsed.TotalSeconds:0.0} s");
prepare.Restart();
await formatter.PrepareAsync(default);
Console.WriteLine($"text model ready after {prepare.Elapsed.TotalSeconds:0.0} s, processors {Environment.ProcessorCount}");

const string German = "Hallo zusammen. Ich habe mir gestern den neuen Entwurf angesehen und finde ihn richtig gut. Bitte schick mir bis Freitag noch die fehlenden Zahlen, damit wir die Präsentation fertig machen können.";
const string English = "Hello everyone. I looked at the new draft yesterday and I really like it. Please send me the missing numbers by Friday so that we can finish the presentation.";
await Dictate("German short", "de_DE", "Ich komme morgen etwas später, weil der Zug nicht fährt.", ["de", "en"], TextStyle.Cleaned, 0.1);
await Dictate("German original", "de_DE", German, ["de", "en"], TextStyle.Original, 0.1);
await Dictate("German cleaned", "de_DE", German, ["de", "en"], TextStyle.Cleaned, 0.1);
await Dictate("English email", "en_US", English, ["de", "en"], TextStyle.Email, 0.1);
await Dictate("German long", "de_DE", string.Join(' ', Enumerable.Repeat(German + " Danach besprechen wir die nächsten Schritte im Team und verteilen die Aufgaben für den kommenden Monat.", 3)), ["de"], TextStyle.Cleaned, 0.1);

var file = Speak("de_DE", string.Join(' ', Enumerable.Repeat(German, 5)));
var watch = Stopwatch.StartNew();
var segments = await MeetingTranscription.RunAsync(file, MeetingSource.File, speech, ["de"], _ => { }, default);
var rate = ErrorRate(string.Join(' ', Enumerable.Repeat(German, 5)), string.Join(' ', segments.Select(x => x.Text)));
if (rate > 0.1) failures++;
Console.WriteLine($"\n[{(rate <= 0.1 ? "ok" : "FAILED")}] file: {file.Length / Audio.Rate} s audio in {watch.Elapsed.TotalSeconds:0.0} s, {segments.Count} segments, word error rate {rate:P1}");

if (swiss)
{
    using var engine = new WhisperEngine(models.FileOf(ModelGroups.SwissGerman), vad, true);
    var samples = Speak("de_DE", German);
    watch.Restart();
    var transcript = await engine.TranscribeAsync(samples, ["de"], 0, default);
    var wer = ErrorRate(German, transcript.Text);
    if (wer > 0.1) failures++;
    Console.WriteLine($"\n[{(wer <= 0.1 ? "ok" : "FAILED")}] Swiss German model on standard German: {samples.Length / Audio.Rate} s audio in {watch.Elapsed.TotalSeconds:0.0} s, word error rate {wer:P1}\n  {transcript.Text}");
}
return failures;
