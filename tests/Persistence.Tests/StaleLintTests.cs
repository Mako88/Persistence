using Persistence.Config;
using Persistence.Store;
using System.Text.Json;

namespace Persistence.Tests;

/// <summary>
/// The stale-wording lint on <c>add</c> (FragmentStore.Lint.cs): undated time-relative words and change-of-mind wording
/// are warned about, never refused, and the fragment is saved as written. The detector is pinned in process; the
/// wiring (a "(Lint: ...)" line after the add, silent under --json) through the real CLI.
/// </summary>
[Collection(nameof(FragmentStoreStaticsCollection))]
public sealed class StaleLintTests : IDisposable
{
    private readonly string db = Path.Combine(Path.GetTempPath(), $"lint-{Guid.NewGuid():N}.db");
    private readonly string dir = Directory.CreateTempSubdirectory("lint-cli-").FullName;

    public void Dispose()
    {
        TestDatabase.Cleanup(db);
        Directory.Delete(dir, recursive: true);
    }

    private Task<FragmentStore> OpenAsync(Persistence.Services.IEmbeddingClient? embedder = null)
    {
        var config = new AppConfig { PeerName = "Claude" };
        config.DatabasePath = db;
        return FragmentStore.OpenAsync(config, embedder: embedder);
    }

    private Task<(int Code, string Out, string Err)> CliAsync(params string[] args) => StoreCli.RunAsync(dir, args);

    public static readonly TheoryData<string> RelativeWords = new()
    {
        "today", "tonight", "tomorrow", "yesterday", "this morning", "this afternoon", "this evening", "this week",
        "next week", "last week", "soon", "later today", "right now", "currently",
    };

    public static readonly TheoryData<string> ChangeOfMindPhrases = new()
    {
        "no longer", "instead of", "replaces", "replaced", "previously", "used to", "changed my mind", "now rather than",
        "supersedes", "not anymore",
    };

    [Theory]
    [MemberData(nameof(RelativeWords))]
    public async Task A_relative_word_warns_on_undated_text_and_not_once_a_date_or_time_anchors_it(string word)
    {
        var undated = $"The deploy of the recall fix runs {word}, after the build.";
        Assert.Equal([word], FragmentStore.UndatedRelativeWords(undated));
        Assert.Empty(FragmentStore.UndatedRelativeWords("2026-12-11: " + undated));
        Assert.Empty(FragmentStore.UndatedRelativeWords("~14:25Z " + undated));
        Assert.Empty(FragmentStore.UndatedRelativeWords("Dec 11, " + undated));

        // Through the store: the notice names the word, and the fragment is saved exactly as written.
        var store = await OpenAsync();
        var fresh = await store.AddAsync("Personal", undated, null, null, null, [], false);
        var lint = await store.LintAsync(fresh, null, isState: false);
        Assert.NotNull(lint);
        Assert.StartsWith("(Lint: ", lint);
        Assert.Contains($"\"{word}\"", lint);
        Assert.Contains("--state", lint);
        Assert.Equal(undated, (await store.GetAsync(fresh.Id)).Content);
        Assert.Null(await store.LintAsync(await store.AddAsync("Personal", "2026-12-11 ~14:00Z, " + undated, null, null, null, [], false), null, false));
    }

    [Fact]
    public void Until_warns_only_as_a_point_in_time_without_a_date()
    {
        // Statekeeper's narrowing (9ece3e9): "until" bounds a record only when it names a period or an awaited event, or
        // follows a suspended state; a date after it anchors the text.
        foreach (var text in new[] { "The deploy is paused until the release.", "Keep the old socket until Friday.",
                     "Recall scope stays off until PR 118 merges.", "Blocked until the secret is set.", "The flag stays as it is until John says otherwise." })
        {
            Assert.Contains("until", FragmentStore.UndatedRelativeWords(text));
        }

        foreach (var text in new[] { "The deploy is paused until 12-12.", "The deploy is paused until 2026-12-12.", "Paused until Dec 12.",
                     "The sweeper retries until the lock is released.", "A message stays queued until a worker acknowledges it." })
        {
            Assert.Empty(FragmentStore.UndatedRelativeWords(text));
        }
    }

    [Fact]
    public void Narrowed_words_pass_today_s_value_and_an_ordering_later()
    {
        Assert.Empty(FragmentStore.UndatedRelativeWords("An import row with no gift date silently gets today's date."));
        Assert.Empty(FragmentStore.UndatedRelativeWords("The later PR carried the fix and the soonest path was dropped."));
        Assert.Empty(FragmentStore.UndatedRelativeWords("Recall runs in 3-4 hops."));
        Assert.Equal(["today"], FragmentStore.UndatedRelativeWords("Recall runs in 3-4 hops today."));
    }

    [Theory]
    [MemberData(nameof(ChangeOfMindPhrases))]
    public async Task A_change_of_mind_phrase_warns_and_the_add_lands_as_written(string phrase)
    {
        var text = $"2026-12-11: the recall floor {phrase} the fixed cutoff for the core check.";
        Assert.Equal([phrase], FragmentStore.ChangeOfMindWording(text));

        var store = await OpenAsync();
        var fresh = await store.AddAsync("Personal", text, null, null, null, [], false);
        var lint = await store.LintAsync(fresh, null, isState: false);
        Assert.NotNull(lint);
        Assert.Contains("reads like a change of mind", lint);
        Assert.Contains("supersede", lint);
        Assert.DoesNotContain("--state", lint); // dated: only the change-of-mind part
        Assert.Equal(text, (await store.GetAsync(fresh.Id)).Content);
    }

    [Fact]
    public async Task A_plain_historical_record_and_a_passive_used_to_trigger_nothing()
    {
        Assert.Empty(FragmentStore.ChangeOfMindWording("The script is used to deploy the store."));
        var store = await OpenAsync();
        foreach (var text in new[] { "2026-11-13: merged PR #26", "The script is used to deploy the store." })
        {
            var fresh = await store.AddAsync("Personal", text, null, null, null, [], false);
            Assert.Null(await store.LintAsync(fresh, null, isState: false));
            Assert.Equal(text, (await store.GetAsync(fresh.Id)).Content);
        }
    }

    [Fact]
    public async Task A_state_fragment_skips_the_time_check_it_already_answers()
    {
        var store = await OpenAsync();
        var fresh = await store.AddAsync("Personal", "Waiting on Ember's review, currently.", null, null, null, [], false, null, isState: true);
        Assert.Null(await store.LintAsync(fresh, null, isState: true));
    }

    [Fact]
    public async Task A_change_of_mind_names_a_view_under_the_near_bar_by_meaning()
    {
        // Cosine 0.74 under the words embedder: under NearCosine (0.82), so the Near notice is silent; over 0.70, so the
        // lint names it as what this may replace.
        var store = await OpenAsync(new FragmentStoreTests.WordsEmbedder());
        var old = await store.AddAsync("Personal", "The nightly backup copies the whole store to the shared drive at three and keeps seven days of copies.", null, null, null, [], false);
        await store.RecallAsync("warm the vectors", 3, []); // the backfill embeds it
        var changed = "The nightly backup no longer goes to the shared drive; it copies the store offsite and keeps fourteen days.";
        var fresh = await store.AddAsync("Personal", changed, null, null, null, [], false);

        Assert.Null(await store.NearestAsync(changed, fresh.Id));
        var lint = await store.LintAsync(fresh, null, isState: false);
        Assert.NotNull(lint);
        Assert.Contains($"If it replaces #{old.Id} (The nightly backup copies", lint);
        Assert.Contains($"`supersede {old.Id},{fresh.Id} --content <the one view>`", lint);
        Assert.Contains("kept as written", lint);

        // Already named by the Near notice: referred to, not previewed again.
        Assert.Contains($"If it replaces #{old.Id} (named above)", await store.LintAsync(fresh, old.Id, isState: false));
    }

    [Fact]
    public async Task The_supersede_hint_names_the_new_fragment_too_so_it_is_not_left_as_a_second_copy()
    {
        // The new fragment is saved before the lint runs: `supersede <old>` alone would leave it beside the successor.
        // Both forms, with a match and without one, must merge it in, as the Near notice's hint does, on one line.
        var store = await OpenAsync();
        var old = await store.AddAsync("Personal", "The nightly backup copies the whole store to the shared drive at three and keeps seven days of copies.", null, null, null, [], false);
        var fresh = await store.AddAsync("Personal", "The backup no longer uses the shared drive; offsite storage keeps a month of snapshots instead.", null, null, null, [], false);
        var matched = await store.LintAsync(fresh, null, isState: false);
        Assert.NotNull(matched);
        Assert.Matches($@"`supersede {old.Id},{fresh.Id} --content [^`]+`", matched);
        Assert.DoesNotContain($"`supersede {old.Id} ", matched);
        Assert.DoesNotContain('\n', matched);

        var lone = await store.AddAsync("Personal", "2026-12-11: the garden hose no longer leaks at the coupling.", null, null, null, [], false);
        var unmatched = await store.LintAsync(lone, null, isState: false);
        Assert.NotNull(unmatched);
        Assert.Matches($@"`supersede <old>,{lone.Id} --content [^`]+`", unmatched);
        Assert.DoesNotContain('\n', unmatched);
    }

    [Fact]
    public async Task A_change_of_mind_with_nothing_near_says_only_how_to_mark_it()
    {
        var store = await OpenAsync();
        await store.AddAsync("Personal", "The garden hose on the north wall leaks at the coupling above forty psi.", null, null, null, [], false);
        var fresh = await store.AddAsync("Personal", "2026-12-11: the recall floor no longer cuts at a fixed score for the core check.", null, null, null, [], false);
        var lint = await store.LintAsync(fresh, null, isState: false);
        Assert.Equal($"(Lint: this reads like a change of mind; `supersede <old>,{fresh.Id} --content <the one view>` is the way to mark what it replaces, "
            + "so the old view stays one `show` away; kept as written.)", lint);
    }

    [Fact]
    public async Task The_cli_add_prints_the_lint_after_saving_names_a_view_by_words_and_is_silent_under_json()
    {
        // Embeddings are off in StoreCli: the words path, overlap 0.36, under NearOverlap (0.5) and over 0.35.
        var old = await CliAsync("add", "--type", "Personal", "--content",
            "The nightly backup copies the whole store to the shared drive at three and keeps seven days of copies.");
        Assert.True(old.Code == 0, old.Err);
        Assert.DoesNotContain("(Lint:", old.Out);

        var changed = "The backup no longer uses the shared drive; offsite storage keeps a month of snapshots instead.";
        var run = await CliAsync("add", "--type", "Personal", "--content", changed);
        Assert.True(run.Code == 0, run.Err);
        Assert.DoesNotContain("(Near #", run.Out);
        Assert.Contains("(Lint: this reads like a change of mind. If it replaces #1 (The nightly backup copies", run.Out);
        Assert.Contains("`supersede 1,2 --content <the one view>` keeps the old view", run.Out);

        var undated = await CliAsync("add", "--type", "Personal", "--content", "The deploy goes out tomorrow.");
        Assert.True(undated.Code == 0, undated.Err);
        Assert.Contains("(Lint: \"tomorrow\" with no date in the text", undated.Out);

        var record = await CliAsync("add", "--type", "Personal", "--content", "2026-11-13: merged PR #26");
        Assert.True(record.Code == 0, record.Err);
        Assert.DoesNotContain("(Lint:", record.Out);

        var json = await CliAsync("add", "--type", "Personal", "--content", "The backup no longer runs; tomorrow it moves offsite.", "--json");
        Assert.True(json.Code == 0, json.Err);
        Assert.DoesNotContain("(Lint:", json.Out);
        JsonDocument.Parse(json.Out).Dispose();

        // Every add landed, as written.
        var shown = await CliAsync("show", "2");
        Assert.Contains(changed, shown.Out);
        var listed = await CliAsync("list", "--json");
        Assert.Equal(5, JsonDocument.Parse(listed.Out).RootElement.GetArrayLength());
    }
}
