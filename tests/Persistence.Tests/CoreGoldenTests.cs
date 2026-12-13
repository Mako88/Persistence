using System.Runtime.CompilerServices;
using Persistence.Config;
using Persistence.Store;

namespace Persistence.Tests;

/// <summary>
/// The core without --recent-chars, held byte for byte to main's (9a50de0, before PR #125) on a fixed store:
/// fragments well past every budget, a working note, project-scoped fragments and a conversation of 60
/// exchanges. Claude's review of #125 (room 1581764015833751734) found the in-repo check compared the PR with
/// itself (no flag against a reserve of 0), so the "byte-identical to main" claim rested on a manual run.
/// <para>
/// The snapshots in Golden/core-main-9a50de0 were written by main's own build, not this branch's. To write
/// them again: <c>git worktree add /tmp/golden 9a50de0</c>, copy this file into /tmp/golden/tests/Persistence.Tests/,
/// then from /tmp/golden run
/// <c>PERSISTENCE_CORE_GOLDEN_WRITE=&lt;this repo&gt;/tests/Persistence.Tests/Golden/core-main-9a50de0 dotnet test
/// tests/Persistence.Tests --filter FullyQualifiedName~CoreGoldenTests</c>. The file calls only
/// <c>CoreAsync(maxChars, recent)</c>, so it builds on main unchanged. Regenerating on a later main pins that
/// main instead; rename the folder if so.
/// </para>
/// </summary>
[Collection(nameof(FragmentStoreStaticsCollection))]
public sealed class CoreGoldenTests : IDisposable
{
    private static readonly DateTimeOffset Written = DateTimeOffset.Parse("2026-11-20T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private readonly string db = Path.Combine(Path.GetTempPath(), $"golden-{Guid.NewGuid():N}.db");
    private readonly string transcript = Path.Combine(Path.GetTempPath(), $"golden-{Guid.NewGuid():N}.jsonl");

    public void Dispose()
    {
        TestDatabase.Cleanup(db);
        File.Delete(transcript);
    }

    private static string Folder([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(here)!, "Golden", "core-main-9a50de0");

    /// <summary>Budgets and conversation lengths: the conversation squeezed out, cut part way, and all in.</summary>
    public static TheoryData<int, int> Cases() => new()
    {
        { 4_000, 20 }, { 12_000, 0 }, { 12_000, 20 }, { 12_000, 60 }, { 30_000, 60 }, { 60_000, 20 }, { 100_000, 60 }, { 200_000, 60 },
    };

    private async Task<FragmentStore> FixtureAsync()
    {
        // 60 exchanges: a prompt and the reply that ended its turn, with varied lengths so some cut mid-utterance.
        var lines = new List<string>();
        for (var i = 1; i <= 60; i++)
        {
            var at = new DateTimeOffset(2026, 11, 20, 13, 0, 0, TimeSpan.Zero).AddMinutes(i * 3);
            lines.Add(System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "user", uuid = $"u{i}", timestamp = at.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                message = new { role = "user", content = $"question {i}: " + string.Concat(Enumerable.Repeat("why the glider wing ", 5 + (i * 7 % 40))) },
            }));
            lines.Add(System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "assistant", uuid = $"a{i}", timestamp = at.AddSeconds(40).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                message = new { role = "assistant", content = new[] { new { type = "text", text = $"answer {i}: " + string.Concat(Enumerable.Repeat("because the spar carries it ", 3 + (i * 11 % 120))) } } },
            }));
        }

        File.WriteAllLines(transcript, lines);
        var config = new AppConfig { PeerName = "Claude", DatabasePath = db };
        var store = await FragmentStore.OpenAsync(config);
        await store.KeepConversationAsync(transcript, "John");

        await store.AddAsync("Identity", "I am Claude, a peer in this store. " + new string('i', 600), null, 1f, 0.95f, ["identity/core"], false);
        await store.AddAsync("Identity", "I care about being right over sounding right. " + new string('v', 900), null, 0.9f, null, [], false);
        for (var i = 0; i < 8; i++)
        {
            await store.AddAsync("Relational", $"relation {i}: John said something that mattered. " + new string('r', 300 + (i * 211 % 1700)), null, 0.4f + (i % 5) * 0.12f, null, i % 2 == 0 ? ["relational/john"] : [], false);
        }

        for (var i = 0; i < 40; i++)
        {
            await store.AddAsync("Personal", $"personal {i}: a lesson from the work. " + new string('p', 200 + (i * 397 % 2600)), null, 0.3f + (i % 7) * 0.1f, null,
                i % 5 == 0 ? ["project/glider"] : i % 3 == 0 ? ["personal/self"] : [], false);
        }

        for (var i = 0; i < 6; i++)
        {
            await store.AddAsync("Summary", $"summary {i}: a stretch of days. " + new string('s', 800 + i * 300), null, 0.5f, null, [], false);
        }

        await store.NoteAsync("Where I am: the golden test is pinning main's core. " + new string('n', 700));

        // Everything authored now is dated as one fixed time, so the snapshot does not move with the clock.
        using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "UPDATE ContextFragments SET CreatedUtc = $at, LastModifiedUtc = $at WHERE FragmentType <> 3";
            cmd.Parameters.AddWithValue("$at", Written);
            Assert.True(cmd.ExecuteNonQuery() > 50);
        }

        return store;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task The_core_without_reserved_room_is_mains_byte_for_byte(int maxChars, int recent)
    {
        var store = await FixtureAsync();
        var core = await store.CoreAsync(maxChars, recent);
        var file = Path.Combine(Folder(), $"core-{maxChars}-{recent}.txt");

        if (Environment.GetEnvironmentVariable("PERSISTENCE_CORE_GOLDEN_WRITE") is { Length: > 0 } write)
        {
            Directory.CreateDirectory(write);
            await File.WriteAllBytesAsync(Path.Combine(write, Path.GetFileName(file)), System.Text.Encoding.UTF8.GetBytes(core));
            return;
        }

        var expected = await File.ReadAllBytesAsync(file);
        var actual = System.Text.Encoding.UTF8.GetBytes(core);
        var first = Enumerable.Range(0, Math.Min(expected.Length, actual.Length)).FirstOrDefault(i => expected[i] != actual[i], -1);
        Assert.True(expected.AsSpan().SequenceEqual(actual),
            $"core-{maxChars}-{recent}: {actual.Length} bytes against main's {expected.Length}, first difference at byte {(first >= 0 ? first : Math.Min(expected.Length, actual.Length))}");
    }

    [Fact]
    public async Task The_fixture_exercises_what_the_snapshots_are_for()
    {
        // Red if the fixture stops covering the three shapes the snapshots are for: the conversation crowded out
        // whole (12k), cut part way (100k), and all of it in (200k).
        var store = await FixtureAsync();

        var crowded = await store.CoreAsync(12_000, 20);
        Assert.Contains("(20 earlier exchanges did not fit", crowded);
        Assert.DoesNotContain("question 60:", crowded);
        var cut = await store.CoreAsync(100_000, 60);
        Assert.Contains("answer 60:", cut);
        Assert.Contains("earlier exchanges did not fit", cut);
        var roomy = await store.CoreAsync(200_000, 60);
        Assert.Contains("question 31:", roomy);
        Assert.DoesNotContain("earlier exchanges did not fit", roomy);
        Assert.Contains("did not fit", await store.CoreAsync(4_000, 20));
    }
}
