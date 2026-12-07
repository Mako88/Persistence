using Persistence.Config;
using Persistence.Data.Entities;
using Persistence.Data.Repositories;
using Persistence.DI;

namespace Persistence.Services;

/// <summary>
/// Associative recall on <em>meaning</em> rather than vocabulary. Wraps the lexical
/// <see cref="MemorySurfacer"/> and fuses its BM25 ranking with a cosine ranking over stored
/// fragment embeddings.
///
/// <para>
/// Both rankings are kept because they fail in opposite directions. BM25 cannot reach a memory that
/// shares no words with the conversation — a note about "mistaking intent for outcome" is invisible
/// while discussing "believing something happened because I meant it". Embeddings reach that, but
/// blur exactly the tokens that most need to match literally: names, ids, error strings, file paths.
/// Fusing keeps each one's strength instead of trading one blind spot for another.
/// </para>
///
/// <para>
/// Every failure — embedding disabled, service unreachable, a malformed response — falls back to the
/// lexical result, which is the behaviour that shipped before this existed. Recall enriches a turn;
/// it must never be able to fail one.
/// </para>
/// </summary>
[Singleton(typeof(IMemorySurfacer))]
public class EmbeddingMemorySurfacer : IMemorySurfacer
{
    private readonly MemorySurfacer lexical;
    private readonly IEmbeddingClient embeddings;
    private readonly IFragmentEmbeddingRepository embeddingRepo;
    private readonly IContextFragmentRepository fragmentRepo;
    private readonly IAppConfig config;
    private readonly QueryEmbedder queryEmbedder;

    /// <summary>
    /// How many candidates each ranking contributes to the fusion. Wider than the requested count so
    /// fusion has room to promote a memory that both rankings like moderately over one that only a
    /// single ranking loves — which is the whole point of fusing them.
    /// </summary>
    private const int PoolMultiplier = 4;
    private const int MinPool = 20;

    /// <summary>
    /// Constructor
    /// </summary>
    public EmbeddingMemorySurfacer(
        MemorySurfacer lexical,
        IEmbeddingClient embeddings,
        IFragmentEmbeddingRepository embeddingRepo,
        IContextFragmentRepository fragmentRepo,
        IAppConfig config,
        QueryEmbedder queryEmbedder)
    {
        this.lexical = lexical;
        this.embeddings = embeddings;
        this.embeddingRepo = embeddingRepo;
        this.fragmentRepo = fragmentRepo;
        this.config = config;
        this.queryEmbedder = queryEmbedder;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ContextFragmentEntity>> SurfaceAsync(
        IReadOnlyCollection<long> excludeIds, string? queryText, int count, CancellationToken ct = default)
    {
        if (count <= 0)
        {
            return [];
        }

        var pool = Math.Max(count * PoolMultiplier, MinPool);
        var lexicalRanked = await lexical.SurfaceAsync(excludeIds, queryText, pool, ct);

        if (!embeddings.IsEnabled || string.IsNullOrWhiteSpace(queryText))
        {
            return lexicalRanked.Take(count).ToList();
        }

        try
        {
            var semanticRanked = await SurfaceSemanticAsync(excludeIds, queryText, pool, ct);

            return semanticRanked.Count == 0
                ? lexicalRanked.Take(count).ToList()
                : Fuse(lexicalRanked, semanticRanked, config.Embedding.FusionK, count);
        }
        catch (OperationCanceledException)
        {
            // Cancellation is the caller's decision, not a failure of meaning: it escapes, never turned into a
            // words-only recall that reads as a success (as ConversationRecaller since PR #15; the chunking
            // design's linked-deadline contract). Covers TaskCanceledException.
            throw;
        }
        catch (Exception ex)
        {
            // Semantic recall is the enrichment, the lexical result is the floor. A store that cannot
            // be embedded today still recalls the way it did yesterday, and says so. The type only, never
            // the message, which can quote the query (content-free diagnostics).
            queryEmbedder.Note($"semantic recall failed ({ex.GetType().Name})");
            return lexicalRanked.Take(count).ToList();
        }
    }

    /// <summary>
    /// Ranks stored memories by cosine similarity to the conversation, blended with the same quality
    /// signal the lexical path uses, after topping up any missing vectors.
    /// </summary>
    private async Task<IReadOnlyList<ContextFragmentEntity>> SurfaceSemanticAsync(
        IReadOnlyCollection<long> excludeIds, string queryText, int pool, CancellationToken ct)
    {
        var model = embeddings.Model;
        var stored = (await embeddingRepo.GetAllAsync(model, ct)).ToDictionary(e => e.ContextFragmentId);

        await BackfillAsync(model, stored, ct);

        if (stored.Count == 0)
        {
            // An embedder that has never worked leaves no vectors, and every recall runs on words alone:
            // the case where a silent fallback misleads most, so it is noted like a refused query.
            queryEmbedder.Note("no memory in this store has a vector yet, so there is nothing to compare meaning with");
            return [];
        }

        if (await queryEmbedder.EmbedQueryAsync(queryText, ct) is not { } query)
        {
            return [];
        }

        // Rank ids by similarity first, then hydrate only the top of the list: the vectors are the
        // cheap part, the fragment rows are not. Unchunked, the score is the cosine to the one query vector, as always.
        var all = stored.Values
            .Select(e => (e.ContextFragmentId, best: query.Score(e.Vector)))
            .Select(x => (x.ContextFragmentId, score: x.best.Score, chunk: x.best.Chunk))
            .ToList();
        var topIds = all
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score)
            .Take(pool * 2)
            .ToList();
        queryEmbedder.Compare(QueryEmbedder.Fragments);

        if (topIds.Count == 0)
        {
            return [];
        }

        var scoreById = topIds.ToDictionary(x => x.ContextFragmentId, x => (x.score, x.chunk));
        var fragments = await fragmentRepo.GetByIdsAsync(topIds.Select(x => x.ContextFragmentId), ct);

        var exclude = excludeIds as ISet<long> ?? new HashSet<long>(excludeIds);
        var authorable = new HashSet<ContextFragmentType>(FragmentTypeRules.Authorable);

        // A match on a superseded view stands for the head of its chain.
        var standsFor = await SupersessionHeads.ResolveAsync(
            fragmentRepo, fragments.Where(SupersessionHeads.IsCandidate), ct);

        var ranked = fragments
            .Where(f => standsFor.ContainsKey(f.Id))
            .Select(f => (head: standsFor[f.Id], similarity: scoreById[f.Id].score, scoreById[f.Id].chunk))
            .Where(x => !x.head.IsDeleted
                        && x.head.Status == ContextFragmentStatus.Active
                        && authorable.Contains(x.head.FragmentType)
                        && !exclude.Contains(x.head.Id))
            .Select(x => (x.head, x.similarity, score: x.similarity * MemorySurfacer.Quality(x.head, config.Embedding.QualityWeight), x.chunk))
            .GroupBy(x => x.head.Id)
            .Select(g => g.OrderByDescending(x => x.score).First()) // old and head both matching: the better score
            .OrderByDescending(x => x.score)
            .ToList();

        // The relevance floor (off unless set), on the semantic list only and before fusion: the words list is never
        // filtered, so an item under it can still come back through shared words. What is recorded is the list before
        // the floor, so a bench can see every candidate's cosine whatever floor it ran with (ids and numbers only).
        var floor = RelevanceFloor.Of(all.Select(x => x.score).ToList(), ranked.Select(x => (x.head.Id, x.similarity)).ToList(),
            config.Embedding.MinCosine, config.Embedding.MinTopZ);
        queryEmbedder.Pool(floor with { Candidates = floor.Candidates.Take(pool).ToList() });
        ranked = ranked.Where(x => floor.Keeps(x.similarity)).Take(pool).ToList();

        // Each candidate's best semantic chunk (chunked max only); the recall reports it for the items it shows.
        foreach (var x in ranked)
        {
            queryEmbedder.Attribute(x.head.Id, x.chunk);
        }

        return ranked.Select(x => x.head).ToList();
    }

    /// <summary>
    /// Embeds a bounded number of fragments that have no current vector, so a store warms up over a
    /// few turns rather than needing a migration-time backfill, and a memory written this turn is
    /// recallable the next. Confirms staleness by content hash before spending an embed call.
    /// </summary>
    private async Task BackfillAsync(
        string model, Dictionary<long, StoredEmbedding> stored, CancellationToken ct)
    {
        var limit = config.Embedding.BackfillPerTurn;

        if (limit <= 0)
        {
            return;
        }

        var staleIds = await embeddingRepo.GetStaleFragmentIdsAsync(model, limit, ct);

        if (staleIds.Count == 0)
        {
            return;
        }

        var all = (await fragmentRepo.GetByIdsAsync(staleIds, ct))
            .Select(f => (fragment: f, text: EmbedText(f)))
            .Where(x => !string.IsNullOrWhiteSpace(x.text))
            .Select(x => (x.fragment, x.text, hash: VectorMath.ContentHash(x.text)))
            .ToList();

        // The SQL prefilter is on timestamps, so a fragment re-tagged or closed without a text edit lands here
        // unchanged. The hash keeps it from being embedded again, and its vector is re-stamped as it is: left
        // stamped before the fragment's change, it came back every turn, and once the window was full of such
        // fragments an edited one behind them was never reached (#107).
        foreach (var (fragment, _, hash) in all)
        {
            if (stored.TryGetValue(fragment.Id, out var existing) && existing.ContentHash == hash)
            {
                await embeddingRepo.UpsertAsync(model, fragment.Id, existing.Vector, hash, ct);
            }
        }

        var candidates = all
            .Where(x => !stored.TryGetValue(x.fragment.Id, out var existing) || existing.ContentHash != x.hash)
            .ToList();

        if (candidates.Count == 0)
        {
            return;
        }

        var outcome = await embeddings.TryEmbedAsync(candidates.Select(c => c.text).ToList(), ct);

        if (outcome.Failure is null && outcome.Vectors.Count == candidates.Count)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                await StoreAsync(candidates[i].fragment.Id, outcome.Vectors[i], candidates[i].hash);
            }

            return;
        }

        if (outcome.Failure is not (ChunkFailure.TooLarge or ChunkFailure.Refused))
        {
            return; // the embedder is down or answered badly: one at a time would fail the same way
        }

        // One input the embedder refused failed the whole batch on every turn, so nothing behind it was embedded
        // (#107: a 1200-character head of dense text came to 520 tokens). One at a time, a refused text halved.
        foreach (var (fragment, text, hash) in candidates)
        {
            var piece = text;

            for (var shrink = 0; ; shrink++)
            {
                var one = await embeddings.TryEmbedAsync([piece], ct);

                if (one.Failure is null && one.Vectors.Count == 1)
                {
                    // The hash is of the whole head, so a fragment embedded from part of it is current, not stale.
                    await StoreAsync(fragment.Id, one.Vectors[0], hash);
                    break;
                }

                if (one.Failure is not (ChunkFailure.TooLarge or ChunkFailure.Refused))
                {
                    return;
                }

                if (shrink == MaxBackfillShrinks || piece.Length / 2 < MinBackfillChars)
                {
                    break; // left without a vector; recall still finds it by its words
                }

                piece = piece[..(piece.Length / 2)];
            }
        }

        async Task StoreAsync(long id, float[] vector, string hash)
        {
            await embeddingRepo.UpsertAsync(model, id, vector, hash, ct);
            stored[id] = new StoredEmbedding(id, vector, hash);
        }
    }

    /// <summary>How many times the backfill halves a text the embedder refused before leaving it without a vector.</summary>
    internal const int MaxBackfillShrinks = 3;

    /// <summary>Shorter than this, half a refused head says too little about the fragment to stand for it.</summary>
    internal const int MinBackfillChars = 150;

    /// <summary>
    /// The text a fragment is embedded from — the opening of its content, or of its summary when it has
    /// no content. Small embedders read 512 tokens; one fragment past that failed the whole backfill batch
    /// on every call, so nothing written after it was ever embedded. The opening is what it is about.
    /// </summary>
    internal static string EmbedText(ContextFragmentEntity fragment) =>
        HeadText(string.IsNullOrWhiteSpace(fragment.Content) ? fragment.Summary ?? "" : fragment.Content);

    /// <summary>
    /// The head policy: a text's first <see cref="MaxEmbedChars"/> characters. Every fragment vector is of its
    /// head, so a check that compares a text with the stored fragments (the near-duplicate check on <c>add</c>,
    /// sleep's pairing) must embed the text's head too, whatever the query policy: embedded by its tail, a long
    /// exact duplicate scored 0.793 against itself and was missed (Arden, 2026-11-11). A query's own policy is
    /// <see cref="QueryEmbedder"/>'s.
    /// </summary>
    public static string HeadText(string text) => text.Length > MaxEmbedChars ? text[..MaxEmbedChars] : text;

    /// <summary>Characters of a fragment embedded: inside 512 tokens for prose, a heuristic rather than a guarantee for dense text.</summary>
    public const int MaxEmbedChars = 1200;

    /// <summary>
    /// Reciprocal rank fusion: each ranking contributes <c>1 / (k + position)</c>, and the sums decide
    /// the final order. Chosen over a weighted score blend because BM25 scores and cosine similarities
    /// are not on comparable scales — normalising them would invent a relationship that isn't there,
    /// whereas rank position is directly comparable and needs no tuning. Internal for tests.
    /// </summary>
    internal static List<ContextFragmentEntity> Fuse(
        IReadOnlyList<ContextFragmentEntity> lexicalRanked,
        IReadOnlyList<ContextFragmentEntity> semanticRanked,
        int k,
        int count)
    {
        var scores = new Dictionary<long, double>();
        var byId = new Dictionary<long, ContextFragmentEntity>();

        void Accumulate(IReadOnlyList<ContextFragmentEntity> ranked)
        {
            for (var position = 0; position < ranked.Count; position++)
            {
                var fragment = ranked[position];

                byId[fragment.Id] = fragment;
                scores[fragment.Id] = scores.GetValueOrDefault(fragment.Id) + 1.0 / (k + position + 1);
            }
        }

        Accumulate(lexicalRanked);
        Accumulate(semanticRanked);

        return scores
            .OrderByDescending(kvp => kvp.Value)
            .ThenBy(kvp => kvp.Key)
            .Take(count)
            .Select(kvp => byId[kvp.Key])
            .ToList();
    }
}
