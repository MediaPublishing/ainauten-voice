using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace AInauten.Voice;

public sealed record HistoryEntry(Guid Id, DateTimeOffset Created, string Text, string Original, double Duration, TextStyle Style,
    string? App, string? AppName, bool UsedFallback, bool IsComplete, DeliveryStatus Delivery, bool Favorite = false, DateTimeOffset? Deleted = null)
{
    public int WordCount => Words.Count(Original.Length == 0 ? Text : Original);
}

public sealed record HistoryFilter(string Search = "", DateTimeOffset? Since = null, bool FavoritesOnly = false, bool Trash = false);
public sealed record HistoryPage(IReadOnlyList<HistoryEntry> Entries, int Total);
public sealed record Usage(DateTimeOffset Created, int Words, double Duration, string App, string AppName);
public sealed record DayUsage(DateOnly Date, int Words, int Dictations);
public sealed record AppUsage(string App, string Name, int Words, int Dictations);

public sealed record Statistics(int Words, int Dictations, double Duration, double? WordsPerMinute, int ActiveDays, int Streak,
    IReadOnlyList<DayUsage> Days, IReadOnlyList<AppUsage> Apps)
{
    public static Statistics Calculate(IReadOnlyList<Usage> usage, DateTime now)
    {
        var today = DateOnly.FromDateTime(now);
        var days = usage.GroupBy(x => DateOnly.FromDateTime(x.Created.LocalDateTime)).ToDictionary(x => x.Key, x => new DayUsage(x.Key, x.Sum(y => y.Words), x.Count()));
        // The streak stays alive until the end of a day without a dictation.
        var cursor = days.ContainsKey(today) ? today : today.AddDays(-1);
        var streak = 0;
        while (days.ContainsKey(cursor)) { streak++; cursor = cursor.AddDays(-1); }
        var timed = usage.Where(x => x.Duration > 0).ToList();
        var duration = timed.Sum(x => x.Duration);
        return new(usage.Sum(x => x.Words), usage.Count, duration, duration > 0 ? timed.Sum(x => x.Words) * 60 / duration : null, days.Count, streak,
            [.. Enumerable.Range(-13, 14).Select(x => today.AddDays(x)).Select(x => days.GetValueOrDefault(x) ?? new(x, 0, 0))],
            [.. usage.GroupBy(x => x.App).Select(x => new AppUsage(x.Key, x.Last().AppName, x.Sum(y => y.Words), x.Count())).OrderByDescending(x => x.Words).ThenBy(x => x.Name, StringComparer.Ordinal)]);
    }
}

/// <summary>Local text history. No audio, clipboard content or window titles are stored.</summary>
public sealed class HistoryStore(string path) : IDisposable
{
    private readonly Lock gate = new();
    private SqliteConnection? connection;

    private SqliteConnection Open()
    {
        if (connection is not null) return connection;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 2 }.ToString());
        try
        {
            db.Open();
            var version = Convert.ToInt32(Command(db, "PRAGMA user_version").ExecuteScalar(), CultureInfo.InvariantCulture);
            if (version > 1) throw new VoiceException("Der Verlauf stammt aus einer neueren App-Version. Die Datei bleibt unverändert.", "The history belongs to a newer app version. The file stays unchanged.");
            if (version == 0)
                Command(db, """
                    BEGIN IMMEDIATE;
                    CREATE TABLE dictations (
                      id TEXT PRIMARY KEY NOT NULL, created REAL NOT NULL, text TEXT NOT NULL, original TEXT NOT NULL, duration REAL NOT NULL,
                      style TEXT NOT NULL, app TEXT, app_name TEXT, fallback INTEGER NOT NULL, complete INTEGER NOT NULL, delivery TEXT NOT NULL,
                      favorite INTEGER NOT NULL DEFAULT 0, deleted REAL, words INTEGER NOT NULL, search_text TEXT NOT NULL);
                    CREATE INDEX history_date ON dictations(deleted, created DESC, id DESC);
                    PRAGMA user_version=1;
                    COMMIT;
                    """).ExecuteNonQuery();
            return connection = db;
        }
        catch { db.Dispose(); throw; }
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object? Value)[] values)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    private static double Seconds(DateTimeOffset x) => x.ToUnixTimeMilliseconds() / 1000.0;
    private static DateTimeOffset Date(double x) => DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(x * 1000)).ToLocalTime();

    /// <summary>Inserting the same dictation again never duplicates it or resets its marks.</summary>
    public bool Insert(HistoryEntry e)
    {
        lock (gate)
        {
            using var command = Command(Open(), "INSERT OR IGNORE INTO dictations VALUES ($id,$created,$text,$original,$duration,$style,$app,$name,$fallback,$complete,$delivery,$favorite,$deleted,$words,$search)",
                ("$id", e.Id.ToString()), ("$created", Seconds(e.Created)), ("$text", e.Text), ("$original", e.Original), ("$duration", e.Duration), ("$style", e.Style.ToString()),
                ("$app", e.App), ("$name", e.AppName), ("$fallback", e.UsedFallback ? 1 : 0), ("$complete", e.IsComplete ? 1 : 0), ("$delivery", e.Delivery.ToString()),
                ("$favorite", e.Favorite ? 1 : 0), ("$deleted", e.Deleted is { } deleted ? Seconds(deleted) : null), ("$words", e.WordCount), ("$search", Words.SearchKey(e.Text + "\n" + e.Original)));
            return command.ExecuteNonQuery() > 0;
        }
    }

    public HistoryPage Page(HistoryFilter filter, int limit = 50, int offset = 0)
    {
        lock (gate)
        {
            var where = filter.Trash ? "deleted IS NOT NULL" : "deleted IS NULL";
            if (filter.FavoritesOnly) where += " AND favorite=1";
            if (filter.Since is not null) where += " AND created>=$since";
            var search = Words.SearchKey(filter.Search.Trim());
            if (search.Length > 0) where += @" AND search_text LIKE $search ESCAPE '\'";
            (string, object?)[] values = [("$since", filter.Since is { } since ? Seconds(since) : 0),
                ("$search", "%" + search.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_") + "%"), ("$limit", limit), ("$offset", offset)];
            using var count = Command(Open(), "SELECT COUNT(*) FROM dictations WHERE " + where, values);
            var total = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
            using var select = Command(Open(), "SELECT id,created,text,original,duration,style,app,app_name,fallback,complete,delivery,favorite,deleted FROM dictations WHERE " + where + " ORDER BY created DESC,id DESC LIMIT $limit OFFSET $offset", values);
            using var reader = select.ExecuteReader();
            var entries = new List<HistoryEntry>();
            while (reader.Read())
                entries.Add(new(Guid.Parse(reader.GetString(0)), Date(reader.GetDouble(1)), reader.GetString(2), reader.GetString(3), reader.GetDouble(4), Enum.Parse<TextStyle>(reader.GetString(5)),
                    reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt32(8) != 0, reader.GetInt32(9) != 0,
                    Enum.Parse<DeliveryStatus>(reader.GetString(10)), reader.GetInt32(11) != 0, reader.IsDBNull(12) ? null : Date(reader.GetDouble(12))));
            return new(entries, total);
        }
    }

    public Statistics Statistics(DateTimeOffset? since = null)
    {
        lock (gate)
        {
            using var command = Command(Open(), "SELECT created,words,duration,app,app_name FROM dictations WHERE deleted IS NULL AND complete=1 AND created>=$since", ("$since", since is { } x ? Seconds(x) : 0));
            using var reader = command.ExecuteReader();
            var usage = new List<Usage>();
            while (reader.Read())
                usage.Add(new(Date(reader.GetDouble(0)), reader.GetInt32(1), reader.GetDouble(2), reader.IsDBNull(3) ? "" : reader.GetString(3), reader.IsDBNull(4) ? L10n.T("Andere Apps", "Other apps") : reader.GetString(4)));
            return Voice.Statistics.Calculate(usage, DateTime.Now);
        }
    }

    public void SetFavorite(Guid id, bool value) => Update("UPDATE dictations SET favorite=$value WHERE id=$id", id, value ? 1 : 0);
    public void SetDeleted(Guid id, bool value) => Update("UPDATE dictations SET deleted=$value WHERE id=$id", id, value ? Seconds(DateTimeOffset.Now) : null);
    private void Update(string sql, Guid id, object? value)
    {
        lock (gate) { using var command = Command(Open(), sql, ("$value", value), ("$id", id.ToString())); command.ExecuteNonQuery(); }
    }

    public void Export(string target, bool includeTrash)
    {
        var entries = new List<HistoryEntry>();
        foreach (var trash in includeTrash ? new[] { false, true } : [false])
            for (var offset = 0; ;)
            {
                var page = Page(new(Trash: trash), 500, offset);
                entries.AddRange(page.Entries);
                offset += page.Entries.Count;
                if (page.Entries.Count == 0 || offset >= page.Total) break;
            }
        AtomicFile.Write(target, JsonSerializer.SerializeToUtf8Bytes(new { version = 1, entries }, ProfileStore.Json));
    }

    /// <summary>Closes the file and hands it to the caller, who moves it to the recycle bin.</summary>
    public void Reset(Action<string> recycle)
    {
        lock (gate)
        {
            Dispose();
            if (File.Exists(path)) recycle(path);
        }
    }
    public void Dispose() { lock (gate) { connection?.Dispose(); connection = null; } }
}

public sealed record AudioFileEntry(Guid Id, string Name, string Text, DateTimeOffset Created, string? Source);

/// <summary>Texts of transcribed files. The media itself stays where it is.</summary>
public sealed class AudioFileHistory(string path)
{
    public List<AudioFileEntry> Entries() => File.Exists(path) ? JsonSerializer.Deserialize<List<AudioFileEntry>>(File.ReadAllBytes(path), ProfileStore.Json) ?? [] : [];
    public void Insert(AudioFileEntry entry)
    {
        List<AudioFileEntry> before;
        try { before = Entries(); }
        catch (JsonException) { File.Move(path, path + "." + Guid.NewGuid().ToString("N") + ".damaged"); before = []; }
        Write([entry, .. before.Where(x => x.Id != entry.Id)]);
    }
    public void Remove(Guid id) => Write([.. Entries().Where(x => x.Id != id)]);
    private void Write(List<AudioFileEntry> entries) => AtomicFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(entries, ProfileStore.Json));
}
