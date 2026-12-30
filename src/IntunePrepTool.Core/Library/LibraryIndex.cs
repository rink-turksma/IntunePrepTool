using System.Globalization;
using Microsoft.Data.Sqlite;

namespace IntunePrepTool.Core.Library;

public enum LibrarySort { Name, Version, Publisher, Organization }
public sealed record IndexUpdate(long Revision, DateTime SyncedUtc, int Changed, int Removed, bool Rebuilt);
public sealed record LibraryPage(long Revision, DateTime SyncedUtc, int Total, IReadOnlyList<LibraryEntry> Entries);

/// <summary>Rebuildable local metadata cache. Only the verified catalog supplies package information.</summary>
public sealed class LibraryIndex
{
    private readonly Guid _id;
    private readonly string _folder;
    internal string DatabasePath => Path.Combine(_folder, "index.db");

    static LibraryIndex()
    {
        // The portable Windows app uses the OS SQLite engine. Linux test runners use libsqlite3.
        if (OperatingSystem.IsWindows()) SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        else SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
    }

    public LibraryIndex(Guid libraryId) : this(libraryId,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IntunePrepTool", "Library")) { }

    internal LibraryIndex(Guid libraryId, string cacheRoot)
    {
        if (libraryId == Guid.Empty || !Path.IsPathFullyQualified(cacheRoot)) throw new ArgumentException("Invalid local index location.");
        _id = libraryId;
        _folder = Path.Combine(cacheRoot, libraryId.ToString("D"));
    }

    private void CheckLocation()
    {
        if (OperatingSystem.IsWindows() && (_folder.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(_folder)!).DriveType is not (DriveType.Fixed or DriveType.Removable)))
            throw new IOException("The index requires a local disk.");
        // A redirected cache must never turn into a live database on a share.
        for (var dir = new DirectoryInfo(_folder); dir != null; dir = dir.Parent)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The index folder cannot be a link.");
        if (new FileInfo(DatabasePath).LinkTarget != null)
            throw new IOException("The index cannot be a link.");
    }

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 3
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        return command;
    }

    private (long Revision, DateTime SyncedUtc) State(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = Command(db, tx, "SELECT library_id, revision, synced, format FROM cache_state WHERE id = 1");
        using var reader = cmd.ExecuteReader();
        if (!reader.Read() || reader.GetString(0) != _id.ToString("D") || reader.GetInt64(3) != 1 ||
            reader.GetInt64(1) < 0 || !DateTime.TryParseExact(reader.GetString(2), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var time))
            throw new InvalidDataException("This index does not match the library.");
        return (reader.GetInt64(1), time);
    }

    private static LibraryEntry Entry(SqliteDataReader reader)
    {
        if (!Guid.TryParse(reader.GetString(0), out var id)) throw new InvalidDataException("Invalid package ID in index.");
        string? Value(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
        return new(id, reader.GetString(1), Value(2), Value(3), Value(4));
    }

    /// <summary>Keep a working index on errors. Only replace a missing, invalid or corrupt database.</summary>
    public IndexUpdate Synchronize(LibrarySnapshot snapshot, CancellationToken token = default)
    {
        if (snapshot.LibraryId != _id) throw new InvalidDataException("Wrong library for this index.");
        token.ThrowIfCancellationRequested();
        CheckLocation();
        var relative = Path.GetRelativePath(snapshot.Folder, _folder);
        if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("The index must be outside the library.");
        Directory.CreateDirectory(_folder);
        // Serializes local refresh and replacement across processes. This never locks the library itself.
        using var writer = new FileStream(Path.Combine(_folder, "refresh.lock"), FileMode.OpenOrCreate,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        if (File.Exists(DatabasePath))
        {
            try { return Apply(DatabasePath, snapshot, false, token); }
            catch (InvalidDataException) { }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 1 or 11 or 26) { } // schema, corrupt, not a database
        }

        var temp = Path.Combine(_folder, $"{Guid.NewGuid():N}.tmp");
        try
        {
            var update = Apply(temp, snapshot, true, token);
            token.ThrowIfCancellationRequested();
            File.Move(temp, DatabasePath, overwrite: true);
            return update;
        }
        finally { File.Delete(temp); }
    }

    private IndexUpdate Apply(string path, LibrarySnapshot snapshot, bool fresh, CancellationToken token)
    {
        using var db = Connect(path, fresh ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite);
        using var tx = db.BeginTransaction();
        var previous = new Dictionary<Guid, LibraryEntry>();
        if (fresh)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE cache_state (id INTEGER PRIMARY KEY, library_id TEXT NOT NULL, revision INTEGER NOT NULL,
                    synced TEXT NOT NULL, format INTEGER NOT NULL);
                CREATE TABLE packages (id TEXT PRIMARY KEY, name TEXT NOT NULL, version TEXT, publisher TEXT,
                    organization TEXT, search_key TEXT NOT NULL);
                CREATE INDEX by_name ON packages(name COLLATE NOCASE, id);
                """);
            schema.ExecuteNonQuery();
        }
        else
        {
            using var check = Command(db, tx, "PRAGMA quick_check(1)");
            if (!Equals(check.ExecuteScalar(), "ok")) throw new InvalidDataException("Damaged library index.");
            var state = State(db, tx);
            if (state.Revision > snapshot.Revision) throw new IOException("The local index already contains a later revision. Refresh the library.");
            using var select = Command(db, tx, "SELECT id, name, version, publisher, organization FROM packages");
            using var rows = select.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var entry = Entry(rows);
                previous.Add(entry.PackageId, entry);
            }
        }

        var changed = 0;
        using var write = Command(db, tx, """
            INSERT OR REPLACE INTO packages (id,name,version,publisher,organization,search_key)
            VALUES ($id,$name,$version,$publisher,$org,$key)
            """);
        foreach (var key in new[] { "$id", "$name", "$version", "$publisher", "$org", "$key" })
            write.Parameters.Add(key, SqliteType.Text);
        foreach (var id in snapshot.PackageIds)
        {
            token.ThrowIfCancellationRequested();
            var entry = snapshot.Summaries.GetValueOrDefault(id) ?? new LibraryEntry(id, id.ToString("D"));
            if (previous.Remove(id, out var cached) && cached == entry) continue;
            write.Parameters["$id"].Value = id.ToString("D");
            write.Parameters["$name"].Value = entry.Name;
            write.Parameters["$version"].Value = (object?)entry.Version ?? DBNull.Value;
            write.Parameters["$publisher"].Value = (object?)entry.Publisher ?? DBNull.Value;
            write.Parameters["$org"].Value = (object?)entry.Organization ?? DBNull.Value;
            write.Parameters["$key"].Value = string.Join('\n', entry.Name, entry.Version, entry.Publisher, entry.Organization).ToUpperInvariant();
            write.ExecuteNonQuery();
            changed++;
        }
        using var remove = Command(db, tx, "DELETE FROM packages WHERE id = $id");
        var keyToRemove = remove.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in previous.Keys)
        {
            token.ThrowIfCancellationRequested();
            keyToRemove.Value = id.ToString("D");
            remove.ExecuteNonQuery();
        }
        var now = DateTime.UtcNow;
        using var save = Command(db, tx, "INSERT OR REPLACE INTO cache_state VALUES (1,$library,$revision,$time,1)");
        save.Parameters.AddWithValue("$library", _id.ToString("D"));
        save.Parameters.AddWithValue("$revision", snapshot.Revision);
        save.Parameters.AddWithValue("$time", now.ToString("O", CultureInfo.InvariantCulture));
        save.ExecuteNonQuery();
        using var allow = Command(db, tx, "DROP TABLE IF EXISTS offline_block");
        allow.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return new(snapshot.Revision, now, changed, previous.Count, fresh);
    }

    // Keep a known rejection across restarts. Only a verified sync can enable reads again.
    public void BlockOffline()
    {
        CheckLocation();
        if (!File.Exists(DatabasePath)) return;
        using var db = Connect(DatabasePath, SqliteOpenMode.ReadWrite);
        using var tx = db.BeginTransaction();
        using var block = Command(db, tx, "CREATE TABLE IF NOT EXISTS offline_block (id INTEGER)");
        block.ExecuteNonQuery();
        tx.Commit();
    }

    private (long Revision, DateTime SyncedUtc) ReadableState(SqliteConnection db, SqliteTransaction tx)
    {
        using var check = Command(db, tx, "SELECT 1 FROM sqlite_master WHERE name='offline_block'");
        if (check.ExecuteScalar() != null) throw new UnauthorizedAccessException("Reconnect to verify library access.");
        return State(db, tx);
    }

    public (string[] Organizations, string[] Publishers) Filters()
    {
        CheckLocation();
        using var db = Connect(DatabasePath, SqliteOpenMode.ReadOnly);
        using var tx = db.BeginTransaction(deferred: true);
        ReadableState(db, tx);
        string[] Values(string column)
        {
            using var cmd = Command(db, tx, $"SELECT DISTINCT {column} FROM packages WHERE {column} <> '' ORDER BY {column} COLLATE NOCASE");
            using var reader = cmd.ExecuteReader();
            var values = new List<string>();
            while (reader.Read()) values.Add(reader.GetString(0));
            return values.ToArray();
        }
        return (Values("organization"), Values("publisher"));
    }

    /// <summary>Queries the local database only. An empty organization matches unscoped packages.</summary>
    public LibraryPage Search(string? text = null, LibrarySort sort = LibrarySort.Name, bool descending = false,
        int offset = 0, int limit = 100, string? organization = null, string? publisher = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        CheckLocation();
        var column = sort switch
        {
            LibrarySort.Name => "name", LibrarySort.Version => "version", LibrarySort.Publisher => "publisher",
            LibrarySort.Organization => "organization", _ => throw new ArgumentOutOfRangeException(nameof(sort))
        };
        using var db = Connect(DatabasePath, SqliteOpenMode.ReadOnly);
        using var tx = db.BeginTransaction(deferred: true);
        var state = ReadableState(db, tx);
        var term = text?.Trim().ToUpperInvariant() ?? "";
        var conditions = new List<string>();
        if (term.Length > 0) conditions.Add("instr(search_key, $term) > 0");
        if (organization != null) conditions.Add("coalesce(organization,'') = $org");
        if (publisher != null) conditions.Add("publisher = $publisher");
        var where = conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
        using var count = Command(db, tx, "SELECT count(*) FROM packages" + where);
        using var select = Command(db, tx, "SELECT id, name, version, publisher, organization FROM packages" + where +
            $" ORDER BY {column} COLLATE NOCASE {(descending ? "DESC" : "ASC")}, id LIMIT $limit OFFSET $offset");
        foreach (var cmd in new[] { count, select })
        {
            if (term.Length > 0) cmd.Parameters.AddWithValue("$term", term);
            if (organization != null) cmd.Parameters.AddWithValue("$org", organization);
            if (publisher != null) cmd.Parameters.AddWithValue("$publisher", publisher);
        }
        select.Parameters.AddWithValue("$limit", limit);
        select.Parameters.AddWithValue("$offset", offset);
        var total = Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
        var entries = new List<LibraryEntry>();
        using var rows = select.ExecuteReader();
        while (rows.Read()) entries.Add(Entry(rows));
        return new(state.Revision, state.SyncedUtc, total, entries);
    }
}
