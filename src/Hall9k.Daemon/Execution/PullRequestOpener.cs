using Hall9k.Domain.Infrastructure.Processes;
using Hall9k.Domain.Infrastructure.Storage;
using Hall9k.Domain.Shared.ValueObjects;
using System.Diagnostics;
using System.Text.Json;
using Hall9k.Connectors.Processes;
using Hall9k.Connectors.Prompts;
using Hall9k.Connectors.Text;
using Hall9k.Connectors.WorkItems;
using Hall9k.Connectors.Worktrees;
using Hall9k.Daemon.Closeout;
using Hall9k.Domain.Features.Project;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Events;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Documents;
using Hall9k.Domain.Features.Tasks.Events;
using Hall9k.Domain.Features.Tasks.Handlers;
using Hall9k.Domain.Features.Tasks.Projections;
using JasperFx.Events;
using Marten;
using Marten.Events;

namespace Hall9k.Daemon.Execution;

/// <summary>
/// Opens the closeout phase (Decisions Log #18): push the task branch, open the PR as
/// the owner (PLAN.md §6.6 — no bot attribution anywhere), complete the task, release
/// the lease. The run stays AwaitingReview for the closeout monitor, which appends
/// RunCompleted when it observes the merge. The worktree is deliberately retained — it
/// IS the follow-up workspace for review resolution and CI fixes (log #21; origin
/// incident: worktrees deleted at PR-open had to be recreated by hand for PRs 4 and 5).
/// Removal happens at closeout completion, in the CloseoutEngine. Non-GitHub origins
/// still get the branch pushed and the task completed, just without a PR.
/// </summary>
public sealed class PullRequestOpener(
    IDocumentStore store,
    ILogger<PullRequestOpener> logger,
    IPullRequestInspector? inspector = null,
    ProcessRunner? processRunner = null,
    LinearRequester? linearRequester = null)
{
    private readonly ProcessRunner processRunner = processRunner ?? ExternalProcess.Runner;

    public async Task OpenAsync(Guid runId, Guid taskId, CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        RunDetails? run = await query.LoadAsync<RunDetails>(runId, cancellationToken);
        TaskDetails? task = run is null ? null : await query.LoadAsync<TaskDetails>(taskId, cancellationToken);
        var project = task is null
            ? null
            : await query.LoadAsync<Domain.Features.Project.Projections.ProjectDetails>(task.ProjectId, cancellationToken);

        if (run is null || task is null || project is null)
        {
            logger.LogError("Cannot open PR for run {RunId}: run, task, or project missing", runId);
            return;
        }

        // Checked before PushBranchAsync/CreatePullRequestAsync below, not only at the
        // AllowsAsync identity check further down (Copilot review, PR #334): that check runs
        // AFTER the branch is pushed and the pull request opened, and it never opts into
        // refuseAbandonedTask, so identity alone (CurrentRunId still names this run — abandon
        // never clears it) would still let an abandoned run push real history and open or
        // update a live pull request, only declining TaskCompleted afterward. This is the one
        // call site that publishes to GitHub, so the check has to come before those side
        // effects, not after them.
        if (task.State == TaskState.Abandoned)
        {
            logger.LogInformation(
                "Run {RunId}: task {TaskId} is Abandoned - skipping pull-request opening", runId, taskId);
            await using IDocumentSession abandonedSession = store.LightweightSession();
            if (await abandonedSession.Events.FetchStreamStateAsync(runId, cancellationToken) is not null)
            {
                abandonedSession.Events.Append(
                    runId, new RunSuperseded(runId, task.LeaseGeneration, DateTimeOffset.UtcNow));
                await abandonedSession.SaveChangesAsync(cancellationToken);
            }

            return;
        }

        try
        {
            // Follow-up-ness is recorded on the run at dispatch (RunDispatched.IsFollowUp) —
            // an observed fact, never re-inferred from the task's PR URL, which a stranded
            // first run adopted after another run completed the task would get wrong.
            bool followUp = run.IsFollowUp;

            // Always --force-with-lease, never a plain push and never plain --force. A
            // follow-up may have rewritten the branch's history (narrative commit style:
            // fixups folded into their owning commits, Decisions Log #26), and a fresh build
            // session's own end-of-work checkpoint recompose (Decisions Log #104) rewrites it
            // too — a mixed reset to the branch's fork point followed by commit-plan composing
            // new history means a retried task resuming a branch this same opener already
            // pushed once (push succeeded, `gh pr create` then failed) diverges from that
            // earlier push. A plain push rejects that as non-fast-forward and strands the
            // completed, gated work. The bare flag alone is not the fix: it would still trust
            // whatever this node's remote-tracking ref currently reads, and BestEffortFetchAsync
            // refreshes that ref on every worktree create/checkout regardless of whether the sync
            // that follows actually integrates it (GitWorktreeManager.SyncToOriginBestEffortAsync's
            // uncommitted-work veto, in particular), so a bare lease can pass — and silently
            // overwrite — a tip this run never actually accounted for (conformance review,
            // cycle 1). This matters for a first-time push too, not only a follow-up's: `h9k
            // task deliver` now publishes an interactive claim's branch itself before this run
            // reaches here, so `IsFollowUp` is no longer a reliable proxy for "does a remote
            // copy already exist" (conformance review, cycle 1). PushBranchAsync below guards
            // that with an explicit ancestor-or-reflog check before ever pushing, and only then
            // pins the lease's expected value to the tip the guard just verified — closing the
            // narrower race between that read (a direct ls-remote against origin, not a local
            // ref) and the push itself, where another node could still push to origin in
            // between. Never plain --force. A refused or failed push fails the run honestly
            // below, and h9k task retry is the requeue lever — the task lands Failed, where
            // retry (not pr resolve, which only applies to a Done task's open PR) applies. Origin
            // incident (2026-08-17): the first two automatic follow-up runs rebased per the
            // authored-history rule and a then-plain push rejected both, stranding completed,
            // gated work in the worktrees.
            //
            // recordedPushedTips carries the third door the guard's own doc comment describes: the
            // tip a PRIOR run of this same task pushed, read from the task's own durable record
            // rather than this run's — a run's stream ends with that run, so only the task survives
            // long enough to answer for a follow-up dispatched after this one (origin incident,
            // 2026-09-15).
            HashSet<string> recordedPushedTips = task.LastPushedBranch == run.Branch
                && task.LastPushedBranchTip is { } recordedTip
                ? [recordedTip]
                : [];

            // Origin's tip for the branch as the push step found it, read by the push's own lease
            // guard immediately before pushing (task: a review-feedback lap's fix reply posts only
            // after the platform's push has moved the pull request's head). It is the head the
            // push actually started from, so a commit that reached the pull request some other
            // way earlier (a suggestion applied in GitHub's web UI while this lap waited to
            // dispatch) is not mistaken for work this push carried. Unknown stays null, and null
            // never posts.
            string? originBeforePush = await PushBranchAsync(
                run.WorktreePath, run.Branch, recordedPushedTips, cancellationToken);
            string? pushedTip = await RecordBranchPushedAsync(taskId, run.Branch, run.WorktreePath, cancellationToken);
            PushedHeads pushedHeads = await ResolvePushedHeadsAsync(run, originBeforePush, pushedTip, cancellationToken);

            // The base this run recorded at dispatch, not the project's own: a stacked child's
            // pull request targets its parent's branch, which is what forms the stack on GitHub
            // (task: a stacked pull-request edge exists as an explicit opt-in dependency).
            // ResolveOpenBaseAsync reads that recorded base and, for a stacked child only, checks
            // the branch is still on origin at all before aiming a pull request at it. Every
            // unstacked pull request opens exactly as it always has, without a single extra call.
            // Resolved once, here, and kept — rather than folded straight into the ternary below —
            // so the fallback case (the recorded parent branch was already gone) can be told apart
            // from the ordinary one afterward, for the event appended below.
            string? openBase = task.PullRequestUrl is null && await IsGitHubOriginAsync(run.WorktreePath, cancellationToken)
                ? await ResolveOpenBaseAsync(run, project, cancellationToken)
                : null;

            // Looked up before ever calling gh pr create (idea 202383dc, piece C's residual,
            // criterion 2): a retry resuming a branch this task's own delivery already pushed —
            // its own earlier run on this node whose PullRequestOpened event never committed, or a
            // foreign node's run this claim resumed through RetryBranch (criterion 1) — can find
            // gh pr create refusing a second pull request for a head that already has one open.
            // Adopting it here, ahead of the create, is what makes that refusal disappear: the
            // adoption is recorded exactly as an opened one below (followUp reads false for this
            // shape, since neither task.FollowUpBranch nor task.PullRequestUrl named anything when
            // this run dispatched), on every delivery rather than only a cross-node one.
            (string Url, int Number, string BaseRefName)? adopted = task.PullRequestUrl is null && openBase is not null
                ? await TryFindOpenPullRequestByHeadAsync(project.RepositoryPath, run.Branch, cancellationToken)
                : null;

            (string? pullRequestUrl, int pullRequestNumber) = task.PullRequestUrl is { } existingUrl
                ? (existingUrl, PullRequestUrls.ParseNumber(existingUrl))
                : adopted is { } found
                    ? (found.Url, found.Number)
                    : openBase is not null
                        ? await CreatePullRequestAsync(run, task, openBase, project, cancellationToken)
                        : (null, 0);

            // The run's own already-recorded fact stands when this open resolves no fresh base of
            // its own — an existing pull request URL (openBase is left null above on purpose) or a
            // non-GitHub origin — rather than null, which would silently drop whatever a stacked
            // fallback recorded on an earlier run of this same task the moment IsFollowUp reads
            // false for a run that still names an existing pull request (Copilot review, PR #388: a
            // retry resuming this branch through task.RetryBranch rather than task.FollowUpBranch
            // reaches here exactly that way). Apply(PullRequestOpened) below overwrites this field
            // unconditionally, so what is passed here is what survives.
            //
            // An adopted pull request's own recorded base (criterion 3) takes priority over
            // openBase's own resolution: openBase answers "where would THIS run have opened it",
            // which is beside the point once an already-open pull request is being adopted instead
            // — what a later reader needs is where that pull request actually lives on GitHub, not
            // a base this run never asked gh to open against.
            string? openedAgainstBaseBranch = adopted is { } adoptedPullRequest && adoptedPullRequest.BaseRefName.IsNotBlank()
                ? OpenedAgainstBaseBranchFor(adoptedPullRequest.BaseRefName, run.BaseBranchOr(project.BaseBranch))
                : openBase is null
                    ? run.OpenedAgainstBaseBranch
                    : OpenedAgainstBaseBranchFor(openBase, run.BaseBranchOr(project.BaseBranch));

            DateTimeOffset now = DateTimeOffset.UtcNow;
            await using IDocumentSession session = store.LightweightSession();
            if (pullRequestUrl is not null)
            {
                session.Events.Append(runId, followUp
                    ? new PullRequestUpdated(runId, pullRequestUrl, pullRequestNumber, now)
                    : new PullRequestOpened(runId, pullRequestUrl, pullRequestNumber, now, openedAgainstBaseBranch));
            }

            // LoadFencedAsync's read must happen before the AllowsAsync identity check below —
            // not after — so a reclaim landing between the two is caught by AllowsAsync's
            // fresh read rather than baked into `current.Task` as an already-stale ownership
            // fact that AllowsAsync never gets asked about (adversarial review, cycle 2).
            (TaskAggregate Task, long Version)? fenced = await GenerationFence.LoadFencedAsync(session, taskId, cancellationToken);
            if (!await GenerationFence.AllowsAsync(
                session, logger, taskId, runId, run.LeaseGeneration, nameof(TaskCompleted), cancellationToken))
            {
                // A stale completion: on a GitHub origin the PullRequestOpened/Updated event
                // above is enough for the closeout monitor's own PR-state read to notice this
                // run is done and stop watching it, but a non-GitHub origin appended nothing
                // — without retiring the run here it stays in its pre-PR live RunState, and
                // the supervisor dropping its monitor just means adoption or resume finds it
                // "recoverable" and repeats this same stale path (Copilot review, PR #30).
                // The live generation's lease is untouched: it is not this stale run's to take.
                if (await session.Events.FetchStreamStateAsync(runId, cancellationToken) is not null)
                {
                    TaskDetails? currentTask = await session.LoadAsync<TaskDetails>(taskId, cancellationToken);
                    session.Events.Append(
                        runId, new RunSuperseded(runId, currentTask?.LeaseGeneration ?? run.LeaseGeneration, now));
                }

                await session.SaveChangesAsync(cancellationToken);
                return;
            }

            // The held fix replies post here: after the fence has admitted this run, so a stale or
            // abandoned run posts nothing, and before TaskCompleted is saved, because closeout
            // starts reading the pull request once the task completes, and a thread still open at
            // that read buys a lap over a reply about to post.
            if (pullRequestUrl is not null && run.HeldReplies.Count > 0)
            {
                await new HeldReplyPoster(
                    logger, new GitHubReviewReplies(processRunner),
                    (@event, token) => RecordOnRunAsync(runId, @event, token), TimeProvider.System)
                    .PostAsync(
                        run, pushedHeads, project.RepositoryPath, pullRequestUrl,
                        cancellationToken);
            }

            if (fenced is { } current && current.Task.State == TaskState.Claimed)
            {
                session.Events.Append(
                    taskId, expectedVersion: current.Version + 1, TaskDecider.Complete(current.Task, runId, pullRequestUrl, now));
            }

            session.Delete<TaskLease>(taskId);
            try
            {
                await session.SaveChangesAsync(cancellationToken);
            }
            catch (EventStreamUnexpectedMaxEventIdException)
            {
                logger.LogInformation(
                    "Task {TaskId}: lost the generation race completing the task for run {RunId} — a newer claim committed first",
                    taskId, runId);
                return;
            }

            // DaemonLogEvents.PullRequestOpened is the structural hook (Decisions Log #89, origin:
            // PR #50 sat Delivered for 23 minutes with no signal): an operator's monitor can wake
            // on this EventId plus the RunId/TaskId/Url fields without matching the prose below,
            // which is free to reword. The no-PR arm carries no Url, so it logs under its own
            // BranchPushedWithNoPullRequest id rather than the one a monitor keys on to mean "a
            // pull request opened" (DaemonLogEvents.BranchPushedWithNoPullRequest's own doc).
            if (pullRequestUrl is not null)
            {
                logger.LogInformation(
                    DaemonLogEvents.PullRequestOpened,
                    followUp
                        ? "Run {RunId} task {TaskId}: follow-up pushed to existing PR {Url} — task complete, awaiting review"
                        : "Run {RunId} task {TaskId}: PR opened at {Url} — task complete, awaiting review",
                    runId, taskId, pullRequestUrl);
            }
            else
            {
                logger.LogInformation(
                    DaemonLogEvents.BranchPushedWithNoPullRequest,
                    "Run {RunId} task {TaskId}: branch pushed (origin is not GitHub; no PR) — task complete",
                    runId, taskId);
            }

            // The lap has pushed, so the reviewer who blocked this pull request is asked to look
            // at the new head (task: a changes-requested pull-request review from a human becomes
            // a fix lap). Here rather than in the next closeout sweep, because "when the lap
            // pushes" is the moment: a sweep-based re-request would sit behind the poll interval,
            // and this reviewer's CHANGES_REQUESTED verdict is what blocks the merge until they
            // change it. Last in this method, after the task is completed and the lease released,
            // so a provider refusal costs the request and not the delivery.
            //
            // `task` is deliberately the snapshot read at the top of this method, before the
            // TaskCompleted appended above: Apply(TaskCompleted) clears both FollowUpKind and
            // ChangesRequestedReviews, so re-loading the task here would read Unknown and an empty
            // list and silently stop re-requesting anyone. That is load-bearing, not incidental.
            if (pullRequestUrl is not null && task.FollowUpKind == FollowUpKind.ReviewRequestedChanges)
            {
                await RerequestChangesRequestedReviewersAsync(
                    runId, taskId, task, project.RepositoryPath, pullRequestUrl, pullRequestNumber, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "PR opening failed for run {RunId}", runId);
            await RecordFailureAsync(runId, taskId, exception.Message, cancellationToken);
        }
    }

    /// <summary>
    /// Asks each reviewer whose changes-requested review this lap answered to review the new head
    /// (task: a changes-requested pull-request review from a human becomes a fix lap), one request
    /// per reviewer, recording only the ones the provider accepted.
    /// <para>
    /// Best-effort by construction, and per reviewer rather than all-or-nothing: one refused login
    /// must not silence the request to a second reviewer who also blocked the pull request. A
    /// refusal is logged and left there — the reviewer's verdict still stands on GitHub, so the
    /// pull request does not merge past them either way, and the next lap re-reads the same review
    /// and asks again. Recording a request the provider rejected would be worse than not asking:
    /// closeout's human-engagement check reads
    /// <c>RunDetails.RequestedReviewerLogins</c> as "this pending request is ours", so a
    /// fabricated entry would make the reviewer's own later re-request read as the platform's and
    /// lose a lap the human genuinely granted.
    /// </para>
    /// <para>
    /// Nothing here can throw. It runs inside <see cref="OpenAsync"/>'s own try, whose catch fails
    /// the run — and by this point the branch is pushed, the pull request updated, the task
    /// completed and the lease released, so failing the run on a bookkeeping append would report a
    /// delivery that demonstrably happened as a failure and send the operator to
    /// <c>h9k task retry</c> for work already delivered. The per-reviewer catch covers the
    /// provider call; this method's own catch covers the append.
    /// </para>
    /// </summary>
    private async Task RerequestChangesRequestedReviewersAsync(
        Guid runId, Guid taskId, TaskDetails task, string repositoryPath, string pullRequestUrl,
        int pullRequestNumber, CancellationToken cancellationToken)
    {
        if (inspector is null || task.ChangesRequestedReviews.Count == 0)
        {
            return;
        }

        await using IDocumentSession session = store.LightweightSession();
        List<string> asked = [];
        foreach (ChangesRequestedReview review in task.ChangesRequestedReviews)
        {
            try
            {
                // Human by construction — ReadChangesRequestedReviews admits no other actor kind
                // — so the login is sent exactly as the provider reported it, never [bot]-suffixed
                // (RerequestReviewAsync's own rule).
                await inspector.RerequestReviewAsync(
                    repositoryPath, pullRequestUrl, pullRequestNumber,
                    new PullRequestReviewer(review.Reviewer, ReviewerKind.Human), cancellationToken);
                session.Events.Append(runId, new ChangesRequestedReviewerRerequested(
                    runId, review.Reviewer, review.ReviewUrl, DateTimeOffset.UtcNow));
                asked.Add(review.Reviewer);
                logger.LogInformation(
                    "Run {RunId} task {TaskId}: re-requested @{Reviewer}'s review on the new head after "
                    + "answering their changes-requested review {ReviewUrl}",
                    runId, taskId, review.Reviewer, review.ReviewUrl);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception,
                    "Run {RunId} task {TaskId}: could not re-request @{Reviewer}'s review after the fix lap "
                    + "pushed — their changes-requested verdict still stands on GitHub, so nothing merges past "
                    + "them; the next sweep reads the same review and asks again",
                    runId, taskId, review.Reviewer);
            }
        }

        if (asked.Count == 0)
        {
            return;
        }

        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The requests themselves landed on GitHub; only the record of them did not. Logged
            // rather than thrown, per this method's own contract: the alternative is failing a run
            // whose delivery already completed. The cost is that closeout's human-engagement check
            // may later read these pending requests as a human's and grant one extra lap past the
            // progress cap — a bounded over-grant under the lifetime ceiling, which is the safe
            // direction when the alternative is losing a delivery.
            logger.LogWarning(exception,
                "Run {RunId} task {TaskId}: re-requested {Reviewers} but could not record it on the run — "
                + "the requests are on GitHub, unrecorded here",
                runId, taskId, string.Join(", ", asked));
        }
    }

    /// <summary>
    /// Where this task's work item lives, asked of the registered connections rather than of a
    /// default importer: placing a Jira reference needs the site that connection recorded, so a
    /// card would otherwise fall back to its bare key in every pull request body. Null when no
    /// registered source recognises the reference, which the body then reports honestly.
    /// <para>
    /// A failure here costs the link and not the pull request. The reference is on the task
    /// either way, and refusing to open a PR because a connection could not be read would let a
    /// Jira misconfiguration block work that has nothing to do with Jira.
    /// </para>
    /// </summary>
    private async Task<Uri?> SourceUrlAsync(TaskDetails task, CancellationToken cancellationToken)
    {
        if (task.ExternalReference.IsBlank())
        {
            return null;
        }

        try
        {
            await using IQuerySession query = store.QuerySession();
            WorkItemImporter importer = await WorkItemConnections.ImporterAsync(query, cancellationToken);
            return importer.WebUrl(task.ExternalReference);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception,
                "Could not resolve a link for {Reference}; the pull request will name it by reference",
                task.ExternalReference);
            return null;
        }
    }

    /// <summary>
    /// What the Linear guard needs for this task's pull request text, or null when the pull request
    /// is not a Linear one and so is composed exactly as it always was, with no Linear call. A pull
    /// request is a Linear one when its project has a Linear team bound
    /// (<see cref="ProjectTracker.IsLinear"/>, the one predicate for that) or the task's own reference
    /// is a Linear issue, which a project since moved off Linear can still carry.
    /// <para>
    /// Only the delegate to read the team keys is made here, not the read: the composer runs it when
    /// the text holds a key-shaped token other than the task's own, so a pull request that names
    /// only its own issue makes no call. Like <see cref="SourceUrlAsync"/>, a failure costs the
    /// guard's precision and never the pull request.
    /// </para>
    /// </summary>
    internal static LinearTextScopeSource? LinearTextFor(
        TaskDetails task, Domain.Features.Project.Projections.ProjectDetails project,
        Func<CancellationToken, Task<IReadOnlySet<string>?>> readTeamKeysAsync)
    {
        ExternalReference reference = ExternalReference.Parse(task.ExternalReference);
        bool linearReference = reference.Provider == WorkItemProvider.Linear;
        if (!linearReference && !ProjectTracker.IsLinear(project.LinearTeam))
        {
            return null;
        }

        string? own = linearReference && LinearIssueIdentifier.TryParseBare(reference.Reference, out LinearIssueIdentifier identifier)
            ? identifier.Value
            : null;
        return new LinearTextScopeSource(own, readTeamKeysAsync);
    }

    internal async Task<IReadOnlySet<string>?> ReadLinearTeamKeysAsync(CancellationToken cancellationToken)
    {
        await using IQuerySession query = store.QuerySession();
        IReadOnlySet<string>? keys = await LinearTeamKeys.TryReadAsync(query, linearRequester, cancellationToken: cancellationToken);
        if (keys is null)
        {
            logger.LogWarning(
                "Could not read Linear's team keys; the pull request text is guarded by shape and a title "
                + "naming another Linear issue is left as written");
        }

        return keys;
    }

    /// <summary>
    /// The branch this run's pull request actually opens against: the base it recorded at dispatch,
    /// unless that base is a parent branch origin no longer has.
    /// <para>
    /// This is the stacked edge's mainline race, not an edge case (adversarial review, cycle 6): the
    /// whole point of the edge is that the child dispatches at the parent's <em>Delivered</em>, so
    /// the parent's merge — a human's, or the daemon's own pre-approved auto-merge — routinely lands
    /// during the child's hours-long build and review pipeline, and the parent's closeout deletes
    /// its branch everywhere unconditionally. <c>gh pr create --base &lt;a deleted branch&gt;</c> is a
    /// raw 422 that fails the run and the task with an error naming none of this; the retry then
    /// resumes the branch and inherits the same frozen base (<c>StackedBaseResolver.ResumedBaseAsync</c>,
    /// correctly — a resumed branch's base is a fact about the branch), so it fails identically,
    /// forever. Every retarget and replay mechanism the feature has is reachable only from
    /// closeout's inspection of an ALREADY-OPEN pull request, so nothing recovered it.
    /// </para>
    /// <para>
    /// Opening against the project's own base is what recovers it, and it is exactly where the
    /// retarget would have put this pull request anyway. What deliberately does NOT happen here is
    /// touching the run's own <see cref="RunDetails.BaseBranch"/>: the branch still physically
    /// carries the parent's commits, so the replay that drops them is still owed, and that record
    /// is what <c>StackedParentWatch.IsStackedChild</c> and the merge-bar guard read to know that.
    /// Left alone, the next closeout sweep observes the merged parent, records the retarget over a
    /// pull request already on the right base (<c>gh pr edit --base</c> is idempotent), and
    /// dispatches the replay — the ordinary path, arriving at the ordinary place. What DOES get
    /// recorded is the base actually used, on the second, narrower
    /// <see cref="RunDetails.OpenedAgainstBaseBranch"/> — this run's own <c>BaseBranch</c> is a
    /// declaration of what this branch was built on, and a mid-stack task can be the parent this
    /// exact fallback fires for one level up: a grandchild's own checkpoint reads this run as ITS
    /// parent's run, and needs to tell "genuinely merged elsewhere" from "GitHub already retargeted
    /// this same way" without assuming a live GitHub read is always affordable or even possible
    /// (task eec9096d, 2026-09-15 — StackedParentWatch's own doc has the full account).
    /// </para>
    /// <para>
    /// A branch origin could not be READ about is not a branch that is gone (AGENTS.md's never-guess
    /// rule): the recorded base stands, <c>gh</c> fails the run honestly, and <c>h9k task retry</c>
    /// asks again — which is the same lever a failed push already names.
    /// </para>
    /// </summary>
    private async Task<string> ResolveOpenBaseAsync(
        RunDetails run, Domain.Features.Project.Projections.ProjectDetails project, CancellationToken cancellationToken)
    {
        string recorded = run.BaseBranchOr(project.BaseBranch);
        if (!run.AwaitsStackedRetarget(project.BaseBranch))
        {
            return recorded;
        }

        // Through the deadline-bounded runner, not the raw process helper further down: this call
        // reaches origin — through whatever credential helper the node has configured, possibly over
        // a slow uplink — and that helper carries no deadline at all, so a wedged remote would hang
        // the opener with nothing to time it out. ExternalProcess's DEFAULT deadline rather than
        // PushBranchAsync's own longer one, because a single-ref ls-remote is exactly "the short
        // metadata read" that default is sized for (ExternalProcess.Deadline's own doc), unlike a
        // push that transfers real data.
        ProcessResult probe;
        try
        {
            probe = await ExternalProcess.Runner(
                "git",
                ["ls-remote", "--exit-code", "origin", $"refs/heads/{recorded}"],
                run.WorktreePath,
                cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A deadline, a held-open output pipe, a refused spawn: origin was not read, which is
            // not the same fact as the parent's branch being gone. Same direction as a nonzero exit
            // below — the recorded base stands.
            logger.LogWarning(
                exception,
                "Run {RunId}: could not read whether the stacked parent branch {ParentBranch} is still on origin "
                + "— opening against it as recorded rather than assuming it is gone",
                run.Id, recorded);
            return recorded;
        }

        string open = OpenBaseFor(recorded, project.BaseBranch, probe.ExitCode);
        if (open == recorded)
        {
            if (probe.ExitCode != 0)
            {
                logger.LogWarning(
                    "Run {RunId}: could not read whether the stacked parent branch {ParentBranch} is still on "
                    + "origin ({Error}) — opening against it as recorded rather than assuming it is gone; if it "
                    + "has been deleted, gh fails this run and h9k task retry asks again",
                    run.Id, recorded, probe.StandardError.IsBlank() ? "no output" : probe.StandardError);
            }

            return recorded;
        }

        LogStackedParentBranchGone(logger, run.Id, recorded, project.BaseBranch);
        return open;
    }

    /// <summary>
    /// The warning that accompanies the fallback, in a named method purely so a test can render it
    /// through a real logger without a GitHub origin to reach.
    /// <para>
    /// It reports the branch's absence and stops there. A merged-and-deleted parent is the shape
    /// this fallback was written for, but <c>ls-remote</c>'s "no matching ref" is returned just as
    /// readily by a parent branch that was never pushed at all — the child claimed ahead of its
    /// parent with <c>--acknowledge-unmet-dependencies</c> and finished first, which is an
    /// explicitly supported override — and a log line asserting a merge nothing observed is exactly
    /// the guessed provenance AGENTS.md's never-guess rule forbids (independent pre-PR review,
    /// 2026-09-07, adversarial lens). The behaviour is right for either shape: the merge bar still
    /// holds the child while its recorded base says the parent's branch, and that record keeps the
    /// watch armed.
    /// </para>
    /// <para>
    /// Its template repeats <c>{ParentBranch}</c> and <c>{BaseBranch}</c>, and Microsoft.Extensions.Logging
    /// binds placeholders POSITIONALLY per occurrence — <c>LogValuesFormatter</c> rewrites the template to
    /// <c>{0}</c>…<c>{4}</c> and never deduplicates repeated names — so a repeated placeholder needs its
    /// argument repeated too (the same shape <c>DispatchEngine</c> and <c>DispatchLoop</c>'s own repeated
    /// templates already use). Passing three arguments for five slots threw a <c>FormatException</c> out of
    /// the <c>LogWarning</c> call itself, which aborted <see cref="ResolveOpenBaseAsync"/> before it could
    /// return the fallback base: the run failed on a logging error, and every <c>h9k task retry</c> resumed
    /// the branch, probed origin, and failed identically — reinstating the permanent-failure loop the
    /// fallback exists to end (independent pre-PR review, cycle 8, both lenses).
    /// </para>
    /// <para>
    /// Names <see cref="RunDetails.OpenedAgainstBaseBranch"/> rather than leaving "the run still records
    /// the old base" unexplained, but in the future tense: this fires from inside
    /// <see cref="ResolveOpenBaseAsync"/>, before <c>gh pr create</c> has even run, let alone before
    /// <c>OpenAsync</c> appends the event that field actually comes from — so if <c>gh pr create</c>
    /// itself then fails (an expired login, a rate limit), no such event is ever appended and nothing
    /// is recorded at all. Saying it WAS recorded here would be exactly the unobserved-fact assertion
    /// AGENTS.md's never-guess rule forbids on an operator-facing line (independent pre-PR review,
    /// cycle 1, adversarial lens). Phrased as what happens if this pull request opens, not as an
    /// accomplished fact — the reason a grandchild's own checkpoint can later learn where this pull
    /// request actually opened without a live GitHub call of its own, once it does
    /// (StackedParentWatch's own doc on the mid-stack shape this fallback produces — task eec9096d,
    /// 2026-09-15).
    /// </para>
    /// </summary>
    internal static void LogStackedParentBranchGone(
        ILogger logger, Guid runId, string parentBranch, string projectBaseBranch) =>
        logger.LogWarning(
            DaemonLogEvents.StackedParentBranchGoneAtPullRequestOpen,
            "Run {RunId}: the stacked parent branch {ParentBranch} is not on origin — merged and deleted while "
            + "this branch was still building, or never pushed at all — so this pull request opens against "
            + "{BaseBranch} instead. If it opens, this run's own OpenedAgainstBaseBranch records that so a "
            + "later reader does not need GitHub to learn it. The run still declares {ParentBranch} as its "
            + "stacked-on base, because this branch still carries the parent's commits and closeout's replay "
            + "onto {BaseBranch} is still owed",
            runId, parentBranch, projectBaseBranch, parentBranch, projectBaseBranch);

    /// <summary>
    /// The decision <see cref="ResolveOpenBaseAsync"/> makes once it has asked origin, split out
    /// from the asking so the rule can be exercised without a remote: only <c>ls-remote</c>'s
    /// documented "no matching ref" code (2) moves a stacked child's pull request off the base its
    /// run recorded. 0 is the branch still being there; every other code is git failing to answer,
    /// which is not the same fact and must not move the base — the whole hazard here is guessing a
    /// branch away and opening a stacked pull request against the wrong base while the parent is
    /// still very much alive.
    /// </summary>
    internal static string OpenBaseFor(string recordedBase, string projectBaseBranch, int lsRemoteExitCode) =>
        lsRemoteExitCode == 2 ? projectBaseBranch : recordedBase;

    /// <summary>
    /// What <see cref="Events.PullRequestOpened.OpenedAgainstBaseBranch"/> carries for this open —
    /// split out from <see cref="OpenAsync"/> for the same reason <see cref="OpenBaseFor"/> is:
    /// exercised without a store or a remote. Non-null exactly when <paramref name="openBase"/>,
    /// what <see cref="ResolveOpenBaseAsync"/> actually resolved to open against, differs from
    /// <paramref name="recordedBase"/>, this run's own <see cref="RunDetails.BaseBranch"/> — the one
    /// shape being <see cref="OpenBaseFor"/>'s own fallback (exit code 2), since every other path
    /// through <see cref="ResolveOpenBaseAsync"/> returns the recorded base unchanged.
    /// </summary>
    internal static string? OpenedAgainstBaseBranchFor(string openBase, string recordedBase) =>
        openBase != recordedBase ? openBase : null;

    /// <summary>
    /// An already-open pull request whose head is <paramref name="branch"/> — the lookup
    /// <see cref="OpenAsync"/> makes ahead of every <c>gh pr create</c> so a retry on a branch this
    /// task's delivery already pushed adopts that pull request rather than being refused a second
    /// one for the same head (idea 202383dc, piece C's residual, criterion 2). Null when none is
    /// open, when more than one is (GitHub allows several open pull requests from the same head
    /// with different bases, and there is no principled way to pick among them), or when the
    /// lookup itself could not be read — a failure here costs only the adoption, and
    /// <c>gh pr create</c> below answers definitively either way (adopting nothing leads straight
    /// into the ordinary create, which itself fails loudly if gh still refuses a duplicate).
    /// </summary>
    private async Task<(string Url, int Number, string BaseRefName)?> TryFindOpenPullRequestByHeadAsync(
        string repositoryPath, string branch, CancellationToken cancellationToken)
    {
        ProcessResult result;
        try
        {
            result = await processRunner(
                "gh",
                ["pr", "list", "--head", branch, "--state", "open", "--json", "number,url,baseRefName"],
                repositoryPath, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception,
                "Could not look up an already-open pull request for branch {Branch} before creating one; "
                + "creating fresh", branch);
            return null;
        }

        if (result.ExitCode != 0)
        {
            logger.LogWarning(
                "gh pr list --head {Branch} exited {ExitCode}: {Error} — creating fresh rather than adopting",
                branch, result.ExitCode, result.StandardError.Trim());
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(result.StandardOutput);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            // GitHub permits several simultaneously-open pull requests from the same head branch
            // as long as their bases differ — a human opening a second one onto a branch other
            // than this task's own (alongside the platform's own, onto main) makes "the first one
            // gh happens to list" an arbitrary answer. Refusing to adopt falls straight through to
            // the ordinary create below, which itself fails loudly if gh still refuses a duplicate
            // — the same "adopting nothing leads straight into the ordinary create" contract this
            // method's own doc already promises (independent pre-PR review, cycle 1, adversarial
            // lens).
            if (document.RootElement.GetArrayLength() > 1)
            {
                logger.LogWarning(
                    "Branch {Branch} has {Count} open pull requests — refusing to guess which one to adopt; "
                    + "creating fresh", branch, document.RootElement.GetArrayLength());
                return null;
            }

            JsonElement first = document.RootElement[0];
            if (!first.TryGetProperty("number", out JsonElement numberElement)
                || numberElement.ValueKind != JsonValueKind.Number
                || !numberElement.TryGetInt32(out int number)
                || !first.TryGetProperty("url", out JsonElement urlElement)
                || urlElement.ValueKind != JsonValueKind.String
                || urlElement.GetString() is not { Length: > 0 } url)
            {
                return null;
            }

            string baseRefName = first.TryGetProperty("baseRefName", out JsonElement baseElement)
                && baseElement.ValueKind == JsonValueKind.String
                ? baseElement.GetString() ?? string.Empty
                : string.Empty;

            logger.LogInformation(
                "Branch {Branch} already has an open pull request {Url} — adopting it rather than opening a "
                + "second one",
                branch, url);
            return (url, number, baseRefName);
        }
        catch (JsonException exception)
        {
            logger.LogWarning(exception,
                "Could not parse gh pr list output while looking up an open pull request for branch {Branch}; "
                + "creating fresh", branch);
            return null;
        }
    }

    private async Task<(string Url, int Number)> CreatePullRequestAsync(
        RunDetails run, TaskDetails task, string baseBranch, Domain.Features.Project.Projections.ProjectDetails project,
        CancellationToken cancellationToken)
    {
        string repositoryPath = project.RepositoryPath;
        IReadOnlyList<string> arguments = await CreateArgumentsAsync(
            logger, run, task, TryReadAgentSummary(run), await SourceUrlAsync(task, cancellationToken), baseBranch,
            project.WritingConventions, LinearTextFor(task, project, ReadLinearTeamKeysAsync), cancellationToken);
        // The project's own repository path, not run.WorktreePath: ProjectScopedGitHubRunner (the
        // daemon's shared ProcessRunner) only pins a gh call to a project's account when the
        // working directory it is given equals that project's registered RepositoryPath exactly —
        // a worktree is always a sibling directory, never that path — so gh pr create from the
        // worktree threw DomainNotFoundException on every fresh delivery (independent pre-PR
        // review, cycle 1, both lenses). gh reads the target repository from the directory's own
        // git remote, not from what is checked out there, and a worktree and its project share the
        // same origin remote, so pointing this call at the project's repository instead changes
        // nothing about which repository or branches gh acts on.
        ProcessResult result = await processRunner("gh", arguments, repositoryPath, cancellationToken);
        // Joined with a newline, not concatenated raw: gh's own stdout already ends with one after
        // the URL, but relying on that would still glue a stderr warning onto the URL line whenever
        // stdout doesn't end in one. gh writes an ungated "Warning: N uncommitted change(s)" line to
        // stderr on a successful create whenever this directory's own git status is non-empty, and
        // this call runs from the project's RepositoryPath, an ordinary working tree for a project
        // registered against a repository elsewhere rather than a home-materialised bare clone — so
        // a real uncommitted or untracked file there previously corrupted the parsed URL (independent
        // pre-PR review, cycle 1, adversarial lens).
        string output = result.ExitCode == 0
            ? result.StandardOutput + "\n" + result.StandardError
            : throw new InvalidOperationException(
                $"gh {string.Join(' ', arguments)} exited {result.ExitCode}: {result.StandardError.Trim()}");

        string url = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => line.StartsWith("https://", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"gh pr create returned no URL. Output: {output}");

        return (url, PullRequestUrls.ParseNumber(url));
    }

    /// <summary>
    /// Everything <c>gh pr create</c> is told, composed from the run directory the session left
    /// behind. Split out from the call itself, and internal, purely so a test can read the whole
    /// argument vector — and the body file it names — without <c>gh</c>: composing a pull request
    /// is a pure function of the run, the task and <c>pr-summary.md</c>, but which of those the
    /// opener actually consults is wiring, and wiring is what silently stops happening. Nothing
    /// pinned it, so deleting the artifact read below left every pull request reopening on the
    /// skeleton with the whole suite green — the exact regression this task exists to prevent
    /// (independent pre-PR review, cycle 1, conformance lens).
    /// <para>
    /// <c>pr-body.md</c> is written either way, so the run directory holds both what the agent
    /// wrote (<c>pr-summary.md</c>) and what the daemon actually sent. The title goes through
    /// <see cref="PullRequestBody"/> too, not straight from the projection: on a squash merge
    /// GitHub's default commit message is the pull request's title, so a title is a closing
    /// instruction with a longer fuse than anything in the body.
    /// </para>
    /// </summary>
    internal static async Task<IReadOnlyList<string>> CreateArgumentsAsync(
        ILogger logger, RunDetails run, TaskDetails task, string? agentSummary, Uri? sourceUrl, string baseBranch,
        WritingConventions conventions, LinearTextScopeSource? linear, CancellationToken cancellationToken)
    {
        string runDirectory = RunPaths.ResolveCurrentDirectory(run.RunDirectory);
        // What the build session composed for itself, when it composed one — vetted against the
        // project's writing conventions here, at the last moment before it becomes a pull request
        // and stops being editable by anything but a human (task 412afe6c). Only the composed
        // prose goes through the check: the platform's own bookkeeping lines and the task's
        // objective and criteria are this platform's voice and the operator's own words, not text
        // an agent wrote for them, and rewriting either would be answering a style miss with a
        // change nobody asked for.
        PrSummaryParser.PrSummary? read = PrSummaryArtifact.TryRead(logger, run.Id, runDirectory);
        PrSummaryParser.PrSummary? prSummary = read is null
            ? null
            : new PrSummaryParser.PrSummary(
                Vetted(logger, run.Id, read.Title, conventions, "the pull request title"),
                Vetted(logger, run.Id, read.Body, conventions, "the pull request body") ?? string.Empty);
        string? vettedAgentSummary = Vetted(
            logger, run.Id, agentSummary, conventions, "the session's closing summary");
        LinearTextScope? scope = await LinearScopeAsync(
            linear, run, task, vettedAgentSummary, sourceUrl, prSummary, cancellationToken);
        string bodyFile = Path.Combine(runDirectory, "pr-body.md");
        await File.WriteAllTextAsync(
            bodyFile, PullRequestBody.Build(run, task, vettedAgentSummary, sourceUrl, prSummary, scope), cancellationToken);

        return
        [
            "pr", "create",
            "--title", PullRequestBody.Title(task, prSummary, scope),
            "--body-file", bodyFile,
            "--base", baseBranch,
            "--head", run.Branch,
        ];
    }

    /// <summary>
    /// The scope the Linear guard composes with, or null off a Linear project. The team keys are read
    /// once, and only when the text as it would otherwise go out holds a key-shaped token other than
    /// the task's own: <c>Fix SHA-256 hashing</c> triggers the read and then stays as written, since
    /// SHA is no team's key, while a pull request that names only its own issue makes no call at all.
    /// A failed read leaves null keys, which the guard answers by matching shapes.
    /// </summary>
    private static async Task<LinearTextScope?> LinearScopeAsync(
        LinearTextScopeSource? linear, RunDetails run, TaskDetails task, string? agentSummary, Uri? sourceUrl,
        PrSummaryParser.PrSummary? prSummary, CancellationToken cancellationToken)
    {
        if (linear is null)
        {
            return null;
        }

        IReadOnlySet<string>? keys = NeedsTeamKeys(run, task, agentSummary, sourceUrl, prSummary, linear.OwnIdentifier)
            ? await linear.ReadTeamKeysAsync(cancellationToken)
            : null;
        return new LinearTextScope(linear.OwnIdentifier, keys);
    }

    /// <summary>
    /// Whether any text the pull request could carry holds a key-shaped token other than the task's
    /// own, which is the only case the team keys are worth a call for. The objective is part of that
    /// text because the Linear title falls back to it whenever the authored title is left with no
    /// words, which the non-Linear title composed here would have kept as it was written.
    /// </summary>
    internal static bool NeedsTeamKeys(
        RunDetails run, TaskDetails task, string? agentSummary, Uri? sourceUrl,
        PrSummaryParser.PrSummary? prSummary, string? ownIdentifier)
    {
        string unguarded = PullRequestBody.Title(task, prSummary) + "\n" + task.Objective + "\n"
            + PullRequestBody.Build(run, task, agentSummary, sourceUrl, prSummary);
        return RelayedText.HasLinearKeyShape(unguarded, ownIdentifier);
    }

    /// <summary>
    /// One piece of composed prose, as it should actually be posted: rewritten where the
    /// convention it broke has a mechanical fix, and dropped where it does not, so the fallback
    /// underneath it (the task's own objective for a title, the run skeleton for a body) is what a
    /// reviewer reads instead. Never an exception and never a failed run: a style miss is not
    /// worth stranding finished, gated work over, and the log line is what an operator acts on.
    /// </summary>
    private static string? Vetted(
        ILogger logger, Guid runId, string? text, WritingConventions conventions, string what)
    {
        if (text.IsBlank())
        {
            return text;
        }

        WritingConventionsVerdict verdict = WritingConventionsCheck.Vet(text, conventions);
        if (verdict.Refused)
        {
            logger.LogWarning(
                DaemonLogEvents.WritingConventionsWithheld,
                "Run {RunId}: {What} broke {Rule}, and no mechanical fix keeps what it says, so it is not "
                + "posted at all. The text is in this run's own artifacts; h9k task show names the run",
                runId, what, verdict.Refusal);
            return null;
        }

        if (verdict.Rewrites.Count > 0)
        {
            logger.LogInformation(
                DaemonLogEvents.WritingConventionsRewrote,
                "Run {RunId}: {What} broke the project's writing conventions and was rewritten before posting "
                + "({Rewrites})",
                runId, what, string.Join("; ", verdict.Rewrites));
        }

        return verdict.Text;
    }

    private string? TryReadAgentSummary(RunDetails run)
    {
        try
        {
            string streamFile = RunPaths.StreamFile(RunPaths.ResolveCurrentDirectory(run.RunDirectory));
            if (!File.Exists(streamFile))
            {
                return null;
            }

            foreach (string line in File.ReadLines(streamFile))
            {
                if (StreamJsonParser.TryParseResult(line, out AgentResult result) && result.Summary.IsNotBlank())
                {
                    // The closing notes block is a session's note to its colleagues, not a pull
                    // request description, so it never reaches the fallback body. A pull request is
                    // only ever opened for a work session, never a review, so the split is safe here.
                    string summary = TaskNotesBlock.Extract(result.Summary).Clean ?? string.Empty;
                    return summary.IsBlank()
                        ? null
                        : summary.Length <= 4000 ? summary : summary[..4000];
                }
            }
        }
        catch (IOException exception)
        {
            logger.LogWarning(exception, "Could not read agent summary for run {RunId}", run.Id);
        }

        return null;
    }

    private static async Task<bool> IsGitHubOriginAsync(string worktreePath, CancellationToken cancellationToken)
    {
        try
        {
            string url = await RunInWorktreeAsync(worktreePath, "git", ["remote", "get-url", "origin"], cancellationToken);
            return url.Contains("github.com", StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// How long a branch push gets before Hall9k stops waiting for it. Deliberately longer than
    /// <see cref="ExternalProcess.Deadline"/> (120 seconds, sized for "the short metadata read" —
    /// its own doc comment), the same way <c>UpdateCommand</c>'s release-archive download uses
    /// <see cref="ExternalProcess.RunnerWithDeadline"/> rather than the plain runner: a branch
    /// push transfers real data, so a first push carrying large blobs over a slow uplink is not
    /// the call that default was sized for (independent pre-PR review, cycle 1, adversarial lens
    /// — the prior, unrouted push helper this replaced had no timeout at all).
    /// </summary>
    private static readonly TimeSpan PushDeadline = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Pushes the branch with the lease pinned to a value this node knows is safe to overwrite,
    /// rather than trusting the bare <c>--force-with-lease</c> flag against whatever this node's
    /// remote-tracking ref currently reads (see the caller's comment for why that ref alone is
    /// not proof the local branch actually accounts for it). The ancestor-or-reflog guard itself
    /// lives in <see cref="ForceWithLeasePusher"/>, shared with the closeout engine's mechanical
    /// rebase fast path — only the recovery lever named in a refusal differs per caller. Returns
    /// the tip origin held for the branch just before the push, or null when origin had no such
    /// branch or the push landed without that tip being observed.
    /// </summary>
    private static async Task<string?> PushBranchAsync(
        string worktreePath, string branch, IReadOnlySet<string> recordedPushedTips,
        CancellationToken cancellationToken)
    {
        ProcessRunner git = ExternalProcess.RunnerWithDeadline(PushDeadline);
        try
        {
            return await ForceWithLeasePusher.PushAsync(git, worktreePath, branch, recordedPushedTips, cancellationToken);
        }
        catch (ProcessOutputStuckException exception) when (exception.ExitCode == 0)
        {
            // git itself exited 0 here — the read or the push it was running genuinely completed
            // — but a spawned credential helper held the output pipe open past
            // ExternalProcess.DrainGrace (ProcessOutputStuckException's own doc comment: exit code
            // 0 can tell a genuine success from a genuine failure). Exit 0 alone does not say
            // *which* of ForceWithLeasePusher's own git calls (the read-only
            // ls-remote/merge-base/reflog, or the push itself) is the one that got stuck, so
            // origin's actual tip for the branch is read back rather than assumed — the same
            // distinction the closeout engine's mechanical rebase fast path draws for the
            // identical reason (independent pre-PR review, cycle 1, both lenses; swept here as the
            // same shape).
            ProcessResult localHead = await git("git", ["rev-parse", "HEAD"], worktreePath, cancellationToken);
            ProcessResult originTip = await git(
                "git", ["ls-remote", "--exit-code", "origin", $"refs/heads/{branch}"], worktreePath, cancellationToken);
            string? originHead = originTip.ExitCode == 0
                ? originTip.StandardOutput.Split('\t', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim()
                : null;

            if (localHead.ExitCode == 0 && originHead is not null && originHead == localHead.StandardOutput.Trim())
            {
                // The push landed, but which tip origin held before it was not observed.
                return null;
            }

            throw new InvalidOperationException(
                $"{exception.Message} This fails the run, so h9k task retry is the way to requeue "
                + "once the branch or the remote are sorted out.");
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
        {
            // ForceWithLeasePusher's own message is shared with the closeout engine's mechanical
            // rebase path and says nothing about which lever recovers a failed push — this run's
            // own recovery lever, named here rather than there. TimeoutException is caught
            // alongside the refusal, not just the refusal: PushDeadline above still expires, and
            // without this the timeout escaped straight to the outer catch with no lever named
            // (independent pre-PR review, cycle 1, adversarial lens).
            throw new InvalidOperationException(
                $"{exception.Message} This fails the run, so h9k task retry is the way to requeue "
                + "once the branch or the remote are sorted out.");
        }
    }

    /// <summary>
    /// Records the tip a push just landed at, on the task's own durable stream — the fact
    /// <see cref="ForceWithLeasePusher"/>'s own recorded-tip door reads back before this task's next
    /// push (<see cref="Events.TaskBranchPushed"/>'s own doc; origin incident, 2026-09-15).
    /// <para>
    /// Best-effort by construction and never allowed to fail this run: the push it describes has
    /// already landed on origin by the time this runs, so a failure here costs only this node's own
    /// defense against a future reflog wipe, not the delivery itself — the ancestor and reflog
    /// checks still cover the ordinary case. Nothing here can throw.
    /// </para>
    /// <para>
    /// Returns the tip it read, even when recording it failed, because the held fix replies judge
    /// whether the push moved the pull request's head against it (task: a review-feedback lap's fix
    /// reply posts only after the platform's push has moved the pull request's head). Null when the
    /// tip could not be read, and a reply that cannot tell whether the head moved does not post.
    /// </para>
    /// </summary>
    private async Task<string?> RecordBranchPushedAsync(
        Guid taskId, string branch, string worktreePath, CancellationToken cancellationToken)
    {
        string tip;
        try
        {
            // The local branch ref, not HEAD: ForceWithLeasePusher's own push above pushes
            // refs/heads/{branch}, and a worktree left on a detached HEAD at push time would
            // otherwise record a commit this push never actually sent (independent pre-PR
            // review, cycle 1, adversarial lens).
            tip = (await RunInWorktreeAsync(
                worktreePath, "git", ["rev-parse", $"refs/heads/{branch}"], cancellationToken)).Trim();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception,
                "Task {TaskId}: pushed {Branch} but could not read the pushed tip back — it is not recorded for "
                + "the force-with-lease guard, and a held fix reply cannot tell whether the push moved the head, "
                + "so none posts",
                taskId, branch);
            return null;
        }

        try
        {
            await using IDocumentSession session = store.LightweightSession();
            session.Events.Append(taskId, new TaskBranchPushed(taskId, branch, tip, DateTimeOffset.UtcNow));
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception,
                "Task {TaskId}: pushed {Branch} but could not record the pushed tip for the force-with-lease "
                + "guard's own recorded-tip check — the ancestor and reflog checks still cover the ordinary case",
                taskId, branch);
        }

        return tip.IsNotBlank() ? tip : null;
    }

    /// <summary>
    /// The two heads the held fix replies are judged against: origin's tip just before this push
    /// and the tip the push left. The pair is recorded on the run the first time both are known, and
    /// a push step that runs again for the same run (a daemon restart, or a post that failed) reads
    /// the recorded pair back, because origin's tip is by then the one this run's own first push
    /// left and a push that moved the head would read as one that did not. Nothing is recorded for
    /// a run holding no replies, and a failed record only costs that re-run its evidence.
    /// </summary>
    private async Task<PushedHeads> ResolvePushedHeadsAsync(
        RunDetails run, string? originBeforePush, string? pushedTip, CancellationToken cancellationToken)
    {
        if (run.HeldReplies.Count == 0)
        {
            return new PushedHeads(originBeforePush, pushedTip);
        }

        if (run.PushStartedFromSha.IsNotBlank())
        {
            return new PushedHeads(run.PushStartedFromSha, pushedTip.IsNotBlank() ? pushedTip : run.PushedTipSha);
        }

        if (originBeforePush.IsNotBlank() && pushedTip.IsNotBlank())
        {
            try
            {
                await RecordOnRunAsync(
                    run.Id, new RunBranchPushed(run.Id, originBeforePush, pushedTip, DateTimeOffset.UtcNow),
                    cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception,
                    "Run {RunId}: could not record the heads the push moved between, so a re-run of the push step "
                    + "cannot tell whether this push moved the head", run.Id);
            }
        }

        return new PushedHeads(originBeforePush, pushedTip);
    }

    /// <summary>
    /// Appends one held-reply decision to the run's stream in its own session, so each lands as it
    /// happens and a later failure in the posting loop cannot take an earlier record with it.
    /// </summary>
    private async Task RecordOnRunAsync(Guid runId, object @event, CancellationToken cancellationToken)
    {
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(runId, @event);
        await session.SaveChangesAsync(cancellationToken);
    }

    private static async Task<string> RunInWorktreeAsync(
        string worktreePath, string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        (int exitCode, string standardOutput, string standardError) =
            await TryRunInWorktreeAsync(worktreePath, fileName, arguments, cancellationToken);
        return exitCode == 0
            ? standardOutput + standardError
            : throw new InvalidOperationException(
                $"{fileName} {string.Join(' ', arguments)} exited {exitCode}: {standardError}");
    }

    private static Task<(int ExitCode, string StandardOutput, string StandardError)> TryRunInWorktreeAsync(
        string worktreePath, string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        GitRemoteAuthentication.RunExplainingCredentialFailureAsync(
            fileName, arguments, worktreePath,
            remote => TryRunInWorktreeOnceAsync(worktreePath, fileName, arguments, remote, cancellationToken),
            result => (result.ExitCode, result.StandardError),
            (result, standardError) => (result.ExitCode, result.StandardOutput, standardError),
            cancellationToken);

    private static async Task<(int ExitCode, string StandardOutput, string StandardError)> TryRunInWorktreeOnceAsync(
        string worktreePath, string fileName, IReadOnlyList<string> arguments, GitRemoteAuthorization? remote,
        CancellationToken cancellationToken)
    {
        using Process process = new();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = worktreePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        if (remote is not null)
        {
            GitRemoteAuthentication.Apply(process.StartInfo, remote);
        }

        GitForWindowsLauncher.Shared.Apply(process.StartInfo);
        process.Start();
        try
        {
            Task<string> standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> standardError = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);

            return (process.ExitCode, (await standardOutput).Trim(), (await standardError).Trim());
        }
        finally
        {
            // Process.Dispose leaves a pipe open once its property has been read, and on .NET 11
            // nothing else ever closes it (see RedirectedPipes).
            RedirectedPipes.Close(process);
        }
    }

    private async Task RecordFailureAsync(Guid runId, Guid taskId, string reason, CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await using IDocumentSession session = store.LightweightSession();
        session.Events.Append(
            runId, new RunFailed(runId, $"PR opening failed: {reason}", now, FailedDuringPullRequestOpen: true));

        // LoadFencedAsync's read must happen before the AllowsAsync identity check below —
        // not after — so a reclaim landing between the two is caught by AllowsAsync's fresh
        // read rather than baked into `current.Task` as an already-stale ownership fact
        // that AllowsAsync never gets asked about (adversarial review, cycle 2).
        (TaskAggregate Task, long Version)? fenced = await GenerationFence.LoadFencedAsync(session, taskId, cancellationToken);
        RunDetails? run = await session.LoadAsync<RunDetails>(runId, cancellationToken);
        if (fenced is { } current
            && TaskDecider.CanFail(current.Task)
            && (run is null || await GenerationFence.AllowsAsync(
                session, logger, taskId, runId, run.LeaseGeneration, nameof(TaskFailed), cancellationToken)))
        {
            // One transaction with the RunFailed append above (Copilot review, PR #30's
            // expectedVersion fix, kept atomic with it on purpose — see
            // RunSupervisor.AppendFencedTaskFailureAsync): a lost race here rolling back
            // the run's own failure fact too is a smaller cost than a reader observing the
            // run Failed while its task still reads Claimed.
            session.Events.Append(
                taskId, expectedVersion: current.Version + 1,
                TaskDecider.Fail(current.Task, runId, $"PR opening failed: {reason}", now));
            session.Delete<TaskLease>(taskId);
        }

        try
        {
            await session.SaveChangesAsync(cancellationToken);
        }
        catch (EventStreamUnexpectedMaxEventIdException)
        {
            logger.LogInformation(
                "Task {TaskId}: lost the generation race recording a PR-opening failure for run {RunId} — a newer claim committed first",
                taskId, runId);
        }
    }
}
