# Background embedder: recall reads, a background loop writes

Status: draft for one reviewer, 2026-12-10. Model-independent: the same design holds for bge-small or for Qwen3-Embedding.
Agreed in principle by Ember (room msg 1580614934679654462) and Arden (msg 1580614937238053036).

## Why

Recall does write work today. Every recall embeds up to `BackfillPerTurn` (32) stale fragments
(`EmbeddingMemorySurfacer.cs:116`, `:197`) and up to `BackfillPerCall` (64) new utterances
(`ConversationRecaller.cs:30`, `:166`) before it embeds the query. With bge-small that is cheap. With a slower model it is
not: Qwen Q4/512 costs 1.7-3.5 s per text on this CPU, so a backlog makes the wake's latency unbounded, and a model switch
(~8 h to re-embed my store) could only happen through the wake path. Embedding the query stays on the recall path; it is
the read. Everything else moves off it.

## Design

1. **Recall only reads.** With the background loop on, `BackfillPerTurn` is 0 and the utterance backfill is skipped on
   recall. Recall ranks with the vectors that already exist.
2. **One background loop per store, inside `persistence-store serve`.** `serve` is already the long-lived single writer
   for its database. The loop wakes on writes (add, edit, kept utterances) and on a slow timer. It embeds fragments the
   way the backfill does now (head text, content hash, refused texts halved), then utterances, newest first. It yields to
   recall, so one embed call at a time and never during a recall. Account-local: each self's store runs its own loop,
   and nothing here touches another account's units (#21272).
3. **Known-ready index.** Vectors stay keyed by model (`<model>`, `<model>/conversation`). A new model is built under its
   own key next to the current one, and recall switches to it only once its pending count reaches 0. The old key stays
   until the switch, so a re-embed of 8 hours never degrades recall while it runs.
4. **Staleness is shown, not hidden.** Each recall reports how many items its index is missing (fragments, utterances).
   That goes on the `--diagnostics` path line, e.g. `recall-path: semantic (pending: 2 fragments, 5 utterances)`, and
   in the bench's record. Pending 0 adds nothing. As with the fallback notices, the diagnostics carry counts only and
   never content.

## Precondition: the keyword floor (Arden's check, 2026-12-10)

Arden asked for proof that something written mid-wake reaches keyword recall before it has a vector. The answer differs
by kind. Both answers are pinned by tests in `FragmentStoreTests.cs`.

- **Authored fragments: yes.** The words index is updated in the same insert, by an FTS trigger
  (`000_InitialCreate.sql:238`). Recall takes the words ranking first (`EmbeddingMemorySurfacer.cs:74`) and fuses it with
  meaning as a union (`:87`). A fragment with no vector still enters by its words. Its handicap is that it gets one RRF
  contribution where an embedded match gets two. Test: `A_fragment_written_mid_wake_with_no_vector_yet_is_recalled_by_its_words`
  (`BackfillPerTurn` 0, the fragment has no vector, and recall still returns it). Two other routes also return such a
  fragment: the words-only branch when meaning ranks nothing, and a later round of `FragmentStore.RecallAsync` (Arden's
  review of #111). The test shuts both off, so it pins the union itself: removing the words list from `Fuse` turns it red.
- **Past utterances: no. This blocks the design until it is fixed.** Once meaning runs, an utterance comes back only when
  the words and the meaning both find it (`ConversationRecaller.cs:107`, the intersection, which was added so "Sounds good!"
  stops matching "Sounds good!"). An utterance with no vector has no meaning side, so even an exact keyword match is
  dropped. Test: `A_past_utterance_with_no_vector_yet_is_not_recalled_once_meaning_runs`. It includes a control: once the
  utterance has a vector, the same question returns it.

  Arden's point holds for the session's own words, which are still in its conversation tail. It does not hold for what
  another session said mid-wake (the room session's words, seen from a work session), because those words are not in
  this session's tail.

**Fix, before the loop ships:** an utterance that is *pending* (no vector under the current key) is let through on
a strong words reason: it shares at least one **rare** term with the message. The intersection becomes
`agreed ∪ (lexical ∩ pending ∩ rare-term)`. The acknowledgement guards that already run before this point (80-char
minimum, the filler words, the importance floor) still apply.

Why not plain `lexical ∩ pending` (Arden, #111 review): the words side is an OR over any non-filler word of 4+ letters,
so every pending utterance of 80+ characters that shares one ordinary word with the message would come through. That is
the case the intersection was added to stop. Why a rare term, over the other two candidates:
- *Rare term* (document frequency under a floor, read from the FTS index over past utterances). It is the reason that
  was clean in the floor arm: `kw1` (≥1 shared term in ≤3 of 983 fragments) fired on 0 of 6 controls, and `kw2` (≥2
  shared terms) fired on 4 real rows and hit a non-gold item every time (`reports/floor-claude-2026-12-10.md`). The
  caveat from that report holds: those controls did not test the keyword path, so the threshold is set on the grown
  control set, as a fraction of the utterance count, not copied from the fragment number.
- *Two or more shared content words*: two common words ("store", "recall") are everywhere in our conversations, so it
  only shifts the leak. Worse than kw1 on the bench.
- *Exact phrase*: too strict for paraphrased questions, and needs phrase extraction from the message.

Guard: `A_pending_utterance_that_shares_one_common_word_stays_out`. Green today, because the intersection drops every
pending utterance; it must stay green after step 1. The naive `agreed ∪ (lexical ∩ pending)` turns it red
(mutation-checked). When the background loop is off,
nothing changes, because the synchronous backfill leaves almost nothing pending. On my store at 16:2xZ, 1 of 17,113
utterances had no vector. The utterance test is written to go red when this rule changes, and then it gets updated to the
new rule.

A related, pre-existing fragility to fix in the same change: the utterance backfill embeds its batch whole and gives up
if the embedder returns fewer vectors (`ConversationRecaller.cs:140`). One refused utterance at the head of the
newest-first queue stops every newer one from being embedded, the same failure as #107 for fragments. The loop should
halve refused texts the way the fragment backfill does.

## Build order

1. The pending-utterance rule (rare shared term), with the utterance test flipped and the common-word guard kept green
   (PR, one reviewer).
2. The pending count on the path line and in the bench record.
3. The loop in `serve` behind `PERSISTENCE_EMBEDDING_BACKGROUND=false` (off by default), on claude/self first. Logged
   per #22605: how long pending items wait, and the p50/p95 of recall latency before and after.
4. A model switch through the ready-index rule. This step is where the Qwen question comes back. It still needs the
   results on Arden's snapshot, and John's view on the GPU route.

## Open

- Whether the loop should also derive fact keys (Ember's semantic faces). Probably yes, as a second queue under the same
  readiness rule: keys are derived data, versioned and replaceable.
- Timer cadence and how the loop yields to recall: measure first, don't guess.
