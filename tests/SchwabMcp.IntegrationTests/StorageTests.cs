using Microsoft.Data.Sqlite;
using SchwabMcp.Server.Options;
using SchwabMcp.Server.Storage;

namespace SchwabMcp.IntegrationTests;

public sealed class StorageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("schwab-mcp-").FullName;
    private string File => Path.Combine(_folder, "sub", "x.db");
    private Database Open() => new(new ServerOptions { DatabasePath = File });
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_folder, true); }

    [Fact]
    public void Creates_the_folder_and_file_for_the_owner_only_and_keeps_data_when_reopened()
    {
        Open().Execute("INSERT INTO watchlists VALUES ('u', 'Tech', 'AAPL', 1)");
        Assert.Equal("AAPL", Open().Single("SELECT symbols FROM watchlists WHERE name = 'tech'", r => r.GetString(0)));
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, System.IO.File.GetUnixFileMode(File));
    }

    [Fact]
    public void Older_databases_are_upgraded_in_place()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        using (var raw = new SqliteConnection("Data Source=" + File))
        {
            raw.Open();
            using var c = raw.CreateCommand();
            c.CommandText = Database.Migrations[0] + "PRAGMA user_version = 1; INSERT INTO watchlists VALUES ('u', 'Old', 'F', 1);";
            c.ExecuteNonQuery();
        }
        Assert.Equal("F", Open().Single("SELECT symbols FROM watchlists", r => r.GetString(0)));
        Assert.Equal(Database.Migrations.Length.ToString(), Open().Single("PRAGMA user_version", r => r.GetString(0)));
    }

    [Fact]
    public void A_database_from_a_newer_version_is_left_alone()
    {
        Open().Execute("PRAGMA user_version = 999");
        Assert.Contains("newer version", Assert.Throws<InvalidOperationException>(Open).Message);
    }

    [Fact]
    public void An_unusable_path_is_a_configuration_error()
    {
        System.IO.File.WriteAllText(Path.Combine(_folder, "file"), "");
        var ex = Assert.Throws<InvalidOperationException>(() => new Database(new ServerOptions { DatabasePath = Path.Combine(_folder, "file", "x.db") }));
        Assert.Contains("DATABASE_PATH", ex.Message);
    }
}
