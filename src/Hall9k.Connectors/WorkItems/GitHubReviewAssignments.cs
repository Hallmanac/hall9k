using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.Text;

namespace Hall9k.Connectors.WorkItems;

/// <summary>One open pull request the search below found, as gh reported it.</summary>
public sealed record ReviewRequestedPullRequest(int Number, string Url, string Title, string? Body);

/// <summary>
/// A pull request's own author, read off the identical <c>pullRequest</c> node the timeline and
/// mention queries already fetch — zero new <c>gh</c> calls (security review idea 6be68ee2,
/// finding 1). <see cref="AccountId"/> is GitHub's numeric <c>databaseId</c>, read through the
/// <c>User</c>/<c>Bot</c> inline fragments <c>Actor</c> itself does not carry the field on — the
/// membership gate matches on this alone, never <see cref="Login"/>, so a renamed account still
/// matches and a same-named impostor never does. Null when GitHub reports no author at all (a
/// deleted account), which the gate reads the identical way it reads a member with no declared
/// account: nothing proves the request is theirs. <see cref="Association"/> is GitHub's own
/// <c>authorAssociation</c> — carried for the park card, never consulted by the gate itself.
/// </summary>
public sealed record PullRequestAuthor(string? Login, long? AccountId, string? Association);

/// <summary>
/// The login <c>gh</c> is authenticated as right now, or why it could not be read —
/// <see cref="GitHubReviewAssignments.ReadCurrentLoginAsync"/>'s answer. Exactly one of
/// <see cref="Login"/> and <see cref="Error"/> is ever set. <see cref="AuthenticationRefusal"/>
/// tells the one failure whose remedy is a login (<c>gh auth login</c>) apart from every other,
/// whose remedy is the tool or the machine.
/// </summary>
public sealed record GitHubLoginRead(string? Login, string? Error, bool AuthenticationRefusal);

/// <summary>
/// Who most recently changed a login's reviewer-request state on a pull request, and when —
/// honestly null in either field when the timeline read could not attribute it (AGENTS.md, never
/// guess at unobserved facts). <see cref="RequestedAt"/> is GitHub's own event timestamp, not
/// this install's poll time — the caller decides which one to record as the observation moment.
/// <see cref="Found"/> is the fact <see cref="Login"/>/<see cref="RequestedAt"/> alone cannot
/// carry (independent pre-PR review, cycle 1, adversarial lens): whether a matching timeline
/// event of the requested <see cref="ReviewTimelineEventKind"/> was actually observed at all,
/// decoupled from whether its actor or timestamp could also be read. A caller deciding whether a
/// withdrawal genuinely happened needs this, not the attribution — a removal event with no
/// readable actor is still a removal, and a gh failure or a genuinely absent event must never be
/// read as one.
/// <para>
/// <see cref="Author"/> is the pull request's own author, read off the same timeline query
/// response at zero extra cost (security review idea 6be68ee2, finding 1) — set whenever the
/// pull request itself resolved, whether or not a matching timeline event was ever found.
/// </para>
/// <para>
/// <see cref="PullRequestMergedOrClosed"/> is the pull request's own <c>state</c>, read off the
/// same response: true only when GitHub reported it <c>MERGED</c> or <c>CLOSED</c>. A failed read,
/// an unresolved pull request, or any other state is false, so nothing ever reads a failure as a
/// finished pull request.
/// </para>
/// </summary>
public sealed record ReviewRequestActor(
    bool Found, string? Login, DateTimeOffset? RequestedAt, PullRequestAuthor? Author = null,
    bool PullRequestMergedOrClosed = false);

/// <summary>
/// One comment <see cref="GitHubReviewAssignments.FindMentionCommentsAsync"/> found mentioning the
/// install's own login on a pull request (idea 2f079bcd, auto-pr-review's second trigger) — an
/// issue comment, a review-comment thread reply, a review's own top-level body, or the pull
/// request's own description, whichever carried the <c>@login</c> text.
/// <see cref="AuthorLogin"/> is what the caller filters the install's own comments out with (a
/// comment the install itself wrote never counts), and <see cref="CommentId"/> — GitHub's GraphQL
/// node id — is the dedupe key a later sweep tick compares against so the same comment never fires
/// twice.
/// <see cref="DatabaseId"/> is the numeric REST id, set only when this comment is an inline
/// review-comment-thread reply — the one shape the REST reply endpoint's <c>in_reply_to</c>
/// parameter actually accepts (<c>resolve-review-threads</c>'s own doc: "Sending a node id to the
/// REST endpoint 404s"). Null for an issue comment, a review body, or the pull request's own
/// description — none of those is a thread the REST endpoint can reply into, so a caller reading
/// null already knows to post an ordinary comment instead of attempting <c>in_reply_to</c>.
/// <see cref="AuthorAccountId"/> is the comment author's numeric GitHub id, at zero extra cost off
/// the identical query — <c>AttachMentionAsync</c>'s own membership gate on a follow-up comment
/// matches on this alone, never <see cref="AuthorLogin"/> (security review idea 6be68ee2, finding
/// 1). Null when GitHub reports no author at all — a deleted account.
/// </summary>
public sealed record PullRequestMentionComment(
    string CommentId, string AuthorLogin, string Body, string Url, DateTimeOffset CreatedAt,
    long? DatabaseId = null, long? AuthorAccountId = null);

/// <summary>
/// <see cref="GitHubReviewAssignments.FindMentionCommentsAsync"/>'s full answer: the mentioning
/// comments themselves, and the pull request's own author — read off the identical response, so a
/// fresh mint triggered by a mention gates on the pull request's author exactly as a
/// review-requested mint does, at no extra <c>gh</c> call.
/// </summary>
public sealed record PullRequestMentionSearch(
    IReadOnlyList<PullRequestMentionComment> Comments, PullRequestAuthor? Author);

/// <summary>
/// Which half of a login's reviewer-request history <see cref="GitHubReviewAssignments.FindMostRecentRequestActorAsync"/>
/// should walk the timeline for: <see cref="Requested"/> for who most recently asked for this
/// login as a reviewer (the assignment's own provenance), <see cref="Removed"/> for who most
/// recently withdrew that request (a recall's own provenance). The two are never the same
/// timeline entry — asking for the most recent match of either kind, as a single lookup once
/// did, attributes a request's own requester as its recaller whenever no removal exists at all
/// (independent pre-PR review, adversarial lens, cycle 1).
/// </summary>
public enum ReviewTimelineEventKind
{
    Requested,
    Removed,
}

/// <summary>
/// The discovery half of the auto-pr-review feature (idea e5e98a33): finding which open pull
/// requests currently request this install's own login as a reviewer, in a repository nothing
/// has adopted a task from yet — the one read nothing in this codebase already does, since every
/// existing GitHub read (<see cref="GitHubPullRequestProvider"/>, closeout's own
/// <c>GitHubPullRequestInspector</c>) starts from a pull request the platform already knows the
/// number of.
/// <para>
/// <see cref="CurrentLoginAsync"/> is read fresh through <c>gh</c> every time it is called,
/// deliberately never cached on a connection record: a stale login would silently stop matching
/// new assignments (or start matching someone else's) the moment the machine's <c>gh auth</c>
/// session changes, and a poll that goes quiet that way looks exactly like an idle queue.
/// </para>
/// </summary>
public sealed class GitHubReviewAssignments(ProcessRunner? runner = null)
{
    private readonly ProcessRunner runner = runner ?? ExternalProcess.Runner;

    // last: 20 is the same deliberate cap GitHubPullRequestInspector's own reviewRequests query
    // uses, for the same reason — a pull request with a reviewer-request history this long has
    // left the range this feature reads, and reading past it silently would risk missing the
    // most recent entry rather than the oldest.
    private const string TimelineFragment =
        """
        fragment ReviewTimeline on PullRequest {
          state
          author { login ... on User { databaseId } ... on Bot { databaseId } }
          authorAssociation
          timelineItems(last: 20, itemTypes: [REVIEW_REQUESTED_EVENT, REVIEW_REQUEST_REMOVED_EVENT]) {
            nodes {
              __typename
              ... on ReviewRequestedEvent {
                createdAt
                actor { login }
                requestedReviewer { __typename ... on User { login } ... on Bot { login } }
              }
              ... on ReviewRequestRemovedEvent {
                createdAt
                actor { login }
                requestedReviewer { __typename ... on User { login } ... on Bot { login } }
              }
            }
          }
        }
        """;

    private const string TimelineQuery =
        """
        query($owner: String!, $name: String!, $number: Int!) {
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) { ...ReviewTimeline }
          }
        }

        """ + TimelineFragment;

    /// <summary>
    /// The most pull requests one batched timeline read asks for. Each costs one 20-node
    /// connection, so 50 keeps a call far inside GitHub's GraphQL node and complexity limits.
    /// </summary>
    internal const int TimelineBatchSize = 50;

    /// <summary>
    /// The login <c>gh</c> is authenticated as right now — read back from GitHub at call time,
    /// never a configured or previously-observed name. Null when <c>gh</c> could not answer (not
    /// installed, not authenticated, offline): the poll treats that exactly like any other failed
    /// inspection rather than crashing the sweep.
    /// </summary>
    public async Task<string?> CurrentLoginAsync(string workingDirectory, CancellationToken cancellationToken) =>
        (await ReadCurrentLoginAsync(workingDirectory, cancellationToken)).Login;

    /// <summary>
    /// The same read, with the failure kept instead of swallowed — what a
    /// <c>tracker-assignee</c> claim gate needs (idea 64c75e43), since a gate that fails closed
    /// has to say <em>why</em> it could not read this install's own identity and what ends the
    /// hold. <see cref="CurrentLoginAsync"/> is this method with the reason dropped, which is
    /// right for a poll whose only move is to try again next tick.
    /// <para>
    /// <see cref="GitHubLoginRead.AuthenticationRefusal"/> is true only when gh actually said the
    /// account was the problem, matched on the same two strings
    /// <c>GitHubWorkItemProvider.Explain</c> matches: a gh that will not start at all, or a
    /// proxy asking for its own credentials, is somebody else's failure and must not send the
    /// reader to re-authenticate a login nothing refused.
    /// </para>
    /// </summary>
    public async Task<GitHubLoginRead> ReadCurrentLoginAsync(
        string workingDirectory, CancellationToken cancellationToken)
    {
        ProcessResult result;
        try
        {
            result = await runner("gh", ["api", "user", "-q", ".login"], workingDirectory, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new GitHubLoginRead(
                null,
                $"gh could not be run from {workingDirectory} to read the login it is authenticated as: "
                + $"{RelayedText.OneLine(exception.Message)}",
                AuthenticationRefusal: false);
        }

        string login = result.StandardOutput.Trim();
        if (result.ExitCode == 0 && login.Length > 0)
        {
            return new GitHubLoginRead(login, null, AuthenticationRefusal: false);
        }

        // gh's stderr on the way into a sentence a terminal prints and a one-line status row
        // frames, so it goes through RelayedText first — exactly what every other gh-stderr path
        // in this feature does (GitHubWorkItemProvider.Explain, ExplainCreate). The commonest
        // failure here is the unauthenticated one, whose message is several lines of its own, and
        // an error carrying those newlines verbatim breaks the row that quotes it (independent
        // pre-PR review, cycle 1, adversarial lens). Folding costs the matching below nothing:
        // the words are all still there, on one line.
        string reported = RelayedText.OneLine(result.StandardError).Trim();
        return new GitHubLoginRead(
            null,
            result.ExitCode == 0
                ? $"gh api user exited successfully from {workingDirectory} but printed no login, so this "
                  + "install's own GitHub identity is unknown."
                : $"gh api user exited {result.ExitCode} from {workingDirectory}: {reported}",
            AuthenticationRefusal: reported.Contains("gh auth login", StringComparison.OrdinalIgnoreCase)
                || reported.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Every open pull request in <paramref name="repository"/> (<c>owner/repo</c>) currently
    /// review-requesting <paramref name="login"/>, per GitHub's own search index — read fresh
    /// every call, never diffed against a prior snapshot here. Throws on a <c>gh</c> failure
    /// rather than returning an empty list, so a project this cannot reach counts as a failed
    /// inspection for the poll's own backoff rather than reading as "nothing is assigned here."
    /// <para>
    /// <c>--limit</c> is explicit rather than left at gh's own default of 30 (independent pre-PR
    /// review, cycle 1, conformance lens): a repository with more standing requests than the
    /// default page silently truncates both this read and <c>ConcludeWithdrawnAsync</c>'s own
    /// comparison against it, which reads a truncated candidate as recalled and abandons a task
    /// nobody withdrew. 500 is far beyond any reviewer queue a real install carries — a login
    /// with that many simultaneous requests has a different problem than this poll can solve —
    /// so a real truncation should never happen in practice; it is chosen explicitly rather than
    /// left to gh's own default precisely so it never becomes an invisible one again.
    /// </para>
    /// </summary>
    public async Task<IReadOnlyList<ReviewRequestedPullRequest>> ListReviewRequestedAsync(
        string repository, string login, string workingDirectory, CancellationToken cancellationToken)
    {
        ProcessResult result = await runner(
            "gh",
            [
                "pr", "list", "--repo", repository, "--state", "open", "--limit", "500",
                "--search", $"review-requested:{login}", "--json", "number,url,title,body",
            ],
            workingDirectory, cancellationToken);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"gh pr list --repo {repository} --search \"review-requested:{login}\" exited "
                + $"{result.ExitCode}: {result.StandardError.Trim()}");
        }

        return ParseReviewRequested(result.StandardOutput);
    }

    /// <summary>Split from the gh call so the mapping is testable against recorded gh output.</summary>
    internal static IReadOnlyList<ReviewRequestedPullRequest> ParseReviewRequested(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<ReviewRequestedPullRequest> found = [];
        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            if (!item.TryGetProperty("number", out JsonElement numberElement)
                || numberElement.ValueKind != JsonValueKind.Number
                || !numberElement.TryGetInt32(out int number))
            {
                continue;
            }

            string url = ReadString(item, "url") ?? string.Empty;
            string title = ReadString(item, "title") ?? string.Empty;
            string? body = ReadString(item, "body") is { Length: > 0 } bodyText ? bodyText : null;
            found.Add(new ReviewRequestedPullRequest(number, url, title, body));
        }

        return found;
    }

    // last: 100 on every leg — a generous cap in the TimelineQuery's own spirit (that field's own
    // doc explains the choice): a pull request carrying more comments, review threads, or reviews
    // than this has left the range this feature reads, and reading past it silently risks missing
    // the very mention this poll exists to find rather than the oldest one. Nested per-thread
    // comments are capped lower (last: 20) because a thread with more replies than that is rare
    // and the query's own cost is threads times comments.
    private const string MentionQuery =
        """
        query($owner: String!, $name: String!, $number: Int!) {
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              id
              author { login ... on User { databaseId } ... on Bot { databaseId } }
              authorAssociation
              body url createdAt
              comments(last: 100) {
                nodes { id author { login ... on User { databaseId } ... on Bot { databaseId } } body url createdAt }
              }
              reviewThreads(last: 100) {
                nodes {
                  comments(last: 20) {
                    nodes { id databaseId author { login ... on User { databaseId } ... on Bot { databaseId } } body url createdAt }
                  }
                }
              }
              reviews(last: 100) {
                nodes { id author { login ... on User { databaseId } ... on Bot { databaseId } } body url submittedAt }
              }
            }
          }
        }
        """;

    /// <summary>
    /// Every open pull request in <paramref name="repository"/> currently mentioning
    /// <paramref name="login"/> anywhere GitHub's own <c>mentions:</c> search qualifier looks — a
    /// direct <c>@login</c> mention, never a team handle, which is a different qualifier the
    /// search never matches (idea 2f079bcd, decision 1). Read fresh every call, exactly like
    /// <see cref="ListReviewRequestedAsync"/>, and for the identical reason: this is the
    /// discovery half, never a diffed snapshot.
    /// </summary>
    public async Task<IReadOnlyList<ReviewRequestedPullRequest>> ListMentionedAsync(
        string repository, string login, string workingDirectory, CancellationToken cancellationToken)
    {
        ProcessResult result = await runner(
            "gh",
            [
                "pr", "list", "--repo", repository, "--state", "open", "--limit", "500",
                "--search", $"mentions:{login}", "--json", "number,url,title,body",
            ],
            workingDirectory, cancellationToken);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"gh pr list --repo {repository} --search \"mentions:{login}\" exited "
                + $"{result.ExitCode}: {result.StandardError.Trim()}");
        }

        return ParseReviewRequested(result.StandardOutput);
    }

    /// <summary>
    /// Every comment on one pull request whose text actually names <paramref name="login"/> as an
    /// <c>@mention</c> — issue comments, review-comment thread replies, and a review's own
    /// top-level body, all three read in one query and merged, oldest first — alongside the pull
    /// request's own author, read off the identical response at zero extra cost (security review
    /// idea 6be68ee2, finding 1). The <c>mentions:</c> search above says a pull request carries a
    /// mention somewhere; this is what finds which comment it actually is, since the search itself
    /// names no comment id.
    /// <para>
    /// A comment authored by <paramref name="login"/> itself is excluded here, at the source,
    /// rather than left to the caller: the install's own comments never count as a trigger (idea
    /// 2f079bcd, decision 2), and a caller that forgot the filter would otherwise see its own
    /// replies as fresh mentions forever.
    /// </para>
    /// </summary>
    public async Task<PullRequestMentionSearch> FindMentionCommentsAsync(
        string owner, string name, int number, string login, string workingDirectory, CancellationToken cancellationToken)
    {
        ProcessResult result = await runner(
            "gh",
            [
                "api", "graphql",
                "-f", $"query={MentionQuery}",
                "-f", $"owner={owner}",
                "-f", $"name={name}",
                "-F", $"number={number}",
            ],
            workingDirectory, cancellationToken);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"gh api graphql (mentions on {owner}/{name}#{number}) exited {result.ExitCode}: "
                + $"{result.StandardError.Trim()}");
        }

        return new PullRequestMentionSearch(
            ParseMentionComments(result.StandardOutput, login), ParseMentionPullRequestAuthor(result.StandardOutput));
    }

    /// <summary>Split from the gh call so the mapping is testable against recorded gh output.</summary>
    internal static IReadOnlyList<PullRequestMentionComment> ParseMentionComments(string json, string login)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (!TryGetMentionPullRequest(document, out JsonElement pullRequest))
        {
            // "pullRequest": null — a stale number in a repository that has moved or renamed.
            // Honestly nothing found rather than a guess (AGENTS.md).
            return [];
        }

        Regex mentionPattern = MentionPattern(login);
        List<PullRequestMentionComment> found = [];
        AddMatching(pullRequest, "comments", found, login, mentionPattern);
        if (pullRequest.TryGetProperty("reviewThreads", out JsonElement threads)
            && threads.TryGetProperty("nodes", out JsonElement threadNodes)
            && threadNodes.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement thread in threadNodes.EnumerateArray())
            {
                // The one shape whose comments the REST reply endpoint's own in_reply_to actually
                // accepts (an inline review-comment-thread reply) — databaseId is read here alone,
                // never for an issue comment or a review body, so a caller reading a non-null
                // DatabaseId already knows which reply mechanism applies (PullRequestMentionComment's
                // own doc).
                AddMatching(thread, "comments", found, login, mentionPattern, includeDatabaseId: true);
            }
        }

        AddMatching(pullRequest, "reviews", found, login, mentionPattern, timestampProperty: "submittedAt");

        // The pull request's own description mentions the login just as validly as a comment does —
        // GitHub's mentions: search matches it too (idea 2f079bcd's own search qualifier) — but it is
        // not a node inside any of the three collections above, so ParseMentionComments would
        // otherwise find the pull request through the search and then find nothing to act on every
        // single sweep (independent pre-PR review, cycle 1, conformance lens, low). Read directly off
        // the pull request object itself; there is no reply-capable thread and no numeric REST id for
        // a description, so DatabaseId stays null exactly as it does for an issue comment or a review
        // body — a caller replies with an ordinary PR comment.
        if (TryBuildMatch(pullRequest, login, mentionPattern, "createdAt", includeDatabaseId: false) is { } description)
        {
            found.Add(description);
        }

        return [.. found.OrderBy(comment => comment.CreatedAt)];
    }

    /// <summary>
    /// Bounded on the far side only: a GitHub username is [A-Za-z0-9-], so "@brian" must not be
    /// read as a mention of "brian" when the text actually says "@brianhall99" or "@brian-2" — a
    /// plain Contains check matches both as a false positive (independent pre-PR review, cycle 1,
    /// adversarial lens). The near side needs no boundary of its own: GitHub reads "@login" as a
    /// mention regardless of what character precedes the "@" (mid-word "cc@login" included), so
    /// anchoring there would silently drop genuine mentions instead.
    /// </summary>
    private static Regex MentionPattern(string login) => new(
        $@"@{Regex.Escape(login)}(?![A-Za-z0-9-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="body"/> tags <paramref name="login"/>, by the same boundary rule the sweep's own match applies (<see cref="MentionPattern"/>).</summary>
    public static bool MentionsLogin(string body, string login) => MentionPattern(login).IsMatch(body);

    /// <summary>
    /// One <c>{ nodes: [...] }</c> collection's own mentioning comments, appended to
    /// <paramref name="found"/> — the shared walk <see cref="ParseMentionComments"/> runs over
    /// issue comments, each review thread's own replies, and review bodies alike, since all three
    /// share the identical <c>id</c>/<c>author</c>/<c>body</c>/<c>url</c> shape and differ only in
    /// which timestamp field GitHub names it (a review's own <c>submittedAt</c> rather than every
    /// comment shape's <c>createdAt</c>).
    /// </summary>
    private static void AddMatching(
        JsonElement parent, string collectionProperty, List<PullRequestMentionComment> found, string login,
        Regex mentionPattern, string timestampProperty = "createdAt", bool includeDatabaseId = false)
    {
        if (!parent.TryGetProperty(collectionProperty, out JsonElement collection)
            || !collection.TryGetProperty("nodes", out JsonElement nodes)
            || nodes.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (JsonElement node in nodes.EnumerateArray())
        {
            if (TryBuildMatch(node, login, mentionPattern, timestampProperty, includeDatabaseId) is { } match)
            {
                found.Add(match);
            }
        }
    }

    /// <summary>One node's own mention match, shared by every caller of <see cref="AddMatching"/> and the pull request's own description — null when it does not mention <paramref name="login"/> at all, is blank, or was written by the login itself.</summary>
    private static PullRequestMentionComment? TryBuildMatch(
        JsonElement node, string login, Regex mentionPattern, string timestampProperty, bool includeDatabaseId)
    {
        string? id = ReadString(node, "id");
        string? body = ReadString(node, "body");
        bool hasAuthor = node.TryGetProperty("author", out JsonElement author) && author.ValueKind == JsonValueKind.Object;
        string? authorLogin = hasAuthor ? ReadString(author, "login") : null;
        long? authorAccountId = hasAuthor && author.TryGetProperty("databaseId", out JsonElement authorIdElement)
            && authorIdElement.ValueKind == JsonValueKind.Number && authorIdElement.TryGetInt64(out long parsedAuthorId)
                ? parsedAuthorId
                : null;
        if (id.IsBlank() || body.IsBlank() || authorLogin.IsBlank()
            || string.Equals(authorLogin, login, StringComparison.OrdinalIgnoreCase)
            || !mentionPattern.IsMatch(body))
        {
            return null;
        }

        string url = ReadString(node, "url") ?? string.Empty;
        DateTimeOffset createdAt =
            ReadString(node, timestampProperty) is { } stamp
            && DateTimeOffset.TryParse(
                stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
                ? parsed
                : DateTimeOffset.MinValue;
        long? databaseId = includeDatabaseId && node.TryGetProperty("databaseId", out JsonElement databaseIdElement)
            && databaseIdElement.ValueKind == JsonValueKind.Number && databaseIdElement.TryGetInt64(out long parsedDatabaseId)
                ? parsedDatabaseId
                : null;
        return new PullRequestMentionComment(id, authorLogin, body, url, createdAt, databaseId, authorAccountId);
    }

    /// <summary>Shared with <see cref="ParseMentionComments"/> so both readers of the identical
    /// response agree on what "no pull request resolved" means.</summary>
    private static bool TryGetMentionPullRequest(JsonDocument document, out JsonElement pullRequest)
    {
        if (document.RootElement.TryGetProperty("data", out JsonElement data)
            && data.TryGetProperty("repository", out JsonElement repository)
            && repository.ValueKind == JsonValueKind.Object
            && repository.TryGetProperty("pullRequest", out JsonElement found)
            && found.ValueKind == JsonValueKind.Object)
        {
            pullRequest = found;
            return true;
        }

        pullRequest = default;
        return false;
    }

    /// <summary>Split from the gh call so the mapping is testable against recorded gh output — the
    /// pull request's own author, read off <see cref="MentionQuery"/>'s identical response.</summary>
    internal static PullRequestAuthor? ParseMentionPullRequestAuthor(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return TryGetMentionPullRequest(document, out JsonElement pullRequest) ? ReadAuthor(pullRequest) : null;
    }

    /// <summary>
    /// Who most recently requested or withdrew <paramref name="login"/> as a reviewer on this
    /// pull request, and when GitHub recorded it — the provenance a newly observed assignment or
    /// recall is recorded against. <paramref name="kind"/> restricts the walk to that one half of
    /// the timeline: the most recent event of either kind, regardless of which, would attribute a
    /// request's own requester as its recaller whenever the pull request carries no removal event
    /// at all (independent pre-PR review, adversarial lens, cycle 1) — a caller recording who
    /// requested asks for <see cref="ReviewTimelineEventKind.Requested"/>, a caller recording who
    /// recalled asks for <see cref="ReviewTimelineEventKind.Removed"/>, and neither ever sees the
    /// other's kind of event. Best-effort: a <c>gh</c> failure or a timeline this method cannot
    /// read returns an actor whose fields are both null rather than throwing, since a missing
    /// "who" must never block recording the "what" and "when" the caller already knows.
    /// </summary>
    public async Task<ReviewRequestActor> FindMostRecentRequestActorAsync(
        string owner, string name, int number, string login, ReviewTimelineEventKind kind,
        string workingDirectory, CancellationToken cancellationToken)
    {
        ProcessResult result;
        try
        {
            result = await runner(
                "gh",
                [
                    "api", "graphql",
                    "-f", $"query={TimelineQuery}",
                    "-f", $"owner={owner}",
                    "-f", $"name={name}",
                    "-F", $"number={number}",
                ],
                workingDirectory, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new ReviewRequestActor(Found: false, null, null);
        }

        if (result.ExitCode != 0)
        {
            return new ReviewRequestActor(Found: false, null, null);
        }

        try
        {
            return ParseMostRecentRequestActor(result.StandardOutput, login, kind);
        }
        catch (Exception exception) when (
            exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new ReviewRequestActor(Found: false, null, null);
        }
    }

    /// <summary>
    /// <see cref="FindMostRecentRequestActorAsync"/> for many pull requests of one repository at
    /// once: one <c>gh api graphql</c> call per <see cref="TimelineBatchSize"/> numbers, each pull
    /// request an aliased selection read by the single read's own rules. The answer holds only the
    /// pull requests a call actually resolved. One that is absent was not observed this time,
    /// whether its entry came back null, lacked a field, was named by an error, or its whole call
    /// failed. gh exits non-zero whenever any entry errs while still printing the partial
    /// <c>data</c>, so the exit code alone never discards the entries that did resolve.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, ReviewRequestActor>> FindMostRecentRequestActorsAsync(
        string owner, string name, IReadOnlyCollection<int> numbers, string login, ReviewTimelineEventKind kind,
        string workingDirectory, CancellationToken cancellationToken)
    {
        Dictionary<int, ReviewRequestActor> found = [];
        foreach (int[] batch in numbers.Distinct().Chunk(TimelineBatchSize))
        {
            ProcessResult result;
            try
            {
                result = await runner(
                    "gh",
                    [
                        "api", "graphql",
                        "-f", $"query={BatchedTimelineQuery(batch)}",
                        "-f", $"owner={owner}",
                        "-f", $"name={name}",
                    ],
                    workingDirectory, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                continue;
            }

            try
            {
                foreach ((int number, ReviewRequestActor actor) in ParseMostRecentRequestActors(
                    result.StandardOutput, batch, login, kind))
                {
                    found[number] = actor;
                }
            }
            catch (Exception exception) when (
                exception is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // No usable data object in the output: nothing in this call was observed.
            }
        }

        return found;
    }

    /// <summary>The alias one pull request's selection carries in a batched timeline query.</summary>
    internal static string TimelineAlias(int number) =>
        "pr" + number.ToString(CultureInfo.InvariantCulture);

    internal static string BatchedTimelineQuery(IEnumerable<int> numbers)
    {
        StringBuilder query = new("query($owner: String!, $name: String!) {\n  repository(owner: $owner, name: $name) {\n");
        foreach (int number in numbers)
        {
            query.Append(CultureInfo.InvariantCulture, $"    {TimelineAlias(number)}: pullRequest(number: {number}) {{ ...ReviewTimeline }}\n");
        }

        return query.Append("  }\n}\n\n").Append(TimelineFragment).ToString();
    }

    /// <summary>
    /// The batched read's parse, split from the gh call so it is testable against recorded gh
    /// output. Throws <see cref="JsonException"/> on output that is not JSON at all.
    /// </summary>
    internal static IReadOnlyDictionary<int, ReviewRequestActor> ParseMostRecentRequestActors(
        string json, IReadOnlyCollection<int> numbers, string login, ReviewTimelineEventKind kind)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Dictionary<int, ReviewRequestActor> found = [];
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("data", out JsonElement data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("repository", out JsonElement repository)
            || repository.ValueKind != JsonValueKind.Object)
        {
            return found;
        }

        HashSet<string> erred = ErredAliases(document.RootElement);
        foreach (int number in numbers)
        {
            string alias = TimelineAlias(number);
            if (!erred.Contains(alias)
                && repository.TryGetProperty(alias, out JsonElement pullRequest)
                && TryParsePullRequestTimeline(pullRequest, login, kind) is { } actor)
            {
                found[number] = actor;
            }
        }

        return found;
    }

    /// <summary>
    /// One entry of a batch, where a malformed node costs only that entry rather than the whole
    /// call. The batch's answer decides whether a task is recalled and whether its pull request
    /// is remembered as finished and never read again, so an entry counts only when it carries
    /// everything the fragment asks for: a <c>state</c>, and a <c>__typename</c> on every
    /// timeline node. Without the first, a removal could recall a task whose pull request's state
    /// was never seen; without the second, a merged pull request could be remembered as finished
    /// off a timeline that was never actually read.
    /// </summary>
    private static ReviewRequestActor? TryParsePullRequestTimeline(
        JsonElement pullRequest, string login, ReviewTimelineEventKind kind)
    {
        if (!IsCompleteBatchEntry(pullRequest))
        {
            return null;
        }

        try
        {
            return ParsePullRequestTimeline(pullRequest, login, kind);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsCompleteBatchEntry(JsonElement pullRequest) =>
        pullRequest.ValueKind == JsonValueKind.Object
        && ReadString(pullRequest, "state") is not null
        && pullRequest.TryGetProperty("timelineItems", out JsonElement timelineItems)
        && timelineItems.ValueKind == JsonValueKind.Object
        && timelineItems.TryGetProperty("nodes", out JsonElement nodes)
        && nodes.ValueKind == JsonValueKind.Array
        && nodes.EnumerateArray().All(node =>
            node.ValueKind == JsonValueKind.Object && ReadString(node, "__typename") is not null);

    /// <summary>Every alias a GraphQL error's <c>path</c> names under <c>repository</c>; an entry an error touched is not trusted.</summary>
    private static HashSet<string> ErredAliases(JsonElement root)
    {
        HashSet<string> erred = new(StringComparer.Ordinal);
        if (!root.TryGetProperty("errors", out JsonElement errors) || errors.ValueKind != JsonValueKind.Array)
        {
            return erred;
        }

        foreach (JsonElement error in errors.EnumerateArray())
        {
            if (error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("path", out JsonElement path)
                && path.ValueKind == JsonValueKind.Array
                && path.GetArrayLength() >= 2
                && path[1].ValueKind == JsonValueKind.String
                && path[1].GetString() is { } alias)
            {
                erred.Add(alias);
            }
        }

        return erred;
    }

    /// <summary>Split from the gh call so the mapping is testable against recorded gh output.</summary>
    internal static ReviewRequestActor ParseMostRecentRequestActor(string json, string login, ReviewTimelineEventKind kind)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        // A pull request GraphQL cannot resolve (a stale number in a repository that has moved
        // or renamed) returns "pullRequest": null rather than an error, with no "timelineItems"
        // to walk — honestly unattributed rather than a guess.
        return document.RootElement.TryGetProperty("data", out JsonElement data)
            && data.TryGetProperty("repository", out JsonElement repository)
            && repository.ValueKind == JsonValueKind.Object
            && repository.TryGetProperty("pullRequest", out JsonElement pullRequest)
            && ParsePullRequestTimeline(pullRequest, login, kind) is { } actor
                ? actor
                : new ReviewRequestActor(Found: false, null, null);
    }

    /// <summary>
    /// One <c>pullRequest</c> node's answer, shared by the single and the batched read. Null when
    /// the node is not an object or carries no <c>timelineItems.nodes</c> array to walk.
    /// </summary>
    private static ReviewRequestActor? ParsePullRequestTimeline(
        JsonElement pullRequest, string login, ReviewTimelineEventKind kind)
    {
        if (pullRequest.ValueKind != JsonValueKind.Object
            || !pullRequest.TryGetProperty("timelineItems", out JsonElement timelineItems)
            || timelineItems.ValueKind != JsonValueKind.Object
            || !timelineItems.TryGetProperty("nodes", out JsonElement nodes)
            || nodes.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        PullRequestAuthor? author = ReadAuthor(pullRequest);
        bool mergedOrClosed = ReadString(pullRequest, "state") is "MERGED" or "CLOSED";

        string expectedTypeName = kind == ReviewTimelineEventKind.Requested
            ? "ReviewRequestedEvent"
            : "ReviewRequestRemovedEvent";

        // timelineItems' own `last:` ordering is oldest-first, so the most recent match is found
        // walking backward from the end rather than taking nodes[0].
        for (int index = nodes.GetArrayLength() - 1; index >= 0; index--)
        {
            JsonElement node = nodes[index];
            if (ReadString(node, "__typename") != expectedTypeName
                || !node.TryGetProperty("requestedReviewer", out JsonElement reviewer)
                || reviewer.ValueKind != JsonValueKind.Object
                || ReadString(reviewer, "login") is not { } reviewerLogin
                || !string.Equals(reviewerLogin, login, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? actorLogin = node.TryGetProperty("actor", out JsonElement actor) && actor.ValueKind == JsonValueKind.Object
                ? ReadString(actor, "login")
                : null;
            DateTimeOffset? requestedAt =
                ReadString(node, "createdAt") is { } stamp
                && DateTimeOffset.TryParse(
                    stamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
                    ? parsed
                    : null;
            return new ReviewRequestActor(Found: true, actorLogin, requestedAt, author, mergedOrClosed);
        }

        return new ReviewRequestActor(Found: false, null, null, author, mergedOrClosed);
    }

    /// <summary>
    /// The pull request's own author and association, read off a <c>pullRequest</c> node that
    /// already carries <c>author { login ... on User { databaseId } ... on Bot { databaseId } }</c>
    /// and <c>authorAssociation</c> as siblings of whatever else the caller's own query asked for.
    /// Null when GitHub reports no author at all — a deleted account.
    /// </summary>
    private static PullRequestAuthor? ReadAuthor(JsonElement pullRequest)
    {
        if (!pullRequest.TryGetProperty("author", out JsonElement author) || author.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? login = ReadString(author, "login");
        long? accountId = author.TryGetProperty("databaseId", out JsonElement idElement)
            && idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out long parsedId)
                ? parsedId
                : null;
        string? association = ReadString(pullRequest, "authorAssociation");
        return new PullRequestAuthor(login, accountId, association);
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
