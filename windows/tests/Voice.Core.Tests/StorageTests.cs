using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AInauten.Voice.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("voice-test").FullName;
    private string At(string name) => Path.Combine(folder, name);
    public void Dispose() => Directory.Delete(folder, true);

    private sealed class Secrets : Dictionary<string, string>, ISecretStore
    {
        public string? Read(string name) => TryGetValue(name, out var x) ? x : null;
        public void Write(string name, string? value) { if (value is null) Remove(name); else this[name] = value; }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> work) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel) => Task.FromResult(work(request));
    }

    private static FeedbackReport Feedback(string text = "Bitte mehr Tastenkürzel 👋", string contact = "") => FeedbackReport.Create(new(0, 1, 2), new(10, 0, 26100, 0), "app", "user_feedback", text, contact);

    [Fact]
    public void Feedback_contains_only_the_agreed_fields()
    {
        var json = System.Text.Json.JsonDocument.Parse(Feedback().ToJson()).RootElement;
        Assert.Equal("architecture build code component events frames osVersion platform reportID schema userInput version", string.Join(' ', json.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal)));
        Assert.Equal("contact description", string.Join(' ', json.GetProperty("userInput").EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal)));
        Assert.Equal(("102", "10.0.26100", "windows"), (json.GetProperty("build").GetString(), json.GetProperty("osVersion").GetString(), json.GetProperty("platform").GetString()));
        Assert.True(FeedbackReport.FitsDescription(new('ü', 1000)));
        Assert.False(FeedbackReport.FitsDescription(new('ü', 1001)));
        Assert.True(FeedbackReport.ValidContact(" name@example.com "));
        Assert.True(FeedbackReport.ValidContact(""));
        Assert.False(FeedbackReport.ValidContact("name@example"));
        Assert.False(FeedbackReport.ValidContact("a@example.com\nb"));
        // For the contract check against the real inbox code.
        if (Environment.GetEnvironmentVariable("VOICE_REPORT") is { Length: > 0 } path) File.WriteAllText(path, Feedback(contact: "name@example.com").ToJson());
    }

    [Fact]
    public async Task Feedback_counts_as_sent_only_with_a_matching_receipt()
    {
        var report = Feedback();
        var calls = 0;
        HttpResponseMessage Reply(HttpStatusCode code, string body = "{}") => new(code) { Content = new StringContent(body) };
        FeedbackClient Client(Func<HttpResponseMessage> reply) => new(new Handler(request =>
        {
            calls++;
            Assert.Equal("https://voice.ainauten.com/api/reports", request.RequestUri!.ToString());
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            Assert.Equal(report.ToJson(), request.Content.ReadAsStringAsync().Result);
            return reply();
        }));
        await Client(() => Reply(HttpStatusCode.Accepted, $$"""{"reportID":"{{report.ReportID}}","accepted":true,"state":"received"}""")).SendAsync(report, default);
        Func<HttpResponseMessage>[] failures =
        [
            () => Reply(HttpStatusCode.Accepted, $$"""{"reportID":"{{Guid.NewGuid()}}","accepted":true,"state":"received"}"""), () => Reply(HttpStatusCode.OK, "<html>"), () => Reply(HttpStatusCode.OK),
            () => Reply(HttpStatusCode.TooManyRequests), () => Reply(HttpStatusCode.BadRequest), () => Reply(HttpStatusCode.Found), () => throw new HttpRequestException(), () => throw new TaskCanceledException(),
        ];
        foreach (var failure in failures) await Assert.ThrowsAsync<VoiceException>(() => Client(failure).SendAsync(report, default));
        Assert.Equal(1 + failures.Length, calls);
    }

    [Fact]
    public void Profile_round_trips_and_a_broken_file_is_kept()
    {
        var store = new ProfileStore(At("settings.json"));
        var (profile, _) = store.Load();
        profile.Settings.AppStyles["outlook.exe"] = TextStyle.Email;
        profile.Dictionary.Add(new() { Phrase = "Nauti" });
        store.Save(profile);
        Assert.Equal(TextStyle.Email, store.Load().Profile.Settings.StyleFor("OUTLOOK.EXE"));
        File.WriteAllText(At("settings.json"), "{kaputt");
        var (recovered, wasRecovered) = store.Load();
        Assert.True(wasRecovered);
        Assert.False(recovered.Settings.HistoryEnabled);
        Assert.Single(Directory.GetFiles(folder, "settings-quarantine-*"));
    }

    [Fact]
    public void Imported_profile_cannot_enable_the_cloud()
    {
        var profile = new Profile();
        profile.Settings.CloudEnabled = true;
        ProfileStore.Export(profile, At("export.json"));
        Assert.False(ProfileStore.Import(At("export.json")).Settings.CloudEnabled);
    }

    [Fact]
    public void History_search_marks_and_export()
    {
        using var history = new HistoryStore(At("history.sqlite"));
        HistoryEntry Entry(string text, double days = 0) => new(Guid.NewGuid(), DateTimeOffset.Now.AddDays(-days), text, text, 10, TextStyle.Cleaned, "outlook.exe", "Outlook", false, true, DeliveryStatus.Confirmed);
        var first = Entry("Grüße aus Zürich 100%");
        Assert.True(history.Insert(first));
        Assert.False(history.Insert(first));
        history.Insert(Entry("Etwas anderes", 1));
        Assert.Equal(first.Id, Assert.Single(history.Page(new("zurich 100%")).Entries).Id);
        Assert.Empty(history.Page(new("100_")).Entries);
        history.SetFavorite(first.Id, true);
        Assert.Equal(1, history.Page(new(FavoritesOnly: true)).Total);
        var statistics = history.Statistics();
        Assert.Equal((2, 2, 14), (statistics.Dictations, statistics.Streak, statistics.Days.Count));
        history.SetDeleted(first.Id, true);
        Assert.Equal(1, history.Page(new()).Total);
        Assert.Equal(1, history.Page(new(Trash: true)).Total);
        history.Export(At("export.json"), true);
        Assert.Contains("Zürich", File.ReadAllText(At("export.json")));
        history.Reset(File.Delete);
        Assert.Equal(0, history.Page(new()).Total);
    }

    [Fact]
    public async Task Cloud_needs_approval_and_keeps_the_wording()
    {
        var secrets = new Secrets { [CloudRecipient.Key] = "k" };
        string? body = null;
        var handler = new Handler(request =>
        {
            body = request.Content!.ReadAsStringAsync().Result;
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"Hallo, Welt.\"}}]}") };
        });
        var formatter = new CloudFormatter("https://api.example.com/v1/", "m", secrets, handler);
        await Assert.ThrowsAsync<VoiceException>(() => formatter.FormatAsync("hallo welt", TextStyle.Cleaned, "", [], default));
        Assert.Null(body);
        CloudRecipient.Approve(secrets, "https://api.example.com/v1");
        Assert.Equal("Hallo, Welt.", await formatter.FormatAsync("hallo welt", TextStyle.Cleaned, "", [], default));
        await Assert.ThrowsAnyAsync<VoiceException>(() => formatter.FormatAsync("hallo mond", TextStyle.Cleaned, "", [], default));
        Assert.Throws<VoiceException>(() => CloudRecipient.Normalize("http://example.com"));
        Assert.Throws<VoiceException>(() => CloudRecipient.Normalize("https://a:b@example.com"));
        Assert.Equal("http://localhost:8080/v1", CloudRecipient.Normalize("http://localhost:8080/v1/"));
    }

    [Fact]
    public async Task Models_resume_and_reject_wrong_files()
    {
        var data = RandomNumberGenerator.GetBytes(3000);
        var file = new ModelFile("a/model.bin", "https://example.com/model.bin", Convert.ToHexStringLower(SHA256.HashData(data)), data.Length, "speech");
        long? from = null;
        var bad = false;
        var handler = new Handler(request =>
        {
            from = request.Headers.Range?.Ranges.First().From;
            var start = (int)(from ?? 0);
            var content = new ByteArrayContent(bad ? new byte[3000 - start] : data[start..]);
            if (from is not null) content.Headers.ContentRange = new(start, data.Length - 1, data.Length);
            return new(from is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = content };
        });
        var store = new ModelStore(folder, new(1, [file]), handler);
        Directory.CreateDirectory(At("a"));
        File.WriteAllBytes(At("a/model.bin.partial"), data[..1000]);
        Assert.False(store.Installed("speech"));
        await store.InstallAsync(["speech"], (_, _, _) => { }, default);
        Assert.Equal(1000, from);
        Assert.True(store.Installed("speech"));
        store.Remove("speech");
        bad = true;
        await Assert.ThrowsAsync<VoiceException>(() => store.InstallAsync(["speech"], (_, _, _) => { }, default));
        Assert.False(store.Installed("speech"));
    }

    [Fact]
    public void Wispr_import_updates_its_own_values_only()
    {
        void Source(string rows)
        {
            File.Delete(At("flow.sqlite"));
            using var db = new SqliteConnection($"Data Source={At("flow.sqlite")};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE Dictionary(id TEXT, phrase TEXT, replacement TEXT, isDeleted INT, isSnippet INT, replacementHtml TEXT); INSERT INTO Dictionary VALUES " + rows;
            command.ExecuteNonQuery();
        }
        File.WriteAllText(At("config.json"), """
            {"prefs":{"user":{"selectedLanguages":["de","en-US","!!"],"shortcuts":{"162+91":"ptt","17+16+32":"popo","999":"dismiss"},"defaultTranscriptionFormat":"Verbatim",
             "userVoices":{"email":{"source":"builtIn","appNames":["Microsoft Outlook","Foo"]},"work":{"source":"custom","appNames":["Slack"]}}}}}
            """);
        Source("('1','nauti','Nauti',0,0,''),('2','weg','x',1,0,''),('3','sig','lang',0,1,''),('4','Reto',NULL,0,0,NULL),('5',' ',NULL,0,0,NULL)");
        var import = new WisprImport(folder);
        var profile = new Profile();
        var preview = import.Preview();
        Assert.Equal((1, 1, 1, 1, 1), (preview.Words, preview.Replacements, preview.Snippets, preview.Invalid, preview.UnsupportedShortcuts));
        Assert.Equal(new(2, 0, 0), WisprImport.Apply(preview, profile));
        Assert.Equal(["de", "en"], profile.Settings.Languages);
        Assert.Equal(new Shortcut(null, Modifiers.Control | Modifiers.Win), profile.Settings.Shortcuts.Hold[0]);
        Assert.Equal(TextStyle.Original, profile.Settings.DefaultStyle);
        Assert.Equal(TextStyle.Email, profile.Settings.AppStyles["outlook.exe"]);
        Assert.False(profile.Settings.AppStyles.ContainsKey("slack.exe"));

        profile.Dictionary.RemoveAll(x => x.Phrase == "Reto");
        profile.Settings.DefaultStyle = TextStyle.Chat;
        Source("('1','nauti','NAUTI',0,0,''),('4','Reto',NULL,0,0,NULL)");
        Assert.Equal(new(0, 1, 1), WisprImport.Apply(import.Preview(), profile));
        Assert.Equal("NAUTI", Assert.Single(profile.Dictionary).Replacement);
        Assert.Equal(TextStyle.Chat, profile.Settings.DefaultStyle);
    }

    [Theory]
    [InlineData("""{"version":1,"settings":null}""")]
    [InlineData("""{"version":1,"settings":{"appStyles":null}}""")]
    [InlineData("""{"version":1,"settings":{"shortcuts":{"hold":[null]}}}""")]
    [InlineData("""{"version":1,"settings":{"shortcuts":{"copyLast":null}}}""")]
    [InlineData("""{"version":1,"dictionary":[null]}""")]
    [InlineData("""{"version":1,"dictionary":null}""")]
    public void Null_values_are_set_aside_instead_of_ending_the_start(string json)
    {
        var place = Path.Combine(folder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(place);
        File.WriteAllText(Path.Combine(place, "settings.json"), json);
        Assert.True(new ProfileStore(Path.Combine(place, "settings.json")).Load().Recovered);
    }

    [Fact]
    public void Manifest_is_pinned()
    {
        var files = ModelManifest.Bundled().Files;
        Assert.All(files, x => { Assert.Equal(64, x.Sha256.Length); Assert.True(x.Size > 0); Assert.DoesNotContain("/main/", x.Url); Assert.StartsWith("https://", x.Url); });
        Assert.Equal(4, files.Select(x => x.Group).Distinct().Count());
    }
}
