using System.Text.Json;
using System.Text.RegularExpressions;

namespace AInauten.Voice;

[Flags]
public enum Modifiers { None = 0, Control = 1, Alt = 2, Shift = 4, Win = 8 }

/// <summary>Key is a Windows virtual-key code. Null means a combination of modifiers only.</summary>
public sealed record Shortcut(int? Key, Modifiers Modifiers)
{
    public static readonly Shortcut Default = new(0x20, Modifiers.Control | Modifiers.Alt);
    public static readonly Shortcut Escape = new(0x1B, Modifiers.None);

    [System.Text.Json.Serialization.JsonIgnore]
    public string Label
    {
        get
        {
            var parts = new List<string>();
            if (Modifiers.HasFlag(Modifiers.Control)) parts.Add(L10n.T("Strg", "Ctrl"));
            if (Modifiers.HasFlag(Modifiers.Win)) parts.Add("Win");
            if (Modifiers.HasFlag(Modifiers.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(Modifiers.Shift)) parts.Add(L10n.T("Umschalt", "Shift"));
            if (Key is { } key) parts.Add(KeyName(key));
            return string.Join(" + ", parts);
        }
    }

    private static string KeyName(int key) => key switch
    {
        0x20 => L10n.T("Leertaste", "Space"),
        0x1B => "Esc",
        0x0D => L10n.T("Eingabe", "Enter"),
        0x09 => "Tab",
        0x08 => L10n.T("Rücktaste", "Backspace"),
        0x2D => L10n.T("Einfg", "Insert"),
        0x2E => L10n.T("Entf", "Delete"),
        0x24 => L10n.T("Pos1", "Home"),
        0x23 => L10n.T("Ende", "End"),
        0x21 => L10n.T("Bild auf", "Page Up"),
        0x22 => L10n.T("Bild ab", "Page Down"),
        0x25 => "←", 0x26 => "↑", 0x27 => "→", 0x28 => "↓",
        0x13 => "Pause",
        0x14 => L10n.T("Feststelltaste", "Caps Lock"),
        >= 0x30 and <= 0x5A => ((char)key).ToString(),
        >= 0x60 and <= 0x69 => "Num " + (key - 0x60),
        >= 0x70 and <= 0x87 => "F" + (key - 0x6F),
        _ => L10n.T("Taste ", "Key ") + key,
    };

    /// <summary>Combinations that would break typing or Windows itself.</summary>
    public string? Problem()
    {
        if (Key is null)
        {
            if (Modifiers is Modifiers.Shift or Modifiers.Win)
                return L10n.T($"{Label} allein stört beim Tippen. Wähle eine andere Kombination.", $"{Label} alone gets in the way of typing. Choose another combination.");
            if (Modifiers == (Modifiers.Control | Modifiers.Alt))
                return L10n.T("Strg + Alt entspricht AltGr und würde @ oder € auslösen. Nimm eine Taste dazu.", "Ctrl + Alt equals AltGr on many keyboards. Add a key.");
            return null;
        }
        if (Modifiers == Modifiers.None && Key is not (>= 0x70 and <= 0x87) and not 0x13)
            return L10n.T("Nimm mindestens Strg, Alt oder Win dazu.", "Add at least Ctrl, Alt or Win.");
        if (Modifiers == Modifiers.Shift && Key is not (>= 0x70 and <= 0x87))
            return L10n.T("Umschalt allein reicht nicht. Nimm Strg, Alt oder Win dazu.", "Shift is not enough. Add Ctrl, Alt or Win.");
        if (Modifiers == Modifiers.Control && (Key is 0x41 or 0x43 or 0x53 or 0x56 or 0x58 or 0x5A)
            || Modifiers == Modifiers.Alt && (Key is 0x09 or 0x73)
            || Modifiers == Modifiers.Win && Key is 0x4C)
            return L10n.T($"{Label} ist in Windows schon belegt.", $"{Label} is already used by Windows.");
        return null;
    }
}

public sealed record ShortcutSet
{
    public List<Shortcut> Hold { get; set; } = [Shortcut.Default];
    public List<Shortcut> HandsFree { get; set; } = [];
    public List<Shortcut> Cancel { get; set; } = [];
    public List<Shortcut> CopyLast { get; set; } = [];
    public List<Shortcut> PasteLast { get; set; } = [];
    public IEnumerable<Shortcut> All() => Hold.Concat(HandsFree).Concat(Cancel).Concat(CopyLast).Concat(PasteLast);
    public ShortcutSet Copy() => new() { Hold = [.. Hold], HandsFree = [.. HandsFree], Cancel = [.. Cancel], CopyLast = [.. CopyLast], PasteLast = [.. PasteLast] };
}

public sealed class Settings
{
    public List<string> Languages { get; set; } = ["de", "en"];
    public ShortcutSet Shortcuts { get; set; } = new();
    public TextStyle DefaultStyle { get; set; } = TextStyle.Cleaned;
    /// <summary>Overrides the per-app choice when set.</summary>
    public TextStyle? ManualStyle { get; set; }
    /// <summary>Keyed by lower-case program file name, for example "outlook.exe".</summary>
    public Dictionary<string, TextStyle> AppStyles { get; set; } = [];
    public bool ClipboardInsertion { get; set; } = true;
    public bool PauseMedia { get; set; } = true;
    public bool HistoryEnabled { get; set; } = true;
    public bool SwissGerman { get; set; }
    public bool UseGpu { get; set; } = true;
    public bool TrayOnly { get; set; }
    public bool AutomaticUpdates { get; set; } = true;
    public bool ShortcutsPaused { get; set; }
    public bool OnboardingComplete { get; set; }
    public bool PracticeCompleted { get; set; }
    /// <summary>"de", "en" or null for the Windows language.</summary>
    public string? InterfaceLanguage { get; set; }
    public string? MicrophoneId { get; set; }
    public bool CloudEnabled { get; set; }
    public string CloudEndpoint { get; set; } = "https://api.openai.com/v1";
    public string CloudModel { get; set; } = "gpt-4.1-mini";

    public TextStyle StyleFor(string? app) =>
        ManualStyle ?? (app is not null && AppStyles.TryGetValue(app.ToLowerInvariant(), out var style) ? style : DefaultStyle);
}

public sealed class DictionaryEntry
{
    public const int MaximumReplacementLength = 16_384;
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Phrase { get; set; } = "";
    public string? Replacement { get; set; }
    public string? SourceId { get; set; }
    public string? SourceFingerprint { get; set; }
    public bool ManuallyModified { get; set; }
}

public sealed class Profile
{
    public int Version { get; set; } = 1;
    public Settings Settings { get; set; } = new();
    public List<DictionaryEntry> Dictionary { get; set; } = [];
    public ImportProvenance? WisprImport { get; set; }
}

/// <summary>Settings and dictionary in one JSON file. Writes go through a temporary file and a rename.</summary>
public sealed class ProfileStore(string path)
{
    public const int MaximumBytes = 8 * 1024 * 1024;
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private readonly Lock gate = new();
    private string UndoPath => Path.Combine(Path.GetDirectoryName(path)!, "wispr-import-undo.json");
    public bool CanUndoImport => File.Exists(UndoPath);

    /// <summary>An unreadable profile is moved aside. The replacement starts with history and clipboard off,
    /// because the previous privacy choice is unknown.</summary>
    public (Profile Profile, bool Recovered) Load()
    {
        lock (gate)
        {
            if (File.Exists(path))
            {
                try { return (Read(path), false); }
                catch (Exception error) when (error is JsonException or VoiceException or NotSupportedException)
                {
                    File.Move(path, Path.Combine(Path.GetDirectoryName(path)!, $"settings-quarantine-{Guid.NewGuid()}.json"));
                }
            }
            var folder = Path.GetDirectoryName(path)!;
            var quarantined = Directory.Exists(folder) && Directory.EnumerateFiles(folder, "settings-quarantine-*.json").Any();
            var profile = new Profile();
            if (quarantined) { profile.Settings.HistoryEnabled = false; profile.Settings.ClipboardInsertion = false; }
            return (profile, quarantined);
        }
    }

    public void Save(Profile profile)
    {
        lock (gate) { Validate(profile); AtomicFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(profile, Json)); }
    }

    public void SaveUndo(Profile before) { lock (gate) AtomicFile.Write(UndoPath, JsonSerializer.SerializeToUtf8Bytes(before, Json)); }

    /// <summary>Restores what an import changed: dictionary, languages, shortcuts and styles. Privacy, cloud and setup stay as they are now.</summary>
    public void UndoImport(Profile current)
    {
        lock (gate)
        {
            var before = Read(UndoPath);
            current.Dictionary = before.Dictionary;
            current.WisprImport = before.WisprImport;
            current.Settings.Languages = before.Settings.Languages;
            current.Settings.Shortcuts = before.Settings.Shortcuts;
            current.Settings.DefaultStyle = before.Settings.DefaultStyle;
            current.Settings.AppStyles = before.Settings.AppStyles;
            Save(current);
            File.Delete(UndoPath);
        }
    }

    /// <summary>An imported file can never switch on a cloud recipient.</summary>
    public static Profile Import(string source)
    {
        var profile = Read(source);
        profile.Settings.CloudEnabled = false;
        return profile;
    }
    public static void Export(Profile profile, string target) => AtomicFile.Write(target, JsonSerializer.SerializeToUtf8Bytes(profile, Json));

    private static Profile Read(string source)
    {
        if (new FileInfo(source).Length > MaximumBytes) throw Invalid();
        var profile = JsonSerializer.Deserialize<Profile>(File.ReadAllBytes(source), Json) ?? throw Invalid();
        Validate(profile);
        return profile;
    }

    /// <summary>For changes that must be checked as a whole before they take effect.</summary>
    public static Profile Copy(Profile profile) => JsonSerializer.Deserialize<Profile>(JsonSerializer.SerializeToUtf8Bytes(profile, Json), Json)!;

    private static VoiceException Invalid() => new("Die Einstellungsdatei ist ungültig.", "The settings file is invalid.");

    public static void Validate(Profile profile)
    {
        var s = profile.Settings;
        // A hand-edited or damaged file can hold null anywhere. Each check runs only when the ones before it passed.
        var valid = profile is { Version: 1, Dictionary: not null } && s is { AppStyles: not null, CloudEndpoint: not null, CloudModel: not null }
            && s.Shortcuts is { Hold: not null, HandsFree: not null, Cancel: not null, CopyLast: not null, PasteLast: not null } && s.Shortcuts.All().All(x => x is not null)
            && profile.Dictionary.All(x => x is { Id: not null, Phrase: not null })
            && profile.WisprImport is null or { SourceIds: not null, AppStyles: not null } && s is { Languages.Count: > 0 and <= 64 }
            && s.Languages.All(x => x is not null && Regex.IsMatch(x, "^[a-z]{2,3}$"))
            && s.Shortcuts.Hold.Count > 0 && s.Shortcuts.All().Count() <= 32
            && s.Shortcuts.All().All(x => x.Key is null ? x.Modifiers != 0 : x.Key is > 0 and < 256)
            && s.AppStyles.Count <= 512 && s.CloudEndpoint.Length <= 2048 && s.CloudModel.Length <= 255
            && profile.Dictionary.Count <= 10_000
            && profile.Dictionary.Select(x => x.Id).Distinct().Count() == profile.Dictionary.Count
            && profile.Dictionary.All(x => !string.IsNullOrWhiteSpace(x.Phrase) && x.Phrase.Length <= 255 && (x.Replacement?.Length ?? 0) <= DictionaryEntry.MaximumReplacementLength);
        if (!valid) throw Invalid();
        if (s.CloudEnabled) CloudRecipient.Normalize(s.CloudEndpoint!);
    }
}

public static class AtomicFile
{
    public static void Write(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(true);
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
