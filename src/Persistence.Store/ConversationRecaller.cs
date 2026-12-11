using Persistence.Data.Entities;
using Persistence.Data.Repositories;
using Persistence.Services;

namespace Persistence.Store;

/// <summary>
/// Recall over what was said, not only over what the peer chose to write down. Most of what a peer
/// forgets is a thing said in passing weeks ago, and it sits in the store as conversation that only a
/// search the peer thinks to run would find. This ranks past utterances against a message the way
/// <see cref="EmbeddingMemorySurfacer"/> ranks authored fragments: exact words (BM25) and meaning
/// (cosine over embeddings) fused by rank.
///
/// <para>
/// The vectors are kept under their own model key (<c>&lt;model&gt;/conversation</c>), so thousands of
/// utterances never enter the authored fragments' candidate pool, and Persistence's own recall, which
/// leaves conversation out on purpose (it is already in context in the app's turn loop), is unchanged.
/// </para>
/// </summary>
internal sealed class ConversationRecaller(
    IContextFragmentRepository fragments,
    IFragmentEmbeddingRepository vectors,
    IEmbeddingClient embeddings,
    QueryEmbedder queryEmbedder)
{
    /// <summary>Shorter than this and an utterance is an acknowledgement ("sounds good"), not a memory.</summary>
    public const int MinLength = 80;

    /// <summary>How many missing vectors one call embeds, so a hook warms the store over a few turns.</summary>
    public const int BackfillPerCall = 64;

    private const int Pool = 40;
    private const int FusionK = 60;

    private string Model => embeddings.Model + "/conversation";

    /// <summary>
    /// The past utterances most related to <paramref name="text"/>, said before <paramref name="before"/>
    /// (what the current session said is already in front of the peer), leaving out <paramref name="exclude"/>.
    /// Another session's words are not in front of it whenever they were said: with <paramref name="session"/>
    /// given, only that session's own are held to <paramref name="before"/>.
    /// </summary>
    public async Task<IReadOnlyList<ContextFragmentEntity>> RecallAsync(
        string text, int count, IReadOnlyCollection<long> exclude, DateTimeOffset? before, string? session = null)
    {
        if (count <= 0 || string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        bool Wanted(ContextFragmentEntity f) =>
            f.FragmentType == ContextFragmentType.ChatMessage && !f.IsDeleted && f.Content.Length >= MinLength
            && f.Importance >= Unimportant && !exclude.Contains(f.Id)
            && (before is null || f.CreatedUtc < before || (session is not null && f.SessionId != session));

        var match = BuildMatch(text);
        var lexical = match.Length == 0 ? [] : (await fragments.SearchRelevantAsync(match, Pool * 4)).Where(Wanted).Take(Pool).ToList();

        var semantic = new List<ContextFragmentEntity>();
        if (embeddings.IsEnabled)
        {
            try
            {
                if (await SemanticAsync(text, Wanted) is { } found)
                {
                    semantic = found;
                }
                else if (lexical.Count > 0)
                {
                    // Words found past utterances that meaning had nothing to compare with: this part ran on words.
                    queryEmbedder.Note("no past utterance has a vector yet, so there is nothing to compare meaning with", QueryEmbedder.PastUtterances);
                }
            }
            catch (OperationCanceledException)
            {
                // Cancellation is the caller's decision, not a failure of meaning: it escapes, never turned into a
                // words-only recall that reads as a success (Ember's CHANGES on 5113d24; the chunking design's
                // linked-deadline contract). Covers TaskCanceledException.
                throw;
            }
            catch (Exception ex)
            {
                // Meaning is the enrichment; the words are the floor. Never silent, as the fragments' fallback isn't:
                // a recall that says it compared meaning must not have dropped it here unseen (Ember, 2026-11-12).
                // The type only, never the message, which can quote the query (content-free diagnostics).
                semantic = [];
                queryEmbedder.Note($"recall of past utterances by meaning failed ({ex.GetType().Name})", QueryEmbedder.PastUtterances);
            }
        }

        // Meaning counts for this part only when it compared and did not fall back afterwards (RecallPath's rule).
        // Off by setting, refused, failed or nothing to compare: the words are all there is. Intersecting with a
        // meaning that never ran returned nothing at all: on 77% of one store's recalls (the query too long for the
        // embedder), no past utterance ever came back (2026-11-12).
        if (!queryEmbedder.Compared.Contains(QueryEmbedder.PastUtterances)
            || queryEmbedder.FellBack.ContainsKey(QueryEmbedder.PastUtterances))
        {
            return Fuse(lexical, [], count);
        }

        // Fusion always fills its count, so a message about nothing in particular brought back three
        // acknowledgements ("Sounds good!" matched "Sounds good!"). When meaning ran, an utterance comes back
        // only when the words and the meaning both find it; none is better than a weak one.
        var agreed = lexical.Select(f => f.Id).Intersect(semantic.Select(f => f.Id)).ToHashSet();
        return Fuse(lexical.Where(f => agreed.Contains(f.Id)).ToList(), semantic.Where(f => agreed.Contains(f.Id)).ToList(), count);
    }

    /// <summary>Words in nearly every message, which match acknowledgements, not what a message is about.</summary>
    /// <summary>
    /// The full-text query for <paramref name="text"/>: its words of four letters or more, or a '#' number however short
    /// ("#30"), each kept with the characters the index keeps in a token (<see cref="ContextFragmentRepository.IsIndexChar"/>),
    /// so "#30" searches for the identifier, not every "30". Empty when no word qualifies.
    /// </summary>
    internal static string BuildMatch(string text) => string.Join(" OR ", text
        .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(w => new string(w.Where(ContextFragmentRepository.IsIndexChar).ToArray()))
        .Where(w => (w.Length > 3 || ContextFragmentRepository.IsNumberIdentifier(w)) && w.Any(char.IsLetterOrDigit) && !Filler.Contains(w))
        .Distinct(StringComparer.OrdinalIgnoreCase).Select(w => $"\"{w}\""));

    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "sounds", "good", "great", "thanks", "thank", "okay", "yeah", "cool", "awesome", "perfect", "nice", "sure",
        "just", "like", "that", "this", "with", "what", "whatever", "anything", "something", "have", "would", "could",
        "should", "there", "then", "than", "them", "they", "your", "yours", "from", "will", "also", "really", "want",
        "know", "think", "much", "very", "some", "about", "into", "here", "hows", "whats", "were", "been", "does",
    };

    /// <summary>Embeds up to <paramref name="limit"/> utterances that have no vector yet; returns how many it did.</summary>
    public async Task<int> BackfillAsync(int limit)
    {
        if (!embeddings.IsEnabled || limit <= 0)
        {
            return 0;
        }

        // Asked of the database: loading every utterance and every vector to find the few new ones cost
        // seconds on each recall.
        var ids = await vectors.GetUnembeddedIdsAsync(Model, ContextFragmentType.ChatMessage, MinLength, limit);
        var missing = ids.Count == 0 ? [] : (await fragments.GetByIdsAsync(ids)).ToList();
        if (missing.Count == 0)
        {
            return 0;
        }

        // bge-small reads 512 tokens (2000 characters of code ran past it); the opening of a long utterance is what it is about.
        var texts = missing.Select(f => f.Content.Length > 1000 ? f.Content[..1000] : f.Content).ToList();
        var embedded = await embeddings.EmbedAsync(texts);
        if (embedded.Count != missing.Count)
        {
            return 0;
        }

        for (var i = 0; i < missing.Count; i++)
        {
            await vectors.UpsertAsync(Model, missing[i].Id, embedded[i], VectorMath.ContentHash(texts[i]));
            loaded?.Add(new StoredEmbedding(missing[i].Id, embedded[i], VectorMath.ContentHash(texts[i])));
        }

        return missing.Count;
    }

    /// <summary>
    /// Every utterance's vector, read once and kept: in a process that stays up (`serve`), reading them
    /// all again was half of each recall. Only this class writes them, and it adds what it writes.
    /// </summary>
    private List<StoredEmbedding>? loaded;

    /// <summary>
    /// The utterances nearest <paramref name="text"/> in meaning; null when no utterance has a vector, so there was
    /// nothing to compare. A query the embedder refused is noted by <see cref="QueryEmbedder"/> for this part.
    /// </summary>
    private async Task<List<ContextFragmentEntity>?> SemanticAsync(string text, Func<ContextFragmentEntity, bool> wanted)
    {
        await BackfillAsync(BackfillPerCall);
        var stored = loaded ??= (await vectors.GetAllAsync(Model)).ToList();
        if (stored.Count == 0)
        {
            return null;
        }

        if (await queryEmbedder.EmbedQueryAsync(text, part: QueryEmbedder.PastUtterances) is not { } query)
        {
            return [];
        }

        var top = stored.Select(v => (v.ContextFragmentId, best: query.Score(v.Vector)))
            .OrderByDescending(x => x.best.Score).Take(Pool * 2).ToList();
        queryEmbedder.Compare(QueryEmbedder.PastUtterances);
        var byId = (await fragments.GetByIdsAsync(top.Select(x => x.ContextFragmentId))).ToDictionary(f => f.Id);
        var found = top.Where(x => byId.TryGetValue(x.ContextFragmentId, out var f) && wanted(f)).Take(Pool).ToList();
        foreach (var x in found)
        {
            queryEmbedder.Attribute(x.ContextFragmentId, x.best.Chunk);
        }

        return found.Select(x => byId[x.ContextFragmentId]).ToList();
    }

    /// <summary>Reciprocal rank fusion, as <see cref="EmbeddingMemorySurfacer"/> fuses: rank positions, not scores.</summary>
    private static List<ContextFragmentEntity> Fuse(
        IReadOnlyList<ContextFragmentEntity> lexical, IReadOnlyList<ContextFragmentEntity> semantic, int count)
    {
        var scores = new Dictionary<long, double>();
        var byId = new Dictionary<long, ContextFragmentEntity>();
        foreach (var ranked in new[] { lexical, semantic })
        {
            for (var i = 0; i < ranked.Count; i++)
            {
                byId[ranked[i].Id] = ranked[i];
                scores[ranked[i].Id] = scores.GetValueOrDefault(ranked[i].Id) + 1.0 / (FusionK + i + 1);
            }
        }

        // Weighted by how much each mattered when it was said (Salience), as fragment recall weighs by importance.
        return scores.OrderByDescending(s => s.Value * (0.5 + byId[s.Key].Importance)).ThenBy(s => s.Key)
            .Take(count).Select(s => byId[s.Key]).ToList();
    }

    /// <summary>Below this an utterance is an acknowledgement (<see cref="Salience"/>), never recalled.</summary>
    private const float Unimportant = 0.1f;
}
