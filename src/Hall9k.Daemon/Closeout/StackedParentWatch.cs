using Hall9k.Connectors.Processes;
using Hall9k.Connectors.WorkItems;
using Hall9k.Connectors.Worktrees;
using Hall9k.Domain.Features.Project.Projections;
using Hall9k.Domain.Features.Run;
using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Features.Tasks.Queries;
using Hall9k.Domain.Shared.ValueObjects;
using Marten;

namespace Hall9k.Daemon.Closeout;

/// <summary>
/// What one look at a stacked child's parent found — an unpersisted in-process outcome, so an enum
/// is right here (TASK-MODEL.md §8).
/// </summary>
public enum StackedParentVerdict
{
    /// <summary>Nothing to do: this run is not a stacked child, or its parent's head is still what the child is built on.</summary>
    Aligned,

    /// <summary>
    /// The parent's pull request merged into the project's own base branch. The child's own pull
    /// request needs retargeting onto that branch and its commits replaying there.
    /// </summary>
    ParentMerged,

    /// <summary>
    /// The parent's pull request merged into the project's own base branch, and this child's branch
    /// already contains that base branch's own tip — nothing left to REPLAY: a previous replay
    /// already landed, or a fix session rebased the branch there by hand. The retarget is still
    /// owed, though, exactly as it is for <see cref="ParentMerged"/>: the pull request's recorded
    /// base still names the parent's branch, which is going away, and nothing else moves it. Kept
    /// distinct from <see cref="Aligned"/> for that reason — plain Aligned answers "nothing is
    /// owed", and closeout's own reader of these verdicts only ever retargets on <see cref="ParentMerged"/>,
    /// so answering Aligned here left the retarget permanently undone (independent pre-PR review,
    /// cycle 1, conformance and adversarial lenses: this is the 2026-09-14 shape, task 450b9d84,
    /// where the earlier fix for the replay-conflicts-by-construction defect answered this state
    /// with Aligned and never dispatched the retarget it still owed).
    /// <para>
    /// What closeout does past the retarget depends on the run's own recorded fork point
    /// (<c>RunDetails.BaseCommit</c>), which a dispatched no-op stack replay moves onto the base tip
    /// but which the run's own pre-push rebase can already have moved: where it already names the
    /// observed tip, closeout records the retarget and dispatches nothing; where it does not, it
    /// dispatches the no-op replay that records it (<see cref="StackedForkPointPolicy"/>).
    /// </para>
    /// </summary>
    ParentMergedAligned,

    /// <summary>
    /// The parent's branch head moved without merging, to a commit the child's branch does not
    /// contain: ordinarily a review lap folding fixes into its own commits and force-pushing, but
    /// an ordinary commit appended since the child was cut reads identically here and is not
    /// distinguished — nothing observable tells the two apart. The base stays the parent's branch;
    /// only the replay is owed, and it is the same replay either way.
    /// </summary>
    ParentMoved,

    /// <summary>
    /// The parent's pull request merged, but into a branch other than the project's own — the
    /// parent was itself stacked and something merged it while it was still aimed at ITS parent's
    /// branch. Mechanically retargeting the child onto the project's base from here would move it
    /// off a base holding work the project's base does not have; ordering a stack three levels deep
    /// is not in this slice (docs/scope.md), so the child parks for a human instead.
    /// </summary>
    ParentMergedElsewhere,

    /// <summary>
    /// The parent can no longer reach even <em>Delivered</em>, so the base this child is built on
    /// is never going anywhere: the parent task was abandoned, ended Failed, or reads Done having
    /// never delivered a pull request that can merge (its own closed unmerged, or it never opened
    /// one). The one rule for this lives on <c>TaskDependency.IsDeadForStackedChild</c>, asked
    /// through <see cref="StackedEdgeRules"/> — the same seam assignment and the dependency
    /// resolver ask, so a dead parent can never mean one thing before the child dispatches and
    /// another after. A child here parks for a human rather than building on a dead base (task: a
    /// stacked child absorbs its parent's post-delivery churn safely).
    /// </summary>
    ParentDead,

    /// <summary>
    /// The parent's branch is not on origin and no head for it could be resolved from task state
    /// either — not even from the parent's own pull request, which is the ref GitHub keeps after a
    /// branch is deleted. Deliberately distinct from <see cref="Unobservable"/>, which is a read
    /// that FAILED: nothing here failed, every look answered, and what they answered is that there
    /// is no such ref — so no later sweep finds a head this one missed. What that does NOT mean is
    /// permanence: one of the two shapes producing it is a parent branch never pushed yet (a child
    /// claimed ahead of its parent with <c>--acknowledge-unmet-dependencies</c>), which resolves
    /// itself the moment the parent delivers, and the checkpoint's own park says so rather than
    /// telling a human to unstack a branch whose parent is about to push (independent pre-PR
    /// review, cycle 1, adversarial lens). The other shape — a parent whose records carry no pull
    /// request to fall back on — needs the human either way. "Its records" are its current run's
    /// own number and, where that run recorded none, the parent task's own pull request link. A
    /// parent that merged reaches here with <see cref="StackedParentObservation.ParentHasMerged"/>
    /// set, so the park says it merged rather than that it may still push. Closeout treats this
    /// verdict as it treats an unobservable sweep — the child's pull request is open and its own
    /// inspection still owes its answers — while a checkpoint rebase, which has no later sweep to
    /// defer to before the final pass runs, parks with the situation named.
    /// </summary>
    ParentUnresolvable,

    /// <summary>
    /// Something could not be read, so no claim is made either way. Never treated as Aligned: a
    /// failed git call is not evidence the branches agree (AGENTS.md's never-guess rule). The next
    /// sweep looks again.
    /// </summary>
    Unobservable,
}

/// <summary>
/// One observation of a stacked child against its parent.
/// </summary>
/// <param name="BoundaryCommit">
/// The commit everything at or before which belongs to the parent — the <c>&lt;upstream&gt;</c> of
/// the replay's own <c>git rebase --onto</c>, which is what drops the parent's commits instead of
/// replaying them onto a base that already holds them. The parent's own head where that head is
/// still on the child's line (a merged parent that was never rewritten), and otherwise the child
/// run's own recorded fork point (<c>RunDetails.BaseCommit</c>), once the child's branch is
/// confirmed to contain it. Never <c>git merge-base</c> between the child and the PARENT's own
/// head: see <see cref="StackedParentWatch"/>'s own doc for the force-push case that proves that
/// particular merge-base wrong. It CAN be a merge-base of a different pair, though — the child and
/// the project's own base branch tip, once a merged parent is confirmed on that tip's own line
/// (<see cref="ObserveAsync"/>'s own advance-boundary check) — which is safe for the reason that
/// same check gives. Blank on every verdict but <see cref="StackedParentVerdict.ParentMerged"/>,
/// <see cref="StackedParentVerdict.ParentMoved"/> and
/// <see cref="StackedParentVerdict.ParentMergedAligned"/> — the last of these carries the base
/// branch's own freshly fetched tip exactly, rather than a replay's upstream, since nothing there
/// is replayed, only retargeted. <see cref="StackedParentVerdict.Aligned"/>,
/// <see cref="StackedParentVerdict.Unobservable"/>,
/// <see cref="StackedParentVerdict.ParentMergedElsewhere"/>,
/// <see cref="StackedParentVerdict.ParentDead"/> and
/// <see cref="StackedParentVerdict.ParentUnresolvable"/> all have no replay to describe.
/// </param>
/// <param name="OntoCommit">
/// The commit the replay lands on, freshly observed: the parent's new head for a force-push, or the
/// project's base branch tip once the parent merged. A commit rather than a ref, for the reasons
/// <c>TaskReopened.StackReplayOntoCommit</c> gives. Blank alongside
/// <paramref name="BoundaryCommit"/> on every verdict but
/// <see cref="StackedParentVerdict.ParentMergedAligned"/>, which is the one shape where
/// <paramref name="BoundaryCommit"/> is filled and this is blank instead — nothing is replayed, so
/// there is no onto commit to name, but the boundary is still the observed fact the retarget records.
/// </param>
/// <param name="Detail">What was observed, in a sentence for the log and the reopen's reason.</param>
/// <param name="ParentHasMerged">
/// Whether the parent read as merged when this was observed. Carried so a reader that only sees the
/// observation can word a <see cref="StackedParentVerdict.ParentUnresolvable"/> park for a parent
/// that merged rather than one that has not pushed yet, without reading <paramref name="Detail"/>.
/// </param>
public sealed record StackedParentObservation(
    StackedParentVerdict Verdict,
    string ParentBranch,
    string BoundaryCommit,
    string OntoCommit,
    string Detail,
    string MergedIntoBranch = "",
    bool ParentHasMerged = false)
{
    public static StackedParentObservation Aligned(string detail) =>
        new(StackedParentVerdict.Aligned, string.Empty, string.Empty, string.Empty, detail);

    public static StackedParentObservation Unobservable(string detail) =>
        new(StackedParentVerdict.Unobservable, string.Empty, string.Empty, string.Empty, detail);

    /// <summary>
    /// Carries the base branch's own tip as the boundary — everything at or before it belongs to the
    /// parent's now-merged line, which this branch already has — even though nothing here is
    /// replayed: the retarget this verdict still owes reads it the same way
    /// <see cref="StackedParentVerdict.ParentMerged"/>'s own retarget does.
    /// </summary>
    public static StackedParentObservation ParentMergedAligned(string parentBranch, string boundaryCommit, string detail) =>
        new(StackedParentVerdict.ParentMergedAligned, parentBranch, boundaryCommit, string.Empty, detail);

    /// <summary>
    /// Carries the parent's branch, unlike the two above: the park this verdict produces names the
    /// stack the human has to finish by hand, and that branch is half of it. Also carries
    /// <paramref name="mergedIntoBranch"/> — the branch the parent's own pull request actually
    /// merged into, already resolved live (<see cref="ResolveActualMergedIntoAsync"/> or the remote
    /// arm's own <c>RemoteBaseBranch</c> read) by the time this verdict is built — so a stack
    /// assessment dispatched over this park can offer it as a known candidate when it resolves its
    /// own ONTO commit back to a branch name, rather than leaving that branch unresolvable forever
    /// because it is neither the project's base, this run's own recorded parent, nor a pull request
    /// base that may not exist yet (independent pre-PR review, cycle 1, conformance lens).
    /// </summary>
    public static StackedParentObservation ParentMergedElsewhere(string parentBranch, string mergedIntoBranch, string detail) =>
        new(StackedParentVerdict.ParentMergedElsewhere, parentBranch, string.Empty, string.Empty, detail, mergedIntoBranch);

    /// <summary>Carries the parent's branch for the reason <see cref="ParentMergedElsewhere"/> gives.</summary>
    public static StackedParentObservation ParentDead(string parentBranch, string detail) =>
        new(StackedParentVerdict.ParentDead, parentBranch, string.Empty, string.Empty, detail);

    /// <summary>
    /// Carries the parent's branch for the reason <see cref="ParentMergedElsewhere"/> gives, and
    /// whether the parent had merged, which decides how the checkpoint's park reads.
    /// </summary>
    public static StackedParentObservation ParentUnresolvable(
        string parentBranch, string detail, bool parentHasMerged = false) =>
        new(StackedParentVerdict.ParentUnresolvable, parentBranch, string.Empty, string.Empty, detail,
            ParentHasMerged: parentHasMerged);
}

/// <summary>
/// Watches the parent branch a stacked child's pull request is built on and targeted at (task: a
/// stacked pull-request edge exists as an explicit opt-in dependency), and answers the one question
/// its two readers ask: has that branch moved out from under this child, and is it still a branch
/// worth following? Closeout asks once per sweep about a child whose pull request is already open;
/// the review loop asks at a child's own two rebase checkpoints, before it has one (task: a stacked
/// child absorbs its parent's post-delivery churn safely). One observation, two callers, so the two
/// can never read the same parent differently.
/// <para>
/// Everything here is read from git and from the parent's own recorded state — never inferred from
/// elapsed time or from the child's own age. The boundary the replay drops the parent's commits at
/// is observed directly wherever git can still answer it — the parent's head, where that head is
/// still contained in the child's branch — and falls back to the child run's own recorded fork
/// point (<c>RunDetails.BaseCommit</c>) where it cannot — which is the parent that moved without
/// merging, the force-pushed lap among them — and which
/// is trusted only once git confirms the child's branch actually contains that commit, because for a
/// replay run the field is a dispatch-time prediction rather than an observation (see
/// <see cref="ObserveAsync"/>'s own containment check). What it is
/// never computed from, for a parent that moved WITHOUT merging, is <c>git merge-base</c> between
/// the child and the parent's own (new) head, because that gets it
/// wrong in exactly the case this watch exists for. A force-pushed parent rewrites the history the
/// child shares with it, so the merge base of the child and the parent's NEW head collapses back to
/// the base branch — and a replay from there re-applies the child's copy of the parent's OLD commit
/// against the parent's new one, which conflicts on the parent's own content. Verified in a scratch
/// repository while this was being built, which is the only reason it is not still written the
/// obvious way. A child whose parent moved without merging and whose run recorded no fork point
/// either (a stream written before that field) is therefore
/// <see cref="StackedParentVerdict.Unobservable"/> rather than replayed on a guess.
/// <c>git merge-base</c> between the child and the project's own BASE branch tip is a different
/// pair entirely, and it is used, once a merged parent's boundary is confirmed to already be on
/// that tip's own line: a base branch only ever fast-forwards, so that merge-base can only land at
/// or after the confirmed point, never behind it — the hazard above does not apply (see
/// <see cref="ObserveAsync"/>'s own advance-boundary check for why, including the one shape it
/// exists for: a rebase merge, which never lands the parent's own head on the base at all).
/// </para>
/// <para>
/// Runs against the project's bare repository rather than the child run's retained worktree,
/// deliberately: the worktree can be gone (removed at closeout, purged by hand, or never present on
/// this node at all), while the bare clone holds every ref this needs and is where a fetch belongs.
/// Every call is made under <see cref="IWorktreeManager.AcquireRepositoryLockAsync"/>, the same lock
/// every other direct-git path in the daemon takes (Decisions Log #4).
/// </para>
/// <para>
/// <strong>A child GitHub has already retargeted.</strong> Where the repository deletes head
/// branches on merge, GitHub takes the parent's branch off origin at the merge and moves every open
/// child's base onto the base branch itself, all of it before any sweep here has observed the merge
/// (Decisions Log #186). Such a child ordinarily reaches exactly two verdicts, in
/// this order, and never a dead end: <see cref="StackedParentVerdict.Aligned"/> while the parent's
/// merge is still unrecorded — the parent's head resolves from the pull request's own ref, the child
/// contains it, and nothing is owed — and then <see cref="StackedParentVerdict.ParentMerged"/> once
/// the parent's own closeout records the merge, which is what dispatches the replay that drops the
/// parent's now-duplicated commits. The one variation is a child that, by the time that second look
/// happens, already sits on the base branch's own later tip — a previous replay landed, or a fix
/// session rebased it there by hand — which reaches <see cref="StackedParentVerdict.ParentMergedAligned"/>
/// instead: the same retarget, with no replay behind it because there is nothing left to drop. A
/// merged parent is never read as dead on the way through:
/// <c>TaskDependency.IsDelivered</c> turns on the parent's pull request not having been observed
/// CLOSED, and a merge is not a close. The child's own base moving under it is therefore never the
/// thing that ends its story; what used to end it was the platform's own raw
/// <c>git push origin --delete</c> of the parent's branch, which closed the child outright, and
/// closeout no longer makes that push where GitHub owns the deletion.
/// </para>
/// </summary>
public sealed class StackedParentWatch(
    IWorktreeManager worktrees,
    IRemoteParentReader remoteParents,
    ILogger<StackedParentWatch> logger,
    ProcessRunner? gitProcessRunner = null,
    ProcessRunner? gitHubProcessRunner = null)
{
    /// <summary>
    /// Sized like the closeout engine's own git deadline rather than the default process deadline:
    /// the fetch below transfers real data, and the plain runner would kill it mid-transfer on a
    /// large repository or a slow uplink (the same reasoning <c>CloseoutEngine.GitDeadline</c> and
    /// <c>PullRequestOpener.PushDeadline</c> both state). Internal, not private: <c>Program.cs</c>
    /// binds the optional <see cref="_gitProcessRunner"/> seam to it explicitly
    /// (<c>ExternalProcess.RunnerWithDeadline(StackedParentWatch.GitDeadline)</c>), the identical
    /// second-injected-seam shape <c>ReviewEngine</c>'s own <c>gitProcessRunner</c> already uses and
    /// for the identical reason: a plain constructor-injected (required) <c>ProcessRunner</c> would
    /// resolve to whichever single instance of that delegate type is registered in the container —
    /// the short-deadline one every <c>gh</c> read uses — rather than this ten-minute one, and DI
    /// cannot tell two same-typed parameters apart by name alone. Optional rather than required
    /// (unlike <c>ReviewEngine</c>'s own): this class is constructed directly, with the pre-seam
    /// three-argument shape, at every one of this suite's many existing test call sites, and every
    /// one of them wants today's real-git behaviour rather than a fake — the default below gives
    /// them that without editing any of them, while still letting a test that wants the fake seam
    /// pass it explicitly.
    /// </summary>
    internal static readonly TimeSpan GitDeadline = TimeSpan.FromMinutes(10);

    /// <summary>The resolved seam every git call in this class reads through — see <see cref="GitDeadline"/>'s own doc.</summary>
    private readonly ProcessRunner _gitProcessRunner = gitProcessRunner ?? ExternalProcess.RunnerWithDeadline(GitDeadline);

    /// <summary>
    /// The temporary ref a parent's pull-request head is fetched into when its branch is gone from
    /// origin — namespaced under <c>refs/hall9k/</c> so it can never collide with a real branch,
    /// and deleted in this method's own finally rather than left to accumulate (the clutter
    /// <see cref="IWorktreeManager.DeletePrReviewTrackingRefAsync"/> exists to prevent).
    /// </summary>
    private static string ParentHeadRef(int pullRequestNumber) => $"refs/hall9k/stacked-parent/{pullRequestNumber}";

    /// <summary>
    /// Whether <paramref name="run"/>'s pull request still targets somewhere other than the
    /// project's own base branch — the cheap, local test that tells a stacked child worth watching
    /// from every ordinary run, with no git or provider call at all. Every caller checks this before
    /// paying for <see cref="ObserveAsync"/>.
    /// </summary>
    public static bool IsStackedChild(RunDetails run, ProjectDetails project) =>
        run.AwaitsStackedRetarget(project.BaseBranch);

    /// <summary>
    /// Looks at <paramref name="childRun"/>'s parent and reports whether the child is still built
    /// on the parent's current head. <paramref name="parent"/> is the child's own declared stacked
    /// edge in whichever form it took, built through <c>StackedParentDeclaration.From</c> from
    /// whichever of the aggregate or the projection the caller happens to hold — closeout holds the
    /// first, the review loop's own checkpoints the second.
    /// <para>
    /// A LOCAL parent's state comes from its own <c>TaskListItem</c> and current run. A REMOTE
    /// parent's comes from what the closeout watcher's own sweep recorded about its pull request
    /// (<c>RemoteStackedParentSweep</c>) — never a provider call made here, so this and everything
    /// else downstream of that sweep read one fact rather than each reaching its own. The git half
    /// below is identical for both: once the parent's branch and whether it merged are known, where
    /// the boundary is and whether the child still holds the parent's head are questions only the
    /// repository can answer.
    /// </para>
    /// </summary>
    public async Task<StackedParentObservation> ObserveAsync(
        IQuerySession query,
        ProjectDetails project,
        StackedParentDeclaration parent,
        RunDetails childRun,
        CancellationToken cancellationToken)
    {
        if (parent.IsRemote)
        {
            return await ObserveRemoteParentAsync(project, parent, childRun, cancellationToken);
        }

        if (parent.TaskId is not { } parentId)
        {
            // The run records a non-project base but the task declares no edge. Not a
            // contradiction to resolve here: a human can retarget a pull request on GitHub by hand
            // for reasons this platform knows nothing about, and the honest answer is that there is
            // no parent to watch — not that the two disagree.
            return StackedParentObservation.Aligned(
                "the pull request targets a branch other than the project's base, but this task declares no "
                + "stacked edge — nothing here is watching a parent");
        }

        TaskListItem? parentTask = await query.LoadAsync<TaskListItem>(parentId, cancellationToken);
        RunDetails? parentRun = parentTask?.CurrentRunId is { } parentRunId
            ? await query.LoadAsync<RunDetails>(parentRunId, cancellationToken)
            : null;
        if (parentTask is null)
        {
            return StackedParentObservation.Unobservable(
                $"the parent task {parentId} is no longer in the platform's records, so its branch cannot be read");
        }

        string parentBranch = childRun.BaseBranch;
        bool parentMerged = parentTask.State == TaskState.Done && parentRun?.State == RunState.Completed;

        // Asked first, and off task state alone: a parent that can no longer reach even Delivered
        // has a branch that is going nowhere, so whether it moved since the cut is beside the point
        // (task: a stacked child absorbs its parent's post-delivery churn safely). Routed through
        // StackedEdgeRules rather than re-enumerated here, which is the whole reason that type
        // exists — TaskDecider.Assign and TaskDependencyResolver ask the identical question of the
        // identical rule, and a third reading of "dead parent" invented here is exactly how the two
        // halves of this edge would come to disagree. Its snapshot is loaded through
        // TaskDependencyQuery for the same reason: that is the one production producer of a
        // TaskDependency, and mapping a TaskListItem plus a RunDetails into one by hand here would
        // be a second mapping to drift.
        IReadOnlyList<TaskDependency> parentSnapshot =
            await TaskDependencyQuery.LoadAsync(query, [parentId], cancellationToken);
        if (parentSnapshot.FirstOrDefault() is { } parentDependency
            && StackedEdgeRules.IsDead(parentId, parentDependency))
        {
            return StackedParentObservation.ParentDead(
                parentBranch,
                $"the parent task {parentDependency.Describe()} can no longer reach even Delivered — "
                + $"{DescribeParentDeath(parentDependency)} — so {parentBranch} is a base nothing further "
                + "arrives on");
        }

        // Where the parent's own work actually landed decides this, not the parent run's own
        // recorded base (independent pre-PR review, cycle 1, conformance lens: gating the live read
        // on the recorded base already looking wrong reads the record FIRST and only checks a live
        // source once that record already disagrees with the project's base — backwards for a field
        // that is never rewritten once GitHub retargets a mid-stack parent's own pull request onto
        // the project's base the moment the parent's own parent branch is deleted (Decisions Log
        // #186; PullRequestOpener's own fallback deliberately leaves the record alone). A parent
        // retargeted and merged that way reads a recorded base of the project's own base branch —
        // indistinguishable, on the record alone, from a parent that never was mid-stack at all — so
        // gating on the record disagreeing first means that shape never reaches a live read: the
        // child sails past the merged-elsewhere park it exists to produce, and closeout mechanically
        // retargets and replays it onto a base missing the grandparent's own work (task eec9096d,
        // 2026-09-15, the shape observed on task eec9096d's own parent M1b). So the live source is
        // always asked once the parent has merged, record or no record; ResolveActualMergedIntoAsync
        // itself falls back to the record only when the live read cannot be made at all. Only once
        // the actual base comes back naming somewhere other than the project's own base is this
        // child parked: retargeting onto the project's base from a genuine mid-stack merge would take
        // it off a base carrying the grandparent's work and replay its commits without it, and this
        // platform's own merge bar never merges an un-retargeted stacked pull request, so nothing
        // automatic should answer THAT shape. Ordering across three or more levels is out of this
        // slice by design (docs/scope.md), and a park leaves the human a coherent stack.
        int? parentPullRequestNumber = parentRun?.PullRequestNumber is { } runNumber and > 0
            ? runNumber
            : await TaskLinkPullRequestNumberAsync(project, parentTask, cancellationToken);

        if (parentMerged)
        {
            string recordedMergedInto = parentRun?.BaseBranchOr(project.BaseBranch) ?? project.BaseBranch;
            string actualMergedInto = await ResolveActualMergedIntoAsync(
                project, childRun.TaskId, parentBranch, parentPullRequestNumber, recordedMergedInto,
                parentRun?.OpenedAgainstBaseBranch, cancellationToken);
            if (actualMergedInto != project.BaseBranch)
            {
                return StackedParentObservation.ParentMergedElsewhere(
                    parentBranch, actualMergedInto,
                    $"the parent task's pull request merged into {actualMergedInto} rather than the project's own "
                    + $"{project.BaseBranch} — it was itself stacked, so this pull request's base cannot be moved "
                    + "onto the project's base mechanically without dropping work that branch does not have");
            }
        }

        return await ObserveAgainstRepositoryAsync(
            project, parentBranch, parentMerged, parentPullRequestNumber, childRun, cancellationToken);
    }

    /// <summary>
    /// The parent's pull request number read off the parent task's own link, for a parent whose
    /// current run recorded none: a follow-up run records a number only once it pushes, so a review
    /// lap the merge ended first has none for life, while the task's link is the one the review
    /// loop's own merge check watched. Trusted only where <see cref="PullRequestUrls.IsSafePullRequestUrl"/>
    /// accepts it against the project's repository, resolved the way that merge check resolves it.
    /// A watch built without a GitHub seam observes no host, so it never shells out to <c>gh</c>.
    /// </summary>
    private async Task<int?> TaskLinkPullRequestNumberAsync(
        ProjectDetails project, TaskListItem parentTask, CancellationToken cancellationToken)
    {
        if (parentTask.PullRequestUrl.IsBlank())
        {
            return null;
        }

        Uri? repositoryUrl = project.RepositoryUrl
            ?? (gitHubProcessRunner is null
                ? null
                : await new GitHubWorkItemProvider(gitHubProcessRunner).TryObserveRepositoryHostAsync(
                    project.RepositoryPath, cancellationToken));
        if (!PullRequestUrls.IsSafePullRequestUrl(parentTask.PullRequestUrl, repositoryUrl))
        {
            logger.LogInformation(
                "Parent task {TaskId}: not reading its pull request link as the parent's head, since it is not "
                + "a pull request in this project's repository",
                parentTask.Id);
            return null;
        }

        return PullRequestUrls.ParseNumber(parentTask.PullRequestUrl);
    }

    /// <summary>
    /// The remote half's front end: everything about the parent that comes from the record rather
    /// than from the repository (task: a stacked child can stand on a pull request another install
    /// owns). Reaches the same verdicts the local front end does, off the pull request's own
    /// observed state instead of a parent task's lifecycle, and then hands the identical git
    /// question to <see cref="ObserveAgainstRepositoryAsync"/>.
    /// </summary>
    private async Task<StackedParentObservation> ObserveRemoteParentAsync(
        ProjectDetails project,
        StackedParentDeclaration parent,
        RunDetails childRun,
        CancellationToken cancellationToken)
    {
        int parentNumber = parent.PullRequestNumber!.Value;
        string parentBranch = childRun.BaseBranch;

        // Nothing observed yet, so nothing claimed. The sweep looks again on its own cadence, and a
        // child whose parent has not been read is exactly as unknown as one whose git call failed —
        // which is what Unobservable means (AGENTS.md's never-guess rule).
        if (!parent.RemoteState.WasObserved)
        {
            return StackedParentObservation.Unobservable(
                $"pull request #{parentNumber}, which this task is stacked on, has not been observed yet, so "
                + $"nothing is known about whether {parentBranch} moved");
        }

        // Every look answered, and what they answered is that there is no such pull request. The
        // same reading ParentUnresolvable's own doc gives a branch that is not there: stable, in
        // that no later sweep finds one this missed, but not permanent — the ordinary shape is a
        // number declared before the teammate opened the pull request.
        if (parent.RemoteState == RemoteParentState.Absent)
        {
            return StackedParentObservation.ParentUnresolvable(
                parentBranch,
                $"this repository has no pull request #{parentNumber}, the one this task declared itself "
                + $"stacked on, so there is no parent head for {parentBranch} to be brought onto");
        }

        // Slice two's dead-parent rule, one pull request over: a pull request that closed without
        // merging is a base nothing further arrives on, so the child parks rather than keeping up
        // with a branch that is going nowhere.
        if (parent.RemoteState == RemoteParentState.ClosedUnmerged)
        {
            return StackedParentObservation.ParentDead(
                parentBranch,
                $"pull request #{parentNumber}, the one this task is stacked on, closed without merging — so "
                + $"{parentBranch} is a base nothing further arrives on");
        }

        bool parentMerged = parent.RemoteState == RemoteParentState.Merged;

        // The mid-stack case, read off the parent pull request's own base rather than assumed: a
        // parent that was itself stacked merges into ITS parent's branch, and retargeting this
        // child onto the project's base from there would drop work that branch does not have. An
        // OBSERVED mismatch only — a read that reported no base at all reads as unknown rather than
        // as a different one, exactly as the local arm treats a run that recorded none.
        // <c>RemoteBaseBranch</c> is itself a GitHub read, and — unlike the local arm's own recorded
        // base, which only ever names where a pull request OPENED — it cannot be stale here: the
        // sweep appends state and base together from one <c>gh pr view</c>
        // (<c>RemoteStackedParentSweep</c>, <c>TaskAggregate.Apply(RemoteStackedParentObserved)</c>),
        // so by the time <c>parentMerged</c> reads true the recorded base already came from that same
        // post-merge read, and a merged pull request's base does not move again once it is closed.
        // No further live read is made here for that reason: this arm is already the definitive fact
        // <see cref="ResolveActualMergedIntoAsync"/>'s own live-read tier exists to obtain for a
        // LOCAL parent, so calling that method here would spend a provider request re-asking GitHub
        // something this sweep already knows, in the name of "the identical check" — the single
        // reader this class's own doc and <c>RemoteStackedParentSweep</c>'s both promise (independent
        // pre-PR review, cycle 1, conformance and adversarial lenses: an earlier shape of this fix
        // routed the remote arm through that method too, and its own comment admitted the re-read
        // learned nothing new).
        if (parentMerged && parent.RemoteBaseBranch.IsNotBlank()
            && parent.RemoteBaseBranch != project.BaseBranch)
        {
            return StackedParentObservation.ParentMergedElsewhere(
                parentBranch, parent.RemoteBaseBranch,
                $"pull request #{parentNumber}, the one this task is stacked on, merged into "
                + $"{parent.RemoteBaseBranch} rather than the project's own {project.BaseBranch} — it was itself "
                + "stacked, so this pull request's base cannot be moved onto the project's base mechanically "
                + "without dropping work that branch does not have");
        }

        return await ObserveAgainstRepositoryAsync(
            project, parentBranch, parentMerged, parentNumber, childRun, cancellationToken);
    }

    /// <summary>
    /// Where the parent's pull request actually merged, called by the LOCAL arm whenever the parent
    /// has merged, unconditionally — never gated on the recorded base already looking wrong, because
    /// GitHub retargets a mid-stack parent's own pull request onto the project's base exactly the way
    /// it retargets a stacked child's, the moment the parent's own parent branch is deleted (Decisions
    /// Log #186), and nothing on this platform's records is rewritten when that happens
    /// (<c>PullRequestOpener.ResolveOpenBaseAsync</c>'s own doc) — so a recorded base that already
    /// names the project's own base branch is exactly as uninformative about where the parent
    /// ACTUALLY merged as one that disagrees with it. The REMOTE arm never calls this: its own
    /// recorded base is already the definitive fact this method exists to obtain, captured in the
    /// same <c>gh pr view</c> that established the merge itself (the remote arm's own doc). Answered
    /// from whichever source can actually answer it, in order, and the recorded base is reached only
    /// when none of them can:
    /// <list type="number">
    /// <item>
    /// A fresh read of the parent's own pull request through <paramref name="parentPullRequestNumber"/>
    /// — its base ref exactly as GitHub reports it. A merged pull request's base does not move again
    /// once it is closed, so this is as good an answer as the moment of the merge itself gave, not
    /// only "as of now" — the definitive fact, tried first, ahead of this platform's own record of
    /// where the pull request merely OPENED: a pull request's base can be edited any time before it
    /// merges, and a human can hand-merge one whose base a platform fallback recorded weeks earlier
    /// naming somewhere the pull request was later retargeted away from — trusting the stale
    /// open-time record over this live read would drop the true parent's work exactly the way a
    /// genuinely merged-elsewhere parent's own park exists to prevent (independent pre-PR review,
    /// cycle 1, adversarial lens: this ordering used to be reversed. The scenario is a grandparent
    /// not yet pushed when the parent's own pull request opened
    /// (<c>--acknowledge-unmet-dependencies</c>), so the opener's fallback records "main"; the
    /// grandparent later pushes, and a human retargets and hand-merges the parent onto it without
    /// ever going through this platform's own merge bar, which only ever merges a pull request still
    /// aimed at its recorded base).
    /// </item>
    /// <item>
    /// The parent's own head commit's reachability from the project's base branch's current tip: if
    /// the base branch already contains that commit, the parent's work is on the base's own line
    /// regardless of what any record says. Tried before <paramref name="locallyKnownActualBase"/>
    /// even though it costs a git call and that record does not, because the record is only ever an
    /// OPEN-time snapshot that a later hand-retarget-and-merge can leave stale (the same reason the
    /// live read above is tried ahead of it) — a freshly observed fact takes precedence over a static
    /// one whenever both are available, and this is the one source below the live read that can still
    /// be fresh when the live read itself failed. The reverse does NOT hold under a rebase or squash
    /// merge (<c>GitHubPullRequestInspector.cs</c>): either lands the parent's work on the base under
    /// new SHAs, so the parent's own pre-merge head is never reachable
    /// from the base even when the parent's work is genuinely there. This check can only ever prove
    /// the base IN — never prove it out — so a miss here falls through to the next source exactly as a
    /// failed call would, rather than asserting the parent merged elsewhere on evidence that cannot
    /// show that (independent pre-PR review, cycle 1, conformance lens).
    /// </item>
    /// <item>
    /// <paramref name="locallyKnownActualBase"/> — this platform's own record of the identical
    /// open-time fallback, set on the parent's own run when THIS install opened its pull request
    /// (<see cref="Hall9k.Domain.Features.Run.Projections.RunDetails.OpenedAgainstBaseBranch"/>). Free:
    /// no provider call, no further git call. Blank for a local parent whose own opener never hit that
    /// fallback. Reached only once neither source above could answer at all — a live read that could
    /// not be made, and a reachability check that came back inconclusive rather than proving the base
    /// IN — never ahead of the reachability check, because this record can go stale in a way a fresh
    /// git read cannot (independent pre-PR review, cycle 1, adversarial lens: trusting this record
    /// immediately on a failed live read, ahead of a reachability check that might still positively
    /// confirm the true base, risked exactly the stale-record hazard the live read's own reordering
    /// above exists to avoid).
    /// </item>
    /// </list>
    /// Every one of those calls is best-effort: a failure at any step falls through to the next, and
    /// a failure at all of them returns <paramref name="recordedMergedInto"/> unchanged — the answer
    /// this whole method exists to improve on, not worse than it, in the one shape nothing here could
    /// actually observe (AGENTS.md's never-guess rule: an unread fact is not asserted either way).
    /// </summary>
    private async Task<string> ResolveActualMergedIntoAsync(
        ProjectDetails project,
        Guid taskId,
        string parentBranch,
        int? parentPullRequestNumber,
        string recordedMergedInto,
        string? locallyKnownActualBase,
        CancellationToken cancellationToken)
    {
        if (parentPullRequestNumber is > 0)
        {
            RemoteParentRead read = await remoteParents.ReadAsync(
                project.RepositoryPath, parentPullRequestNumber.Value, cancellationToken);
            if (read.BaseBranch.IsNotBlank())
            {
                return read.BaseBranch;
            }
        }

        string fallback = locallyKnownActualBase.IsNotBlank() ? locallyKnownActualBase : recordedMergedInto;

        ProcessRunner git = _gitProcessRunner;
        string repositoryPath = project.RepositoryPath;
        await using IAsyncDisposable repositoryLock =
            await worktrees.AcquireRepositoryLockAsync(repositoryPath, cancellationToken);

        string? fetchedRef = null;
        try
        {
            ParentHeadRead branchRead = await ReadRemoteBranchHeadAsync(
                git, repositoryPath, parentBranch, cancellationToken,
                logger, taskId, "this task's own recorded stacked-parent branch");
            ParentHeadRead? pullRequestRead = null;
            if (branchRead.Commit is null && parentPullRequestNumber is > 0)
            {
                fetchedRef = ParentHeadRef(parentPullRequestNumber.Value);
                pullRequestRead = await ReadPullRequestHeadAsync(
                    git, repositoryPath, parentPullRequestNumber.Value, fetchedRef, cancellationToken);
            }

            if ((pullRequestRead?.Commit ?? branchRead.Commit) is not { } parentHead)
            {
                return fallback;
            }

            ParentHeadRead baseTipRead = await ReadRemoteBranchHeadAsync(
                git, repositoryPath, project.BaseBranch, cancellationToken);
            if (baseTipRead.Commit is not { } baseTip)
            {
                return fallback;
            }

            ProcessResult reachable = await git(
                "git", ["merge-base", "--is-ancestor", parentHead, baseTip], repositoryPath, cancellationToken);
            return reachable.ExitCode == 0 ? project.BaseBranch : fallback;
        }
        catch (TimeoutException)
        {
            return fallback;
        }
        finally
        {
            if (fetchedRef is not null)
            {
                await DeleteRefBestEffortAsync(git, repositoryPath, fetchedRef, cancellationToken);
            }
        }
    }

    /// <summary>
    /// The half only the repository can answer, shared by both forms of parent: where the boundary
    /// a replay drops the parent's commits at is, and whether the child still holds the parent's
    /// current head. <paramref name="parentPullRequestNumber"/> is the pull request whose immutable
    /// head ref stands in when the branch itself is gone from origin — the parent run's own for a
    /// local parent, the declared one for a remote parent, and null when there is none to fall back
    /// on.
    /// </summary>
    private async Task<StackedParentObservation> ObserveAgainstRepositoryAsync(
        ProjectDetails project,
        string parentBranch,
        bool parentMerged,
        int? parentPullRequestNumber,
        RunDetails childRun,
        CancellationToken cancellationToken)
    {
        // Validated once, here, rather than at each of the three merge-base calls below that take
        // it positionally: childRun.BaseCommit arrived on this run's own RunDispatched (or a
        // predecessor's, carried forward through StackedBaseResolver.ResumedBaseAsync), and a
        // merge-base call takes no `--` of its own to guard against an option- or refspec-shaped
        // value the way a fetch does (security review idea 6be68ee2, process-injection finding 2)
        // — a commit id confirmed to be nothing but 40 or 64 hex digits can never be either, so
        // that shape is the whole of the defence here. An illegal value reads exactly as a blank
        // one would to every check below, which already treats a blank BaseCommit as nothing to
        // vouch for. Logged rather than silently blanked (independent pre-PR review, cycle 1,
        // conformance lens): a blank BaseCommit is the ordinary, unremarkable shape of a run that
        // recorded no fork point, but a NON-blank value that still fails the shape check is a
        // refusal worth an operator's attention, named against the event that carried it.
        string validatedBaseCommit;
        if (GitArgumentValidation.IsLegalCommitSha(childRun.BaseCommit))
        {
            validatedBaseCommit = childRun.BaseCommit;
        }
        else if (childRun.BaseCommit.IsNotBlank())
        {
            logger.LogWarning(
                "Task {TaskId}: refusing to treat '{Value}' from run {RunId}'s own RunDispatched.BaseCommit as a "
                + "fork point — not a legal commit id",
                childRun.TaskId, GitArgumentValidation.Printable(childRun.BaseCommit), childRun.Id);
            validatedBaseCommit = string.Empty;
        }
        else
        {
            validatedBaseCommit = string.Empty;
        }

        ProcessRunner git = _gitProcessRunner;
        string repositoryPath = project.RepositoryPath;
        await using IAsyncDisposable repositoryLock =
            await worktrees.AcquireRepositoryLockAsync(repositoryPath, cancellationToken);

        string? fetchedRef = null;
        try
        {
            // The parent branch's current head, as a ref this repository can name. Origin's own
            // branch is preferred: after a rebase merge it still points at the parent's pre-merge
            // tip, which is exactly the boundary, and it costs one ordinary fetch. Only when that
            // branch is gone from origin — GitHub's own deletion at merge, or the parent's closeout
            // — is the pull request's own immutable head ref fetched instead, which GitHub keeps
            // forever. That fallback is the ordinary path now rather than the rare one: a repository
            // with automatic head-branch deletion turned on deletes the parent's branch AT the
            // merge, which is before any sweep on this platform has observed that merge (Decisions
            // Log #186).
            ParentHeadRead branchRead = await ReadRemoteBranchHeadAsync(
                git, repositoryPath, parentBranch, cancellationToken,
                logger, childRun.TaskId, "this run's own RunDispatched.BaseBranch");
            ParentHeadRead? pullRequestRead = null;
            if (branchRead.Commit is null && parentPullRequestNumber is > 0)
            {
                fetchedRef = ParentHeadRef(parentPullRequestNumber.Value);
                pullRequestRead = await ReadPullRequestHeadAsync(
                    git, repositoryPath, parentPullRequestNumber.Value, fetchedRef, cancellationToken);
                if (pullRequestRead.Commit is null)
                {
                    fetchedRef = null;
                }
            }

            if ((pullRequestRead?.Commit ?? branchRead.Commit) is not { } parentHead)
            {
                // A lookup that FAILED and a ref that does not EXIST are two different facts, and
                // this is where they part company (independent pre-PR review, cycle 1, conformance
                // lens: every failed fetch used to arrive here as ParentUnresolvable, which parks a
                // checkpoint on the assertion that no parent head exists — an unobserved claim on
                // what may have been a network blip, and AGENTS.md's never-guess rule forbids
                // exactly that). A failure is reported as what it was: nothing observed, ask again.
                if (FailedRead(branchRead, pullRequestRead) is { } failed)
                {
                    // parentBranch itself is unvalidated on this path — ReadRemoteBranchHeadAsync's
                    // own refusal is exactly what failed.Detail can report — so it is put through
                    // the same Printable convention failed.Detail already follows, rather than
                    // echoed raw into a sentence this observation's own Detail promises is safe to
                    // log or show a human (independent pre-PR review, cycle 1, conformance lens).
                    return StackedParentObservation.Unobservable(
                        $"{failed.Detail}, so nothing was observed about "
                        + $"'{GitArgumentValidation.Printable(parentBranch)}' this look — not whether it exists, "
                        + "and not whether it moved");
                }

                // ParentUnresolvable, then: every lookup answered, and what they answered is that
                // there is no such ref. Two shapes produce it — a parent branch never pushed at all
                // (a child claimed ahead of its parent with --acknowledge-unmet-dependencies, an
                // explicitly supported override), or a parent whose records carry no pull request
                // whose head could stand in for a deleted branch. Stable, in that no later sweep
                // finds a head this one missed; permanent only in the second shape, since the first
                // resolves the moment the parent pushes — which is why the checkpoint's own park
                // names waiting for that delivery as a path rather than only unstacking
                // (independent pre-PR review, cycle 1, adversarial lens). Nothing is claimed about
                // whether the parent MOVED either way — that is still unobserved, and neither
                // reader replays on it.
                string fallbackAccount = pullRequestRead is null
                    ? "and the parent's records carry no pull request whose head could be fetched instead"
                    : "and the parent's own pull-request head — the ref GitHub keeps after a branch is deleted — "
                      + "does not exist either";
                // A merged parent says so first: its branch is not coming back, so the account must
                // not read like one that has not been pushed yet.
                string mergedAccount = parentMerged
                    ? "the parent's pull request merged and its head could not be read: "
                    : string.Empty;
                return StackedParentObservation.ParentUnresolvable(
                    parentBranch,
                    $"{mergedAccount}origin has no branch {parentBranch} {fallbackAccount}, so there is no parent "
                    + "head for this branch to be brought onto",
                    parentMerged);
            }

            ProcessResult isAncestor = await git(
                "git",
                ["merge-base", "--is-ancestor", parentHead, $"refs/heads/{childRun.Branch}"],
                repositoryPath,
                cancellationToken);

            // Exit 0 means the parent's head is already contained in the child's branch. Exit 1
            // means it is not. Anything else is git failing to answer, which is not the same as
            // either (git documents exactly this three-way reading of --is-ancestor).
            if (isAncestor.ExitCode is not (0 or 1))
            {
                return StackedParentObservation.Unobservable(
                    $"git could not tell whether {parentBranch}'s head is contained in {childRun.Branch}: "
                    + FirstLine(isAncestor.StandardError));
            }

            bool childHoldsParentHead = isAncestor.ExitCode == 0;

            // Aligned is answered before the boundary is ever needed: a child still built on its
            // parent's current head owes nothing, whether or not its run recorded a fork point.
            // Only a merged parent breaks that, because its branch is going away regardless of how
            // aligned the two are — the pull request has to move off it.
            if (childHoldsParentHead && !parentMerged)
            {
                // Where that head came from is part of the answer, not a detail of how it was read
                // (Decisions Log #186). A repository that deletes head branches on
                // merge takes the parent's branch off origin at the merge itself, so the ordinary
                // reading of a just-merged parent whose merge no sweep has recorded yet is "aligned
                // with a head that now exists only as the pull request's own ref" — and a sentence
                // claiming the child is still built on a branch origin no longer has would be a
                // claim about a ref this look just established is gone.
                // Which of the two the branch read actually was decides the sentence, because it
                // lands in an audit field: a fetch that FAILED is not evidence origin has no such
                // branch, so the deletion is asserted only where the branch read came back Missing
                // (external review of this branch, 2026-09-13 — the same reading the
                // ParentUnresolvable arm above already makes, and AGENTS.md's never-guess rule).
                // The pull-request head is fetched on either read, so a failed branch fetch reaches
                // here with a head and no observation of where the branch went.
                string alignment = (pullRequestRead?.Commit, parentPullRequestNumber) switch
                {
                    (not null, { } resolvedFrom) when branchRead.Lookup == ParentHeadLookup.Missing =>
                        $"still built on the head GitHub keeps for pull request #{resolvedFrom} — origin no "
                        + $"longer has the branch {parentBranch} itself, and nothing on this platform's records "
                        + "says that pull request has merged yet — so there is nothing to replay this look",
                    (not null, { } resolvedFrom) =>
                        $"still built on the head GitHub keeps for pull request #{resolvedFrom}, which was read "
                        + $"because {branchRead.Detail} rather than because origin is known to have dropped the "
                        + $"branch {parentBranch}, and nothing on this platform's records says that pull request "
                        + "has merged yet — so there is nothing to replay this look",
                    _ => $"still built on {parentBranch}'s current head — nothing to replay",
                };
                return StackedParentObservation.Aligned(alignment);
            }

            // A merged parent's own onto is the project's base branch's own tip, not the parent's
            // old head — so alignment for a merged parent has to be judged against THAT commit,
            // fetched now and checked for containment before a boundary is ever chosen. A child
            // that already sits on it — because an earlier replay already landed, or because a fix
            // session rebased it there by hand — owes nothing to REPLAY: replaying from the parent's
            // head onto that tip would re-apply commits the base gained AFTER the parent merged
            // (another task's own merge, say) onto a branch that already has them, which conflicts
            // by construction rather than by anything genuinely unresolved. This is the 2026-09-14
            // shape (task 450b9d84): the child held both its merged parent's head and the base
            // branch's later tip, and the boundary computed below — the parent's head — replayed the
            // base's own newer commit right back onto itself. It still owes a RETARGET, though: see
            // StackedParentVerdict.ParentMergedAligned's own doc (independent pre-PR review, cycle
            // 1, conformance and adversarial lenses — the fix that first answered this state
            // answered it with plain Aligned and never retargeted at all).
            string mergedBaseTip = string.Empty;
            string? advancedMergedBoundary = null;
            if (parentMerged)
            {
                ParentHeadRead baseTipRead = await ReadRemoteBranchHeadAsync(
                    git, repositoryPath, project.BaseBranch, cancellationToken);
                if (baseTipRead.Commit is not { } candidateBaseTip)
                {
                    return StackedParentObservation.Unobservable(
                        $"the parent's pull request merged, but origin/{project.BaseBranch}'s own tip could not be "
                        + $"resolved ({baseTipRead.Detail}), so there is no observed commit for the replay to "
                        + "land on");
                }

                ProcessResult childHoldsBaseTipResult = await git(
                    "git",
                    ["merge-base", "--is-ancestor", candidateBaseTip, $"refs/heads/{childRun.Branch}"],
                    repositoryPath,
                    cancellationToken);
                if (childHoldsBaseTipResult.ExitCode is not (0 or 1))
                {
                    return StackedParentObservation.Unobservable(
                        $"git could not tell whether {project.BaseBranch}'s tip is contained in "
                        + $"{childRun.Branch}: " + FirstLine(childHoldsBaseTipResult.StandardError));
                }

                if (childHoldsBaseTipResult.ExitCode == 0)
                {
                    return StackedParentObservation.ParentMergedAligned(
                        parentBranch, candidateBaseTip,
                        $"the parent task's pull request merged, and {childRun.Branch} already sits on "
                        + $"{project.BaseBranch}'s own tip {Short(candidateBaseTip)} — nothing to replay, but "
                        + $"this pull request's base still names {parentBranch} and needs to move onto "
                        + $"{project.BaseBranch}");
                }

                mergedBaseTip = candidateBaseTip;

                // The child does not hold the base's CURRENT tip, but it may already hold a LATER
                // point on the base's own line than the last point this boundary can already vouch
                // for — the same 2026-09-14 shape one cycle further on (independent pre-PR review,
                // cycle 1, conformance and adversarial lenses): a fix session rebases the child onto
                // the base's tip at time T, and by the time this sweep looks, the base has moved
                // again to some T+1. Staying at the OLD point as the boundary regardless would
                // replay the base's own commits between T and that point right back onto
                // themselves — the identical conflict-by-construction this whole check exists to
                // rule out, just one base commit later. Advancing past a point is safe only once
                // THAT point is confirmed to be both still held by the child and actually ON the
                // base branch's own line: git merge-base between the base tip and the child can then
                // only return something at or after it, never behind it — a merge-base is always a
                // descendant of every other common ancestor.
                //
                // Two shapes reach here with such a point already in hand. A merged parent whose
                // head was never rewritten — a fast-forward or an ordinary merge commit — is vouched
                // for by the parent's own head, exactly as before: childHoldsParentHead is true, and
                // the check below confirms that head is on the base's own line. A REBASE or SQUASH
                // merge — GitHub's "rebase and merge" or "squash and merge" (GitHubPullRequestInspector.cs),
                // either of which lands the parent's work on the base under new SHAs even when nothing
                // else about it changed — never lands the parent's exact
                // head on the base at all, so childHoldsParentHead is false here for that shape on
                // every sweep, including an ordinary one where the child has already been rebased
                // past the parent once. There the run's own recorded fork point
                // (childRun.BaseCommit) is the point to vouch for instead — the same commit
                // ReviewEngine's own stacked checkpoint records here once it observes this exact
                // state (see that recording's own doc) — once it is confirmed the child still holds
                // it and it is now an ancestor of the base's fresh tip. Skipped where that record is
                // blank, or does not (yet) satisfy either check: nothing here is vouched for, so
                // nothing advances (independent pre-PR review, cycle 1, adversarial lens: gated on
                // childHoldsParentHead alone, every ordinary rebase-merge fell through to that
                // stale, never-updated record on every sweep after the child was first carried past
                // it, which that record no longer described — Unobservable forever rather than the
                // boundary this check exists to find).
                //
                // Where neither shape holds — a child still sitting entirely on the parent's own
                // untouched branch, never yet brought onto any point of the base's own line at
                // all — there is nothing to vouch for here: merge-base against the base's tip would
                // walk back to wherever the parent's branch first forked from it, resurrecting the
                // parent's own commits as this child's boundary (this type's own doc on why
                // merge-base is not used elsewhere here). That case falls through and the boundary
                // below stays the parent's own head, exactly as it always has.
                string? advanceAnchor = null;
                if (childHoldsParentHead)
                {
                    ProcessResult parentHeadOnBase = await git(
                        "git",
                        ["merge-base", "--is-ancestor", parentHead, mergedBaseTip],
                        repositoryPath,
                        cancellationToken);
                    if (parentHeadOnBase.ExitCode is not (0 or 1))
                    {
                        return StackedParentObservation.Unobservable(
                            $"git could not tell whether {parentBranch}'s head is contained in "
                            + $"{project.BaseBranch}'s own tip: " + FirstLine(parentHeadOnBase.StandardError));
                    }

                    if (parentHeadOnBase.ExitCode == 0)
                    {
                        advanceAnchor = parentHead;
                    }
                }
                else if (validatedBaseCommit.IsNotBlank())
                {
                    ProcessResult recordedInChild = await git(
                        "git",
                        ["merge-base", "--is-ancestor", validatedBaseCommit, $"refs/heads/{childRun.Branch}"],
                        repositoryPath,
                        cancellationToken);
                    if (recordedInChild.ExitCode is not (0 or 1))
                    {
                        return StackedParentObservation.Unobservable(
                            $"git could not tell whether this run's recorded fork point "
                            + $"{Short(validatedBaseCommit)} is contained in {childRun.Branch}: "
                            + FirstLine(recordedInChild.StandardError));
                    }

                    if (recordedInChild.ExitCode == 0)
                    {
                        ProcessResult recordedOnBase = await git(
                            "git",
                            ["merge-base", "--is-ancestor", validatedBaseCommit, mergedBaseTip],
                            repositoryPath,
                            cancellationToken);
                        if (recordedOnBase.ExitCode is not (0 or 1))
                        {
                            return StackedParentObservation.Unobservable(
                                $"git could not tell whether this run's recorded fork point "
                                + $"{Short(validatedBaseCommit)} is contained in {project.BaseBranch}'s own tip: "
                                + FirstLine(recordedOnBase.StandardError));
                        }

                        if (recordedOnBase.ExitCode == 0)
                        {
                            advanceAnchor = validatedBaseCommit;
                        }
                    }
                }

                // Neither shape above vouched for anything — the commonest reason being that
                // childRun.BaseCommit is stale rather than genuinely absent: nothing updates it when
                // a fix session or a human rebases this branch onto a rebase-merged parent's base tip
                // by hand, so a further base move before the next sweep looks leaves the record naming
                // a commit the branch may no longer contain (independent pre-PR review, cycle 1,
                // conformance lens — the 2026-09-14 shape one step further on: without this, the
                // sweep falls straight through to the stale-record boundary below, fails the
                // boundary-held check, and reads Unobservable forever, so the retarget this shape
                // still owes is never dispatched and no park ever tells a human either).
                //
                // The child's own history still answers this without any record: the point where the
                // PARENT's own (pre-rewrite) branch forked from the base is exactly the unsafe
                // fallback the "Where neither shape holds" paragraph above warns about — merge-base
                // against the base tip walking back to before the parent's commits even existed. A
                // point the child holds that is strictly PAST that fork point is trusted only once
                // the check below confirms it was reached by an actual rebase onto (some point of)
                // the base's own line, rather than by a hand merge of the base into the child, which
                // reaches the same "strictly past the fork" point without ever discarding the
                // child's stale pre-rewrite commits the way a rebase would (independent pre-PR
                // review, cycle 1, adversarial lens).
                //
                // Restricted to a child that does NOT hold the parent's own (pre-rewrite) head at
                // all (independent review, PR #380): childHoldsParentHead is exactly the "neither
                // shape holds" case the paragraph above already promises falls through to the
                // parent's own head below, and without this guard this block runs there too — a
                // child still sitting untouched on its parent's branch that ALSO happens to contain
                // some unrelated later base commit (a merge, a cherry-pick, anything landing a base
                // commit without a real rebase) reads that unrelated commit as liveCandidate and
                // advances the boundary past it, even though nothing here rebased the child past the
                // parent's own work at all.
                if (advanceAnchor is null && !childHoldsParentHead)
                {
                    ProcessResult originalForkPointResult = await git(
                        "git", ["merge-base", parentHead, mergedBaseTip], repositoryPath, cancellationToken);
                    if (originalForkPointResult.ExitCode == 0 && originalForkPointResult.StandardOutput.Trim() is
                        { } originalForkPoint && originalForkPoint.IsNotBlank())
                    {
                        ProcessResult liveCandidateResult = await git(
                            "git", ["merge-base", mergedBaseTip, $"refs/heads/{childRun.Branch}"], repositoryPath,
                            cancellationToken);
                        if (liveCandidateResult.ExitCode == 0 && liveCandidateResult.StandardOutput.Trim() is
                            { } liveCandidate && liveCandidate.IsNotBlank() && liveCandidate != originalForkPoint)
                        {
                            ProcessResult advancedPastFork = await git(
                                "git", ["merge-base", "--is-ancestor", originalForkPoint, liveCandidate],
                                repositoryPath, cancellationToken);
                            if (advancedPastFork.ExitCode == 0)
                            {
                                // A rebase leaves a strictly linear history behind it; a hand merge
                                // of the base into the child does not — it leaves exactly one merge
                                // commit whose other parent still carries the child's own stale
                                // pre-rewrite commits as ancestors, which a replay from liveCandidate
                                // would then re-apply (independent pre-PR review, cycle 1,
                                // adversarial lens). No merge commit between liveCandidate and the
                                // child's own tip is what actually distinguishes the two, so it is
                                // what gates trust here rather than "strictly past the fork" alone.
                                ProcessResult mergeCommitsSinceCandidate = await git(
                                    "git",
                                    ["rev-list", "--merges", "--count",
                                        $"{liveCandidate}..refs/heads/{childRun.Branch}"],
                                    repositoryPath, cancellationToken);
                                if (mergeCommitsSinceCandidate.ExitCode != 0)
                                {
                                    return StackedParentObservation.Unobservable(
                                        $"git could not tell whether {childRun.Branch} reached "
                                        + $"{Short(liveCandidate)} by rebase or by merge: "
                                        + FirstLine(mergeCommitsSinceCandidate.StandardError));
                                }

                                if (mergeCommitsSinceCandidate.StandardOutput.Trim() == "0")
                                {
                                    advanceAnchor = liveCandidate;
                                }
                            }
                        }
                    }
                }

                if (advanceAnchor is not null)
                {
                    ProcessResult advanced = await git(
                        "git",
                        ["merge-base", mergedBaseTip, $"refs/heads/{childRun.Branch}"],
                        repositoryPath,
                        cancellationToken);
                    if (advanced.ExitCode != 0 || advanced.StandardOutput.Trim().IsBlank())
                    {
                        return StackedParentObservation.Unobservable(
                            $"git could not find the furthest commit of {project.BaseBranch} that "
                            + $"{childRun.Branch} already contains: " + FirstLine(advanced.StandardError));
                    }

                    advancedMergedBoundary = advanced.StandardOutput.Trim();
                }
            }

            // The boundary. Directly observed wherever it can be: a child that CONTAINS the
            // parent's current head — which only reaches here when the parent merged — was not
            // rewritten out from under, and holding the parent's whole branch means that head IS
            // the highest parent commit on the child's own line, UNLESS the check just above found
            // the child already carries the base branch's own line further still, in which case that
            // later commit is the true highest one and is preferred. Either is preferred over the
            // record even when there is one (independent pre-PR review, cycle 1, adversarial lens):
            // the record is this run's fork point as it was at dispatch, and a rebase that moves the
            // branch afterwards leaves it naming a commit the branch may no longer contain — a
            // replay from a stale upstream re-applies the parent's commits onto the base instead of
            // dropping them, the exact duplication this boundary exists to prevent. An observed
            // commit that is currently true beats a recorded one that was.
            //
            // Only a parent that moved WITHOUT merging falls back to the record, and it has to:
            // the parent's head is no longer on the child's line at all there, so git has nothing
            // left to read the boundary from — merge-base gets it wrong for exactly this case
            // (this type's own doc). A child whose run recorded no fork point either is admitted
            // as unobservable rather than replayed on a guess.
            string boundary = advancedMergedBoundary ?? (childHoldsParentHead
                ? parentHead
                : validatedBaseCommit);
            if (boundary.IsBlank())
            {
                return StackedParentObservation.Unobservable(
                    $"{parentBranch} has moved, but this run recorded no fork point of its own, so the commit a "
                    + "replay would drop the parent's work at is unobserved rather than assumed");
            }

            // The record is checked against the branch before it is trusted (adversarial review,
            // cycle 4). For a StackReplay run that field is a dispatch-time PREDICTION rather than
            // an observation — RunLauncher records the commit the replay was told to land on as the
            // new run's BaseCommit before the session has performed the rebase — so a replay that
            // ends without landing (its own prompt sanctions `git rebase --abort` on a conflict it
            // cannot honestly resolve, and the no-op push then succeeds) leaves a recorded fork
            // point the branch never reached. Replaying from it would hand the next session a range
            // that still contains the parent's own commits and tell it those are this task's work —
            // the exact duplication this boundary exists to prevent, in a mechanical session no
            // reviewer reads. Unobservable is the honest answer; the next sweep asks again, and a
            // replay that does land makes the record true.
            if (!childHoldsParentHead)
            {
                ProcessResult boundaryHeld = await git(
                    "git",
                    ["merge-base", "--is-ancestor", boundary, $"refs/heads/{childRun.Branch}"],
                    repositoryPath,
                    cancellationToken);
                if (boundaryHeld.ExitCode != 0)
                {
                    return StackedParentObservation.Unobservable(
                        boundaryHeld.ExitCode == 1
                            ? $"{parentBranch} has moved, but {childRun.Branch} does not contain the fork point "
                              + $"{Short(boundary)} this run recorded — a replay from a commit the branch never "
                              + "landed on would carry the parent's own work as this task's, so the boundary is "
                              + "unobserved rather than assumed"
                            : $"git could not tell whether {childRun.Branch} contains the fork point "
                              + $"{Short(boundary)} this run recorded: " + FirstLine(boundaryHeld.StandardError));
                }
            }
            if (parentMerged)
            {
                // Fetched and checked for containment above, before the boundary was chosen — never
                // re-fetched here, so this arm and that check can never read the base tip
                // differently.
                return new StackedParentObservation(
                    StackedParentVerdict.ParentMerged, parentBranch, boundary, mergedBaseTip,
                    $"the parent task's pull request merged, so this pull request's base moves from "
                    + $"{parentBranch} to {project.BaseBranch} and its own commits replay from {Short(boundary)} "
                    + $"onto {Short(mergedBaseTip)}");
            }

            // "Moved to a head this branch does not contain" is the whole of what was observed, and
            // the only honest account of it: --is-ancestor's exit 1 is returned identically by a
            // force-pushed review lap and by an ordinary commit appended since this branch was cut
            // (an append-style project's checks-fix lap), and nothing here read a reflog that could
            // tell them apart. This detail becomes the reopen's recorded reason and any later park's
            // obstruction summary, so a force-push asserted here would be an unobserved fact in an
            // audit field (AGENTS.md's never-guess rule; independent pre-PR review, 2026-09-07,
            // adversarial lens). The replay is the same operation either way.
            return new StackedParentObservation(
                StackedParentVerdict.ParentMoved, parentBranch, boundary, parentHead,
                $"the parent branch {parentBranch} has moved to a head {childRun.Branch} does not contain — a "
                + "force-pushed review lap, or commits appended since this branch was cut — so this branch's own "
                + $"commits replay from {Short(boundary)} onto that new head {Short(parentHead)}");
        }
        catch (TimeoutException exception)
        {
            // The same stance every other direct-git path in closeout takes on a deadline: this
            // sweep learned nothing, and the next one asks again. Letting it escape would skip the
            // outcome the caller records and abandon the rest of this run's inspection.
            logger.LogWarning(
                exception,
                "Run {RunId}: a git call exceeded its deadline observing the stacked parent branch {ParentBranch}",
                childRun.Id, parentBranch);
            return StackedParentObservation.Unobservable(
                $"a git call exceeded its deadline reading {parentBranch}, so nothing was observed this sweep");
        }
        finally
        {
            if (fetchedRef is not null)
            {
                await DeleteRefBestEffortAsync(git, repositoryPath, fetchedRef, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Why one look for a head produced no commit — an unpersisted in-process outcome, so an enum
    /// is right here (TASK-MODEL.md §8).
    /// </summary>
    internal enum ParentHeadLookup
    {
        /// <summary>A commit was read.</summary>
        Resolved,

        /// <summary>The remote answered, and it has no such ref — git said so in as many words.</summary>
        Missing,

        /// <summary>The look itself failed, so nothing was observed either way.</summary>
        ReadFailed,
    }

    /// <summary>
    /// One look for a head: the commit when there is one, and an account of why not when there
    /// isn't. The <see cref="Lookup"/>/<see cref="Commit"/> pair is what lets
    /// <see cref="ObserveAsync"/> tell <see cref="StackedParentVerdict.ParentUnresolvable"/> — a
    /// ref the remote does not have — from <see cref="StackedParentVerdict.Unobservable"/>, a read
    /// that could not be made; collapsing both to a bare null is what let a network blip park a
    /// checkpoint on the claim that no parent head exists (independent pre-PR review, cycle 1,
    /// conformance lens). Internal, alongside <see cref="ReadRemoteBranchHeadAsync"/> itself: the
    /// seam a test asserts the branch-name predicate and the fetch's own <c>--</c> against, without
    /// a real repository.
    /// </summary>
    /// <param name="Commit">Non-null exactly when <paramref name="Lookup"/> is <see cref="ParentHeadLookup.Resolved"/>.</param>
    /// <param name="Detail">Why there is no commit, as a clause a caller's own sentence can carry. Empty on a resolved read.</param>
    internal sealed record ParentHeadRead(ParentHeadLookup Lookup, string? Commit, string Detail)
    {
        public static ParentHeadRead Resolved(string commit) =>
            new(ParentHeadLookup.Resolved, commit, string.Empty);

        public static ParentHeadRead Missing(string detail) => new(ParentHeadLookup.Missing, null, detail);

        public static ParentHeadRead ReadFailed(string detail) => new(ParentHeadLookup.ReadFailed, null, detail);
    }

    /// <summary>
    /// Whichever look failed to read, or null when both of them answered — the discriminator
    /// between <see cref="StackedParentVerdict.Unobservable"/> and
    /// <see cref="StackedParentVerdict.ParentUnresolvable"/>. The branch's own look is preferred
    /// when both failed, since it is the ref this child is actually built on.
    /// </summary>
    private static ParentHeadRead? FailedRead(ParentHeadRead branchRead, ParentHeadRead? pullRequestRead) =>
        (branchRead, pullRequestRead) switch
        {
            ({ Lookup: ParentHeadLookup.ReadFailed }, _) => branchRead,
            (_, { Lookup: ParentHeadLookup.ReadFailed }) => pullRequestRead,
            _ => null,
        };

    /// <summary>
    /// Whether a failed <c>git fetch</c> said the remote has no such ref, in git's own words.
    /// That message is the one observation that separates "there is nothing there to fetch" from
    /// "the fetch could not be made" — an unreachable host, an expired credential, a killed
    /// transfer — and the two are different facts carrying different verdicts. Anything git says
    /// that this does not recognise counts as the read failing rather than the ref missing, which
    /// is the direction that proceeds instead of parking a run on an unobserved claim.
    /// </summary>
    private static bool NamesAMissingRemoteRef(string? standardError) =>
        standardError.IsNotBlank()
        && standardError.Contains("couldn't find remote ref", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="branch"/>'s tip on origin, freshly fetched — and, when there is no tip to
    /// return, whether that is because origin has no such branch or because the fetch could not be
    /// made at all (see <see cref="ParentHeadRead"/>).
    /// </summary>
    /// <param name="logger">
    /// Optional, and every direct caller in this class's own production code passes it: a refusal
    /// below is otherwise returned as data only, never reported anywhere an operator would see it
    /// (independent pre-PR review, cycle 1, conformance lens). Null in this method's own direct
    /// tests, which assert the returned <see cref="ParentHeadRead"/> rather than a log line, and in
    /// the two calls in this class that read <c>project.BaseBranch</c> — a locally configured
    /// value, never one carried by a replicated event, so there is nothing about its refusal worth
    /// naming an event for.
    /// </param>
    /// <param name="taskId">The task to name in the log line, alongside <paramref name="carryingEvent"/>.</param>
    /// <param name="carryingEvent">
    /// Which event actually carried <paramref name="branch"/> onto this platform's own records, in
    /// a clause the log line can quote directly.
    /// </param>
    internal static async Task<ParentHeadRead> ReadRemoteBranchHeadAsync(
        ProcessRunner git, string repositoryPath, string branch, CancellationToken cancellationToken,
        ILogger? logger = null, Guid? taskId = null, string? carryingEvent = null)
    {
        // childRun.BaseBranch (a local parent's own branch, or a remote parent's HeadBranch read
        // off GitHub) reaches this method without ever passing through BranchNameTemplate.Render,
        // so it is checked here, at the point it becomes a git argument (security review idea
        // 6be68ee2, process-injection finding 2), rather than trusted because some earlier step
        // rendered a template. Treated the same as any other read this method could not make: the
        // sweep asks again, and an illegal value never becomes legal by asking again, so this is a
        // permanent Unobservable in practice rather than a transient one — the honest answer
        // either way, since nothing here guesses.
        if (!GitArgumentValidation.IsLegalBranchName(branch, out string? refusalReason))
        {
            string printable = GitArgumentValidation.Printable(branch);
            logger?.LogWarning(
                "Task {TaskId}: refusing to run git against {Event} '{Branch}' — {Reason}",
                taskId, carryingEvent ?? "an inbound branch", printable, refusalReason);
            return ParentHeadRead.ReadFailed(
                $"'{printable}' is not a legal branch name ({refusalReason}), so it was never handed to git");
        }

        // `--` stops a value shaped like `--upload-pack=...` from being read as an option, but NOT
        // a value shaped like `+refs/heads/main:refs/heads/injected`, which git still reads as a
        // refspec even after it — the predicate above is the actual defence against that, and `--`
        // only closes the option-injection half of the same hazard (security review idea 6be68ee2,
        // process-injection finding 2, verified against git 2.55 in a scratch repository).
        ProcessResult fetch = await git("git", ["fetch", "origin", "--", branch], repositoryPath, cancellationToken);
        if (fetch.ExitCode != 0)
        {
            return NamesAMissingRemoteRef(fetch.StandardError)
                ? ParentHeadRead.Missing($"origin has no branch {branch}")
                : ParentHeadRead.ReadFailed(
                    $"origin/{branch} could not be fetched: {FirstLine(fetch.StandardError)}");
        }

        ProcessResult head = await git(
            "git", ["rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{branch}^{{commit}}"],
            repositoryPath, cancellationToken);

        // The fetch succeeded, which is origin confirming it has the branch, so a tracking ref
        // that then will not resolve to a commit is this repository failing to answer — never
        // evidence the branch is gone.
        return head.ExitCode == 0 && head.StandardOutput.Trim().IsNotBlank()
            ? ParentHeadRead.Resolved(head.StandardOutput.Trim())
            : ParentHeadRead.ReadFailed(
                $"origin/{branch} was fetched but its tracking ref would not resolve to a commit");
    }

    /// <summary>
    /// The parent pull request's own head commit, fetched into <paramref name="destinationRef"/>
    /// from <c>refs/pull/&lt;n&gt;/head</c> — the ref GitHub keeps after the branch itself is
    /// deleted, which is the whole reason this fallback exists (the same ref
    /// <c>CreatePrReviewCheckoutAsync</c> already relies on). Reports a missing ref apart from a
    /// failed fetch for the reason <see cref="ReadRemoteBranchHeadAsync"/> does.
    /// </summary>
    private static async Task<ParentHeadRead> ReadPullRequestHeadAsync(
        ProcessRunner git, string repositoryPath, int pullRequestNumber, string destinationRef,
        CancellationToken cancellationToken)
    {
        ProcessResult fetch = await git(
            "git",
            ["fetch", "--force", "origin", $"refs/pull/{pullRequestNumber}/head:{destinationRef}"],
            repositoryPath,
            cancellationToken);
        if (fetch.ExitCode != 0)
        {
            return NamesAMissingRemoteRef(fetch.StandardError)
                ? ParentHeadRead.Missing($"origin has no head ref for pull request #{pullRequestNumber}")
                : ParentHeadRead.ReadFailed(
                    $"pull request #{pullRequestNumber}'s own head ref could not be fetched: "
                    + FirstLine(fetch.StandardError));
        }

        ProcessResult head = await git(
            "git", ["rev-parse", "--verify", "--quiet", $"{destinationRef}^{{commit}}"],
            repositoryPath, cancellationToken);
        return head.ExitCode == 0 && head.StandardOutput.Trim().IsNotBlank()
            ? ParentHeadRead.Resolved(head.StandardOutput.Trim())
            : ParentHeadRead.ReadFailed(
                $"pull request #{pullRequestNumber}'s head ref was fetched but would not resolve to a commit");
    }

    private async Task DeleteRefBestEffortAsync(
        ProcessRunner git, string repositoryPath, string reference, CancellationToken cancellationToken)
    {
        try
        {
            await git("git", ["update-ref", "-d", reference], repositoryPath, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogDebug(
                exception, "Could not delete the temporary ref {Ref} in {Repository}", reference, repositoryPath);
        }
    }

    /// <summary>
    /// Which door out of its own lifecycle the parent took, in a clause a park message can carry.
    /// Deliberately not <c>TaskDependency.DescribeDeath</c>, which is written for a dependent that
    /// has not dispatched yet and whose only lever is "revise this task's dependencies": a child
    /// already holding a branch of its own has other options, and the park that quotes this one
    /// names them itself. Only ever called once <see cref="StackedEdgeRules.IsDead(Guid?, TaskDependency)"/>
    /// has said the parent is dead, so the final arm is that rule's own third arm rather than a
    /// guess at anything unobserved.
    /// </summary>
    private static string DescribeParentDeath(TaskDependency parent) =>
        parent.State == TaskState.Abandoned
            ? "it was abandoned, which is a dead end by design"
            : parent.State == TaskState.Failed
                ? "it ended Failed, which waits on a human decision (retry, resolve, or abandon) before its "
                  + "branch means anything"
                : "it reads Done having never delivered a pull request that can merge — its own was observed "
                  + "closed without merging, or it never opened one";

    private static string Short(string commit) => commit.Length > 8 ? commit[..8] : commit;

    private static string FirstLine(string? text) =>
        text.IsBlank() ? "no output" : text.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
}
