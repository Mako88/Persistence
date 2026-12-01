using Dapper;
using Microsoft.Data.Sqlite;
using Persistence.Config;
using Persistence.Data;
using Persistence.Store;

namespace Persistence.Tests;

/// <summary>
/// <see cref="TestDatabase.Cleanup"/> leaves nothing behind. On 2026-11-29 ~2.9 GB of leaked -wal/-shm sidecars
/// filled the /tmp tmpfs shared by everyone on home: tests that open a raw connection with Foreign Keys=False use
/// a pool Cleanup never cleared, so those connections stayed open and kept their WAL files.
/// </summary>
[Collection(nameof(FragmentStoreStaticsCollection))]
public sealed class TestDatabaseTests
{
    private static IEnumerable<string> Left(string db) =>
        Directory.GetFiles(Path.GetDirectoryName(db)!, Path.GetFileName(db) + "*");

    /// <summary>Files this process still holds open under <paramref name="db"/>'s name, deleted or not (Linux only):
    /// an unlinked file a pooled connection keeps open still takes its space until the process exits.</summary>
    private static IEnumerable<string> HeldOpen(string db) =>
        new DirectoryInfo("/proc/self/fd").GetFiles()
            .Select(fd => { try { return fd.LinkTarget ?? ""; } catch (IOException) { return ""; } })
            .Where(target => target.StartsWith(db, StringComparison.Ordinal));

    [Fact]
    public async Task Cleanup_RemovesTheDatabaseAndItsSidecars_EvenWithARawForeignKeysOffConnectionPooled()
    {
        // Red if Cleanup deletes only the .db file (sidecars left), or clears only the Foreign Keys=True pool (the raw
        // connection stays open, holding its deleted files' space).
        var db = Path.Combine(Path.GetTempPath(), $"testdb-{Guid.NewGuid():N}.db");
        var config = new AppConfig { PeerName = "Arden" };
        config.DatabasePath = db;
        var store = await FragmentStore.OpenAsync(config);
        await store.AddAsync("Personal", "a fragment, so the WAL has something in it", null, 0.5f, null, [], false);

        await using (var raw = new SqliteConnection($"Data Source={db};Foreign Keys=False;"))
        {
            await raw.OpenAsync();
            await raw.ExecuteAsync("UPDATE ContextFragments SET Importance = 0.6");
        }

        Assert.Contains(db + "-wal", Left(db));

        TestDatabase.Cleanup(db);

        Assert.Empty(Left(db));
        if (OperatingSystem.IsLinux())
        {
            Assert.Empty(HeldOpen(db));
        }
    }
}
