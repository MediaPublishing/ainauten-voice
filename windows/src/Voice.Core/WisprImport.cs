using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace AInauten.Voice;

/// <summary>What the last import set, so a later one updates its own values and leaves local changes alone.</summary>
public sealed class ImportProvenance
{
    public HashSet<string> SourceIds { get; set; } = [];
    public List<string>? Languages { get; set; }
    public ShortcutSet? Shortcuts { get; set; }
    public TextStyle? DefaultStyle { get; set; }
    public Dictionary<string, TextStyle> AppStyles { get; set; } = [];
}

public sealed class ImportPreview
{
    public int Words { get; set; }
    public int Replacements { get; set; }
    public int Snippets { get; set; }
    public int Invalid { get; set; }
    public int UnsupportedShortcuts { get; set; }
    public List<string> Languages { get; set; } = [];
    public ShortcutSet? Shortcuts { get; set; }
    public TextStyle? DefaultStyle { get; set; }
    public Dictionary<string, TextStyle> AppStyles { get; } = [];
    internal List<DictionaryEntry> Rows { get; } = [];
}

public sealed record ImportResult(int Imported, int Updated, int Preserved);

/// <summary>Reads the dictionary and settings of an installed Wispr Flow. The source is opened read-only.</summary>
public sealed partial class WisprImport(string folder)
{
    public static string DefaultFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Wispr Flow");
    private string Database => Path.Combine(folder, "flow.sqlite");
    private string Config => Path.Combine(folder, "config.json");
    public bool Available => File.Exists(Database) && File.Exists(Config);

    private static readonly Dictionary<string, string> Apps = new()
    {
        ["Slack"] = "slack.exe", ["Microsoft Teams"] = "ms-teams.exe", ["Microsoft Outlook"] = "outlook.exe",
        ["Superhuman"] = "superhuman.exe", ["WhatsApp"] = "whatsapp.exe", ["WeChat"] = "weixin.exe", ["Messenger"] = "messenger.exe",
    };

    public ImportPreview Preview()
    {
        if (!Available)
            throw new VoiceException("Auf diesem PC wurden keine Wispr-Flow-Daten gefunden.", "No Wispr Flow data was found on this PC.");
        var preview = new ImportPreview();
        for (var attempt = 0; ; attempt++)
        {
            try { ReadDictionary(preview); break; }
            catch (SqliteException) when (attempt < 2) { preview.Rows.Clear(); preview.Words = preview.Replacements = preview.Snippets = preview.Invalid = 0; Thread.Sleep(150); }
            catch (SqliteException) { throw new VoiceException("Die Wispr-Flow-Datenbank ist gerade belegt. Beende Wispr Flow und versuche es erneut.", "The Wispr Flow database is busy. Quit Wispr Flow and try again."); }
        }
        try { ReadPreferences(preview); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new VoiceException("Die Wispr-Einstellungen haben ein unbekanntes Format. Es wurde nichts importiert.", "The Wispr settings have an unknown format. Nothing was imported.");
        }
        return preview;
    }

    private void ReadDictionary(ImportPreview preview)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1 }.ToString());
        db.Open();
        using var columns = db.CreateCommand();
        columns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Dictionary') WHERE name IN ('id','phrase','replacement','isDeleted','isSnippet','replacementHtml')";
        if (Convert.ToInt32(columns.ExecuteScalar()) != 6)
            throw new VoiceException("Das Wispr-Wörterbuch hat ein unbekanntes Format. Es wurde nichts importiert.", "The Wispr dictionary has an unknown format. Nothing was imported.");
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id,phrase,replacement,isDeleted,isSnippet,replacementHtml FROM Dictionary ORDER BY id";
        using var reader = command.ExecuteReader();
        string? Text(int index) => reader.IsDBNull(index) ? null : Convert.ToString(reader.GetValue(index), System.Globalization.CultureInfo.InvariantCulture);
        bool Flag(int index) => Text(index) is not (null or "0" or "");
        while (reader.Read())
        {
            if (Flag(3)) continue;
            if (Flag(4) || !string.IsNullOrEmpty(Text(5))) { preview.Snippets++; continue; }
            string? id = Text(0), phrase = Text(1), replacement = Text(2) is { Length: > 0 } value ? value : null;
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(phrase) || phrase.Length > 255 || replacement?.Length > DictionaryEntry.MaximumReplacementLength) { preview.Invalid++; continue; }
            if (replacement is null) preview.Words++; else preview.Replacements++;
            preview.Rows.Add(new() { Phrase = phrase, Replacement = replacement, SourceId = "wispr:" + id, SourceFingerprint = Fingerprint(phrase, replacement) });
        }
    }

    /// <summary>Identity, transcripts, account and cloud fields are never read.</summary>
    private void ReadPreferences(ImportPreview preview)
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(Config));
        var user = json.RootElement.GetProperty("prefs").GetProperty("user");
        if (user.TryGetProperty("selectedLanguages", out var languages) && languages.ValueKind == JsonValueKind.Array)
            preview.Languages = [.. languages.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Split('-')[0]).Where(x => LanguagePattern().IsMatch(x)).Distinct()];
        if (user.TryGetProperty("shortcuts", out var shortcuts) && shortcuts.ValueKind == JsonValueKind.Object)
        {
            var set = new ShortcutSet { Hold = [] };
            foreach (var binding in shortcuts.EnumerateObject())
            {
                var target = (binding.Value.ValueKind == JsonValueKind.String ? binding.Value.GetString() : null) switch
                {
                    "ptt" => set.Hold, "popo" => set.HandsFree, "dismiss" => set.Cancel, "copy_last_text" => set.CopyLast, "paste_last_text" => set.PasteLast, _ => null,
                };
                if (target is null) continue;
                if (DecodeShortcut(binding.Name) is { } shortcut && (target == set.Cancel || shortcut.Problem() is null)) target.Add(shortcut);
                else preview.UnsupportedShortcuts++;
            }
            if (set.Hold.Count > 0) preview.Shortcuts = set;
        }
        preview.DefaultStyle = user.TryGetProperty("defaultTranscriptionFormat", out var format) && format.ValueKind == JsonValueKind.String ? format.GetString() switch
        {
            "Apply AI formatting" => TextStyle.Cleaned,
            "Verbatim" or "No AI formatting" => TextStyle.Original,
            "Casual messaging" => TextStyle.Chat,
            _ => null,
        } : null;
        if (user.TryGetProperty("userVoices", out var voices) && voices.ValueKind == JsonValueKind.Object)
            foreach (var voice in voices.EnumerateObject())
            {
                TextStyle? style = voice.Name switch { "email" => TextStyle.Email, "work" or "personal" => TextStyle.Chat, "other" => TextStyle.Cleaned, _ => null };
                if (style is null || voice.Value.ValueKind != JsonValueKind.Object || !voice.Value.TryGetProperty("source", out var source) || source.ToString() != "builtIn"
                    || !voice.Value.TryGetProperty("appNames", out var names) || names.ValueKind != JsonValueKind.Array) continue;
                foreach (var name in names.EnumerateArray()) if (Apps.TryGetValue(name.ToString(), out var app)) preview.AppStyles[app] = style.Value;
            }
    }

    [GeneratedRegex("^[a-z]{2,3}$")]
    private static partial Regex LanguagePattern();

    /// <summary>Key codes joined by "+", as Windows virtual-key codes.</summary>
    internal static Shortcut? DecodeShortcut(string binding)
    {
        var codes = new List<int>();
        foreach (var part in binding.Split('+')) if (int.TryParse(part, out var code) && code is > 0 and < 256) codes.Add(code); else return null;
        var modifiers = Modifiers.None;
        int? key = null;
        foreach (var code in codes)
        {
            var modifier = code switch
            {
                0x10 or 0xA0 or 0xA1 => Modifiers.Shift, 0x11 or 0xA2 or 0xA3 => Modifiers.Control,
                0x12 or 0xA4 or 0xA5 => Modifiers.Alt, 0x5B or 0x5C => Modifiers.Win, _ => Modifiers.None,
            };
            if (modifier != Modifiers.None) modifiers |= modifier;
            else if (key is null) key = code;
            else return null;
        }
        return key is null && modifiers == Modifiers.None ? null : new(key, modifiers);
    }

    internal static string Fingerprint(string phrase, string? replacement) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { phrase.Normalize(), replacement ?? "" })));
    private static (string, string) Content(DictionaryEntry x) => (x.Phrase.Normalize().ToLowerInvariant(), x.Replacement ?? "");

    public static ImportResult Apply(ImportPreview preview, Profile profile)
    {
        var history = profile.WisprImport ??= new();
        int imported = 0, updated = 0, preserved = 0;
        var known = profile.Dictionary.Select(Content).ToHashSet();
        foreach (var row in preview.Rows)
        {
            var existing = profile.Dictionary.FirstOrDefault(x => x.SourceId == row.SourceId);
            if (existing is not null)
            {
                if (existing.ManuallyModified) preserved++;
                else if (existing.SourceFingerprint != row.SourceFingerprint)
                {
                    (existing.Phrase, existing.Replacement, existing.SourceFingerprint) = (row.Phrase, row.Replacement, row.SourceFingerprint);
                    updated++;
                }
            }
            // An entry that was imported before and removed here stays removed.
            else if (history.SourceIds.Contains(row.SourceId!)) { if (!known.Contains(Content(row))) preserved++; }
            else if (known.Add(Content(row)))
            {
                profile.Dictionary.Add(new() { Phrase = row.Phrase, Replacement = row.Replacement, SourceId = row.SourceId, SourceFingerprint = row.SourceFingerprint });
                imported++;
            }
            history.SourceIds.Add(row.SourceId!);
        }
        var (settings, defaults) = (profile.Settings, new Settings());
        if (preview.Languages.Count > 0 && settings.Languages.SequenceEqual(history.Languages ?? defaults.Languages)) { settings.Languages = [.. preview.Languages]; history.Languages = [.. preview.Languages]; }
        if (preview.Shortcuts is { } shortcuts && settings.Shortcuts.All().SequenceEqual((history.Shortcuts ?? defaults.Shortcuts).All())) { settings.Shortcuts = shortcuts.Copy(); history.Shortcuts = shortcuts.Copy(); }
        if (preview.DefaultStyle is { } style && settings.DefaultStyle == (history.DefaultStyle ?? defaults.DefaultStyle)) { settings.DefaultStyle = style; history.DefaultStyle = style; }
        foreach (var (app, value) in preview.AppStyles)
        {
            TextStyle? current = settings.AppStyles.TryGetValue(app, out var x) ? x : null, before = history.AppStyles.TryGetValue(app, out var y) ? y : null;
            if (current == before) { settings.AppStyles[app] = value; history.AppStyles[app] = value; }
        }
        return new(imported, updated, preserved);
    }
}
