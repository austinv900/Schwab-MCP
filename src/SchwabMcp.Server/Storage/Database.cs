using Microsoft.Data.Sqlite;
using SchwabMcp.Server.Options;

namespace SchwabMcp.Server.Storage;

/// <summary>Opens the SQLite file and keeps its schema up to date.</summary>
public sealed class Database
{
    // Append only: each entry runs once, and user_version records how many have run.
    internal static readonly string[] Migrations =
    [
        """
        CREATE TABLE connections (
            user_id TEXT PRIMARY KEY, secrets TEXT NOT NULL, login_expires INTEGER NOT NULL);
        CREATE TABLE grants (
            id TEXT PRIMARY KEY, user_id TEXT NOT NULL, client_name TEXT NOT NULL, scopes TEXT NOT NULL, max_order_cost TEXT,
            refresh_hash TEXT NOT NULL, previous_hash TEXT, rotated_at INTEGER NOT NULL, expires INTEGER NOT NULL);
        CREATE INDEX grants_user ON grants (user_id);
        CREATE TABLE watchlists (
            user_id TEXT NOT NULL, name TEXT NOT NULL COLLATE NOCASE, symbols TEXT NOT NULL, updated INTEGER NOT NULL,
            PRIMARY KEY (user_id, name));
        CREATE TABLE scans (
            user_id TEXT NOT NULL, name TEXT NOT NULL COLLATE NOCASE, definition TEXT NOT NULL, updated INTEGER NOT NULL,
            PRIMARY KEY (user_id, name));
        CREATE TABLE alerts (
            id INTEGER PRIMARY KEY AUTOINCREMENT, user_id TEXT NOT NULL, definition TEXT NOT NULL, status TEXT NOT NULL,
            created INTEGER NOT NULL, checked INTEGER, triggered INTEGER, message TEXT);
        CREATE INDEX alerts_user ON alerts (user_id, status);
        CREATE TABLE order_log (
            id INTEGER PRIMARY KEY AUTOINCREMENT, user_id TEXT NOT NULL, time INTEGER NOT NULL, account TEXT NOT NULL,
            action TEXT NOT NULL, input TEXT NOT NULL, request TEXT NOT NULL, status TEXT NOT NULL, order_id TEXT, detail TEXT, idempotency_key TEXT);
        CREATE UNIQUE INDEX order_log_key ON order_log (user_id, idempotency_key) WHERE idempotency_key IS NOT NULL;
        """,
        """
        CREATE TABLE webhooks (
            id TEXT PRIMARY KEY, user_id TEXT NOT NULL, target TEXT NOT NULL, events TEXT NOT NULL, created INTEGER NOT NULL,
            last_attempt INTEGER, last_result TEXT);
        CREATE INDEX webhooks_user ON webhooks (user_id);
        CREATE TABLE deliveries (
            id INTEGER PRIMARY KEY AUTOINCREMENT, webhook_id TEXT NOT NULL, user_id TEXT NOT NULL, event_id TEXT NOT NULL, body TEXT NOT NULL,
            created INTEGER NOT NULL, attempts INTEGER NOT NULL DEFAULT 0, next_attempt INTEGER NOT NULL);
        CREATE INDEX deliveries_due ON deliveries (next_attempt);
        CREATE TABLE order_watch (user_id TEXT PRIMARY KEY, since INTEGER NOT NULL);
        CREATE TABLE order_states (
            user_id TEXT NOT NULL, order_id TEXT NOT NULL, status TEXT NOT NULL, filled TEXT NOT NULL, entered INTEGER NOT NULL,
            PRIMARY KEY (user_id, order_id));
        CREATE TABLE login_notices (user_id TEXT PRIMARY KEY, expires INTEGER NOT NULL, told TEXT NOT NULL);
        """,
    ];

    private readonly string _connectionString;

    public Database(ServerOptions options)
    {
        var path = Path.GetFullPath(options.DatabasePath);
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Invalid configuration: DATABASE_PATH can't be created at {path}.", ex);
        }
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = true, DefaultTimeout = 15 }.ToString();
        Migrate();
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    private void Migrate()
    {
        using var db = Open();
        Run(db, "PRAGMA journal_mode = WAL");
        var version = Convert.ToInt32(Scalar(db, "PRAGMA user_version"));
        if (version > Migrations.Length)
            throw new InvalidOperationException("The database was created by a newer version of this server. Update the server, or use another DATABASE_PATH.");
        for (; version < Migrations.Length; version++)
        {
            using var tx = db.BeginTransaction();
            Run(db, Migrations[version]);
            Run(db, $"PRAGMA user_version = {version + 1}");
            tx.Commit();
        }
    }

    public SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    public int Execute(string sql, params (string Name, object? Value)[] args)
    {
        using var db = Open();
        return Run(db, sql, args);
    }

    /// <summary>Runs all of these or none.</summary>
    public void Transact(IEnumerable<Statement> statements)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        foreach (var s in statements) Run(db, s.Sql, s.Args);
        tx.Commit();
    }

    public T? Single<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args) where T : class =>
        Query(sql, map, args).FirstOrDefault();

    public List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var db = Open();
        using var command = Command(db, sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(map(reader));
        return rows;
    }

    private static int Run(SqliteConnection db, string sql, params (string, object?)[] args)
    {
        using var command = Command(db, sql, args);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var command = Command(db, sql);
        return command.ExecuteScalar();
    }

    private static SqliteCommand Command(SqliteConnection db, string sql, params (string Name, object? Value)[] args)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
}

public sealed record Statement(string Sql, params (string Name, object? Value)[] Args);

internal static class ReaderExtensions
{
    public static string? Text(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    public static DateTimeOffset Time(this SqliteDataReader r, int i) => DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(i));
    public static DateTimeOffset? TimeOrNull(this SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.Time(i);
}
