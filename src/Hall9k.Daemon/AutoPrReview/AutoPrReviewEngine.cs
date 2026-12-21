using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.Text;
using Hall9k.Connectors.WorkItems;
using Hall9k.Daemon.ClaudeAccounts;
using Hall9k.Daemon.Execution;
using Hall9k.Domain.Features.AutoPrReview;
using Hall9k.Domain.Features.Owner;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Documents;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Features.Tasks.Queries;
using Hall9k.Domain.Features.Trust;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using Hall9k.Domain.Shared.ValueObjects;
using JasperFx.Events;
using Marten;
using Marten.Linq.MatchesSql;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Hall9k.Daemon.AutoPrReview;

/// <summary>
/// One sweep's tally, the <see cref="Hall9k.Daemon.Closeout.CloseoutSweepResult"/> shape applied
/// to this feature: <see cref="ProjectsFailed"/> feeds the monitor's own backoff decision exactly
/// as that sibling's <c>Failures</c> does, keyed the identical way — a project this sweep could
/// not reach at all (no repository resolved, gh itself unreachable) counts, one project's own
/// unrelated trouble (a single unreadable pull request) does not widen the interval for every
/// other project's own healthy reads. <see cref="ProjectsInspected"/> counts every registered
/// project since Decisions Log #161, not only the opted-in ones — a project recorded as off is
/// still read, because its requests are still recorded.
/// </summary>
public sealed record AutoPrReviewSweepResult(
    int ProjectsInspected, int ProjectsFailed, int TasksCreated, int AssignmentsRecalled);

/// <summary>
/// What one candidate's own decision came to: the outcome recorded against the pull request, the
/// task it produced or was covered by, whatever the outcome needs said in words to be actionable,
/// and the request actor read for it (null when nothing read one — an already-covered candidate
/// pays no timeline subprocess at all).
/// </summary>
internal sealed record MintAttempt(
    ReviewRequestOutcome Outcome, Guid? TaskId, string? Detail, ReviewRequestActor? Actor = null,
    PeerHold? Hold = null);

/// <summary>
/// <see cref="AutoPrReviewObservation.DecideMembershipGate"/>'s own answer: whether a candidate's
/// mint proceeds exactly as it does today (<see cref="Run"/>), still mints but leaves the
/// dispatch for a human (<see cref="Park"/>), or is not this sweep's to decide at all
/// (<see cref="Unknown"/>) because this node has not yet computed who the project's members are.
/// </summary>
internal enum MembershipGateDecision
{
    Run,
    Park,
    Unknown,
}

/// <summary>
/// The fleet peer a review request is being held for and the moment this node stops waiting for it
/// and mints itself if nothing covers the pull request by then.
/// </summary>
internal sealed record PeerHold(Guid LeaderNodeId, DateTimeOffset EndsAt)
{
    /// <summary>The words the row's detail and the one Info line say about the hold, in UTC because a log has no reader's clock.</summary>
    public string Describe() =>
        $"node {DomainId.Short(LeaderNodeId)} mints it first; this node mints at {EndsAt:yyyy-MM-dd HH:mm:ss}Z "
        + "if no task covers it by then";
}

/// <summary>
/// The words the once-per-pull-request Info line says about an outcome (Decisions Log #161), and
/// the decision of whether a line is owed at all — pure, so both are testable without a sweep.
/// </summary>
internal static class AutoPrReviewObservation
{
    /// <summary>
    /// A line is owed for a request nothing has recorded yet, and for one whose recorded answer
    /// has actually changed since — never for a standing request whose answer is the same as last
    /// tick's, which at a three-minute interval would bury every other line in the log.
    /// <para>
    /// The answer is the outcome <em>and</em> the task it names (independent pre-PR review, cycle
    /// 1, adversarial lens, low): a genuine re-review mints a second task under the same
    /// <see cref="ReviewRequestOutcome.TaskCreated"/> outcome, and comparing outcomes alone would
    /// suppress the one line an operator watching the log has to see for it — the transition this
    /// record exists to make visible. <paramref name="taskId"/> is the id the row is about to
    /// carry, so a sweep that merely rediscovers the same task still says nothing.
    /// </para>
    /// </summary>
    public static bool IsReportable(
        ObservedReviewRequest? recorded, ReviewRequestOutcome outcome, Guid? taskId) =>
        recorded is null || recorded.Outcome != outcome || recorded.TaskId != taskId;

    /// <summary>
    /// Whether this node holds a review request for a fleet peer instead of minting for it now, and
    /// if so which peer and until when. The node whose id sorts lowest among the owner's enrolled,
    /// unrevoked nodes, this one included, mints at once; every other node holds until GitHub's own
    /// requested-at time is older than <paramref name="hold"/>, so a peer's task has had the hold to
    /// replicate. Null means mint now.
    /// <para>
    /// Everything that could make the fleet unknowable reads as leader, because that is what every
    /// node did before this rule existed: a null <paramref name="enrolledNodeIds"/> (no chain
    /// computed yet, or none naming this owner) and an enrolled set naming only this node both
    /// answer null. A zero or negative hold means this node never defers, whatever its rank. The
    /// measure is <paramref name="requestedAt"/> and never when this node first saw the request, so
    /// a node that wakes late from sleep mints at once and nothing about the hold is persisted.
    /// </para>
    /// </summary>
    public static PeerHold? DecideMintHold(
        Guid thisNodeId, IReadOnlyCollection<Guid>? enrolledNodeIds, DateTimeOffset requestedAt,
        DateTimeOffset now, TimeSpan hold)
    {
        if (hold <= TimeSpan.Zero || enrolledNodeIds is null)
        {
            return null;
        }

        // Guid ordering is the one PullRequestReviewDuplicateRule already orders task ids by: for the
        // UUIDv7 ids this platform mints it is the ordering of the canonical string, so the lowest
        // node id is the one every node reading the same chain names.
        Guid leader = enrolledNodeIds.Append(thisNodeId).Min();
        if (leader == thisNodeId)
        {
            return null;
        }

        DateTimeOffset endsAt = requestedAt + hold;
        return now >= endsAt ? null : new PeerHold(leader, endsAt);
    }

    /// <summary>What every "off on this node" outcome and detail says.</summary>
    public const string OffOnThisNode = "auto pr-review is off on this node, so this one is yours to take by hand";

    /// <summary>The command that turns this node's own switch back on, recorded as the outcome's detail.</summary>
    public static string TurnBackOnHere(string projectName) =>
        $"h9k project set {projectName} --auto-pr-review-here on turns it back on here";

    /// <summary>
    /// Whether this node is the fleet's own leader for the follow-up lap of a task with no placement
    /// (task 7ae690f5; <see cref="DecideFollowUpDispatchNode"/> routes a placed task instead): the
    /// identical lowest-Guid ordering <see cref="DecideMintHold"/> already ranks a fresh mint by,
    /// but with no timeout or takeover — a follow-up lap answers one specific comment rather than a standing request that keeps being true, so there is no "the leader had
    /// a whole hold to replicate a task" moment for a peer to eventually take over from; every
    /// non-leader node simply never dispatches one, and the manual lever
    /// (<c>h9k pr review --since-my-review</c>) is what actually answers a comment the leader never
    /// gets to. A null <paramref name="enrolledNodeIds"/> reads as leader, the identical
    /// unknowable-fleet default <see cref="DecideMintHold"/> already applies.
    /// </summary>
    public static bool IsFleetLeader(Guid thisNodeId, IReadOnlyCollection<Guid>? enrolledNodeIds) =>
        enrolledNodeIds is null || enrolledNodeIds.Append(thisNodeId).Min() == thisNodeId;

    /// <summary>
    /// Why this node does not dispatch a mention follow-up lap on a task, or null when it does. A
    /// placed task dispatches only on the node it is placed on, wherever that node ranks; an unplaced
    /// one (queued before mints carried placement, or by hand without <c>--node</c>) falls back to
    /// <see cref="IsFleetLeader"/>.
    /// </summary>
    public static string? DecideFollowUpDispatchNode(
        Guid thisNodeId, Guid? placedOnNodeId, IReadOnlyCollection<Guid>? enrolledNodeIds) =>
        placedOnNodeId switch
        {
            { } placed when placed == thisNodeId => null,
            not null => "recorded; the task is placed on another node, so only that node dispatches its "
                + "follow-up and this node never claims or launches one; yours to take by hand with "
                + "h9k pr review --since-my-review",
            null when IsFleetLeader(thisNodeId, enrolledNodeIds) => null,
            null => "recorded; a fleet peer ranks first for this project's own follow-up dispatch, so this "
                + "node never claims or launches one — yours to take by hand with h9k pr review --since-my-review",
        };

    /// <summary>
    /// Whether a mention on this owner's own task is the pull request's author answering the
    /// review, which gets a row and no run: the comment's author is the pull request's author
    /// (matched by login, case-insensitively, since the sweep reads no account id for either side
    /// of this and GitHub logins are case-insensitive) and the task is following its pull request
    /// through (<paramref name="awaitsFollowThrough"/>, <c>TaskDecider.AwaitsPrReviewFollowThrough</c>).
    /// A task holding an unwalked report is not following anything through yet, so an author's
    /// mention there still takes the ordinary follow-up path, and a mention from anyone else always
    /// does. A pull request whose author could not be read (a null or blank login) is never matched.
    /// </summary>
    public static bool IsPullRequestAuthorReply(
        string? pullRequestAuthorLogin, string? commentAuthorLogin, bool awaitsFollowThrough) =>
        awaitsFollowThrough
        && pullRequestAuthorLogin.IsNotBlank()
        && string.Equals(pullRequestAuthorLogin.Trim(), commentAuthorLogin?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <c>AttachMentionAsync</c>'s own bounded follow-up dispatch is held for this task —
    /// the LIFETIME cap or the cooldown between laps (task 7ae690f5, Opus verdict 2026-09-27) —
    /// decided purely over facts already on the per-node <see cref="ObservedReviewMention"/> rows
    /// this task carries with <c>Outcome</c> <c>Attached</c>: <paramref name="priorAttachedCount"/>
    /// is how many follow-ups this node has ever dispatched for the task, and
    /// <paramref name="mostRecentAttachedAt"/> is the latest one's own <c>ObservedAt</c>. No new
    /// event or counter is needed because that outcome already records every dispatch. Null means
    /// dispatch; a non-null string is the detail an <see cref="ReviewMentionOutcome.AttachedNoFollowUp"/>
    /// row names, pointing at the manual lever (<c>h9k pr review --since-my-review</c>) the cap or
    /// cooldown leaves standing.
    /// </summary>
    public static string? DecideMentionFollowUpHold(
        int priorAttachedCount, DateTimeOffset? mostRecentAttachedAt, DateTimeOffset now, int cap, TimeSpan cooldown)
    {
        if (priorAttachedCount >= cap)
        {
            return $"this task has already dispatched {priorAttachedCount} mention follow-up lap(s), the "
                + $"lifetime cap of {cap} — yours to take by hand with h9k pr review --since-my-review";
        }

        if (mostRecentAttachedAt is { } lastAttachedAt)
        {
            DateTimeOffset readyAt = lastAttachedAt + cooldown;
            if (now < readyAt)
            {
                return $"the last mention follow-up lap dispatched at {lastAttachedAt:yyyy-MM-dd HH:mm:ss}Z; "
                    + $"this task cools down until {readyAt:yyyy-MM-dd HH:mm:ss}Z — yours to take by hand "
                    + "with h9k pr review --since-my-review";
            }
        }

        return null;
    }

    /// <summary>
    /// Whether the gate applies to a repository at all, by the rule <see cref="DecideMembershipGate"/>
    /// opens with: an explicit <c>--review-requires-membership</c> wins, otherwise it is on unless the
    /// repository is known to be private or internal. A visibility read that failed or was never made
    /// (null) is on. Shared with the closeout feedback gate so the two can never disagree about it.
    /// </summary>
    public static bool MembershipGateIsOn(bool? isPrivate, bool? explicitSetting) =>
        ReviewMembershipGateSetting.GateIsOn(isPrivate, explicitSetting);

    /// <summary>
    /// Whether hall9k team membership gates this pull request's own review request or mention
    /// before it runs unattended (security review idea 6be68ee2, finding 1): a private or
    /// internal repository already required an owner's own grant to see it at all, so it keeps
    /// today's collaborator behaviour; a public one does not, and GitHub's own reviewer-request
    /// or @mention surface can be worked by anyone who can open a pull request against it. The
    /// identical function also gates a mention follow-up's own dispatch, with the comment's
    /// author in place of the pull request's.
    /// <para>
    /// <paramref name="isPrivate"/> is this sweep's own fresh <c>gh repo view --json isPrivate</c>
    /// read — true for both PRIVATE and INTERNAL, GitHub's own reading of the field — or null
    /// when that read failed. <paramref name="explicitSetting"/> is
    /// <c>h9k project set --review-requires-membership</c>'s own recorded value: true for on,
    /// false for off, null for unset (nothing recorded, or explicitly reset to <c>default</c>) —
    /// and it always overrides the visibility read when it is not null, an explicit choice being
    /// more specific than a computed one. A gate that ends up off needs no membership at all: a
    /// private repository, or an explicit off, runs exactly as it does today whatever
    /// <paramref name="memberAccountIds"/> holds.
    /// </para>
    /// <para>
    /// <paramref name="memberAccountIds"/> is null when this node has not yet computed the
    /// project's members' declared GitHub account ids at all (the first sweep after a restart, or
    /// a chain read that has not named this owner) — genuinely unknown, not "no members declared
    /// anything" — and answers <see cref="MembershipGateDecision.Unknown"/> rather than guessing
    /// either way: the caller skips this candidate without recording anything and asks again next
    /// sweep, since nothing here is the one-shot decision a mention comment id already is
    /// (<c>ProcessMentionAsync</c> stores <see cref="ObservedReviewMention"/> once and never
    /// revisits it). Matched against <paramref name="authorAccountId"/> by the numeric id alone,
    /// never a login, so a renamed account still matches and a same-named impostor never does — a
    /// Bot's own numeric id runs through the identical check and parks exactly like any other
    /// account this project's members never declared.
    /// </para>
    /// </summary>
    public static MembershipGateDecision DecideMembershipGate(
        bool? isPrivate, bool? explicitSetting, long? authorAccountId, IReadOnlyCollection<long>? memberAccountIds)
    {
        if (!MembershipGateIsOn(isPrivate, explicitSetting))
        {
            return MembershipGateDecision.Run;
        }

        if (memberAccountIds is null)
        {
            return MembershipGateDecision.Unknown;
        }

        return authorAccountId is { } id && memberAccountIds.Contains(id)
            ? MembershipGateDecision.Run
            : MembershipGateDecision.Park;
    }

    /// <summary>
    /// A fresh mention mint answers two separate "who is this task unattended against" questions
    /// the identical gate has to combine (independent pre-PR review, cycle 3, conformance lens):
    /// the comment's own author, since the mint dispatches unattended in answer to that comment,
    /// and the pull request's own author, since the checkout the run reviews is the pull request's
    /// regardless of who asked for a look at it. A review-requested mint only ever has the second
    /// question; a mention's own follow-up (<c>AttachMentionAsync</c>) only ever has the first,
    /// because the task it attaches to already answered the second at its own mint. <see
    /// cref="MembershipGateDecision.Park"/> wins over both other answers: a stranger's own pull
    /// request stays parked even when a member asked about it, and a stranger's own comment stays
    /// parked even on a member's pull request, exactly as each gate already decides alone.
    /// <see cref="MembershipGateDecision.Unknown"/> wins over <see cref="MembershipGateDecision.Run"/>
    /// otherwise, so a combined answer is never more confident than its least certain half.
    /// </summary>
    public static MembershipGateDecision CombineMembershipGates(
        MembershipGateDecision commentGate, MembershipGateDecision authorGate) =>
        (commentGate, authorGate) switch
        {
            (MembershipGateDecision.Park, _) or (_, MembershipGateDecision.Park) => MembershipGateDecision.Park,
            (MembershipGateDecision.Unknown, _) or (_, MembershipGateDecision.Unknown) => MembershipGateDecision.Unknown,
            _ => MembershipGateDecision.Run,
        };

    /// <summary>
    /// The outcome to record now, given whatever was recorded before. A request this install
    /// minted a task for keeps <see cref="ReviewRequestOutcome.TaskCreated"/> when a later sweep
    /// merely rediscovers that same task through the already-covered fast path: it is the same
    /// fact restated, and letting it overwrite the record would both rewrite what this install
    /// actually did about the request and spend a second Info line on one pull request on the
    /// very next tick — the exact noise the one-line-per-pull-request rule exists to prevent.
    /// A different task covering it (a human's own <c>--from-pr</c> adoption after this one was
    /// abandoned) is a genuinely different answer and is recorded as such.
    /// <para>
    /// A row that already carries GitHub's own requested-at time keeps whatever it recorded when
    /// this tick's timeline read came back without one (independent pre-PR review, cycle 1,
    /// adversarial lens, low). <c>FindMostRecentRequestActorAsync</c> answers a flaky
    /// <c>gh api graphql</c> the same way it answers a pull request GraphQL cannot resolve — an
    /// actor with null fields — so a single hiccup against a standing request would otherwise
    /// overwrite an <em>observed</em> timestamp's verdict with "GitHub's own requested-at time
    /// could not be read", flip back on the next successful tick, and spend two Info lines and a
    /// misleading <c>h9k status</c> row on a failure that changed nothing. A failed read is not
    /// new information about the request, and the row's own <c>RequestedAt</c> is still there:
    /// the honest record is the one an earlier sweep actually observed (AGENTS.md: never guess at
    /// unobserved facts — including guessing that what was observed has stopped being true). The
    /// hold itself is unaffected — nothing mints on a tick that could not read the time — and a
    /// request first seen during the hiccup has no recorded time at all, so it is recorded as
    /// unknown exactly as before.
    /// </para>
    /// </summary>
    public static ReviewRequestOutcome Settle(
        ObservedReviewRequest? recorded, ReviewRequestOutcome outcome, Guid? taskId) =>
        recorded switch
        {
            not null when outcome == ReviewRequestOutcome.HeldRequestTimeUnknown
                && recorded.RequestedAt is not null => recorded.Outcome,
            not null when recorded.Outcome == ReviewRequestOutcome.TaskCreated
                && outcome == ReviewRequestOutcome.AlreadyCovered
                && taskId is not null
                && recorded.TaskId == taskId => ReviewRequestOutcome.TaskCreated,
            // The identical rediscovery-of-the-same-task case, for a parked mint (independent
            // pre-PR review, cycle 1, adversarial lens, low): a non-member's mint records
            // TaskCreatedParked, and the very next sweep's own fast path rediscovers that same
            // still-Published task as AlreadyCovered. Without this arm, AlreadyCovered would
            // overwrite the parked outcome and its detail, and IsReportable would spend an extra
            // Info line saying nothing new happened — exactly the noise this method exists to
            // prevent, and the needs-you row an operator assigns from is unaffected either way,
            // since that comes from the task itself, never this outcome.
            not null when recorded.Outcome == ReviewRequestOutcome.TaskCreatedParked
                && outcome == ReviewRequestOutcome.AlreadyCovered
                && taskId is not null
                && recorded.TaskId == taskId => ReviewRequestOutcome.TaskCreatedParked,
            _ => outcome,
        };

    public static string Describe(ReviewRequestOutcome outcome, string? detail, Guid? taskId)
    {
        string task = taskId is { } id ? DomainId.Short(id) : "none";
        string sentence = ReviewRequestOutcome.FromInput(outcome.Value) switch
        {
            { } known when known == ReviewRequestOutcome.TaskCreated =>
                $"task {task} is created and reviewing",
            { } known when known == ReviewRequestOutcome.TaskCreatedParked =>
                $"task {task} is created but not queued: its author is not a declared hall9k team member "
                + "on a repository the membership gate covers — h9k task queue is the human go "
                + "(security review idea 6be68ee2, finding 1)",
            { } known when known == ReviewRequestOutcome.AlreadyCovered =>
                $"task {task} already covers it; nothing new was created",
            { } known when known == ReviewRequestOutcome.HandedToTeammate =>
                $"the review was handed to {(detail.IsBlank() ? "a teammate" : detail)}: task {task}, minted for this "
                + "request, is theirs now, and nothing new is created unless the request is made again",
            { } known when known == ReviewRequestOutcome.HeldSettingOff =>
                "nothing was created: auto pr-review is off here, so this one is yours to take by hand",
            { } known when known == ReviewRequestOutcome.HeldOffOnThisNode =>
                $"nothing was created: {AutoPrReviewObservation.OffOnThisNode}",
            { } known when known == ReviewRequestOutcome.HeldBeforeCutoff =>
                "nothing was created: the request predates this project's own auto-pr-review cutoff, so it "
                + "never starts on its own (the no-backfill guard) and is yours to take by hand",
            { } known when known == ReviewRequestOutcome.HeldRequestTimeUnknown =>
                "nothing was created: GitHub's own requested-at time could not be read, so nothing proves "
                + "the request postdates this project's own cutoff — yours to take by hand",
            { } known when known == ReviewRequestOutcome.HeldForPeer =>
                "nothing was created yet: a fleet peer ranks first and mints it, so this node holds and mints "
                + "only if nothing covers it when the hold ends",
            { } known when known == ReviewRequestOutcome.HeldMintCapReached =>
                "nothing was created: this repository's own hourly auto-pr-review mint cap is reached — "
                + "re-graded every sweep, so it mints once the window rolls",
            { } known when known == ReviewRequestOutcome.MintFailed =>
                "nothing was created: the pull request could not be adopted",
            _ => $"an outcome this build does not recognise ({RelayedText.OneLine(outcome.Value)})",
        };

        // The receiving member is already in the handed-to sentence, so it is not repeated.
        return detail.IsBlank() || outcome == ReviewRequestOutcome.HandedToTeammate ? sentence : $"{sentence} ({detail})";
    }
}

/// <summary>
/// The auto-pr-review core (idea e5e98a33, PLAN.md §16 decision #34's amendment, amended again
/// by #161): for every registered project, asks GitHub which open pull requests in that
/// project's repo currently request this install's own login — read back from GitHub every
/// sweep, never a configured or cached name — records each one once, and for each one with no
/// live task already watching it, mints, publishes, and starts a pr-review task exactly as
/// <c>h9k task add --from-pr</c> would, at the project's effective speed. The reviewer assignment
/// on GitHub is the go signal; there is no scheduling code here beyond the three general dispatch
/// levers this feature deliberately builds nothing new on top of: the ordinary claim rotation, the
/// queue-first marker (Decisions Log #127), and the ceiling-exempt claim <c>h9k task start</c>
/// already uses (Decisions Log #103, #125).
/// <para>
/// Every project, not only the opted-in ones (Decisions Log #161): the effective speed is
/// <see cref="AutoPrReviewSetting"/>'s resolution — <c>Normal</c> unless this project recorded
/// something else — and a project that recorded <c>off</c> still has its requests observed and
/// recorded, because the row an operator has to act on is only possible if the request was seen
/// at all. Two guards bound what that on-by-default reading may start: the no-backfill cutoff
/// (<see cref="AutoPrReviewCutoff"/>) and the same one-live-task-per-pull-request dedup this
/// engine has always enforced.
/// </para>
/// <para>
/// The same sweep also watches every non-terminal task it previously auto-created
/// (<see cref="TaskListItem.AutoPrReviewAssigneeLogin"/> non-null) for the mirror image: a
/// reviewer request GitHub no longer reports. Before the run ever dispatches (Published or
/// Queued), that concludes the task honestly — the go signal recalled by the same authority that
/// gave it. Once the run is Claimed or parked, it is recorded as an observation only; the work,
/// and any findings already produced, are never discarded for a reviewer reshuffle.
/// </para>
/// </summary>
public sealed class AutoPrReviewEngine(
    IDocumentStore store,
    NodeContext node,
    RunLauncher launcher,
    ProcessRunner processRunner,
    LaunchHoldEngine launchHold,
    ILogger<AutoPrReviewEngine> logger,
    PullRequestReviewDuplicateConvergence? duplicateConvergence = null,
    EnrolledNodeSnapshots? enrolledNodes = null,
    IOptions<DaemonOptions>? options = null,
    TimeProvider? clock = null)
{
    private static readonly string[] TerminalStates =
        [TaskState.Done.Value, TaskState.Abandoned.Value];

    /// <summary>
    /// Every "now" this sweep stamps onto a record or an event — a seam so a test can fix the
    /// clock rather than couple to the host's own real one (this project's test-hygiene rule:
    /// a new test must not reach <c>DateTimeOffset.UtcNow</c> through the code under test while
    /// fixing its own date). Production never passes <paramref name="clock"/> and gets the real one.
    /// </summary>
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// The standing duplicate pass this sweep runs after every project has been read. Optional so a
    /// test that never touches duplicates constructs this engine as it always has; production
    /// injects the one instance the message sweep shares, so the two never race each other.
    /// </summary>
    private readonly PullRequestReviewDuplicateConvergence _duplicateConvergence =
        duplicateConvergence ?? new PullRequestReviewDuplicateConvergence(
            store, node, NullLogger<PullRequestReviewDuplicateConvergence>.Instance);

    /// <summary>
    /// At most one ceiling-exempt launch per sweep (Decisions Log #64's own origin OOM,
    /// independent pre-PR review cycle 1, conformance and adversarial lenses both): the consent
    /// text a human agrees to at <c>h9k project set --auto-pr-review now</c>
    /// (<c>ProjectSetCommand.AutoPrReviewConsequence</c>) promises "an extra concurrent agent
    /// session", singular, and a single sweep iterating every currently-requested pull request
    /// across every opted-in project with no cap at all could otherwise start as many ceiling-exempt
    /// sessions as there are open requests in one tick. A candidate beyond the cap is not dropped —
    /// it is minted, published and assigned exactly as a <c>First</c>-speed task is, so it still
    /// takes the next free ordinary dispatch slot rather than waiting a full poll interval for
    /// nothing to happen.
    /// </summary>
    private const int MaxImmediateLaunchesPerSweep = 1;

    private readonly GitHubReviewAssignments reviewAssignments = new(processRunner);

    /// <summary>
    /// The hold this node applies to a request a fleet peer ranks first for, read from the bound
    /// <see cref="DaemonOptions"/> and so fixed for the daemon's life. A negative value, which only a
    /// hand-edited file can produce, is zero: this node never defers.
    /// </summary>
    private TimeSpan MintHold => TimeSpan.FromSeconds(Math.Max(
        0, (options?.Value ?? new DaemonOptions()).AutoPrReviewMintHoldSeconds));

    private int _immediateLaunchesThisSweep;

    /// <summary>
    /// Watched tasks whose recall check last read their pull request merged or closed, with
    /// nothing from that read left to record, keyed by task id with the project id as the value
    /// so a project's sweep can drop the ones that are no longer watched. The recall check skips
    /// these, so a finished pull request costs one timeline read per daemon process rather than
    /// one per sweep. In memory only: a restart reads each such task once more. A task is
    /// forgotten again the moment its pull request reappears in the review-requested search.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, Guid> _finishedPullRequestTasks = new();

    /// <summary>
    /// Read fresh at the point <see cref="CreateOneAsync"/> decides whether to launch immediately,
    /// not sampled once at the top of the sweep and reused (Copilot review, PR #317; this replaced
    /// an earlier per-sweep field after independent pre-PR review, cycle 1, conformance lens, first
    /// flagged the shape below): a node-wide launch hold means this node cannot launch a working
    /// session at all right now (task: a session that exits at once with no work done is treated as
    /// the node failing to launch sessions), so a Now-speed candidate must take the ordinary
    /// queue-first slot below rather than the ceiling-exempt immediate launch — claiming and
    /// spawning straight into a broken node strands one more task the same way the dispatcher's own
    /// claim gate already refuses to, since this direct claim-and-launch bypasses that gate
    /// entirely (it never goes through <c>DispatchEngine</c>). A sweep walks every project and
    /// candidate in turn, with real GitHub fetches and <c>LinkedWorkItemImport</c> calls between
    /// them, so a hold raised mid-sweep by an earlier candidate's own failure must still be seen by
    /// a later one's decision — a value sampled once at the sweep's own start cannot see that.
    /// <para>
    /// The project's own Claude Code account is asked here too: while the account it is bound to is refused,
    /// none of its sessions start, exactly as none start on this node while the node-wide hold stands, and
    /// every other project's work goes on.
    /// </para>
    /// </summary>
    private async Task<bool> LaunchHoldActiveAsync(Guid projectId, CancellationToken cancellationToken) =>
        await launchHold.CurrentHoldAsync(node.NodeId, cancellationToken) is { LaunchHoldActive: true }
        || await ClaudeAccountResolution.IsRefusedAsync(store, projectId, cancellationToken);

    /// <summary>
    /// Whether this node's own period spend budget is exhausted, the roughly ten-line equivalent of
    /// <c>DispatchEngine.SpendBudgetExhaustedAsync</c> built on the identical <see cref="PeriodSpend.ReadAsync"/>
    /// (task 7ae690f5): a mention follow-up bypasses <c>DispatchEngine</c> entirely with the
    /// ceiling-exempt sentinel, exactly as a mint's own Now-speed launch does, so nothing else on
    /// this path ever asks the spend budget's own question before dispatching. No in-memory cache
    /// of its own, unlike that sibling: a follow-up's own dispatch is rare enough (bounded further
    /// by the cap and cooldown above it) that resumming the period's events here on every check
    /// costs nothing worth caching against.
    /// </summary>
    private async Task<bool> SpendBudgetExhaustedAsync(IQuerySession session, CancellationToken cancellationToken)
    {
        DaemonOptions daemonOptions = options?.Value ?? new DaemonOptions();
        if (daemonOptions.SpendBudgetTokens is not { } budget)
        {
            return false;
        }

        SpendPeriod period = SpendPeriod.FromInput(daemonOptions.SpendPeriod);
        DateTimeOffset periodStart = period.StartOf(_clock.GetUtcNow());
        PeriodSpend spend = await PeriodSpend.ReadAsync(session, periodStart, cancellationToken);
        return spend.TotalInputTokens >= budget;
    }

    /// <summary>
    /// The last moment this node logged the per-repository hourly mint cap being reached, keyed by
    /// repository — so <see cref="HourlyMintCapReachedAsync"/> logs once per repository per rolling
    /// hour rather than once per sweep tick for the life of the cap standing (Decisions Log #161's
    /// own "never a line per tick" discipline, applied to a second cap). A plain dictionary, not a
    /// concurrent one: sequential ticks only (<see cref="PollOnceAsync"/>'s own doc on
    /// <see cref="_immediateLaunchesThisSweep"/> gives the identical reasoning), so nothing here is
    /// ever read or written from two threads at once.
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _hourlyCapLastLoggedAt = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The per-repository hourly mint cap (task 7ae690f5): a flood-control backstop, decided as a
    /// query over <see cref="TaskListItem"/> rows already carrying <see cref="TaskListItem.WasAutoPrReviewCreated"/>
    /// and this repository's own external reference, rather than a counter of its own — a restart
    /// loses nothing to re-derive, and the count is near fleet-wide within replication lag since
    /// only the fleet's own leader mints in steady state. The window is rolling (the last hour as
    /// of <paramref name="now"/>), not aligned to the clock hour, the same "measured off the fact,
    /// never the sweep tick" discipline <see cref="AutoPrReviewObservation.DecideMintHold"/> already
    /// applies to its own hold.
    /// </summary>
    private async Task<bool> HourlyMintCapReachedAsync(
        IDocumentSession session, string repository, DateTimeOffset now, CancellationToken cancellationToken)
    {
        int cap = (options?.Value ?? new DaemonOptions()).AutoPrReviewHourlyMintCapPerRepository;
        if (cap <= 0)
        {
            return false;
        }

        DateTimeOffset windowStart = now - TimeSpan.FromHours(1);
        // Filtered to this repository in memory, not in SQL: WasAutoPrReviewCreated and AddedAt
        // together already narrow this to every auto-created pr-review task across every project
        // in the last rolling hour — small by construction, since a fleet minting past this cap
        // every hour is exactly the flood this backstop exists to catch. The identical
        // externalReference shape CreateOneAsync's own guessedReference is, minus the pull
        // request number: every mint this repository has ever earned, whichever pull request it
        // was for, prefixed the same canonical way.
        string referencePrefix = $"{WorkItemProvider.GitHubPullRequest.Value}:{repository}#";
        IReadOnlyList<TaskListItem> mintedRecently = await session.Query<TaskListItem>()
            .Where(task => task.WasAutoPrReviewCreated)
            .Where(task => task.AddedAt >= windowStart)
            .ToListAsync(cancellationToken);
        int mintedThisHour = mintedRecently.Count(task =>
            task.ExternalReference is { } reference
            && reference.StartsWith(referencePrefix, StringComparison.OrdinalIgnoreCase));
        if (mintedThisHour < cap)
        {
            return false;
        }

        if (!_hourlyCapLastLoggedAt.TryGetValue(repository, out DateTimeOffset lastLogged)
            || now - lastLogged >= TimeSpan.FromHours(1))
        {
            _hourlyCapLastLoggedAt[repository] = now;
            logger.LogWarning(
                "Auto-pr-review's hourly mint cap ({Cap}) is reached for {Repository}; holding further mints "
                + "until the window rolls", cap, repository);
        }

        return true;
    }

    /// <summary>
    /// One Info line per project, at daemon start, naming whether auto pr-review is on or off
    /// there and whether that is the project's own recorded choice or the platform default
    /// (Decisions Log #161) — printed always, at the default too, because the origin incident was
    /// not a wrong setting but an invisible one: the feature sat installed and silent on both
    /// nodes for three days with nothing on any surface saying so.
    /// <para>
    /// It is also where this install's own no-backfill cutoff is first recorded, since the first
    /// daemon start after the flip is exactly the moment the on-by-default behaviour arrives
    /// here. A failure to reach the database is logged and swallowed by the monitor rather than
    /// taking the poll loop down with it: the sweep re-records the cutoff on its own first tick.
    /// </para>
    /// </summary>
    public async Task AnnounceSettingsAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset adoptedAt = await EnsureDefaultAdoptionAsync(cancellationToken);

        await using IQuerySession query = store.QuerySession();
        IReadOnlyList<ProjectDetails> projects = [.. (await query.Query<ProjectDetails>().ToListAsync(cancellationToken))
            .Where(project => !project.IsArchived)];
        IReadOnlyDictionary<Guid, AutoPrReviewSetting> settings = await AutoPrReviewSetting.ResolveAllAsync(
            query, projects.Select(project => project.Id), cancellationToken);

        logger.LogInformation(
            "Auto-pr-review is on by default (Decisions Log #161), watching both a review request and a "
            + "GitHub mention of the install's own login (idea 2f079bcd); this install adopted that on "
            + "{AdoptedAt:u}, and nothing GitHub recorded before a project's own cutoff starts a task on its own",
            adoptedAt);

        foreach (ProjectDetails project in projects.OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase))
        {
            AutoPrReviewSetting setting = settings[project.Id];
            logger.LogInformation(
                "Auto pr-review is {State} for project {Project} on this node — {Setting} — covering both a "
                + "review request and a GitHub mention of the install's own login; change the team speed with "
                + "h9k project set {Project} --auto-pr-review off|normal|first|now, or this node's own switch "
                + "with h9k project set {Project} --auto-pr-review-here on|off",
                setting.OnOffHere, project.Name, setting.SideBySide, project.Name, project.Name);
        }
    }

    public async Task<AutoPrReviewSweepResult> PollOnceAsync(CancellationToken cancellationToken)
    {
        // Sequential ticks only (AutoPrReviewMonitor awaits one PollOnceAsync before starting the
        // next), so a plain field is safe here without any locking.
        _immediateLaunchesThisSweep = 0;

        DateTimeOffset adoptedAt = await EnsureDefaultAdoptionAsync(cancellationToken);

        IReadOnlyList<ProjectDetails> projects;
        IReadOnlyDictionary<Guid, AutoPrReviewSetting> settings;
        await using (IQuerySession query = store.QuerySession())
        {
            // Every project, not only the ones this feature will act for (Decisions Log #161):
            // a review request GitHub makes of this install's own login is recorded once per pull
            // request whatever the project's setting says, because the off-row an operator has to
            // act on is only possible if the request was observed at all. The cost is one
            // gh pr list per project per tick rather than per opted-in project per tick — a
            // human-timescale poll against a handful of projects, which is what the interval is
            // sized for.
            //
            // An archived project (task: a project can be archived, listed as archived,
            // reactivated, and renamed) is excluded here rather than merely left off like the
            // opt-out case above: off still watches for a request an operator has to act on, but
            // an archived repository is not one this install is maintaining any more, and
            // reactivating resumes this sweep for it immediately.
            projects = [.. (await query.Query<ProjectDetails>().ToListAsync(cancellationToken))
                .Where(project => !project.IsArchived)];
            settings = await AutoPrReviewSetting.ResolveAllAsync(
                query, projects.Select(project => project.Id), cancellationToken);
        }

        int inspected = 0;
        int failed = 0;
        int created = 0;
        int recalled = 0;
        foreach (ProjectDetails project in projects)
        {
            inspected++;
            try
            {
                (int projectCreated, int projectRecalled) = await SweepProjectAsync(
                    project, settings[project.Id], adoptedAt, cancellationToken);
                created += projectCreated;
                recalled += projectRecalled;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                failed++;
                logger.LogWarning(
                    exception, "Auto-pr-review sweep failed for project {Project}; will retry next tick", project.Name);
            }
        }

        // After the project loop, and whether or not every project could be read: the pass reads
        // only this node's own store, so a GitHub outage on one project must not leave a duplicate
        // pair standing. It runs after minting so a twin minted earlier in this very sweep is seen.
        try
        {
            await _duplicateConvergence.ConvergeAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Auto-pr-review's duplicate convergence pass failed; will retry next tick");
        }

        return new AutoPrReviewSweepResult(inspected, failed, created, recalled);
    }

    /// <summary>
    /// This install's own adoption moment, read if it exists and written once if it does not —
    /// never recomputed (Decisions Log #161), because a cutoff that moved every start would let
    /// a request that was too old yesterday be too old again tomorrow while a fresh one in
    /// between was never actionable at all. A racing second writer is answered by re-reading
    /// rather than overwriting: whichever moment landed first is this install's honest one.
    /// </summary>
    private async Task<DateTimeOffset> EnsureDefaultAdoptionAsync(CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        AutoPrReviewDefaultAdoption? recorded =
            await session.LoadAsync<AutoPrReviewDefaultAdoption>(node.NodeId, cancellationToken);
        if (recorded is not null)
        {
            return recorded.AdoptedAt;
        }

        AutoPrReviewDefaultAdoption adoption = new() { Id = node.NodeId, AdoptedAt = _clock.GetUtcNow() };
        session.Insert(adoption);
        try
        {
            await session.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Auto-pr-review recorded this install's on-by-default cutoff at {AdoptedAt:u}: a review request "
                + "GitHub recorded before it never starts a task on its own (Decisions Log #161)",
                adoption.AdoptedAt);
            return adoption.AdoptedAt;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Insert, not Store, precisely so a second writer's own moment cannot overwrite the
            // one already recorded: the duplicate-key failure is the guarantee, and the answer to
            // it is to read back whoever won rather than to re-record.
            await using IQuerySession retry = store.QuerySession();
            if (await retry.LoadAsync<AutoPrReviewDefaultAdoption>(node.NodeId, cancellationToken) is { } theirs)
            {
                return theirs.AdoptedAt;
            }

            logger.LogWarning(exception, "Auto-pr-review could not record this install's on-by-default cutoff");
            throw;
        }
    }

    private async Task<(int Created, int Recalled)> SweepProjectAsync(
        ProjectDetails project, AutoPrReviewSetting setting, DateTimeOffset adoptedAt,
        CancellationToken cancellationToken)
    {
        Uri? repositoryUrl = project.RepositoryUrl
            ?? await new GitHubWorkItemProvider(processRunner).TryObserveRepositoryHostAsync(project.RepositoryPath, cancellationToken);
        string repository = RunLauncher.OwnerRepoFrom(repositoryUrl)
            ?? throw new InvalidOperationException(
                $"Could not resolve which GitHub repository {project.Name} is ({project.RepositoryPath}) — "
                + "neither the project's own recorded URL nor gh repo view named one.");

        string login = await reviewAssignments.CurrentLoginAsync(project.RepositoryPath, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Could not read gh's authenticated login from {project.RepositoryPath} — gh may not be "
                + "installed or signed in on this node.");

        IReadOnlyList<ReviewRequestedPullRequest> currentlyRequested =
            await reviewAssignments.ListReviewRequestedAsync(repository, login, project.RepositoryPath, cancellationToken);

        // The membership gate's own two inputs (security review idea 6be68ee2, finding 1), both
        // read once per project per sweep, never cached across ticks: a fresh
        // gh repo view --json isPrivate, and this project's own explicit override, if any. A
        // failed visibility read is fail-closed (null feeds the gate as "gate on") rather than
        // reusing a stale value — the last SUCCESSFULLY observed visibility still stands in
        // ProjectRepositoryVisibility for h9k project show, but never as this sweep's own answer.
        bool? isPrivate = await ReadAndRecordRepositoryVisibilityAsync(project, repository, cancellationToken);
        ReviewMembershipGateSetting membershipSetting;
        await using (IQuerySession query = store.QuerySession())
        {
            membershipSetting = await ReviewMembershipGateSetting.ResolveAsync(query, project.Id, cancellationToken);
        }

        DateTimeOffset cutoff = AutoPrReviewCutoff.For(project.RegisteredAt, adoptedAt);
        int created = await ObserveRequestsAsync(
            project, setting, repository, login, cutoff, currentlyRequested, isPrivate, membershipSetting, cancellationToken);
        int recalled = await ConcludeWithdrawnAsync(project, repository, login, currentlyRequested, cancellationToken);
        await ForgetWithdrawnObservationsAsync(repository, login, currentlyRequested, cancellationToken);
        // The second search (idea 2f079bcd, decision 1): every open pull request in this
        // repository currently mentioning the install's own login, alongside the review-requested
        // search above — the same "read fresh every sweep" discipline, and the same "every
        // registered project, whatever its setting says" scope, for the identical reason: the
        // needs-you row an operator has to act on is only possible if the mention was observed at
        // all, even when the project's own setting refuses to act on it.
        created += await ObserveMentionsAsync(
            project, setting, repository, login, cutoff, isPrivate, membershipSetting, cancellationToken);
        return (created, recalled);
    }

    /// <summary>
    /// The membership gate's own visibility half (security review idea 6be68ee2, finding 1): a
    /// fresh <c>gh repo view --json isPrivate</c>, once per project per sweep, no cache — GitHub's
    /// own reading of the field, true for both PRIVATE and INTERNAL, false only for PUBLIC. Written
    /// to <see cref="ProjectRepositoryVisibility"/> only on success, so <c>h9k project show</c>
    /// always names the last visibility this daemon actually observed rather than erasing it on a
    /// transient failure; the gate itself is handed null on failure regardless (fail closed — see
    /// <see cref="AutoPrReviewObservation.DecideMembershipGate"/>), never the stale stored value,
    /// since nothing proved the repository is still whatever it last read as.
    /// </summary>
    private async Task<bool?> ReadAndRecordRepositoryVisibilityAsync(
        ProjectDetails project, string repository, CancellationToken cancellationToken)
    {
        ProcessResult result;
        try
        {
            result = await processRunner(
                "gh", ["repo", "view", repository, "--json", "isPrivate"], project.RepositoryPath, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(exception, "Auto-pr-review could not read {Repository}'s own visibility this tick", repository);
            return null;
        }

        if (result.ExitCode != 0)
        {
            logger.LogDebug(
                "Auto-pr-review's gh repo view --json isPrivate exited {ExitCode} for {Repository}; the "
                + "membership gate fails closed (on) this tick", result.ExitCode, repository);
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
            if (!document.RootElement.TryGetProperty("isPrivate", out JsonElement element)
                || (element.ValueKind != JsonValueKind.True && element.ValueKind != JsonValueKind.False))
            {
                return null;
            }

            bool isPrivate = element.GetBoolean();
            await using IDocumentSession session = store.LightweightSession();
            session.Store(new ProjectRepositoryVisibility
            {
                Id = project.Id,
                IsPrivate = isPrivate,
                ObservedAt = _clock.GetUtcNow(),
            });
            await session.SaveChangesAsync(cancellationToken);
            return isPrivate;
        }
        catch (JsonException exception)
        {
            logger.LogDebug(exception, "Auto-pr-review could not parse {Repository}'s own visibility this tick", repository);
            return null;
        }
    }

    /// <summary>
    /// Every currently review-requested pull request, recorded once and acted on according to
    /// this project's own effective setting and this install's no-backfill cutoff (Decisions Log
    /// #161). The order the four questions are asked in is itself the decision:
    /// <list type="number">
    /// <item>Is a live task already covering it? Then nothing is asked of anyone, and no
    /// <c>gh</c> call beyond the search is paid — the fast path this engine has always had.</item>
    /// <item>Can GitHub's own requested-at time be read? Without it nothing proves the request
    /// postdates the cutoff, so nothing starts on its own.</item>
    /// <item>Does it postdate the cutoff? The no-backfill guard outranks the setting, because a
    /// stale request stays stale after an operator turns the setting on — telling them
    /// otherwise would be the one row that lies about its own lever.</item>
    /// <item>Is the setting off here? Then the row is theirs to act on.</item>
    /// </list>
    /// </summary>
    private async Task<int> ObserveRequestsAsync(
        ProjectDetails project, AutoPrReviewSetting setting, string repository, string login,
        DateTimeOffset cutoff, IReadOnlyList<ReviewRequestedPullRequest> currentlyRequested,
        bool? isPrivate, ReviewMembershipGateSetting membershipSetting, CancellationToken cancellationToken)
    {
        int created = 0;
        foreach (ReviewRequestedPullRequest candidate in currentlyRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();

            await using IDocumentSession session = store.LightweightSession();
            // This node and this project, because they are the decider: the row this sweep reads
            // back and grades against is the one its own setting, registration and adoption
            // moment wrote, never another project's or another install's answer to the same
            // question (ObservedReviewRequest.ComputeId).
            string id = ObservedReviewRequest.ComputeId(
                node.NodeId, project.Id, repository, candidate.Number, login);
            ObservedReviewRequest? recorded = await session.LoadAsync<ObservedReviewRequest>(id, cancellationToken);

            MintAttempt? attempt = await DecideAsync(
                session, project, setting, repository, login, cutoff, candidate, isPrivate, membershipSetting,
                cancellationToken);
            if (attempt is null)
            {
                // Membership unknown (security review idea 6be68ee2, finding 1): this node has not
                // yet computed the project's declared member accounts at all — the first sweep
                // after a restart. Never mint-and-park on a guess: skip this candidate entirely,
                // recording nothing, so the very next sweep decides fresh once the message sweep's
                // own chain read has caught up (unlike a mention's one-shot comment id, a standing
                // review request is safe to reconsider every tick).
                //
                // Debug, not Info: this fires on every ordinary sweep tick between a restart and
                // the first successful chain read, which is expected and usually brief. But nothing
                // else here ever says a word if that read never succeeds — a node whose owner never
                // got a root fingerprint, or whose chain read throws every tick — so a request on a
                // public repository this gate covers would otherwise be skipped forever with no log
                // line and no needs-you row, the exact silent failure Decisions Log #161 exists to
                // prevent (independent pre-PR review, cycle 3, conformance lens).
                logger.LogDebug(
                    "Auto-pr-review is holding {Repository}#{Number} in project {Project}: this node has not "
                    + "yet computed its declared hall9k team members, so the membership gate cannot decide "
                    + "whether to mint",
                    repository, candidate.Number, project.Name);
                continue;
            }

            if (attempt.Outcome == ReviewRequestOutcome.TaskCreated || attempt.Outcome == ReviewRequestOutcome.TaskCreatedParked)
            {
                created++;
            }

            await RecordObservationAsync(
                session, project, setting, repository, login, candidate, recorded, attempt, cancellationToken);
        }

        return created;
    }

    private async Task<MintAttempt?> DecideAsync(
        IDocumentSession session, ProjectDetails project, AutoPrReviewSetting setting, string repository,
        string login, DateTimeOffset cutoff, ReviewRequestedPullRequest candidate,
        bool? isPrivate, ReviewMembershipGateSetting membershipSetting, CancellationToken cancellationToken)
    {
        // A cheap fast path in front of the gh pr view subprocess the import below always pays
        // (independent pre-PR review, cycle 1, conformance lens, low): the overwhelmingly common
        // case on every sweep after the first is "a live task already covers this pull request",
        // and a case-insensitive match against the reference guessed from repository — never
        // gh's own canonical casing, per the discipline the canonical dedup check inside
        // CreateOneAsync still enforces — catches it without ever shelling out. A guess that
        // finds nothing here is not trusted as "nothing exists": it is only a fast path in front
        // of the canonical check, never a replacement for it, so the import and the exact-match
        // dedup still run regardless of what this finds.
        string guessedReference = $"{WorkItemProvider.GitHubPullRequest.Value}:{repository}#{candidate.Number}";
        IReadOnlyList<TaskListItem> liveLikely = await session.Query<TaskListItem>()
            .Where(task => task.MatchesSql("lower(d.data ->> 'externalReference') = lower(?)", guessedReference))
            .Where(task => task.MatchesSql("d.data ->> 'state' <> ?", TaskState.Abandoned.Value))
            .Where(task => task.MatchesSql(
                "NOT (d.data ->> 'type' = ? AND d.data ->> 'state' = ?)",
                TaskType.PrReview.Value, TaskState.Done.Value))
            .ToListAsync(cancellationToken);
        // Only this owner's own task covers a request addressed to this owner: a teammate's live
        // review of the same pull request is a different owner's work, so it neither answers the
        // request nor holds the mint back (OwnerScopedCoverage). A task this node cannot yet
        // attribute to any owner does cover it, because it may be this owner's own (a parked mint
        // a fleet peer made, whose creator's root has not arrived), and minting over it is the
        // duplicate the fleet-leader hold exists to prevent. Which of this owner's tasks is
        // returned is part of whether an Info line is owed at all
        // (AutoPrReviewObservation.IsReportable), so it is the newest, the same task h9k status'
        // own pane names as the covering one: an arbitrary pick over two rows could name a
        // different one per tick, a line per tick for a request whose answer never changed.
        (string? thisOwnerRoot, IReadOnlyList<CoveringTaskCandidate> likelyCandidates) =
            await OwnerScopedCoverage.ReadAsync(session, node.OwnerId, liveLikely, cancellationToken);
        ReviewCoverage likelyCoverage = OwnerScopedCoverage.Decide(thisOwnerRoot, likelyCandidates);
        if (likelyCoverage is { Kind: ReviewCoverageKind.Own or ReviewCoverageKind.Unattributable, Task: { } likelyCovering })
        {
            return new MintAttempt(ReviewRequestOutcome.AlreadyCovered, likelyCovering.Id, null);
        }

        // GitHub's own timestamp, read fresh every sweep and deliberately never reused from the
        // row this candidate already has: the timeline read returns the MOST RECENT request for
        // this login, so a re-request is a new answer to the same question. Serving a remembered
        // one instead would hold a request the requester has since re-made — permanently, for a
        // request older than the cutoff, since nothing else would ever move that comparison —
        // and would feed a stale timestamp to IsGenuineReRequestAsync below, which is exactly the
        // comparison that tells a genuine re-review apart from the same standing request. The
        // cost is one graphql call per standing request per tick, which is what this path paid
        // before the record existed; a candidate a live task already covers still returns above
        // without paying it at all.
        ReviewRequestActor actor = await reviewAssignments.FindMostRecentRequestActorAsync(
            OwnerFrom(repository), NameFrom(repository), candidate.Number, login,
            ReviewTimelineEventKind.Requested, project.RepositoryPath, cancellationToken);

        if (actor.RequestedAt is not { } requestedAt)
        {
            // Debug, not Info: a flaky graphql call and a pull request GraphQL genuinely cannot
            // resolve are indistinguishable from here, and the recorded row is the surface that
            // says which requests are held (AutoPrReviewObservation.Settle keeps an already-read
            // time's own verdict rather than letting one bad tick rewrite it). This line is what
            // makes a repeating read failure findable in the log without an Info line per tick.
            logger.LogDebug(
                "Auto-pr-review could not read GitHub's own requested-at time for {Repository}#{Number} on "
                + "this tick; nothing starts on its own from a request whose time is unproven",
                repository, candidate.Number);
            return new MintAttempt(ReviewRequestOutcome.HeldRequestTimeUnknown, null, null, actor);
        }

        // A review this owner's fleet minted for this same request and then handed to a teammate
        // still answers the request: it is the teammate's now, so it is no coverage of this owner's,
        // but minting over it would hand this owner a second review of one standing request. A
        // request GitHub records later than the one that minted it is a fresh one and mints.
        if (await HandedToTeammateAsync(session, project, guessedReference, login, actor, cancellationToken) is { } handed)
        {
            return handed;
        }

        if (!AutoPrReviewCutoff.StartsOnItsOwn(actor.RequestedAt, cutoff))
        {
            return new MintAttempt(ReviewRequestOutcome.HeldBeforeCutoff, null, null, actor);
        }

        if (!setting.IsOn)
        {
            return new MintAttempt(ReviewRequestOutcome.HeldSettingOff, null, null, actor);
        }

        // This node's own switch, after the team setting so an off team still reads as the team's
        // answer, and ahead of the mint hold: a node that never mints holds nothing for anyone.
        if (!setting.OnHere)
        {
            return new MintAttempt(
                ReviewRequestOutcome.HeldOffOnThisNode, null, AutoPrReviewObservation.TurnBackOnHere(project.Name), actor);
        }

        // The membership gate (security review idea 6be68ee2, finding 1): matched on the pull
        // request author's own numeric id, read at zero new calls off the identical timeline query
        // actor above already paid for — never the login, so a renamed account still matches.
        // Unknown (this node has not yet computed the project's declared member accounts at all)
        // answers null here so ObserveRequestsAsync skips the candidate without recording anything,
        // rather than mint-and-park on a guess.
        MembershipGateDecision gate = AutoPrReviewObservation.DecideMembershipGate(
            isPrivate, membershipSetting.ExplicitValue, actor.Author?.AccountId,
            enrolledNodes?.TryGet(project.Id)?.MemberAccountIds);
        if (gate == MembershipGateDecision.Unknown)
        {
            return null;
        }

        // After the four questions above and before CreateOneAsync, so the gh pr view import is
        // never paid while held. Speed (First, Now, Normal) is decided inside CreateOneAsync and
        // stays blind to this. The fleet is the message sweep's own last chain read, never a fetch
        // here.
        if (AutoPrReviewObservation.DecideMintHold(
            node.NodeId, enrolledNodes?.TryGet(project.Id)?.FleetNodeIds, requestedAt, _clock.GetUtcNow(), MintHold) is { } peerHold)
        {
            return new MintAttempt(ReviewRequestOutcome.HeldForPeer, null, peerHold.Describe(), actor, peerHold);
        }

        // The per-repository hourly mint cap (task 7ae690f5): a flood-control backstop distinct
        // from the fleet-coordination hold just above. A request is re-graded every sweep, so
        // holding it here costs nothing — the very next sweep past the window re-decides fresh.
        if (await HourlyMintCapReachedAsync(session, repository, _clock.GetUtcNow(), cancellationToken))
        {
            // Detail is null, not the same sentence Describe's own HeldMintCapReached case already
            // renders (independent pre-PR review, cycle 1, adversarial lens): a non-null detail here
            // would have Describe append it a second time in parentheses, since that switch case has
            // no dynamic facts of its own to add the way HeldForPeer's peerHold.Describe() does.
            return new MintAttempt(ReviewRequestOutcome.HeldMintCapReached, null, null, actor);
        }

        try
        {
            return await CreateOneAsync(
                session, project, setting, repository, candidate, login, actor,
                parked: gate == MembershipGateDecision.Park, isPrivate, cancellationToken);
        }
        catch (DomainException exception)
        {
            // A race with GitHub itself (closed or merged between the search and the import) or a
            // genuinely unreadable pull request: recorded as a refused mint and skipped rather
            // than failing the whole project's sweep, since every other candidate this project
            // offered is unrelated to this one's own trouble — and recorded rather than only
            // logged, so the operator gets a row naming what to do by hand.
            logger.LogWarning(
                exception, "Auto-pr-review could not adopt {Repository}#{Number}; skipping this poll",
                repository, candidate.Number);
            return new MintAttempt(
                ReviewRequestOutcome.MintFailed, null, RelayedText.OneLine(exception.Message), actor);
        }
    }

    /// <summary>
    /// The record itself, and the one Info line per pull request an orchestrator window's log
    /// tail picks up (Decisions Log #161). The line is written when the row is new or when its
    /// recorded answer — the outcome, or the task that answer names — actually changed; never on
    /// every tick for a standing request whose answer is the same as last tick's, which would
    /// bury the log, and never suppressed for a genuinely different one (an off project turned
    /// on, a held request that finally minted, a re-review minting a second task under the same
    /// outcome), which is exactly the transition the operator is watching for.
    /// <para>
    /// "Its recorded answer" means this decider's own: the row is keyed on the observing node and
    /// project as well as the request (<see cref="ObservedReviewRequest.ComputeId"/>), so what a
    /// second project pointing at the same repository — or a second install sharing this database
    /// under the same <c>gh</c> login — graded the same request cannot flip this row's answer and
    /// spend a line per tick saying so. One line per pull request per decider, and in the
    /// ordinary single-project-single-node case that is one line per pull request.
    /// </para>
    /// </summary>
    private async Task RecordObservationAsync(
        IDocumentSession session, ProjectDetails project, AutoPrReviewSetting setting, string repository,
        string login, ReviewRequestedPullRequest candidate, ObservedReviewRequest? recorded,
        MintAttempt attempt, CancellationToken cancellationToken)
    {
        DateTimeOffset now = _clock.GetUtcNow();
        ObservedReviewRequest observed = recorded ?? new ObservedReviewRequest
        {
            Id = ObservedReviewRequest.ComputeId(
                node.NodeId, project.Id, repository, candidate.Number, login),
            FirstObservedAt = now,
        };

        ReviewRequestOutcome outcome = AutoPrReviewObservation.Settle(recorded, attempt.Outcome, attempt.TaskId);
        // Read off recorded, not off observed: the two are the same object whenever a row already
        // existed, so anything read after the assignments below would be this sweep's own answer.
        Guid? taskId = attempt.TaskId ?? recorded?.TaskId;
        bool reportable = AutoPrReviewObservation.IsReportable(recorded, outcome, taskId);
        // Both are part of the row's own key, so they are restated rather than changed: a row
        // this decider loaded by that key already carries them.
        observed.ObservingNodeId = node.NodeId;
        observed.ProjectId = project.Id;
        observed.Repository = repository;
        observed.Number = candidate.Number;
        observed.PullRequestUrl = candidate.Url;
        observed.ReviewerLogin = login;
        observed.RequesterLogin = attempt.Actor?.Login ?? observed.RequesterLogin;
        observed.RequestedAt = attempt.Actor?.RequestedAt ?? observed.RequestedAt;
        observed.LastObservedAt = now;
        observed.SettingWhenObserved = setting.Speed;
        observed.SettingWasRecorded = setting.Recorded;
        observed.Outcome = outcome;
        // The detail belongs to the outcome it was recorded with: a settled outcome that kept an
        // earlier sweep's answer keeps that sweep's own words too, rather than pairing last
        // tick's sentence with this tick's rediscovery.
        observed.OutcomeDetail = outcome == attempt.Outcome ? attempt.Detail : observed.OutcomeDetail;
        observed.TaskId = taskId;
        // The hold's own facts live only as long as the outcome does. A tick that could not read
        // the time keeps the recorded HeldForPeer (Settle) and so keeps what it recorded with it.
        bool heldForPeer = outcome == ReviewRequestOutcome.HeldForPeer;
        observed.HoldLeaderNodeId = heldForPeer ? attempt.Hold?.LeaderNodeId ?? observed.HoldLeaderNodeId : null;
        observed.HoldEndsAt = heldForPeer ? attempt.Hold?.EndsAt ?? observed.HoldEndsAt : null;

        session.Store(observed);
        await session.SaveChangesAsync(cancellationToken);

        if (reportable)
        {
            logger.LogInformation(
                "Auto-pr-review observed a review request: {Repository}#{Number} in project {Project} — "
                + "auto pr-review is {State} here ({Setting}) — {Outcome}",
                repository, candidate.Number, project.Name, setting.OnOffHere, setting.SideBySide,
                AutoPrReviewObservation.Describe(outcome, observed.OutcomeDetail, observed.TaskId));
        }
    }

    /// <summary>
    /// Drops the rows for pull requests GitHub no longer reports as requesting this login — a
    /// withdrawal, a merge, a close, or a submitted review that cleared the request all end it.
    /// Absence from the search is enough here and deliberately not enough in
    /// <c>ConcludeOneAsync</c>: dropping a row costs a re-record and one more log line if the
    /// request returns, while abandoning a task on the same evidence would throw work away. It is
    /// only ever reached after a successful search, since a <c>gh</c> failure throws out of
    /// <c>SweepProjectAsync</c> before this runs.
    /// <para>
    /// Scoped to <paramref name="repository"/> and <paramref name="login"/> together — exactly
    /// the scope of the search that produced <paramref name="currentlyRequested"/> — and
    /// deliberately not to the sweeping project's or this node's own id, even though both are
    /// part of a row's key (<see cref="ObservedReviewRequest.ComputeId"/>). What a row is keyed
    /// on is who graded the request; what this search proves is whether GitHub still makes it,
    /// which is one fact about the pull request and the login and no decider's own. So every
    /// decider's row for a request GitHub has stopped reporting goes, including a second
    /// project's pointing at the same repository and an install's that has since been
    /// decommissioned — neither of which would otherwise ever be cleared, leaving a needs-you row
    /// in <c>h9k status</c> for a request nobody is making. Narrower on the number alone, a row
    /// recorded when the project pointed at a different repository would be deleted against a
    /// search that never covered it (Copilot review, PR #292).
    /// </para>
    /// <para>
    /// Only the rows about <paramref name="login"/> — the very login the search that produced
    /// <paramref name="currentlyRequested"/> was scoped to (independent pre-PR review, cycle 1,
    /// adversarial lens, medium). Two installs can share one database, which is why
    /// <see cref="AutoPrReviewDefaultAdoption"/> is keyed per node, and a search run as one
    /// <c>gh</c> authentication is no evidence at all about a request GitHub made of another
    /// login: deleting on it would clear the other install's row every sweep, which that install
    /// re-records on its own next tick — a delete line and an observe line per standing request
    /// per tick, forever, and a <c>h9k status</c> row that appears or vanishes depending on which
    /// daemon wrote last. The cost of the scope is that a row survives an install
    /// re-authenticating <c>gh</c> as somebody else, since nothing this install can still observe
    /// says whether that request stands; it is recorded evidence about a login, not a guess, and
    /// the honest answer is to leave it rather than delete what can no longer be checked
    /// (AGENTS.md: never guess at unobserved facts).
    /// </para>
    /// </summary>
    private async Task ForgetWithdrawnObservationsAsync(
        string repository, string login,
        IReadOnlyList<ReviewRequestedPullRequest> currentlyRequested, CancellationToken cancellationToken)
    {
        HashSet<int> stillRequested = [.. currentlyRequested.Select(pullRequest => pullRequest.Number)];

        await using IDocumentSession session = store.LightweightSession();
        // lower() on both sides, the same discipline ComputeId's own key already applies: the
        // repository a row recorded is spelled as the observing project's URL spelled it, and
        // GitHub is under no obligation to match that casing from one project to the next.
        IReadOnlyList<ObservedReviewRequest> observed = await session.Query<ObservedReviewRequest>()
            .Where(request => request.MatchesSql("lower(d.data ->> 'repository') = lower(?)", repository))
            .Where(request => request.MatchesSql("lower(d.data ->> 'reviewerLogin') = lower(?)", login))
            .ToListAsync(cancellationToken);

        bool anyForgotten = false;
        foreach (ObservedReviewRequest request in observed
            .Where(request => !stillRequested.Contains(request.Number)))
        {
            session.Delete(request);
            anyForgotten = true;
            logger.LogInformation(
                "Auto-pr-review no longer sees a review of {Repository}#{Number} requested of {Login}; "
                + "clearing its row", repository, request.Number, request.ReviewerLogin);
        }

        if (anyForgotten)
        {
            await session.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// One task for one currently review-requested pull request this install has no live task
    /// watching yet — the mirror of <c>TaskAddCommand.RefuseSecondAdoptionAsync</c>'s own dedup
    /// query, since a manually-adopted <c>--from-pr</c> task and an auto-created one share the
    /// identical one-per-item rule (PLAN.md §3.1a): a Done pr-review does not block a fresh
    /// adoption (a completed review does not hold its pull request hostage), so a re-request
    /// after an earlier auto-created review closed mints a fresh task, honestly noted as a
    /// re-review rather than silently indistinguishable from the first one.
    /// <para>
    /// The dedup check runs on the canonical reference the import itself returns
    /// (<see cref="ImportedWorkItem.Reference"/>), never on a reference guessed from
    /// <paramref name="repository"/> before importing — the same discipline
    /// <c>TaskAddCommand.AdoptAsync</c> already follows, and for the identical reason:
    /// <paramref name="repository"/> is parsed from this project's own recorded repository URL,
    /// which is under no obligation to match GitHub's own canonical casing, while every task this
    /// engine has ever created stores the import's own canonical form. A dedup check keyed on a
    /// mismatched guess would never find its own prior task and re-mint a duplicate every sweep —
    /// exactly the failure the one-live-task-per-pull-request rule exists to prevent.
    /// </para>
    /// </summary>
    private async Task<MintAttempt> CreateOneAsync(
        IDocumentSession session, ProjectDetails project, AutoPrReviewSetting setting, string repository,
        ReviewRequestedPullRequest candidate, string login, ReviewRequestActor actor,
        bool parked, bool? isPrivate, CancellationToken cancellationToken)
    {
        // processRunner threaded through explicitly (independent pre-PR review, cycle 1,
        // adversarial lens): ImporterAsync's own default construction ignores whatever runner it
        // is handed unless asked, which silently shells to the real gh underneath this engine's
        // own injected ProcessRunner and left this whole mint path unreachable by a scripted test.
        WorkItemImporter importer = await WorkItemConnections.ImporterAsync(session, cancellationToken, processRunner: processRunner);
        ImportedWorkItem imported = await importer.ImportAsync(
            new WorkItemImportRequest(WorkItemProvider.GitHubPullRequest, $"{repository}#{candidate.Number}", project.RepositoryPath),
            cancellationToken);

        string canonical = imported.Reference.ToString();
        IReadOnlyList<TaskListItem> liveCovering = await session.Query<TaskListItem>()
            .Where(task => task.ExternalReference == canonical)
            .Where(task => task.MatchesSql("d.data ->> 'state' <> ?", TaskState.Abandoned.Value))
            .Where(task => task.MatchesSql(
                "NOT (d.data ->> 'type' = ? AND d.data ->> 'state' = ?)",
                TaskType.PrReview.Value, TaskState.Done.Value))
            .ToListAsync(cancellationToken);
        // This owner's own task, or one this node cannot attribute, and its newest, for the same
        // reasons the fast path in DecideAsync gives.
        (string? thisOwnerRoot, IReadOnlyList<CoveringTaskCandidate> liveCandidates) =
            await OwnerScopedCoverage.ReadAsync(session, node.OwnerId, liveCovering, cancellationToken);
        if (OwnerScopedCoverage.Decide(thisOwnerRoot, liveCandidates)
            is { Kind: ReviewCoverageKind.Own or ReviewCoverageKind.Unattributable, Task: { } existing })
        {
            return new MintAttempt(ReviewRequestOutcome.AlreadyCovered, existing.Id, null, actor);
        }

        // Both terminal states, not Done alone (independent pre-PR review, cycle 1, both
        // lenses): an operator who abandons an auto-created review the standing request never
        // cleared must have that stick, exactly like a Done one does, or the very next sweep
        // re-mints it — h9k task abandon cannot decline an auto-created review at all while the
        // request stands otherwise. IsGenuineReRequestAsync below still lets a real re-request
        // through either way; only the same-standing-request case is what this guards.
        // WasAutoPrReviewCreated, not AutoPrReviewAssigneeLogin (independent pre-PR review, cycle
        // 2, adversarial lens): that field is transient and goes null on any recall, even a
        // "work continues" one recorded while this same task's run kept going to Done — reusing
        // it here would silently drop the re-review note for a task recalled mid-run once a real
        // re-request later arrives, because by then AutoPrReviewAssigneeLogin already reads null
        // for reasons unrelated to provenance. WasAutoPrReviewCreated is set once and never
        // cleared, so this only ever finds a task auto-pr-review itself minted — never a task a
        // human created by hand with h9k task add --from-pr, whose own abandonment or closeout
        // says nothing about whether this feature already covered any request at all (independent
        // pre-PR review, cycle 1, adversarial lens: the note below states "auto-created" and this
        // query is what has to make that true rather than assumed).
        // A closed task of another owner's holds nothing back from this one: only an earlier review
        // that is this owner's, or that this node cannot attribute to anyone else, makes a standing
        // request a request already answered.
        IReadOnlyList<TaskListItem> closedAutoCreated = await session.Query<TaskListItem>()
            .Where(task => task.ExternalReference == canonical)
            .Where(task => task.WasAutoPrReviewCreated)
            .Where(task => task.MatchesSql(
                "d.data ->> 'type' = ? AND d.data ->> 'state' IN (?, ?)",
                TaskType.PrReview.Value, TaskState.Done.Value, TaskState.Abandoned.Value))
            .ToListAsync(cancellationToken);
        (string? closedOwnerRoot, IReadOnlyList<CoveringTaskCandidate> closedCandidates) =
            await OwnerScopedCoverage.ReadAsync(session, node.OwnerId, closedAutoCreated, cancellationToken);
        TaskListItem? previousReview = OwnerScopedCoverage.NewestMaybeOwn(closedOwnerRoot, closedCandidates);

        if (previousReview is not null
            && !await IsGenuineReRequestAsync(session, previousReview, actor.RequestedAt, cancellationToken))
        {
            // Still the same standing request an earlier auto-created review already covered —
            // not a re-review, just a reviewer request GitHub never cleared (walk-pr-review-findings
            // can end with nothing posted, or review resolve can close the task without a GitHub
            // review ever being submitted). Minting again here on every later sweep is the
            // infinite re-mint loop both review lenses found (independent pre-PR review, cycle 1).
            logger.LogDebug(
                "Auto-pr-review skipped {Repository}#{Number}: task {TaskId} already exists for this same "
                + "standing request", repository, candidate.Number, DomainId.Short(previousReview.Id));
            return new MintAttempt(
                ReviewRequestOutcome.AlreadyCovered, previousReview.Id,
                "an earlier auto-created task already covered this same standing request", actor);
        }

        DateTimeOffset now = _clock.GetUtcNow();
        // Platform-authored, never the pull request's own title (security review idea 6be68ee2,
        // finding 1): the objective is the one field an auto-mint prints everywhere — h9k status,
        // h9k task list, every needs-you row — with no fence and no caveat around it, unlike the
        // body WorkItemContext.Compose already quotes. A stranger's title landing there verbatim
        // was this platform's widest unfenced surface for text a pull request's own author wrote.
        string objective = $"Review pull request {imported.Reference.Reference}";

        string provenance = actor.Login is { } assigner
            ? $"GitHub reviewer assignment observed: {assigner} requested {login} as a reviewer"
              + (actor.RequestedAt is { } at ? $" at {at:yyyy-MM-dd HH:mm:ss}Z" : string.Empty) + "."
            : $"GitHub reviewer assignment observed: {login} was requested as a reviewer (the actor who "
              + "requested it could not be read from GitHub's own timeline).";
        // Never previousReview.AddedAt (independent pre-PR review, cycle 1, both lenses):
        // TaskListItem.AddedAt is written once, at TaskAdded, and no Apply ever moves it — it is
        // the earlier task's creation time, not the date it closed or was abandoned, and stating
        // it as the closing date is exactly the plausible-but-unobserved fill-in AGENTS.md's
        // never-guess-at-unobserved-facts rule forbids. TaskListItem carries no close/abandon
        // timestamp to report instead, so the honest fix is to say what is actually observed —
        // the task id and its outcome — and leave the date out rather than mislabel one.
        // Never "an earlier request" (independent pre-PR review, cycle 4, both lenses):
        // control reaches here either because IsGenuineReRequestAsync compared timestamps and
        // found this one postdates the one previousReview was minted from (genuinely a later
        // request), or because previousReview's own stream predates
        // PullRequestReviewAssignmentObserved.RequestedAt and there was nothing to compare
        // against at all (the method's own documented conservative fallback) — a case this note
        // cannot tell apart from the first without re-reading the stream itself, so it states
        // only what is true either way: that an earlier auto-created task existed for this pull
        // request, not that the request it existed for was necessarily a distinct, earlier one.
        // Never "already reviewed this pull request" either (independent pre-PR review, cycle 6,
        // adversarial lens): the most common way an auto-created task reaches Abandoned is
        // ConcludeOneAsync's own pre-dispatch recall, where the task never ran and reviewed
        // nothing, and a Done task can equally be one h9k task resolve closed on a human's
        // attestation with no findings report ever produced. TaskListItem carries no field that
        // says whether a review actually happened, only that the task existed and how it ended —
        // stating "reviewed" would be the same plausible-but-unobserved fill-in the AddedAt
        // comment above already refuses to make. The Abandoned branch drops the "This is a
        // re-review" framing outright, not only the word "reviewed" (independent pre-PR review,
        // cycle 10, adversarial lens): the most common way there — the same pre-dispatch recall —
        // never ran anything, so calling the new request a re-review still asserts the one fact
        // this branch cannot observe. The Done branch keeps it: a Done pr-review task ordinarily
        // did produce a report, so "re-review" is the honest word there.
        string? reReviewNote = previousReview is not null
            ? previousReview.State == TaskState.Abandoned
                ? $"An earlier auto-created task ({DomainId.Short(previousReview.Id)}) existed for this "
                  + "pull request and was abandoned — whether it reviewed anything before that is not recorded."
                : $"This is a re-review: task {DomainId.Short(previousReview.Id)} existed for this "
                  + "pull request and closed Done."
            : null;
        string additionalContext = reReviewNote is null ? provenance : $"{provenance}\n{reReviewNote}";
        // Exactly as h9k task add --from-pr does (independent pre-PR review, cycle 1, conformance
        // lens: the two adoption paths had drifted apart, and an auto-created review carried
        // strictly less to check the diff against than an identical hand-created one).
        string? linkedContext = await LinkedWorkItemImport.TryImportContextAsync(
            session, project, imported, cancellationToken, processRunner: processRunner);
        string composedAdditional = linkedContext.IsNotBlank()
            ? $"{linkedContext}\n\n{additionalContext}"
            : additionalContext;
        string agentContext = ComposePrReviewContext(imported, composedAdditional);

        string[] criteria =
        [
            "The findings report is walked with the owner (walk-pr-review-findings) and every finding is directed.",
        ];

        Guid taskId = DomainId.New();
        TaskAdded added = TaskDecider.Add(
            taskId, project.Id, objective, criteria, TaskType.PrReview, agentContext, constraints: null,
            imported.Reference, now, node.OwnerId, model: null, blockedBy: null, sourceIdeaId: null, epicId: null);

        PullRequestReviewAssignmentObserved observed = new(
            taskId, imported.Url?.ToString() ?? candidate.Url, login, actor.Login, now, actor.RequestedAt);

        TaskAggregate task = new();
        task.Apply(added);
        task.Apply(observed);

        List<object> events = [added, observed];

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, now, node.OwnerId, project.BacklogPolicy);
        task.Apply(published);
        events.Add(published);

        // The membership gate's own park (security review idea 6be68ee2, finding 1): Add and
        // Publish land exactly as they do for a member's request, but Assign never runs — an
        // unassigned task never dispatches (no worktree, branch, or session exists), so this is
        // the pre-checkout park and h9k task queue is the human go. Speed is meaningless to a
        // task nothing will claim, so the speed handling below is skipped outright, not merely
        // downgraded. The task is still this owner's to answer for, so the assignee is recorded
        // (TaskAssigneeSet) even though nothing is queued: a teammate's node must not read the
        // creator fallback for it.
        string? ownerRootFingerprint = await OwnerRootFingerprintResolver.ResolveAsync(
            session, node.OwnerId, cancellationToken);
        if (parked)
        {
            TaskAssigneeSet assignee = new(taskId, node.OwnerId, ownerRootFingerprint, now, node.OwnerId);
            task.Apply(assignee);
            events.Add(assignee);

            PullRequestGateParkFacts parkFacts = await ReadGateParkFactsAsync(
                repository, candidate.Number, project.RepositoryPath, cancellationToken);
            EnrolledFleetSnapshot? fleet = enrolledNodes?.TryGet(project.Id);
            PullRequestReviewGateParked gateParked = new(
                taskId, actor.Author?.Login, actor.Author?.AccountId, actor.Author?.Association,
                parkFacts.HeadOwner, parkFacts.IsCrossRepository, isPrivate, parkFacts.ChangedFileCount,
                fleet?.MemberAccountIds is { } memberIds ? [.. memberIds] : [],
                fleet?.MembersWithoutDeclaredAccount is { } withoutDeclaration ? [.. withoutDeclaration] : [], now,
                imported.Title);
            task.Apply(gateParked);
            events.Add(gateParked);

            session.Events.StartStream<TaskAggregate>(taskId, [.. events]);
            await session.SaveChangesAsync(cancellationToken);

            logger.LogDebug(
                "Auto-created pr-review task {TaskId} for {Repository}#{Number}, parked by the membership "
                + "gate (security review idea 6be68ee2, finding 1) — published and held but not queued",
                taskId, repository, candidate.Number);

            return new MintAttempt(
                ReviewRequestOutcome.TaskCreatedParked, taskId,
                "published and held but not queued by the membership gate — h9k task queue to run it", actor);
        }

        // Placed on the minting node, so no peer of this owner's fleet claims it from the shared queue.
        TaskAssigned assigned = TaskDecider.Assign(
            task, node.OwnerId, dependencies: [], now, node.OwnerId, ownerRootFingerprint,
            placedOnNodeId: Optional<Guid?>.Of(node.NodeId));
        task.Apply(assigned);
        events.Add(assigned);

        // A Now-speed candidate beyond this sweep's own immediate-launch cap, or while a
        // node-wide launch hold stands, is not silently downgraded: it still takes the
        // queue-first marker First speed uses, so it takes the next free ordinary dispatch slot
        // (behind DispatchEngine's own claim gate, which already refuses to claim into a held
        // node) rather than sitting until the next poll interval.
        bool launchHoldActive = setting.Speed == AutoPrReviewSpeed.Now && await LaunchHoldActiveAsync(project.Id, cancellationToken);
        bool launchImmediately = setting.Speed == AutoPrReviewSpeed.Now && !launchHoldActive
            && ++_immediateLaunchesThisSweep <= MaxImmediateLaunchesPerSweep;

        Guid? deliberateRunId = null;
        int? deliberateLeaseGeneration = null;
        string? deferral = null;
        if (setting.Speed == AutoPrReviewSpeed.First
            || (setting.Speed == AutoPrReviewSpeed.Now && !launchImmediately))
        {
            if (setting.Speed == AutoPrReviewSpeed.Now)
            {
                // Carried on the observation's own outcome rather than logged on a line of its
                // own (Decisions Log #161): one Info line per pull request is what an
                // orchestrator window's log tail can rely on, so a fact about this pull request
                // belongs in that line rather than beside it.
                deferral = launchHoldActive
                    ? "deferred to the ordinary queue-first slot — a node-wide launch hold stands, so this "
                        + "sweep never claims or launches directly into it"
                    : "deferred to the ordinary queue-first slot — this sweep already used its one "
                        + "immediate ceiling-exempt launch";
            }

            TaskRevised revised = TaskDecider.Revise(
                task, Optional<string>.None, Optional<IReadOnlyList<string>>.None, Optional<string>.None,
                Optional<IReadOnlyList<Guid>>.None, Optional<TaskType>.None, Optional<AgentModel>.None,
                now, node.OwnerId, Optional<Guid?>.None, Optional<bool>.Of(true));
            task.Apply(revised);
            events.Add(revised);
        }
        else if (launchImmediately)
        {
            deliberateRunId = DomainId.New();
            // interactiveMode defaults false and stays there: this claim is the daemon's own
            // automated "now"-speed dispatch, not a human at the wheel (task: interactive mode
            // becomes a recorded property of the task) — nobody asked to arbitrate a pr-review
            // task's boundaries by hand, and PrReviewEngine has no boundary this flag could gate
            // anyway.
            TaskClaimed claimed = TaskDecider.ClaimDeliberately(
                task, node.OwnerId, deliberateRunId.Value, now, dependencyOverrideAcknowledged: false,
                ownerRootFingerprint: ownerRootFingerprint);
            task.Apply(claimed);
            events.Add(claimed);
            deliberateLeaseGeneration = claimed.LeaseGeneration;
        }

        long claimedVersion = events.Count;
        session.Events.StartStream<TaskAggregate>(taskId, [.. events]);
        await session.SaveChangesAsync(cancellationToken);

        // No Info line of its own here (Decisions Log #161): the observation this mint answers
        // logs exactly one Info line per pull request, and it names the task, the project, the
        // setting and this outcome — a second line for the same pull request is the noise that
        // rule exists to prevent. The task id is at Debug for a log read at that level.
        logger.LogDebug(
            "Auto-created pr-review task {TaskId} for {Repository}#{Number}, assigned to {Login} at "
            + "{Speed} speed", taskId, repository, candidate.Number, login, setting.Speed.Value);

        if (deliberateRunId is { } runId && deliberateLeaseGeneration is { } generation)
        {
            try
            {
                // The ceiling-exempt sentinel node id, exactly as h9k task start's own claim uses:
                // launched through this daemon's own run-launching mechanism (RunLauncher already
                // knows how to dispatch a pr-review task, per Decisions Log #99 — nothing about
                // that is rebuilt here) rather than waiting for the ordinary claim sweep, which
                // would never pick this run up anyway since NodeLoad never counts a
                // Guid.Empty-claimed run. dispatchingNodeId names this physical daemon so
                // RunSupervisor's own sentinel-run adoption can tell this node's runs apart from
                // another node's sharing the same database.
                await launcher.LaunchAsync(
                    taskId, runId, Guid.Empty, node.OwnerId, generation,
                    dispatchingNodeId: node.NodeId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // RunLauncher.LaunchAsync's own catch handles every ordinary launch failure by
                // failing the task through RecordLaunchFailureAsync, but deliberately excludes
                // cancellation so a daemon shutdown mid-launch propagates rather than being
                // recorded as an agent failure — uncaught here, that would leave this task
                // permanently Claimed with no run stream and nothing that ever recovers it
                // (independent pre-PR review, cycle 1, adversarial lens), the same gap h9k task
                // start's own FailDeliberateClaimAsync closes for the identical deliberate-claim
                // shape.
                await FailDeliberateLaunchAsync(
                    taskId, runId, claimedVersion,
                    "the daemon stopped while launching this auto-created review", CancellationToken.None);
                throw;
            }
        }

        return new MintAttempt(
            ReviewRequestOutcome.TaskCreated, taskId,
            deferral ?? (launchImmediately ? "started immediately, ceiling-exempt" : null), actor);
    }

    /// <summary>
    /// The deterministic pull request facts a parked card names, beyond the author (security
    /// review idea 6be68ee2, finding 1): whether the head is a fork, the head's own owner, and the
    /// changed-file count — never a model session's own summary (tools before tokens). Read only
    /// when a candidate is actually being parked, never on the ordinary member-request path, since
    /// no other reader of this sweep needs them: one small, targeted <c>gh pr view</c> beside the
    /// import <see cref="CreateOneAsync"/> already pays for every mint, member and non-member
    /// alike. Best-effort — a failed or unreadable read leaves every field null/false rather than
    /// failing the park itself, since the park's own go (<c>h9k task queue</c>) does not depend on
    /// any of them.
    /// </summary>
    private sealed record PullRequestGateParkFacts(string? HeadOwner, bool IsCrossRepository, int? ChangedFileCount)
    {
        public static readonly PullRequestGateParkFacts Unread = new(null, false, null);
    }

    private async Task<PullRequestGateParkFacts> ReadGateParkFactsAsync(
        string repository, int number, string workingDirectory, CancellationToken cancellationToken)
    {
        ProcessResult result;
        try
        {
            result = await processRunner(
                "gh",
                ["pr", "view", number.ToString(CultureInfo.InvariantCulture), "--repo", repository,
                    "--json", "headRepositoryOwner,isCrossRepository,files"],
                workingDirectory, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(
                exception, "Auto-pr-review could not read the fork/head/changed-file facts for a parked "
                + "{Repository}#{Number}; the card names what could be observed", repository, number);
            return PullRequestGateParkFacts.Unread;
        }

        if (result.ExitCode != 0)
        {
            return PullRequestGateParkFacts.Unread;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
            JsonElement root = document.RootElement;
            string? headOwner = root.TryGetProperty("headRepositoryOwner", out JsonElement ownerElement)
                && ownerElement.ValueKind == JsonValueKind.Object
                && ownerElement.TryGetProperty("login", out JsonElement loginElement)
                && loginElement.ValueKind == JsonValueKind.String
                    ? loginElement.GetString()
                    : null;
            bool isCrossRepository = root.TryGetProperty("isCrossRepository", out JsonElement crossElement)
                && crossElement.ValueKind == JsonValueKind.True;
            int? changedFileCount = root.TryGetProperty("files", out JsonElement filesElement)
                && filesElement.ValueKind == JsonValueKind.Array
                    ? filesElement.GetArrayLength()
                    : null;
            return new PullRequestGateParkFacts(headOwner, isCrossRepository, changedFileCount);
        }
        catch (JsonException exception)
        {
            logger.LogDebug(
                exception, "Auto-pr-review could not parse the fork/head/changed-file facts for a parked "
                + "{Repository}#{Number}; the card names what could be observed", repository, number);
            return PullRequestGateParkFacts.Unread;
        }
    }

    /// <summary>
    /// The compensation <c>TaskStartCommand.FailDeliberateClaimAsync</c> runs for the identical
    /// deliberate-claim shape: a fenced check that nothing else already moved this stream past the
    /// claim this call is compensating for, then an honest <see cref="TaskFailed"/> rather than a
    /// permanently stranded Claimed task with no run and no lease.
    /// </summary>
    private async Task FailDeliberateLaunchAsync(
        Guid taskId, Guid runId, long claimedVersion, string reason, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        StreamState? fence = await session.Events.FetchStreamStateAsync(taskId, cancellationToken);
        if (fence is null || fence.Version != claimedVersion)
        {
            return;
        }

        TaskAggregate? current = await session.Events.AggregateStreamAsync<TaskAggregate>(
            taskId, version: fence.Version, token: cancellationToken);
        if (current is null || !TaskDecider.CanFail(current))
        {
            return;
        }

        session.Events.Append(taskId, expectedVersion: fence.Version + 1,
            TaskDecider.Fail(current, runId, $"Auto-pr-review's immediate launch failed: {reason}", _clock.GetUtcNow()));
        await session.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Whether <paramref name="currentRequestedAt"/> — the currently-requested candidate's own
    /// most recent <c>ReviewRequestedEvent</c> timestamp — postdates the request
    /// <paramref name="previousReview"/> was minted from, the one fact that tells a genuine
    /// re-request (Alice requests again after every finding was directed) apart from the same
    /// standing request GitHub never cleared (independent pre-PR review, cycle 1, both lenses).
    /// Conservative wherever the evidence is missing: no currently-observed timestamp at all
    /// means there is nothing to prove this is a fresh request, so it is treated as the same
    /// standing one rather than risk the infinite re-mint loop this check exists to close; no
    /// baseline recorded on the previous task (a stream predating <see cref="PullRequestReviewAssignmentObserved.RequestedAt"/>)
    /// means there is nothing to compare against, so any currently-observed timestamp counts as
    /// fresher rather than permanently blocking re-review on tasks this field predates.
    /// <para>
    /// Internal (rather than private) so the dedup-timestamp comparison is directly testable
    /// (test: AutoPrReviewEngine dedup coverage) without also depending on
    /// <c>WorkItemConnections.ImporterAsync</c>'s un-injectable real-<c>gh</c> construction.
    /// </para>
    /// </summary>
    internal static async Task<bool> IsGenuineReRequestAsync(
        IDocumentSession session, TaskListItem previousReview, DateTimeOffset? currentRequestedAt,
        CancellationToken cancellationToken)
    {
        if (currentRequestedAt is not { } current)
        {
            return false;
        }

        PullRequestReviewAssignmentObserved? previousObserved = await MostRecentObservedAsync(
            session, previousReview.Id, cancellationToken);

        return previousObserved?.RequestedAt is not { } previous || current > previous;
    }

    /// <summary>
    /// The newest review this feature minted on this pull request for <paramref name="login"/> that a
    /// grant has since moved from this owner to a teammate, answered as
    /// <see cref="ReviewRequestOutcome.HandedToTeammate"/> while the request GitHub reports is still
    /// the one it was minted from, live or closed. Null when there is none, or when this request is a
    /// later one (<see cref="IsGenuineReRequestAsync"/>), which mints a fresh review for this owner.
    /// A review added by hand carries no minting request and is never one of these.
    /// </summary>
    private async Task<MintAttempt?> HandedToTeammateAsync(
        IDocumentSession session, ProjectDetails project, string guessedReference, string login,
        ReviewRequestActor actor, CancellationToken cancellationToken)
    {
        string? thisOwnerRoot = await OwnerRootFingerprintResolver.ResolveAsync(session, node.OwnerId, cancellationToken);
        if (thisOwnerRoot is null)
        {
            return null;
        }

        IReadOnlyList<TaskListItem> minted = await session.Query<TaskListItem>()
            .Where(task => task.MatchesSql("lower(d.data ->> 'externalReference') = lower(?)", guessedReference))
            .Where(task => task.WasAutoPrReviewCreated)
            .Where(task => task.MatchesSql("d.data ->> 'type' = ?", TaskType.PrReview.Value))
            .ToListAsync(cancellationToken);
        foreach (TaskListItem moved in minted
            .Where(task => task.HandedFromOwnerFingerprints.Contains(thisOwnerRoot))
            .OrderByDescending(task => task.AddedAt)
            .ThenByDescending(task => task.Id))
        {
            PullRequestReviewAssignmentObserved? mintedFrom = await MostRecentObservedAsync(session, moved.Id, cancellationToken);
            if (!string.Equals(mintedFrom?.AssigneeLogin, login, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (await IsGenuineReRequestAsync(session, moved, actor.RequestedAt, cancellationToken))
            {
                return null;
            }

            string? receiverRoot = moved.AssigneeOwnerFingerprint ?? moved.AssignedOwnerFingerprint;
            if (receiverRoot == thisOwnerRoot)
            {
                // Handed away and then back: the review is this owner's own again, so it covers the
                // request as any of their own reviews does, and no teammate is named as holding it.
                return new MintAttempt(
                    ReviewRequestOutcome.AlreadyCovered, moved.Id,
                    "a review minted for this same standing request was handed back to this owner and covers it",
                    actor);
            }

            string receiver = receiverRoot is null
                ? "a teammate"
                : MemberLabelResolver.LabelForFingerprint(
                    await session.LoadAsync<ProjectMemberLabels>(project.Id, cancellationToken), receiverRoot);
            return new MintAttempt(ReviewRequestOutcome.HandedToTeammate, moved.Id, RelayedText.OneLine(receiver), actor);
        }

        return null;
    }

    /// <summary>
    /// The most recent <see cref="PullRequestReviewAssignmentObserved"/> this task's own stream
    /// carries — the request (URL and timestamp both) the task was actually minted from, read
    /// fresh from the stream rather than cached on the projection, the same source
    /// <see cref="IsGenuineReRequestAsync"/> already reads on the mint side.
    /// </summary>
    private static async Task<PullRequestReviewAssignmentObserved?> MostRecentObservedAsync(
        IDocumentSession session, Guid taskId, CancellationToken cancellationToken)
    {
        IReadOnlyList<IEvent> stream = await session.Events.FetchStreamAsync(taskId, token: cancellationToken);
        return stream
            .Select(recorded => recorded.Data)
            .OfType<PullRequestReviewAssignmentObserved>()
            .LastOrDefault();
    }

    /// <summary>
    /// Every non-terminal task this feature previously auto-created whose pull request no longer
    /// review-requests this login, per the current sweep's own read — the comparison point is
    /// <see cref="TaskListItem.AutoPrReviewAssigneeLogin"/> itself (set only by this feature), so a
    /// task a human minted by hand with <c>h9k task add --from-pr</c> is never touched here, and a
    /// task already recalled once does not fire again on every later poll.
    /// </summary>
    private async Task<int> ConcludeWithdrawnAsync(
        ProjectDetails project, string repository, string login,
        IReadOnlyList<ReviewRequestedPullRequest> currentlyRequested, CancellationToken cancellationToken)
    {
        HashSet<int> stillRequested = [.. currentlyRequested.Select(pr => pr.Number)];

        await using IQuerySession query = store.QuerySession();
        IReadOnlyList<TaskListItem> watched = await query.Query<TaskListItem>()
            .Where(task => task.ProjectId == project.Id)
            .Where(task => task.AutoPrReviewAssigneeLogin != null)
            .Where(task => task.MatchesSql("d.data ->> 'type' = ?", TaskType.PrReview.Value))
            .Where(task => task.MatchesSql("d.data ->> 'state' NOT IN (?, ?)", TerminalStates[0], TerminalStates[1]))
            .ToListAsync(cancellationToken);

        // Only this install's own tasks: a teammate's replicated review of the same pull request
        // carries their login, and the recall this sweep reads from GitHub is about this one, so
        // concluding theirs would append to a stream that is theirs alone. A task this node cannot
        // yet attribute to an owner is left alone too.
        (string? thisOwnerRoot, IReadOnlyList<CoveringTaskCandidate> candidates) =
            await OwnerScopedCoverage.ReadAsync(
                query, node.OwnerId,
                [.. watched.Where(task => string.Equals(task.AutoPrReviewAssigneeLogin, login, StringComparison.OrdinalIgnoreCase))],
                cancellationToken);

        List<TaskListItem> ownTasks = [.. candidates
            .Where(candidate => OwnerScopedCoverage.IsOwn(thisOwnerRoot, candidate.Facts))
            .Select(candidate => candidate.Task)];
        ForgetFinishedTasksNoLongerWatched(project.Id, ownTasks);
        IReadOnlyCollection<Guid>? fleetNodeIds = enrolledNodes?.TryGet(project.Id)?.FleetNodeIds;

        List<(TaskListItem Task, int Number)> toRead = [];
        foreach (TaskListItem watchedTask in ownTasks)
        {
            if (watchedTask.ExternalReference is not { } reference
                || ExternalReference.Parse(reference) is not { Provider: var provider, Key: { Length: > 0 } key }
                || provider != WorkItemProvider.GitHubPullRequest
                || !int.TryParse(key, out int number))
            {
                continue;
            }

            if (stillRequested.Contains(number))
            {
                // A closed pull request reopened and requesting this login again is open from here on.
                _finishedPullRequestTasks.TryRemove(watchedTask.Id, out _);
                continue;
            }

            if (!_finishedPullRequestTasks.ContainsKey(watchedTask.Id)
                && ChecksRecallOnThisNode(watchedTask, fleetNodeIds))
            {
                toRead.Add((watchedTask, number));
            }
        }

        if (toRead.Count == 0)
        {
            return 0;
        }

        // One batched read for the whole project rather than one per task. A pull request missing
        // from the answer was not observed this sweep, so its task is read again next sweep.
        IReadOnlyDictionary<int, ReviewRequestActor> timelines = await reviewAssignments.FindMostRecentRequestActorsAsync(
            OwnerFrom(repository), NameFrom(repository), [.. toRead.Select(read => read.Number)], login,
            ReviewTimelineEventKind.Removed, project.RepositoryPath, cancellationToken);

        int recalled = 0;
        foreach ((TaskListItem watchedTask, int number) in toRead)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!timelines.TryGetValue(number, out ReviewRequestActor? actor))
            {
                logger.LogDebug(
                    "Auto-pr-review could not read {Repository}#{Number}'s timeline for task {TaskId} this sweep, so it is "
                    + "not concluding a recall and the next sweep reads it again",
                    repository, number, watchedTask.Id);
                continue;
            }

            try
            {
                switch (await ConcludeOneAsync(watchedTask, repository, number, actor, cancellationToken))
                {
                    case RecallCheckOutcome.Recalled:
                        recalled++;
                        break;
                    case RecallCheckOutcome.PullRequestFinished:
                        _finishedPullRequestTasks[watchedTask.Id] = project.Id;
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(
                    exception, "Auto-pr-review could not record the withdrawn assignment for task {TaskId}",
                    watchedTask.Id);
            }
        }

        return recalled;
    }

    /// <summary>
    /// Whether this node runs the recall check for <paramref name="watchedTask"/>. Before dispatch
    /// (Published or Queued) every node does, since a recall there abandons the task before its run
    /// starts and must not wait on an offline placed node. Past dispatch the recall is only an
    /// observation, so only one node of the fleet reads it: the placed node, or the fleet leader
    /// for a task with no placement (<see cref="AutoPrReviewObservation.DecideFollowUpDispatchNode"/>).
    /// </summary>
    private bool ChecksRecallOnThisNode(TaskListItem watchedTask, IReadOnlyCollection<Guid>? fleetNodeIds) =>
        watchedTask.State == TaskState.Published
        || watchedTask.State == TaskState.Queued
        || AutoPrReviewObservation.DecideFollowUpDispatchNode(
            node.NodeId, watchedTask.PlacedOnNodeId, fleetNodeIds) is null;

    /// <summary>Drops this project's remembered finished tasks that are no longer watched (concluded, recalled, or handed on).</summary>
    private void ForgetFinishedTasksNoLongerWatched(Guid projectId, IReadOnlyList<TaskListItem> watched)
    {
        HashSet<Guid> watchedIds = [.. watched.Select(task => task.Id)];
        foreach ((Guid taskId, Guid rememberedProjectId) in _finishedPullRequestTasks)
        {
            if (rememberedProjectId == projectId && !watchedIds.Contains(taskId))
            {
                _finishedPullRequestTasks.TryRemove(taskId, out _);
            }
        }
    }

    /// <summary>What one recall check concluded; only <see cref="PullRequestFinished"/> stops later sweeps reading the task.</summary>
    private enum RecallCheckOutcome
    {
        /// <summary>A recall was recorded on the task.</summary>
        Recalled,

        /// <summary>Nothing was recorded, and the next sweep reads the task again.</summary>
        NotRecalled,

        /// <summary>The read showed the pull request merged or closed and left nothing to record.</summary>
        PullRequestFinished,
    }

    /// <summary>
    /// Decides the removal first and the pull request's state second, so a recall made just before
    /// a merge is still recorded. <see cref="RecallCheckOutcome.PullRequestFinished"/> only when the
    /// read showed the pull request merged or closed and either found no removal or found one that
    /// predates the task's own request; every path that leaves a recordable recall unrecorded (a
    /// lost race, a failed write) is <see cref="RecallCheckOutcome.NotRecalled"/> or throws, so the
    /// next sweep reads again.
    /// </summary>
    private async Task<RecallCheckOutcome> ConcludeOneAsync(
        TaskListItem watchedTask, string repository, int number, ReviewRequestActor actor,
        CancellationToken cancellationToken)
    {
        if (!actor.Found)
        {
            // Dropping out of the review-requested search is not proof of a recall (independent
            // pre-PR review, cycle 1, adversarial lens): a merge, a submitted review that cleared
            // the request, or a transient gh failure all look identical from here, and none of
            // them means the assignment was withdrawn. Only a timeline that actually shows the
            // removal event is positive evidence of one — absence alone concludes nothing, and
            // the next sweep's fresh read decides instead.
            logger.LogDebug(
                "Auto-pr-review saw {Repository}#{Number} drop out of the review-requested search for task "
                + "{TaskId}, but the timeline shows no removal event — not concluding a recall this sweep",
                repository, number, watchedTask.Id);
            return actor.PullRequestMergedOrClosed
                ? RecallCheckOutcome.PullRequestFinished
                : RecallCheckOutcome.NotRecalled;
        }

        await using IDocumentSession session = store.LightweightSession();
        StreamState? fence = await session.Events.FetchStreamStateAsync(watchedTask.Id, cancellationToken);
        if (fence is null)
        {
            return RecallCheckOutcome.NotRecalled;
        }

        TaskAggregate? task = await session.Events.AggregateStreamAsync<TaskAggregate>(
            watchedTask.Id, version: fence.Version, token: cancellationToken);
        if (task is null || task.AutoPrReviewAssigneeLogin is null)
        {
            // Already handled by an earlier tick, or the stream moved since this sweep's own
            // read — a lost race, not a defect: the next poll's own fresh read is authoritative.
            return RecallCheckOutcome.NotRecalled;
        }

        // Positive evidence that this removal is the one that actually recalled the request this
        // task was minted from — not just any removal sitting somewhere in the last 20 timeline
        // events, which can be a leftover from an earlier request/re-request cycle whose own
        // removal predates the request that later minted this task (independent pre-PR review,
        // cycle 1, both lenses). Conservative in the same shape IsGenuineReRequestAsync already
        // applies on the mint side: no baseline recorded on this task (a stream predating
        // PullRequestReviewAssignmentObserved.RequestedAt) means there is nothing to compare
        // against, so any removal found counts; a baseline exists but the removal itself carries
        // no timestamp (GitHub's createdAt failed to parse) means there is nothing to prove this
        // evidence is fresh, so it does not conclude a recall. ">=", not ">": GitHub's own
        // createdAt timestamps are second-resolution, and a removal genuinely paired with this
        // task's own minting request can legitimately read identically to it once truncated —
        // a stale removal from a genuinely earlier cycle is strictly, meaningfully earlier than
        // the request that later minted this task, never merely tied with it.
        PullRequestReviewAssignmentObserved? mintObserved = await MostRecentObservedAsync(
            session, watchedTask.Id, cancellationToken);
        bool removalPostdatesMint = mintObserved?.RequestedAt is not { } mintedAt
            || (actor.RequestedAt is { } removedAt && removedAt >= mintedAt);
        if (!removalPostdatesMint)
        {
            logger.LogDebug(
                "Auto-pr-review saw a removal event for {Repository}#{Number} on task {TaskId}, but it "
                + "predates the request the task was minted from — not concluding a recall this sweep",
                repository, number, watchedTask.Id);
            return actor.PullRequestMergedOrClosed
                ? RecallCheckOutcome.PullRequestFinished
                : RecallCheckOutcome.NotRecalled;
        }

        DateTimeOffset now = _clock.GetUtcNow();
        bool concludesBeforeDispatch = task.State == TaskState.Published || task.State == TaskState.Queued;

        // The real observed URL from this task's own minting event, matching the sibling Observed
        // event's own field — never a hardcoded github.com URL, which resolves to the wrong
        // repository (or nothing) on a GitHub Enterprise host (independent pre-PR review, cycle 1,
        // adversarial lens), and never the bare "owner/repo#42" canonical reference either, which
        // is a different shape for a different reader.
        string pullRequestUrl = mintObserved?.PullRequestUrl ?? $"https://github.com/{repository}/pull/{number}";
        PullRequestReviewAssignmentRecalled recalled = new(
            task.Id, pullRequestUrl, actor.Login, now, concludesBeforeDispatch);

        if (!concludesBeforeDispatch)
        {
            session.Events.Append(task.Id, recalled);
            await session.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Task {TaskId}'s GitHub reviewer assignment was recalled after its run already started — "
                + "recorded as an observation; the work continues", task.Id);
            return RecallCheckOutcome.Recalled;
        }

        task.Apply(recalled);
        string reason = actor.Login is { } recaller
            ? $"The GitHub reviewer assignment that created this task was recalled by {recaller} before the "
              + "run ever dispatched — the go signal recalled by the same authority that gave it "
              + "(PLAN.md §16 decision #34's amendment)."
            : "The GitHub reviewer assignment that created this task was recalled before the run ever "
              + "dispatched — the go signal recalled by the same authority that gave it "
              + "(PLAN.md §16 decision #34's amendment).";
        TaskAbandoned abandoned = TaskDecider.Abandon(task, reason, now, node.OwnerId);

        // Fenced (independent pre-PR review, cycle 1, both lenses): concludesBeforeDispatch was
        // decided from the aggregate read above, and a claim can commit between that read and
        // this append the same way GenerationFence.LoadFencedAsync's own doc comment warns about
        // — the ordinary claim sweep dispatches independently of this one. An unfenced append
        // would land TaskAbandoned on top of a TaskClaimed it never accounted for, stranding a
        // live agent's worktree and lease under a task that now reads Abandoned. Mirrors
        // FailDeliberateLaunchAsync's identical fenced-compensation shape for the same hazard.
        try
        {
            session.Events.Append(task.Id, expectedVersion: fence.Version + 2, recalled, abandoned);
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (EventStreamUnexpectedMaxEventIdException)
        {
            logger.LogInformation(
                "Task {TaskId} was claimed between this sweep's read and its recall — not concluding it; "
                + "the work continues and the next poll's own fresh read decides instead", task.Id);
            return RecallCheckOutcome.NotRecalled;
        }

        logger.LogInformation(
            "Task {TaskId} concluded: its GitHub reviewer assignment was recalled before the run dispatched",
            task.Id);
        return RecallCheckOutcome.Recalled;
    }

    private static string OwnerFrom(string repository) => repository.Split('/')[0];

    private static string NameFrom(string repository) => repository.Split('/')[1];

    /// <summary>
    /// The pr-review-specific sibling of <see cref="WorkItemContext.Compose"/>: the same
    /// provenance header and quoted-source shape, with the title inside the fence beside the body
    /// (independent pre-PR review, cycle 1, conformance lens). <c>Compose</c> fences the title
    /// the same way now; this composition stays separate because an auto-minted pr-review task on
    /// a public repository is minted straight from GitHub's own reviewer-assignment webhook with
    /// no human reading the title first, and its framing sentence names the pull request rather
    /// than an item.
    /// </summary>
    internal static string ComposePrReviewContext(ImportedWorkItem imported, string? additionalContext)
    {
        StringBuilder context = new();
        context.AppendLine($"Imported from {imported.Reference}.");
        context.AppendLine(
            $"State as observed at import ({imported.ObservedStamp}): {imported.Status}. "
            + "Hall9k took a one-time snapshot and does not track the item afterwards, so treat "
            + "this as history rather than as the item's current state.");
        if (imported.Url is { } url)
        {
            context.AppendLine(url.ToString());
        }

        context.AppendLine();
        context.AppendLine(WorkItemContext.PrReviewNonInstructionFraming);
        context.AppendLine();

        string title = RelayedText.OneLine(imported.Title).Trim();
        string body = imported.Body ?? "The pull request had no description when it was imported.";
        string titledBody = $"Title: {title}\n\n{body}";
        string fence = RelayedText.FenceFor(titledBody);
        context.AppendLine(fence);
        context.Append(titledBody);
        if (!titledBody.EndsWith('\n'))
        {
            context.AppendLine();
        }

        context.Append(fence);

        if (additionalContext.IsNotBlank())
        {
            context.AppendLine();
            context.AppendLine();
            context.Append(additionalContext.Trim());
        }

        return context.ToString();
    }

    /// <summary>
    /// The mentions half of this sweep (idea 2f079bcd, decision 1): every open pull request
    /// mentioning the install's own login, and every comment on each one that actually names it —
    /// the search alone only proves a pull request carries a mention somewhere, never which
    /// comment. Every comment this method has already decided is skipped outright
    /// (<see cref="ObservedReviewMention"/> is the permanent dedupe record, unlike its sibling
    /// <see cref="ObservedReviewRequest"/>: a comment never stops having been written, so once a
    /// comment id is recorded here it is never re-decided, whatever its outcome was — the same
    /// "a comment id already handled never fires again" rule the request side does not need,
    /// because a standing request can genuinely change and a written comment cannot).
    /// </summary>
    private async Task<int> ObserveMentionsAsync(
        ProjectDetails project, AutoPrReviewSetting setting, string repository, string login,
        DateTimeOffset cutoff, bool? isPrivate, ReviewMembershipGateSetting membershipSetting,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ReviewRequestedPullRequest> mentioned =
            await reviewAssignments.ListMentionedAsync(repository, login, project.RepositoryPath, cancellationToken);

        int created = 0;
        foreach (ReviewRequestedPullRequest candidate in mentioned)
        {
            cancellationToken.ThrowIfCancellationRequested();

            PullRequestMentionSearch search;
            try
            {
                search = await reviewAssignments.FindMentionCommentsAsync(
                    OwnerFrom(repository), NameFrom(repository), candidate.Number, login, project.RepositoryPath,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // One unreadable pull request's own trouble (a rate limit, a transient network or
                // GraphQL error) must not widen the whole project's sweep failure — the identical
                // per-item isolation ConcludeWithdrawnAsync's own loop already gives the review-
                // request half (independent pre-PR review, cycle 3, conformance lens).
                logger.LogWarning(
                    exception,
                    "Auto-pr-review could not read mention comments for {Repository}#{Number}; skipping "
                    + "this poll", repository, candidate.Number);
                continue;
            }

            foreach (PullRequestMentionComment comment in search.Comments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (await ProcessMentionAsync(
                        project, setting, repository, login, cutoff, candidate, comment, search.Author,
                        isPrivate, membershipSetting, cancellationToken))
                    {
                        created++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    // Covers a lost optimistic-concurrency race too (a concurrent
                    // PrReviewFollowThroughEngine tick appending to the same task): the comment is
                    // not recorded as observed, so the next sweep's own fresh read decides instead,
                    // the same recovery ConcludeOneAsync's own EventStreamUnexpectedMaxEventIdException
                    // catch gives the request side.
                    logger.LogWarning(
                        exception,
                        "Auto-pr-review could not process mention comment {CommentId} on {Repository}#{Number}; "
                        + "skipping this poll", comment.CommentId, repository, candidate.Number);
                }
            }
        }

        return created;
    }

    /// <summary>
    /// One mentioning comment, decided and recorded — returns whether it minted a fresh task, the
    /// one fact <see cref="ObserveMentionsAsync"/> tallies. A comment already recorded is skipped
    /// before anything else runs, including the dedup query the mint path would otherwise pay for
    /// on every single sweep for the life of the pull request.
    /// </summary>
    private async Task<bool> ProcessMentionAsync(
        ProjectDetails project, AutoPrReviewSetting setting, string repository, string login,
        DateTimeOffset cutoff, ReviewRequestedPullRequest candidate, PullRequestMentionComment comment,
        PullRequestAuthor? prAuthor, bool? isPrivate, ReviewMembershipGateSetting membershipSetting,
        CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        string id = ObservedReviewMention.ComputeId(
            node.NodeId, project.Id, repository, candidate.Number, login, comment.CommentId);
        if (await session.LoadAsync<ObservedReviewMention>(id, cancellationToken) is not null)
        {
            return false;
        }

        (ReviewMentionOutcome Outcome, Guid? TaskId, string? Detail)? decided = await DecideMentionAsync(
            session, project, setting, repository, login, cutoff, candidate, comment, prAuthor, isPrivate,
            membershipSetting, cancellationToken);
        if (decided is not { } decision)
        {
            // Nothing is recorded at all, so the identical comment id is still fresh next sweep —
            // the one shape that keeps "never mint-and-park on a guess" true even though a
            // mention's own dedup is otherwise permanent. Every branch that defers to the next
            // sweep this way — the membership gate reading Unknown for a fresh mint or for an
            // attach's own follow-up dispatch, the fleet-leader mint hold, and the hourly mint cap
            // — logs its own specific Debug line at the point it decides to hold, rather than a
            // catch-all here repeating a membership-gate message that would be wrong for the other
            // two (independent pre-PR review, cycle 1, conformance lens: the mint hold and hourly
            // cap branches already logged their own correct line and then fell through to an
            // incorrect second one here).
            return false;
        }

        ObservedReviewMention observed = new()
        {
            Id = id,
            ObservingNodeId = node.NodeId,
            ProjectId = project.Id,
            Repository = repository,
            Number = candidate.Number,
            PullRequestUrl = candidate.Url,
            MentionedLogin = login,
            CommentId = comment.CommentId,
            CommentAuthorLogin = comment.AuthorLogin,
            CommentBody = comment.Body,
            CommentUrl = comment.Url,
            CommentDatabaseId = comment.DatabaseId,
            CommentCreatedAt = comment.CreatedAt,
            ObservedAt = _clock.GetUtcNow(),
            Outcome = decision.Outcome,
            OutcomeDetail = decision.Detail,
            TaskId = decision.TaskId,
        };
        session.Store(observed);
        await session.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Auto-pr-review observed a mention: {Repository}#{Number} comment {CommentId} by {Author} in "
            + "project {Project} — {Outcome}",
            repository, candidate.Number, comment.CommentId, comment.AuthorLogin, project.Name,
            DescribeMentionOutcome(decision.Outcome, decision.Detail, decision.TaskId));

        return decision.Outcome == ReviewMentionOutcome.TaskCreated
            || decision.Outcome == ReviewMentionOutcome.TaskCreatedParked
            || decision.Outcome == ReviewMentionOutcome.AnswerOnlyTaskCreated
            || decision.Outcome == ReviewMentionOutcome.AnswerOnlyTaskCreatedParked;
    }

    /// <summary>
    /// A mention on a pull request that only another owner's live task covers: recorded against no
    /// task at all, so the teammate's stream never hears of it, nothing is claimed and nothing is
    /// minted. The row it surfaces on this owner's board says the reply happens on GitHub.
    /// </summary>
    private static (ReviewMentionOutcome Outcome, Guid? TaskId, string? Detail) CoveredByTeammate() =>
        (ReviewMentionOutcome.CoveredByTeammate, null, null);

    private static string DescribeMentionOutcome(ReviewMentionOutcome outcome, string? detail, Guid? taskId)
    {
        string task = taskId is { } id ? DomainId.Short(id) : "none";
        string sentence = ReviewMentionOutcome.FromInput(outcome.Value) switch
        {
            { } known when known == ReviewMentionOutcome.TaskCreated =>
                $"task {task} is created and reviewing",
            { } known when known == ReviewMentionOutcome.TaskCreatedParked =>
                $"task {task} is created but not queued: its author is not a declared hall9k team member "
                + "on a repository the membership gate covers — h9k task queue is the human go "
                + "(security review idea 6be68ee2, finding 1)",
            { } known when known == ReviewMentionOutcome.AnswerOnlyTaskCreated =>
                $"task {task} is created and answering this comment on the owner's own pull request, "
                + "with no review of it",
            { } known when known == ReviewMentionOutcome.AnswerOnlyTaskCreatedParked =>
                $"task {task} is created to answer this comment on the owner's own pull request, with no "
                + "review of it, but not queued: the membership gate holds it, and h9k task queue is the "
                + "human go",
            { } known when known == ReviewMentionOutcome.Attached =>
                $"attached to task {task}",
            { } known when known == ReviewMentionOutcome.AttachedNoFollowUp =>
                $"attached to task {task}, no follow-up dispatched",
            { } known when known == ReviewMentionOutcome.AuthorReplied =>
                $"recorded on task {task}: the pull request's author answered the review, so it is shown as a "
                + "row and no follow-up is dispatched",
            { } known when known == ReviewMentionOutcome.CoveredByTeammate =>
                "nothing was claimed, appended or created: the only live task covering this pull request is "
                + "another owner's, or one this node cannot yet attribute to this owner, so the mention is "
                + "recorded here and answered on GitHub",
            { } known when known == ReviewMentionOutcome.HeldSettingOff =>
                "nothing was created: auto pr-review is off here, so this one is yours to take by hand",
            { } known when known == ReviewMentionOutcome.HeldOffOnThisNode =>
                $"nothing was created: {AutoPrReviewObservation.OffOnThisNode}",
            { } known when known == ReviewMentionOutcome.HeldBeforeCutoff =>
                "nothing was created: the comment predates this project's own auto-pr-review cutoff, so it "
                + "never starts on its own (the no-backfill guard) and is yours to take by hand",
            { } known when known == ReviewMentionOutcome.MintFailed =>
                "nothing was created: the pull request could not be adopted",
            _ => $"an outcome this build does not recognise ({RelayedText.OneLine(outcome.Value)})",
        };

        return detail.IsBlank() ? sentence : $"{sentence} ({detail})";
    }

    /// <summary>
    /// One mentioning comment's own decision, in the same order <see cref="DecideAsync"/> asks its
    /// four questions in, minus the actor-timeline read a mention has no equivalent of (the
    /// comment's own <c>createdAt</c> already IS the fact both the cutoff and the record need):
    /// <list type="number">
    /// <item>Is a live task already covering this pull request? If it is this owner's, attach rather
    /// than mint, never a second task per pull request per install. If only another owner's covers
    /// it (or one this node cannot attribute to this owner), record the mention against no task
    /// (<see cref="ReviewMentionOutcome.CoveredByTeammate"/>), ahead of the cutoff and the setting:
    /// nothing is claimed, appended or minted. Attaching always records the mention on
    /// the task's own stream; whether it ALSO dispatches a follow-up lap is gated by the identical
    /// cutoff and setting checks below, computed once here and handed in — a covering task must
    /// never buy an attach-triggered launch a mint on the same comment could not (independent
    /// pre-PR review, cycle 1, both lenses).</item>
    /// <item>Does the comment postdate this project's own cutoff? The no-backfill guard outranks
    /// the setting, exactly as it does on the request side.</item>
    /// <item>Is the setting off here? Then the row is theirs to act on.</item>
    /// <item>Mint, as a full review, or as the bounded answer lap alone when this install's own login
    /// wrote the pull request (<see cref="MentionRouting"/>).</item>
    /// </list>
    /// </summary>
    private async Task<(ReviewMentionOutcome Outcome, Guid? TaskId, string? Detail)?> DecideMentionAsync(
        IDocumentSession session, ProjectDetails project, AutoPrReviewSetting setting, string repository,
        string login, DateTimeOffset cutoff, ReviewRequestedPullRequest candidate, PullRequestMentionComment comment,
        PullRequestAuthor? prAuthor, bool? isPrivate, ReviewMembershipGateSetting membershipSetting,
        CancellationToken cancellationToken)
    {
        // The identical guessed-reference fast path DecideAsync's own comment explains at length:
        // never trusted as "nothing exists" on its own, only as a cheap check in front of the
        // canonical dedup CreateFromMentionAsync still runs after importing.
        string guessedReference = $"{WorkItemProvider.GitHubPullRequest.Value}:{repository}#{candidate.Number}";
        IReadOnlyList<TaskListItem> liveLikely = await session.Query<TaskListItem>()
            .Where(task => task.MatchesSql("lower(d.data ->> 'externalReference') = lower(?)", guessedReference))
            .Where(task => task.MatchesSql("d.data ->> 'state' <> ?", TaskState.Abandoned.Value))
            .Where(task => task.MatchesSql(
                "NOT (d.data ->> 'type' = ? AND d.data ->> 'state' = ?)",
                TaskType.PrReview.Value, TaskState.Done.Value))
            .ToListAsync(cancellationToken);
        (string? thisOwnerRoot, IReadOnlyList<CoveringTaskCandidate> likelyCandidates) =
            await OwnerScopedCoverage.ReadAsync(session, node.OwnerId, liveLikely, cancellationToken);

        bool pastCutoff = AutoPrReviewCutoff.StartsOnItsOwn(comment.CreatedAt, cutoff);
        ReviewCoverage likelyCoverage = OwnerScopedCoverage.Decide(thisOwnerRoot, likelyCandidates);
        MentionRoute route = MentionRouting.Decide(likelyCoverage, prAuthor?.Login, login);
        switch (route)
        {
            case MentionRoute.Attach when likelyCoverage.Task is { } likelyCovering:
                return await AttachMentionAsync(
                    session, likelyCovering, project.Name, setting, pastCutoff, candidate, login, comment, prAuthor, isPrivate,
                    membershipSetting, cancellationToken);
            // Decided ahead of the cutoff and the setting, because nothing here starts anything for
            // either to hold back: the pull request is a teammate's review, and this mention is
            // recorded, not appended to their task.
            case MentionRoute.CoveredByTeammate:
                return CoveredByTeammate();
        }

        if (!pastCutoff)
        {
            return (ReviewMentionOutcome.HeldBeforeCutoff, null, null);
        }

        if (!setting.IsOn)
        {
            return (ReviewMentionOutcome.HeldSettingOff, null, null);
        }

        if (!setting.OnHere)
        {
            return (ReviewMentionOutcome.HeldOffOnThisNode, null, AutoPrReviewObservation.TurnBackOnHere(project.Name));
        }

        // The membership gate (security review idea 6be68ee2, finding 1), applied to BOTH the
        // comment's own author and the pull request's own author for a fresh mint (independent
        // pre-PR review, cycle 3, conformance lens — correcting cycle 1's "never the pull request's
        // own" ruling, which left a stranger's own pull request dispatched unattended the moment
        // any member mentioned the install on it): the report this mint dispatches unattended
        // answers THIS comment (CreateFromMentionAsync's own "You were asked" criterion), so a
        // stranger's comment on a member's own pull request is exactly as unattended-unsafe as a
        // stranger's own pull request is — but the checkout the run actually reviews is the pull
        // request's, regardless of who asked for a look at it, exactly as a review-requested mint's
        // own gate already requires. CombineMembershipGates parks on either half failing and holds
        // as Unknown when neither fails but either is unproven, so ProcessMentionAsync records
        // nothing at all for this comment and reconsiders it on the next sweep: a mention comment id
        // is otherwise decided once (ObservedReviewMention's own permanent dedup), so mint-and-park
        // on a guess would be irreversible in a way the review-request side's retry never is.
        MembershipGateDecision commentGate = AutoPrReviewObservation.DecideMembershipGate(
            isPrivate, membershipSetting.ExplicitValue, comment.AuthorAccountId,
            enrolledNodes?.TryGet(project.Id)?.MemberAccountIds);
        MembershipGateDecision authorGate = AutoPrReviewObservation.DecideMembershipGate(
            isPrivate, membershipSetting.ExplicitValue, prAuthor?.AccountId,
            enrolledNodes?.TryGet(project.Id)?.MemberAccountIds);
        MembershipGateDecision gate = AutoPrReviewObservation.CombineMembershipGates(commentGate, authorGate);
        if (gate == MembershipGateDecision.Unknown)
        {
            // Debug, not Info, for the identical reason ObserveRequestsAsync's own Unknown line is
            // Debug: expected and brief on an ordinary restart, but otherwise the one place a node
            // whose chain read never catches up would silently skip every mention forever with
            // nothing in the log to say why (independent pre-PR review, cycle 3, conformance lens).
            logger.LogDebug(
                "Auto-pr-review is holding a mention on {Repository}#{Number} in project {Project}: this node "
                + "has not yet computed its declared hall9k team members, so the membership gate cannot decide "
                + "whether to mint or dispatch",
                repository, candidate.Number, project.Name);
            return null;
        }

        // A fresh mint is held for the fleet's own leader exactly as a review request's is (task
        // 7ae690f5): comment.CreatedAt stands in for GitHub's own requested-at time, since a
        // comment has no separate "requested" moment of its own, and the fleet snapshot read is
        // unchanged from DecideAsync's own identical check. Nothing is recorded while held, unlike
        // HeldForPeer on the request side (independent pre-PR review): ObservedReviewMention's own
        // class doc makes it a PERMANENT one-shot dedupe, so a row recorded now would never be
        // re-decided once the hold ends — this comment would simply never mint if the leader never
        // comes back. Returning null reuses the identical "not decided yet, try again next sweep"
        // path the membership gate's own Unknown answer already takes.
        if (AutoPrReviewObservation.DecideMintHold(
            node.NodeId, enrolledNodes?.TryGet(project.Id)?.FleetNodeIds, comment.CreatedAt, _clock.GetUtcNow(), MintHold)
            is { } peerHold)
        {
            logger.LogDebug(
                "Auto-pr-review is holding a mention mint on {Repository}#{Number} in project {Project}: {Detail}",
                repository, candidate.Number, project.Name, peerHold.Describe());
            return null;
        }

        // The per-repository hourly mint cap (task 7ae690f5) — left unrecorded past the cap for
        // the identical permanent-dedupe reason the fleet-leader hold just above is: a capped
        // mention is retried on the very next sweep once the window rolls, rather than lost for
        // good the moment ObservedReviewMention's own dedupe closes over it.
        if (await HourlyMintCapReachedAsync(session, repository, _clock.GetUtcNow(), cancellationToken))
        {
            logger.LogDebug(
                "Auto-pr-review is holding a mention mint on {Repository}#{Number} in project {Project}: the "
                + "hourly auto-pr-review mint cap is reached for this repository", repository, candidate.Number,
                project.Name);
            return null;
        }

        try
        {
            return await CreateFromMentionAsync(
                session, project, setting, repository, candidate, login, comment, prAuthor, pastCutoff,
                parked: gate == MembershipGateDecision.Park, answerOnly: route == MentionRoute.MintAnswer,
                isPrivate, membershipSetting, cancellationToken);
        }
        catch (DomainException exception)
        {
            logger.LogWarning(
                exception, "Auto-pr-review could not mint a mention-triggered task for {Repository}#{Number}",
                repository, candidate.Number);
            return (ReviewMentionOutcome.MintFailed, null, RelayedText.OneLine(exception.Message));
        }
    }

    /// <summary>
    /// Attaches a mention to a live pr-review task that already covers this pull request — never a
    /// second task (idea 2f079bcd, decision 2). The attach itself — recording the mention on the
    /// task's own stream — always happens: it costs nothing and keeps the record honest whatever
    /// the setting says, exactly as an observed review request is recorded whatever the setting
    /// says. The one exception to dispatching is the pull request's own author answering this
    /// owner's review on a task already following it through
    /// (<see cref="AutoPrReviewObservation.IsPullRequestAuthorReply"/>): that is recorded as
    /// <see cref="ReviewMentionOutcome.AuthorReplied"/> and surfaced as a row, and none of the
    /// gates below is asked, since nothing is dispatched. Otherwise dispatching the bounded
    /// follow-up lap is a second, separate decision, gated on all of:
    /// <list type="number">
    /// <item>the task is currently eligible for one at all
    /// (<see cref="TaskDecider.AwaitsPrReviewMentionFollowUp"/>: the report is already parked and
    /// unresolved, or the task is waiting on the pull request or the author) — never for a task
    /// that is still Queued, Blocked, or actively being reviewed by a live run, where the mention
    /// is recorded for the record and picked up by whatever runs next rather than interrupting it;</item>
    /// <item><paramref name="pastCutoff"/> and <paramref name="setting"/> being on — the identical
    /// no-backfill and off-silences-it guards a mint answers to, since dispatching here is exactly
    /// as much a "start on its own" action as a mint is (independent pre-PR review, cycle 1, both
    /// lenses: this ordering used to attach-and-launch before ever asking either question); and</item>
    /// <item>this sweep's own shared ceiling — a node-wide launch hold, or the one ceiling-exempt
    /// immediate launch <see cref="MaxImmediateLaunchesPerSweep"/> allows across BOTH triggers —
    /// since this claim uses the identical ceiling-exempt sentinel a mint's own Now-speed launch
    /// does, and bypasses the ordinary dispatcher exactly as that launch does.</item>
    /// </list>
    /// A comment id is a one-shot dedup key (the class doc on <see cref="ObservedReviewMention"/>),
    /// so a mention held back by the ceiling or a launch hold is not retried automatically — it
    /// stays attached and visible on the task (an owner can always run
    /// <c>h9k pr review --since-my-review</c> by hand), rather than silently reappearing to
    /// automation on some later sweep with no record of ever having been seen before.
    /// <para>
    /// Returns null on the one case that must NOT record anything, ever (independent pre-PR
    /// review, cycle 1, conformance lens): membership unknown. Unlike a settled Park, Unknown means
    /// this node has not yet computed the project's declared member accounts at all — the first
    /// sweep after a restart — and the caller has not yet stored <see cref="ObservedReviewMention"/>
    /// for this comment id at the point this method returns (<c>ProcessMentionAsync</c> stores it
    /// only after <c>DecideMentionAsync</c> returns), so this is exactly as safe to skip and retry
    /// next sweep as a fresh mint's own Unknown is. A comment id already handled never fires again,
    /// so recording anything here — even <see cref="ReviewMentionOutcome.AttachedNoFollowUp"/> —
    /// would have permanently closed the door on a genuine member's follow-up dispatching once
    /// membership becomes known, contradicting the very next sweep this doc otherwise promises.
    /// </para>
    /// </summary>
    private async Task<(ReviewMentionOutcome Outcome, Guid? TaskId, string? Detail)?> AttachMentionAsync(
        IDocumentSession session, TaskListItem existing, string projectName, AutoPrReviewSetting setting, bool pastCutoff,
        ReviewRequestedPullRequest candidate, string login, PullRequestMentionComment comment,
        PullRequestAuthor? prAuthor, bool? isPrivate, ReviewMembershipGateSetting membershipSetting,
        CancellationToken cancellationToken)
    {
        StreamState? fence = await session.Events.FetchStreamStateAsync(existing.Id, cancellationToken);
        if (fence is null)
        {
            return (ReviewMentionOutcome.MintFailed, null, "the covering task's own stream could not be read");
        }

        TaskAggregate? task = await session.Events.AggregateStreamAsync<TaskAggregate>(
            existing.Id, version: fence.Version, token: cancellationToken);
        if (task is null)
        {
            return (ReviewMentionOutcome.MintFailed, null, "the covering task's own stream could not be read");
        }

        // The claim seam's own owner check, over the stream as it stands now rather than the board
        // row the caller chose from: nothing below appends to, claims or launches on a task this
        // owner does not hold, whoever asked. TaskDecider.ClaimForMentionFollowUp does no identity
        // check of its own, and the Owner-role override a human may use from the CLI is never
        // applied to a claim the daemon makes by itself.
        string? thisOwnerRoot = await OwnerRootFingerprintResolver.ResolveAsync(
            session, node.OwnerId, cancellationToken);
        if (!OwnerScopedCoverage.IsOwn(thisOwnerRoot, await TaskOwnerFactsReader.ReadAsync(session, task, cancellationToken)))
        {
            return CoveredByTeammate();
        }

        DateTimeOffset now = _clock.GetUtcNow();
        PullRequestReviewMentionObserved observed = TaskDecider.ObservePrReviewMention(
            task, candidate.Url, comment.CommentId, comment.AuthorLogin, comment.Body, comment.Url,
            comment.CreatedAt, now, comment.DatabaseId, mentionedLogin: login);

        // The pull request's author answering this owner's own review gets a row and no run, decided
        // ahead of the cutoff, the setting and the membership gate because none of them has anything
        // to hold back: nothing is claimed or launched either way. It is recorded under its own
        // outcome rather than Attached, so the follow-up lifetime cap never counts it.
        if (AutoPrReviewObservation.IsPullRequestAuthorReply(
            prAuthor?.Login, comment.AuthorLogin, TaskDecider.AwaitsPrReviewFollowThrough(task)))
        {
            session.Events.Append(existing.Id, expectedVersion: fence.Version + 1, observed);
            await session.SaveChangesAsync(cancellationToken);
            return (
                ReviewMentionOutcome.AuthorReplied, existing.Id,
                "recorded; the pull request's own author answered the review, so it is shown as a row and "
                + "no follow-up was dispatched");
        }

        bool reportParkedAwaitingWalk = await IsReportParkedAwaitingWalkAsync(session, task, cancellationToken);
        if (!TaskDecider.AwaitsPrReviewMentionFollowUp(task, reportParkedAwaitingWalk))
        {
            session.Events.Append(existing.Id, expectedVersion: fence.Version + 1, observed);
            await session.SaveChangesAsync(cancellationToken);
            return (
                ReviewMentionOutcome.AttachedNoFollowUp, existing.Id,
                "recorded; the task is not currently waiting on its pull request or holding an unwalked "
                + "report, so no follow-up was dispatched");
        }

        if (!pastCutoff)
        {
            session.Events.Append(existing.Id, expectedVersion: fence.Version + 1, observed);
            await session.SaveChangesAsync(cancellationToken);
            return (
                ReviewMentionOutcome.AttachedNoFollowUp, existing.Id,
                "recorded; the comment predates this project's own auto-pr-review cutoff, so no follow-up "
                + "was dispatched (the no-backfill guard) — yours to take by hand");
        }

        if (!setting.IsOn)
        {
            session.Events.Append(existing.Id, expectedVersion: fence.Version + 1, observed);
            await session.SaveChangesAsync(cancellationToken);
            return (
                ReviewMentionOutcome.AttachedNoFollowUp, existing.Id,
                "recorded; auto-pr-review is off here, so no follow-up was dispatched — yours to take by hand");
        }

        // Ahead of the placement check below, so a task placed on this very node still dispatches
        // nothing here once this node is switched out.
        if (!setting.OnHere)
        {
            session.Events.Append(existing.Id, expectedVersion: fence.Version + 1, observed);
            await session.SaveChangesAsync(cancellationToken);
            return (
                ReviewMentionOutcome.AttachedNoFollowUp, existing.Id,
                $"recorded; no follow-up was dispatched: {AutoPrReviewObservation.OffOnThisNode} with "
                + $"h9k pr review --since-my-review; {AutoPrReviewObservation.TurnBackOnHere(projectName)}");
        }

        // The membership gate, applied to the COMMENT's own author rather than the pull request's
        // (security review idea 6be68ee2, finding 1) — the identical pure function, since a
        // stranger's own comment on a member's pull request is exactly as unattended-unsafe as a
        // stranger's own pull request is. The attach above already happened unconditionally: only
        // the dispatch is gated here.
        MembershipGateDecision commentGate = AutoPrReviewObservation.DecideMembershipGate(
            isPrivate, membershipSetting.ExplicitValue, comment.AuthorAccountId,
            enrolledNodes?.TryGet(existing.ProjectId)?.MemberAccountIds);
        if (commentGate == MembershipGateDecision.Unknown)
        {
            // This node has not yet computed the project's declared member accounts at all — the
            // first sweep after a restart (independent pre-PR review, cycle 1, conformance lens).
            // Nothing is recorded here, not even the attach: ProcessMentionAsync has not yet stored
            // ObservedReviewMention for this comment id at this point (it stores only after
            // DecideMentionAsync returns), so returning null lets the very next sweep decide fresh
            // once membership is known, exactly as a fresh mint's own Unknown already does — rather
            // than permanently recording AttachedNoFollowUp on a guess and closing the door on a
            // genuine member's follow-up for good.
            logger.LogDebug(
                "Auto-pr-review is holding a mention follow-up on task {TaskId} ({Url}): this node has not "
                + "yet computed its declared hall9k team members, so the membership gate cannot decide "
                + "whether to dispatch",
                existing.Id, candidate.Url);
            return null;
        }

        if (commentGate != MembershipGateDecision.Run)
        {
            session.Events.Append(existing.Id, expectedVersion: fence.Version + 1, observed);
            await session.SaveChangesAsync(cancellationToken);
            return (
                ReviewMentionOutcome.AttachedNoFollowUp, existing.Id,
                "recorded; the comment's own author is not a declared hall9k team member on a repository "
                + "the membership gate covers, so no follow-up was dispatched — yours to take by hand "
                + "(security review idea 6be68ee2, finding 1)");
        }

        // Only one node dispatches a follow-up: the node the task is placed on, or for an unplaced
        // task the fleet's lowest-id node (task 7ae690f5). ClaimForMentionFollowUp checks neither, so
        // without this every node sharing the fleet's database would launch its own run against the
        // same task. Read off the fenced aggregate, not the board row.
        if (AutoPrReviewObservation.DecideFollowUpDispatchNode(
            node.NodeId, task.PlacedOnNodeId, enrolledNodes?.TryGet(existing.ProjectId)?.FleetNodeIds)
            is { } elsewhereDetail)
        {
            session.Events.Append(existing.Id, expectedVersion: fence.Version + 1, observed);
            await session.SaveChangesAsync(cancellationToken);
            return (ReviewMentionOutcome.AttachedNoFollowUp, existing.Id, elsewhereDetail);
        }

        // The LIFETIME cap and the cooldown between laps (task 7ae690f5, Opus verdict 2026-09-27),
        // decided purely over this node's own ObservedReviewMention rows already recorded Attached
        // for this task — no new event or counter needed, since that outcome already records every
        // earlier dispatch.
        DaemonOptions daemonOptions = options?.Value ?? new DaemonOptions();
        IReadOnlyList<ObservedReviewMention> priorFollowUps = await session.Query<ObservedReviewMention>()
            .Where(mention => mention.ObservingNodeId == node.NodeId)
            .Where(mention => mention.TaskId == existing.Id)
            .Where(mention => mention.MatchesSql("d.data ->> 'outcome' = ?", ReviewMentionOutcome.Attached.Value))
            .ToListAsync(cancellationToken);
        if (AutoPrReviewObservation.DecideMentionFollowUpHold(
            priorFollowUps.Count,
            priorFollowUps.Count > 0 ? priorFollowUps.Max(mention => mention.ObservedAt) : null,
            now, daemonOptions.AutoPrReviewMentionFollowUpCap, daemonOptions.AutoPrReviewMentionFollowUpCooldown)
            is { } capOrCooldownDetail)
        {
            session.Events.Append(existing.Id, expectedVersion: fence.Version + 1, observed);
            await session.SaveChangesAsync(cancellationToken);
            return (ReviewMentionOutcome.AttachedNoFollowUp, existing.Id, capOrCooldownDetail);
        }

        // The period spend budget (task 7ae690f5), the roughly ten-line equivalent of
        // DispatchEngine.SpendBudgetExhaustedAsync built on the identical PeriodSpend.ReadAsync —
        // no in-memory cache of its own, unlike that sibling, since a follow-up's own dispatch is
        // rare enough that resumming the period's events here costs nothing worth caching against.
        if (await SpendBudgetExhaustedAsync(session, cancellationToken))
        {
            session.Events.Append(existing.Id, expectedVersion: fence.Version + 1, observed);
            await session.SaveChangesAsync(cancellationToken);
            return (
                ReviewMentionOutcome.AttachedNoFollowUp, existing.Id,
                "recorded; this node's spend budget for the current period is exhausted, so no follow-up "
                + "was dispatched — yours to take by hand with h9k pr review --since-my-review");
        }

        // Unconditional on setting.Speed, unlike a mint's own Now-only check: a follow-up has no
        // First-speed queued alternative to fall back to (ClaimForMentionFollowUp always uses the
        // ceiling-exempt sentinel), so the hold and the shared ceiling are the only things standing
        // between this claim and a broken or already-spent node (independent pre-PR review, cycle
        // 1, adversarial lens).
        bool launchHoldActive = await LaunchHoldActiveAsync(existing.ProjectId, cancellationToken);
        bool launchImmediately = !launchHoldActive && ++_immediateLaunchesThisSweep <= MaxImmediateLaunchesPerSweep;
        if (!launchImmediately)
        {
            session.Events.Append(existing.Id, expectedVersion: fence.Version + 1, observed);
            await session.SaveChangesAsync(cancellationToken);
            string reason = launchHoldActive
                ? "a node-wide launch hold stands, so this sweep never claims or launches directly into it"
                : "this sweep already used its one immediate ceiling-exempt launch across both triggers";
            return (
                ReviewMentionOutcome.AttachedNoFollowUp, existing.Id,
                $"recorded; {reason} — yours to take by hand with h9k pr review --since-my-review");
        }

        Guid runId = DomainId.New();
        // The original review's own run — the one holding review-1-findings.md — rather than
        // task.PrReviewFollowThroughRunId, which OpenPrReviewFollowThrough overwrites with whatever
        // run most recently opened the follow-through, including an earlier follow-up's own run
        // with no findings file of its own (independent pre-PR review, cycle 1, adversarial lens).
        // Never RunIds[0] itself (independent pre-PR review, cycle 5, conformance lens): a
        // pr-review task's first claim can now dispatch nothing but a pre-flight and requeue
        // before any run is ever opened, so RunIds[0] can be a run with no RunDetails at all —
        // OriginalReviewRunResolver walks the history for the first one that actually has one.
        Guid? priorReviewRunId = await OriginalReviewRunResolver.ResolveAsync(
            session, task.RunIds, cancellationToken);
        string? ownerRootFingerprint = await OwnerRootFingerprintResolver.ResolveAsync(
            session, node.OwnerId, cancellationToken);
        TaskClaimed claimed = TaskDecider.ClaimForMentionFollowUp(
            task, node.OwnerId, runId, now, reportParkedAwaitingWalk, ownerRootFingerprint);
        session.Events.Append(existing.Id, expectedVersion: fence.Version + 2, observed, claimed);
        // This claim uses the ceiling-exempt sentinel (NodeId == Guid.Empty), exactly as a mint's
        // own deliberate claim does, and RunSupervisor.RefreshAdoptedLeaseAsync's own doc states
        // the invariant that shape depends on: "a sentinel-claimed run never had a TaskLease
        // written for it in the first place". Unlike a mint's claim, this one takes over a task
        // that may already be Claimed with a live TaskLease still on file from its original
        // dispatch (a park refreshes that lease rather than deleting it) — left in place, that
        // stale lease would name the wrong node and generation the moment adoption or the expiry
        // sweep reads it (independent pre-PR review, cycle 3, adversarial lens). Deleting it here,
        // in the same transaction as the claim, keeps the invariant true regardless of whether a
        // lease existed to delete.
        session.Delete<TaskLease>(existing.Id);
        long claimedVersion = fence.Version + 2;
        await session.SaveChangesAsync(cancellationToken);

        MentionFollowUpLaunch launch;
        try
        {
            launch = await launcher.LaunchPrReviewMentionFollowUpAsync(
                existing.Id, runId, claimed.NodeId, node.OwnerId, claimed.LeaseGeneration, node.NodeId, comment,
                priorReviewRunId, knownOwnLogin: login, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The identical fenced compensation FailDeliberateLaunchAsync runs for a mint's own
            // deliberate claim (independent pre-PR review, cycle 1, adversarial lens): uncaught,
            // a daemon shutdown mid-launch would leave this task permanently Claimed under a run
            // with no stream and nothing that ever recovers it.
            await FailDeliberateLaunchAsync(
                existing.Id, runId, claimedVersion,
                "the daemon stopped while launching this mention follow-up", CancellationToken.None);
            throw;
        }

        // Recorded as no follow-up, never Attached: the lifetime cap counts Attached rows, and a
        // comment the launch refused spent none of it (the claim was already given back).
        return launch.Skipped
            ? (
                ReviewMentionOutcome.AttachedNoFollowUp, existing.Id,
                $"recorded; the follow-up was refused before it launched: {RelayedText.OneLine(launch.SkipReason ?? string.Empty)}")
            : (
                ReviewMentionOutcome.Attached, existing.Id,
                "attached, and a bounded follow-up lap was dispatched to answer it");
    }

    /// <summary>
    /// Whether this pr-review task's own report is parked and not yet resolved — a fact that lives
    /// entirely on the run stream (<c>PrReviewEngine.ComposeReportAndParkAsync</c> leaves the task
    /// itself Claimed and parks its current run in <c>RunState.ReviewParked</c>), so
    /// <see cref="TaskAggregate"/> alone can never answer it. Read here, once, and handed to the
    /// domain as an observed fact (<see cref="TaskDecider.AwaitsPrReviewMentionFollowUp"/>).
    /// </summary>
    private async Task<bool> IsReportParkedAwaitingWalkAsync(
        IDocumentSession session, TaskAggregate task, CancellationToken cancellationToken)
    {
        if (task.Type != TaskType.PrReview || task.State != TaskState.Claimed || task.CurrentRunId is not { } runId)
        {
            return false;
        }

        RunDetails? run = await session.LoadAsync<RunDetails>(runId, cancellationToken);
        return run?.State == RunState.ReviewParked;
    }

    private static readonly string[] MentionReviewCriteria =
    [
        "The findings report is walked with the owner (walk-pr-review-findings) and every finding is directed.",
        "The report's own \"You were asked\" section answers the tagged comment that minted this task.",
    ];

    /// <summary>
    /// One fresh pr-review task for a mention on a pull request no live task covers (idea 2f079bcd,
    /// decision 2) — the mirror of <see cref="CreateOneAsync"/>, minus the re-request-genuineness
    /// dance that method needs and this one does not: a comment id is unique forever, so there is
    /// no "same standing request" a later sweep could ever confuse a fresh comment with. A Done or
    /// Abandoned task's own prior coverage is exactly as silent here as it is on the request side —
    /// nothing about a closed-out earlier review blocks a fresh mint.
    /// <para>
    /// <paramref name="answerOnly"/> is <see cref="MentionRouting"/>'s verdict that this install's own
    /// login wrote the pull request (decision dce39370): everything above and below this mint, the
    /// cutoff, the setting, the membership gate, the fleet hold, the hourly cap and the launch hold,
    /// is unchanged, and only what the task is differs. Its objective, criterion and provenance say it
    /// answers the comment, and its mention event marks it so every dispatch of it is the answer lap
    /// (<c>RunLauncher.LaunchAsync</c>), never the two-lens review.
    /// </para>
    /// </summary>
    private async Task<(ReviewMentionOutcome Outcome, Guid? TaskId, string? Detail)?> CreateFromMentionAsync(
        IDocumentSession session, ProjectDetails project, AutoPrReviewSetting setting, string repository,
        ReviewRequestedPullRequest candidate, string login, PullRequestMentionComment comment,
        PullRequestAuthor? prAuthor, bool pastCutoff, bool parked, bool answerOnly, bool? isPrivate,
        ReviewMembershipGateSetting membershipSetting, CancellationToken cancellationToken)
    {
        WorkItemImporter importer = await WorkItemConnections.ImporterAsync(session, cancellationToken, processRunner: processRunner);
        ImportedWorkItem imported = await importer.ImportAsync(
            new WorkItemImportRequest(WorkItemProvider.GitHubPullRequest, $"{repository}#{candidate.Number}", project.RepositoryPath),
            cancellationToken);

        string canonical = imported.Reference.ToString();
        IReadOnlyList<TaskListItem> liveCovering = await session.Query<TaskListItem>()
            .Where(task => task.ExternalReference == canonical)
            .Where(task => task.MatchesSql("d.data ->> 'state' <> ?", TaskState.Abandoned.Value))
            .Where(task => task.MatchesSql(
                "NOT (d.data ->> 'type' = ? AND d.data ->> 'state' = ?)",
                TaskType.PrReview.Value, TaskState.Done.Value))
            .ToListAsync(cancellationToken);
        (string? thisOwnerRoot, IReadOnlyList<CoveringTaskCandidate> liveCandidates) =
            await OwnerScopedCoverage.ReadAsync(session, node.OwnerId, liveCovering, cancellationToken);
        // The canonical dedup caught a live task the guessed-reference fast path in
        // DecideMentionAsync missed (a casing mismatch), and answers to the same owner rule: attach
        // to this owner's own, never mint over or attach to a teammate's. pastCutoff is already
        // known true and setting.RunsHere already known true here: DecideMentionAsync only reaches
        // this method after those gates passed.
        switch (OwnerScopedCoverage.Decide(thisOwnerRoot, liveCandidates))
        {
            case { Kind: ReviewCoverageKind.Own, Task: { } existing }:
                return await AttachMentionAsync(
                    session, existing, project.Name, setting, pastCutoff, candidate, login, comment, prAuthor, isPrivate,
                    membershipSetting, cancellationToken);
            case { Kind: ReviewCoverageKind.Teammate or ReviewCoverageKind.Unattributable }:
                return CoveredByTeammate();
        }

        DateTimeOffset now = _clock.GetUtcNow();
        // Platform-authored, never the pull request's own title — see CreateOneAsync's identical
        // comment (security review idea 6be68ee2, finding 1). An answer-only task (decision dce39370:
        // the pull request is the owner's own) says it answers the comment and never that it reviews
        // anything.
        string objective = answerOnly
            ? MentionRouting.AnswerObjective(comment.AuthorLogin, imported.Reference.Reference)
            : $"Review pull request {imported.Reference.Reference}";

        string provenance = answerOnly
            ? MentionRouting.AnswerProvenance(comment.AuthorLogin, login, comment.CreatedAt)
            : $"GitHub mention observed: {comment.AuthorLogin} tagged {login} in a comment on "
                + $"this pull request at {comment.CreatedAt:yyyy-MM-dd HH:mm:ss}Z.";
        string? linkedContext = await LinkedWorkItemImport.TryImportContextAsync(
            session, project, imported, cancellationToken, processRunner: processRunner);
        string composedAdditional = linkedContext.IsNotBlank() ? $"{linkedContext}\n\n{provenance}" : provenance;
        string agentContext = ComposePrReviewContext(imported, composedAdditional);

        string[] criteria = answerOnly
            ? [MentionRouting.AnswerCriterion]
            : [.. MentionReviewCriteria];

        Guid taskId = DomainId.New();
        TaskAdded added = TaskDecider.Add(
            taskId, project.Id, objective, criteria, TaskType.PrReview, agentContext, constraints: null,
            imported.Reference, now, node.OwnerId, model: null, blockedBy: null, sourceIdeaId: null, epicId: null);

        PullRequestReviewMentionObserved observed = new(
            taskId, imported.Url?.ToString() ?? candidate.Url, comment.CommentId, comment.AuthorLogin,
            comment.Body, comment.Url, comment.CreatedAt, now, comment.DatabaseId, MintedTask: true,
            MentionedLogin: login, AnswerOnly: answerOnly);

        TaskAggregate task = new();
        task.Apply(added);
        task.Apply(observed);

        List<object> events = [added, observed];

        TaskPublished published = TaskDecider.Publish(
            task, TaskDependencyGraph.Empty, now, node.OwnerId, project.BacklogPolicy);
        task.Apply(published);
        events.Add(published);

        // The membership gate's own park (security review idea 6be68ee2, finding 1) — the
        // identical shape CreateOneAsync's own review-requested path follows: Add and Publish
        // land, Assign never runs, and h9k task queue is the human go. The author named here is
        // the pull request's own (independent pre-PR review, cycle 3, conformance lens — the gate
        // above now matches on both the comment's own author and the pull request's, so this card
        // carries the same "GitHub's own reading of the pull request's author" its own doc always
        // promised, identically to CreateOneAsync's review-requested park); a park this gate reached
        // through the comment's own author failing, rather than the pull request's, still shows a
        // pull request author who reads as a declared member here — the comment author's own login
        // is already on the task's PullRequestReviewMentionObserved event and this outcome's own log
        // line, so it is not lost, only not repeated on this card.
        string? ownerRootFingerprint = await OwnerRootFingerprintResolver.ResolveAsync(
            session, node.OwnerId, cancellationToken);
        if (parked)
        {
            // The assignee is recorded though nothing is queued, exactly as CreateOneAsync's own park does.
            TaskAssigneeSet assignee = new(taskId, node.OwnerId, ownerRootFingerprint, now, node.OwnerId);
            task.Apply(assignee);
            events.Add(assignee);

            PullRequestGateParkFacts parkFacts = await ReadGateParkFactsAsync(
                repository, candidate.Number, project.RepositoryPath, cancellationToken);
            EnrolledFleetSnapshot? fleet = enrolledNodes?.TryGet(project.Id);
            PullRequestReviewGateParked gateParked = new(
                taskId, prAuthor?.Login, prAuthor?.AccountId, prAuthor?.Association,
                parkFacts.HeadOwner, parkFacts.IsCrossRepository, isPrivate, parkFacts.ChangedFileCount,
                fleet?.MemberAccountIds is { } memberIds ? [.. memberIds] : [],
                fleet?.MembersWithoutDeclaredAccount is { } withoutDeclaration ? [.. withoutDeclaration] : [], now,
                imported.Title);
            task.Apply(gateParked);
            events.Add(gateParked);

            session.Events.StartStream<TaskAggregate>(taskId, [.. events]);
            await session.SaveChangesAsync(cancellationToken);

            logger.LogDebug(
                "Auto-created pr-review task {TaskId} for {Repository}#{Number} from a mention, parked by "
                + "the membership gate (security review idea 6be68ee2, finding 1) — published and held but not queued",
                taskId, repository, candidate.Number);

            return (
                answerOnly ? ReviewMentionOutcome.AnswerOnlyTaskCreatedParked : ReviewMentionOutcome.TaskCreatedParked,
                taskId, "published and held but not queued by the membership gate — h9k task queue to run it");
        }

        // Placed on the minting node, so no peer of this owner's fleet claims it from the shared queue.
        TaskAssigned assigned = TaskDecider.Assign(
            task, node.OwnerId, dependencies: [], now, node.OwnerId, ownerRootFingerprint,
            placedOnNodeId: Optional<Guid?>.Of(node.NodeId));
        task.Apply(assigned);
        events.Add(assigned);

        // The identical ceiling-exempt-launch bookkeeping CreateOneAsync's own tail keeps, for the
        // identical reason: one immediate launch per sweep across BOTH triggers, since the consent
        // text a human agreed to at --auto-pr-review now still promises "an extra concurrent agent
        // session", singular, whichever trigger asked for it.
        bool launchHoldActive = setting.Speed == AutoPrReviewSpeed.Now && await LaunchHoldActiveAsync(project.Id, cancellationToken);
        bool launchImmediately = setting.Speed == AutoPrReviewSpeed.Now && !launchHoldActive
            && ++_immediateLaunchesThisSweep <= MaxImmediateLaunchesPerSweep;

        Guid? deliberateRunId = null;
        int? deliberateLeaseGeneration = null;
        string? deferral = null;
        if (setting.Speed == AutoPrReviewSpeed.First
            || (setting.Speed == AutoPrReviewSpeed.Now && !launchImmediately))
        {
            if (setting.Speed == AutoPrReviewSpeed.Now)
            {
                deferral = launchHoldActive
                    ? "deferred to the ordinary queue-first slot — a node-wide launch hold stands, so this "
                        + "sweep never claims or launches directly into it"
                    : "deferred to the ordinary queue-first slot — this sweep already used its one "
                        + "immediate ceiling-exempt launch";
            }

            TaskRevised revised = TaskDecider.Revise(
                task, Optional<string>.None, Optional<IReadOnlyList<string>>.None, Optional<string>.None,
                Optional<IReadOnlyList<Guid>>.None, Optional<TaskType>.None, Optional<AgentModel>.None,
                now, node.OwnerId, Optional<Guid?>.None, Optional<bool>.Of(true));
            task.Apply(revised);
            events.Add(revised);
        }
        else if (launchImmediately)
        {
            deliberateRunId = DomainId.New();
            TaskClaimed claimed = TaskDecider.ClaimDeliberately(
                task, node.OwnerId, deliberateRunId.Value, now, dependencyOverrideAcknowledged: false,
                ownerRootFingerprint: ownerRootFingerprint);
            task.Apply(claimed);
            events.Add(claimed);
            deliberateLeaseGeneration = claimed.LeaseGeneration;
        }

        long claimedVersion = events.Count;
        session.Events.StartStream<TaskAggregate>(taskId, [.. events]);
        await session.SaveChangesAsync(cancellationToken);

        logger.LogDebug(
            "Auto-created pr-review task {TaskId} for {Repository}#{Number} from a mention by {Author}, at "
            + "{Speed} speed", taskId, repository, candidate.Number, comment.AuthorLogin, setting.Speed.Value);

        if (deliberateRunId is { } runId && deliberateLeaseGeneration is { } generation)
        {
            try
            {
                await launcher.LaunchAsync(
                    taskId, runId, Guid.Empty, node.OwnerId, generation,
                    dispatchingNodeId: node.NodeId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await FailDeliberateLaunchAsync(
                    taskId, runId, claimedVersion,
                    "the daemon stopped while launching this auto-created review", CancellationToken.None);
                throw;
            }
        }

        return (
            answerOnly ? ReviewMentionOutcome.AnswerOnlyTaskCreated : ReviewMentionOutcome.TaskCreated, taskId,
            deferral ?? (launchImmediately ? "started immediately, ceiling-exempt" : null));
    }
}
