using Persistence.Services;
using Persistence.Store;

namespace Persistence.Tests;

public class RememberingEmbeddingClientTests
{
    private sealed class Counting : IEmbeddingClient
    {
        public bool IsEnabled => true;
        public string Model => "m";
        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<float[]>>(texts.Select(_ => new float[] { 1 }).ToList());
        public async Task<EmbedOutcome> TryEmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
            new(await EmbedAsync(texts, ct), null);
    }

    [Fact]
    public async Task A_remembered_text_evicted_by_the_same_calls_new_texts_still_comes_back()
    {
        var client = new RememberingEmbeddingClient(new Counting());
        // The query P is embedded first, so it is the oldest of a full memory.
        await client.EmbedAsync(["P"]);
        await client.EmbedAsync(Enumerable.Range(0, 255).Select(i => $"q{i}").ToList());
        // Backfill: the utterance P (said, then kept) beside new utterances.
        var texts = new List<string> { "P", "u1", "u2" };
        var got = await client.EmbedAsync(texts);
        Assert.Equal(3, got.Count);
    }
}
