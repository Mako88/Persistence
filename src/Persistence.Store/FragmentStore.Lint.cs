using Persistence.Data.Entities;
using System.Text.RegularExpressions;

namespace Persistence.Store;

/// <summary>
/// The stale-wording lint on <c>add</c>: a warning, never a refusal (Statekeeper borrow 4, agreed with Ember 2026-12-03;
/// statekeeper-delta-2026-12-10.md). The store's main staleness cause is unmarked supersession and present-state text
/// that outlives its moment. Statekeeper refuses such writes; our records are meant to hold history and authorship
/// stays with the writer, so the add always lands as written and the lint only says what it saw and what would mark it.
/// Two checks: time-relative words in a text with no date or time anywhere, and wording that reads like a changed view.
/// </summary>
internal sealed partial class FragmentStore
{
    /// <summary>
    /// Cosine at which a fragment is named as what a change of mind may replace. Under <see cref="NearCosine"/> (0.82, the
    /// same view written twice) on purpose: a related but different view scores 0.73 to 0.79 on bge-small, and a changed
    /// view is exactly that. The wording has already said "changed", so a lower bar names a likelier candidate, not noise.
    /// </summary>
    public const double ChangeOfMindCosine = 0.70;

    /// <summary>
    /// Word overlap (shared over the shorter, as <see cref="NearestAsync(string, long?, int)"/> scores it) at which a fragment
    /// is named as what a change of mind may replace, where no vectors are at hand. Lower than <see cref="NearOverlap"/>
    /// (0.5) for the same reason as <see cref="ChangeOfMindCosine"/>: a changed view shares its subject, not its claim.
    /// </summary>
    public const double ChangeOfMindOverlap = 0.35;

    /// <summary>How much of the replaced fragment the change-of-mind notice shows: one line, enough to recognise it.</summary>
    private const int LintPreviewChars = 100;

    private const string LintDay = "(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday|mon|tue|tues|wed|thu|thur|thurs|fri|sat|sun)";
    private const string LintMonth = "(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|june?|july?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)";

    /// <summary>
    /// What anchors a text in time, anywhere in it: an ISO date (2026-12-11), a month-day (12-11, Dec 11, 11 Dec) or a
    /// clock time (14:25, 14:25Z, ~14:25Z). Most of our fragments open "2026-12-11 ~14:00Z, ..." and are dated already.
    /// The numeric month-day wants two digits each side, so "3-4 words" is not a date; "10-15 minutes" still reads as one,
    /// which only makes the lint quieter.
    /// </summary>
    private static readonly Regex DateAnchor = new(
        @"\b\d{4}-\d\d-\d\d\b|\b(?:0[1-9]|1[0-2])-(?:0[1-9]|[12]\d|3[01])\b"
        + $@"|\b{LintMonth}\.?\s+\d{{1,2}}(?:st|nd|rd|th)?\b|\b\d{{1,2}}(?:st|nd|rd|th)?\s+{LintMonth}\b"
        + @"|(?<![\d:])(?:[01]?\d|2[0-3]):[0-5]\dZ?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The time-relative words, whole words, longest first so "later today" is one finding, not two. Narrow on purpose:
    /// a lint that warns for nothing is a lint nobody reads. "today's" is a value ("today's date", "today's code"), not a
    /// day, so it passes (Statekeeper 9ece3e9). A bare "later" is an ordering ("the later PR") and is not listed; only
    /// "later today". "until" is checked apart, by <see cref="UntilBoundsInTime"/>.
    /// </summary>
    private static readonly Regex RelativeTime = new(
        @"\b(?:later today|this (?:morning|afternoon|evening|week)|(?:next|last) week|right now|today(?!['’]s)|tonight|tomorrow|yesterday|soon|currently)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Until = new(@"\buntil\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // "until" bounds a record in time only when what follows names a period or an awaited one-off event ("until Friday",
    // "until the release", "until PR 3622 merges", "until John says otherwise"), or when what comes before is a suspended
    // state ("paused until ...", "blocked until the secret is set"). "retries until the lock is released" says how a
    // thing behaves every time and stays true: it passes. Ported from Statekeeper's _until (9ece3e9), where it took 23 of
    // 37 real refusals off with nothing true lost. A date after "until" anchors the text, so the whole check is quiet then.
    private const string UntilLead = @"^\s+(?:(?:about|around|roughly|at least|after|early|late|the end of|end of|mid)[- ])*";

    private static readonly Regex UntilWhen = new(
        UntilLead + $@"(?:{LintDay}\b|{LintMonth}\b|\d{{1,2}}(?::\d\d)?\s?(?:am|pm)\b|\d{{1,2}}(?:st|nd|rd|th)\b|q[1-4]\b|(?:a |some )?later date\b"
        + @"|tomorrow\b|today\b|tonight\b|now\b|then\b|later\b|next\b|this (?:week|weekend|month|sprint|quarter|year)\b|further notice\b|eod\b|eow\b|eom\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex UntilEventNoun = new(
        UntilLead + @"(?:the |a |our |its |their |that |this )?(?:[\w.-]+ ){0,2}?(?:release|rollout|roll-out|launch|cutover|cut-over|go-live|sprint|quarter"
        + @"|pilot|freeze|deadline|week|weekend|month|year|holidays?|meeting|standup|retro|demo|offsite|audit|deploy|merge|review)\b(?! times? out)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex UntilEvent = new(
        @"\b(?:merges?|merged|lands?|landed|ships?|shipped|goes live|go live|(?:is|are|gets?|been) (?:rebuilt|fixed|rewritten|retired|migrated|upgraded|approved|deployed)"
        + @"|approves?|signs? off|decides?|says? otherwise|replies|answers|(?:is|are) back)\b|\b(?:PR|pull request|ticket|issue) ?#?\d+|#\d{2,}|\bJohn\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex UntilState = new(
        @"\b(?:frozen|blocked|paused|disabled|on hold|parked|deferred|postponed|suspended|shelved|unverified|unproven|untested|unconfirmed|undecided|waiting|held"
        + @"|(?:is|are|stays?|remains?|kept|turned|switched|left) off)\b[^.;]{0,50}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Wording that reads like a changed view. "used to" after a form of "be" or "get" is the passive ("the script is used
    /// to deploy"), a description, not a change, so it passes.
    /// </summary>
    private static readonly Regex ChangeOfMind = new(
        @"\b(?:no longer|instead of|replaces|replaced|previously|(?<!\b(?:is|are|was|were|be|been|being|get|gets|got)\s+)used to|changed my mind"
        + @"|now rather than|supersedes|not anymore)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True when <paramref name="text"/> carries a date or a clock time anywhere (<see cref="DateAnchor"/>).</summary>
    public static bool HasDateAnchor(string text) => DateAnchor.IsMatch(text);

    /// <summary>
    /// The time-relative words in <paramref name="text"/>, lower-cased, in order, without repeats; none when the text
    /// carries a date or a time anywhere, since then the words can be read against it.
    /// </summary>
    public static IReadOnlyList<string> UndatedRelativeWords(string text)
    {
        if (HasDateAnchor(text))
        {
            return [];
        }

        var hits = RelativeTime.Matches(text).Select(m => (m.Index, Word: string.Join(' ', m.Value.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))))
            .Concat(Until.Matches(text).Where(m => UntilBoundsInTime(text, m)).Select(m => (m.Index, Word: "until")));
        return hits.OrderBy(h => h.Index).Select(h => h.Word).Distinct().ToList();
    }

    /// <summary>The change-of-mind phrases in <paramref name="text"/>, lower-cased, in order, without repeats.</summary>
    public static IReadOnlyList<string> ChangeOfMindWording(string text) =>
        ChangeOfMind.Matches(text).Select(m => string.Join(' ', m.Value.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))).Distinct().ToList();

    private static bool UntilBoundsInTime(string text, Match until)
    {
        var before = Regex.Split(text[..until.Index], @"[.;]\s").Last();
        var rest = text[(until.Index + until.Length)..];
        var after = Regex.Split(rest[..Math.Min(rest.Length, 120)], @"[.;](?:\s|$)")[0];
        return UntilWhen.IsMatch(after) || UntilEventNoun.IsMatch(after) || UntilEvent.IsMatch(after) || UntilState.IsMatch(before);
    }

    /// <summary>
    /// The one "(Lint: ...)" notice for a fragment just added, or null when its wording is clean. Reads only; the fragment
    /// is saved before this runs and nothing here changes it. <paramref name="namedNear"/> is the fragment the Near notice
    /// already named, so the same one is not previewed twice. A fragment added with <c>--state</c> skips the time check:
    /// it is already a present state that can be closed.
    /// </summary>
    public async Task<string?> LintAsync(ContextFragmentEntity fresh, long? namedNear, bool isState)
    {
        var parts = new List<string>();
        if (ChangeOfMindWording(fresh.Content).Count > 0)
        {
            var nearest = (await NearestAsync(fresh.Content, fresh.Id, 1)).FirstOrDefault(n => n.Score >= (n.By == "meaning" ? ChangeOfMindCosine : ChangeOfMindOverlap));
            var id = nearest?.Fragment.Id;
            // The merge form, as the Near notice gives it: this fragment is already saved, so superseding the old one
            // alone would leave this one beside the successor as a second copy of the new view.
            parts.Add(nearest is null
                ? $"this reads like a change of mind; `supersede <old>,{fresh.Id} --content <the one view>` is the way to mark what it replaces, "
                    + "so the old view stays one `show` away; kept as written."
                : $"this reads like a change of mind. If it replaces #{id} ({(id == namedNear ? "named above" : OneLine(nearest.Fragment, LintPreviewChars))}), "
                    + $"`supersede {id},{fresh.Id} --content <the one view>` keeps the old view one `show` away; kept as written.");
        }

        if (!isState && UndatedRelativeWords(fresh.Content) is { Count: > 0 } words)
        {
            parts.Add($"{string.Join(", ", words.Select(w => $"\"{w}\""))} with no date in the text: anchor {(words.Count == 1 ? "it" : "them")} with a date, "
                + "or if the whole fragment is a present state, `--state` lets it be closed later (`add --help` documents --state).");
        }

        return parts.Count == 0 ? null : $"(Lint: {string.Join(" Also ", parts)})";
    }

    /// <summary>A fragment's content cut to <paramref name="maxContent"/> on one line, as a notice quotes it.</summary>
    public static string OneLine(ContextFragmentEntity f, int maxContent) =>
        Render(f, maxContent).Split('\n', 2)[1].ReplaceLineEndings(" ");
}
