using Persistence.Services;

namespace Persistence.Store;

/// <summary>
/// The embedding client, remembering the vectors of the texts it embedded last. One recall embeds the
/// same message up to four times (each round over the fragments, then the conversation), each a call to
/// the embedding server; remembered, the message is embedded once.
/// </summary>
internal sealed class RememberingEmbeddingClient(IEmbeddingClient inner) : IEmbeddingClient
{
    private const int Kept = 256;
    private readonly Dictionary<string, float[]> remembered = [];
    private readonly Queue<string> order = new();

    public bool IsEnabled => inner.IsEnabled;

    public string Model => inner.Model;

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
        (await TryEmbedAsync(texts, ct)).Vectors;

    public async Task<EmbedOutcome> TryEmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        // This call's vectors, read before the memory changes: adding the new texts below can evict a text this same call
        // found remembered (the oldest), and reading it back afterwards threw KeyNotFoundException (2026-12-10).
        var found = new Dictionary<string, float[]>();
        foreach (var t in texts)
        {
            if (remembered.TryGetValue(t, out var v))
            {
                found[t] = v;
            }
        }

        var missing = texts.Where(t => !found.ContainsKey(t)).Distinct().ToList();
        if (missing.Count > 0)
        {
            var (embedded, failure) = await inner.TryEmbedAsync(missing, ct);
            if (embedded.Count != missing.Count)
            {
                // A failed call is the callers' to handle, as it was without the memory, with the inner client's why.
                return new EmbedOutcome([], failure ?? ChunkFailure.Refused);
            }

            for (var i = 0; i < missing.Count; i++)
            {
                found[missing[i]] = embedded[i];
                remembered[missing[i]] = embedded[i];
                order.Enqueue(missing[i]);
                if (order.Count > Kept)
                {
                    remembered.Remove(order.Dequeue());
                }
            }
        }

        return new EmbedOutcome(texts.Select(t => found[t]).ToList(), null);
    }
}
