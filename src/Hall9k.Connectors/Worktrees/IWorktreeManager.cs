using Hall9k.Domain.Features.Project;

namespace Hall9k.Connectors.Worktrees;

/// <summary>
/// Everything the branch a fresh run works on is cut from. <paramref name="BranchNameTemplate"/>
/// is the project's own convention and <paramref name="ExternalReference"/> the task's linked item
/// (<c>jira:PROJ-123</c>, <c>github:owner/repo#42</c>, or null) — both are carried rather than
/// looked up, because the branch name is rendered exactly once, here, and every consumer
/// afterwards reads the name recorded on <c>RunDispatched</c>.
/// </summary>
public sealed record WorktreeRequest(
    string RepositoryPath,
    /// <summary>
    /// The branch this run's work is cut from. The project's own base branch for every ordinary
    /// run; a stacked child's parent branch instead (task: a stacked pull-request edge exists as
    /// an explicit opt-in dependency), which is why this is a caller-resolved value rather than
    /// something read from the project here.
    /// </summary>
    string BaseBranch,
    Guid TaskId,
    Guid RunId,
    string Objective,
    BranchNameTemplate BranchNameTemplate,
    string? ExternalReference);

/// <summary>Follow-up runs resume the task's existing pull-request branch — no new branch is cut.</summary>
public sealed record FollowUpWorktreeRequest(
    string RepositoryPath,
    string Branch,
    Guid TaskId,
    Guid RunId);

/// <summary>
/// A pr-review task's read-only target: someone else's pull request, fetched fresh at every
/// dispatch (retry included) rather than resumed — nothing is ever committed into it, so
/// there is nothing to preserve between attempts the way a follow-up's own branch is.
/// </summary>
public sealed record PrReviewWorktreeRequest(
    string RepositoryPath,
    int PullRequestNumber,
    Guid TaskId,
    Guid RunId,
    /// <summary>
    /// The head commit a safe pre-flight verdict was judged against (idea 6be68ee2, finding 1,
    /// phase two), checked against the tracking ref this fetch actually observes — GitHub's own
    /// read (<c>PullRequestFacts.HeadRefOid</c>) and this checkout's own fetch of
    /// <c>refs/pull/&lt;n&gt;/head</c> are two separate observations that can disagree if the head
    /// moved in between. Null or blank both skip the check entirely
    /// (<c>GitWorktreeManager</c> reads it with <c>IsNotBlank</c>, not a null check alone) — every
    /// caller outside the daemon's own pre-flight-gated dispatch, such as <c>h9k pr review</c>'s
    /// interactive checkout, which never runs the pre-flight at all. The mention follow-up is not
    /// one of these: it passes <c>facts.HeadRefOid</c> the same as the ordinary pr-review dispatch
    /// does, since it runs through the identical pre-flight gate (<c>RunLauncher.EnsurePrReviewPreflightSafeAsync</c>).
    /// </summary>
    string? ExpectedHeadOid = null,
    /// <summary>
    /// The pull request's base branch name (<c>main</c>, not <c>origin/main</c>). When set, the commit
    /// the checkout's <c>origin/&lt;base&gt;</c> names is pinned in the project's repository for the
    /// checkout's lifetime, so a force-pushed or deleted base cannot take it away. Null skips the pin.
    /// </summary>
    string? BaseBranch = null);

/// <summary>
/// A checkout a run works in. <paramref name="StartPoint"/> is the ref the branch was cut from as
/// this manager named it (<c>origin/main</c>, or the branch itself when it was resumed rather than
/// cut). <paramref name="StartPointCommit"/> is that ref resolved to a commit at the moment of the
/// cut — the branch's fork point, observed when it was true.
/// <para>
/// A commit and not just the ref, because a ref stops naming that point the moment it moves: a
/// stacked child's replay onto a force-pushed parent needs the head the child was actually built
/// on, and <c>git merge-base</c> cannot recover it — a force-push rewrites the shared history, so
/// the merge base collapses back to the base branch and a replay from there re-applies the parent's
/// OLD commit against its new one (verified in a scratch repository: it conflicts on the parent's
/// own content). Empty when nothing was resolved: a resumed branch has no fresh cut to report, and
/// a rev-parse that could not be read is admitted as unknown rather than guessed at (AGENTS.md).
/// </para>
/// </summary>
public sealed record Worktree(string Path, string Branch, string StartPoint, string StartPointCommit = "");

/// <summary>
/// What a refresh of a long-lived reading checkout actually managed. <paramref name="Detail"/>
/// is a sentence for a log line, and it never claims more than was observed: an unreachable
/// remote or a checkout that could not be fast-forwarded says so, rather than being folded into
/// silence that reads as "up to date".
/// </summary>
public sealed record CheckoutRefresh(bool UpToDate, string Detail);

// Unsealed, against this repo's own seal-by-default rule, for exactly three subclasses:
// BranchGoneException, PullRequestHeadMovedException and OriginUnreachableException below. Every
// catch site that wants "anything the worktree layer could not do" still reads WorktreeException
// and keeps catching all of them.
public class WorktreeException(string message) : Exception(message);

/// <summary>
/// The one <see cref="WorktreeException"/> a caller can act on rather than only report: the branch
/// it asked to resume exists neither locally nor on origin, so there are no artifacts left to
/// resume and a fresh cut from the base branch loses nothing. Distinct from the base type because
/// every OTHER failure <see cref="IWorktreeManager.CheckoutExistingAsync"/> can raise — a
/// <c>worktree add</c> that failed, an unreadable repository, a lock directory that vanished — is
/// a machine that could not do the job, where starting over would discard work that is genuinely
/// still there. A fetch that failed counts as one of those: origin was never actually read, so its
/// silence about the branch says nothing, and <see cref="IWorktreeManager.CheckoutExistingAsync"/>
/// raises <see cref="OriginUnreachableException"/> there rather than this one.
/// <para>
/// Origin incident (2026-09-19 14:33 and 14:35 EDT, task a56cf16e, runs 01a0baf1 and 01a0baf3):
/// <c>h9k task take --force</c> pulled a task off a Mac node whose run had built for eleven minutes
/// without ever pushing, and both retries on the taking node failed at launch on a branch that had
/// never left the Mac. Nothing was abandoned by starting clean there — nothing had arrived in the
/// first place — so the loud failure Decisions Log #224 gives a foreign-node resume is now scoped
/// to the failures that really do mean lost work, and this one starts the retry clean instead.
/// </para>
/// </summary>
public sealed class BranchGoneException(string branch, string message) : WorktreeException(message)
{
    /// <summary>The branch that is on neither side, carried apart from the message so a caller can name it without parsing prose.</summary>
    public string Branch { get; } = branch;
}

/// <summary>
/// A safe pre-flight verdict's own judged head oid (idea 6be68ee2, finding 1, phase two) does not
/// match the commit this checkout's own fetch of <c>refs/pull/&lt;n&gt;/head</c> actually observed
/// — GitHub's own read at pre-flight time and this fetch are two separate observations of the same
/// pull request, and a caller must run a fresh pre-flight against <see cref="ObservedHeadOid"/>
/// rather than proceed with a checkout the verdict was never actually about.
/// </summary>
public sealed class PullRequestHeadMovedException(string expectedHeadOid, string observedHeadOid, string message)
    : WorktreeException(message)
{
    /// <summary>The oid the pre-flight verdict was judged against.</summary>
    public string ExpectedHeadOid { get; } = expectedHeadOid;

    /// <summary>The oid this checkout's own fetch actually observed.</summary>
    public string ObservedHeadOid { get; } = observedHeadOid;
}

/// <summary>
/// A checkout that needed origin and could not read it: the fetch of a pull request's head
/// (<see cref="IWorktreeManager.CreatePrReviewCheckoutAsync"/>), or the fetch that decides whether
/// a branch this node does not hold still exists on origin (<see cref="IWorktreeManager.CheckoutExistingAsync"/>).
/// Typed so a caller can tell "git said no" from "git could not be asked" without parsing prose,
/// but it does not itself say whether the failure was a passing network error: that is
/// <see cref="GitNetworkFailure.IsTransient"/>'s question, asked of <see cref="GitError"/>, because a
/// fetch can also fail for a reason waiting will not fix (no such ref, authentication refused).
/// Derives from <see cref="WorktreeException"/> so every catch that already takes the base type,
/// including the own-node retry's start-clean fallback, keeps taking this one unchanged.
/// </summary>
public sealed class OriginUnreachableException(string gitError, string message) : WorktreeException(message)
{
    /// <summary>Git's own error text for the failed fetch, carried apart from the message so a caller can classify and quote it.</summary>
    public string GitError { get; } = gitError;
}

/// <summary>
/// One worktree per run, siblings of the repository (Decisions Log #4). The executor
/// consumes this seam; nothing here spawns agents.
/// </summary>
public interface IWorktreeManager
{
    Task<Worktree> CreateAsync(WorktreeRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Puts an EXISTING branch into a usable worktree (follow-up runs on a task's PR
    /// branch). Worktrees are retained through closeout (Decisions Log #21), so the
    /// branch is usually still checked out in the previous run's worktree — that worktree
    /// is reused as-is. Otherwise: a fresh worktree on the local branch, fast-forwarded
    /// to origin when it moved ahead; recreated from origin when only the remote still
    /// has it (the other-node and purged-artifact cases).
    /// </summary>
    Task<Worktree> CheckoutExistingAsync(FollowUpWorktreeRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// A read-only, detached checkout of a pull request's head commit (<c>refs/pull/&lt;n&gt;/head</c>,
    /// which GitHub exposes on the base repository regardless of whether the pull request is
    /// from a fork — no second remote needed either way). No local branch is created, so there
    /// is nothing here a session could accidentally push.
    /// <para>
    /// The checkout is a standalone clone, not a worktree of the project's repository
    /// (<see cref="PrReviewCheckoutPlan"/>): a repository of its own with a real <c>.git</c>
    /// directory, borrowing the project's objects, holding every remote-tracking ref and tag the
    /// project's repository holds, and with no remote and no hooks. A review session can therefore
    /// run read-only git against any revision of any file. Build and fix worktrees are unchanged.
    /// </para>
    /// <para>
    /// A creation that fails partway leaves no directory behind.
    /// </para>
    /// </summary>
    Task<Worktree> CreatePrReviewCheckoutAsync(PrReviewWorktreeRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a worktree (force — done worktrees may hold build debris). The branch survives.
    /// A standalone review checkout (<see cref="CreatePrReviewCheckoutAsync"/>) is deleted as a
    /// directory, and only when it sits directly beside <paramref name="repositoryPath"/> and is
    /// provably one of its own; any other path is left to <c>git worktree remove</c>, which refuses
    /// what is not a linked worktree, so the repository and its other worktrees are never touched.
    /// </summary>
    Task RemoveAsync(string repositoryPath, string worktreePath, CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort deletion of the remote-tracking ref <see cref="CreatePrReviewCheckoutAsync"/>
    /// fetched a reviewed pull request's head into (adversarial review, cycle 1): nothing else
    /// ever removes it, so a project used for routine pr-review work would otherwise accumulate
    /// one permanent <c>refs/remotes/origin/pr-review/&lt;n&gt;</c> ref per pull request ever
    /// reviewed, and — worse than the clutter — the accumulation collides with a real branch
    /// literally named <c>pr-review</c> ever appearing on origin, which the ordinary tracking-ref
    /// fetch cannot create alongside a same-named directory of numbered refs. Call only after the
    /// worktree that held the ref detached is already removed.
    /// </summary>
    Task DeletePrReviewTrackingRefAsync(string repositoryPath, int pullRequestNumber, CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort deletion of a task branch everywhere it lingers after its pull request
    /// merged: the local branch (git branch -D — PRs land via rebase merge, so the tip is
    /// never an ancestor of the base branch; the merged-PR signal the caller observed is
    /// the justification), the remote branch (when the merge did not already delete it, and
    /// when <paramref name="readRemoteDeletion"/> says that deletion is this platform's to make),
    /// and stale remote-tracking refs (git fetch --prune). Call only after the branch's
    /// worktree is removed — a checked-out branch cannot be deleted.
    /// <para>
    /// <paramref name="readRemoteDeletion"/> is the caller's decision, never inferred here: the whole
    /// sequence is <see cref="MergedBranchCleanup.Plan"/>, and why a repository that deletes head
    /// branches on merge must be left to make the remote deletion itself is that type's own doc
    /// (Decisions Log #186). Either withheld value leaves the branch on origin and still runs the
    /// local deletion and the prune.
    /// </para>
    /// <para>
    /// It is a read rather than a value because the wait for the repository lock has no bound, and a
    /// pull request opened on the branch during that wait would be closed by a push that trusted an
    /// answer from before it. This method runs it once, holding the lock and before any git call. It
    /// must not take the repository lock itself, which is not reentrant. If it throws, nothing is
    /// deleted.
    /// </para>
    /// </summary>
    Task DeleteBranchEverywhereAsync(
        string repositoryPath,
        string branch,
        Func<CancellationToken, Task<RemoteBranchDeletionOwner>> readRemoteDeletion,
        CancellationToken cancellationToken);

    /// <summary>Startup sweep: collect worktree records orphaned by crashes.</summary>
    Task PruneAsync(string repositoryPath, CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort fast-forward of a checkout a session is about to READ, rather than one it is
    /// about to work in: the home's <c>repo/dev</c>, cut once by <c>h9k project init</c> and
    /// otherwise never touched. A session is spawned there to read the project's own rules, so a
    /// checkout months behind the remote answers with rules nobody uses any more.
    /// <para>
    /// Fast-forward only, and never throws: a reading session running against slightly old code
    /// is worth far more than one refused because the remote was unreachable. What it did or
    /// could not do comes back in the result so the caller can say it out loud, which is the
    /// half that actually matters — the defect this exists for was a stale checkout that nothing
    /// reported (Decisions Log #76).
    /// </para>
    /// <para>
    /// The repository to fetch is resolved from the checkout itself rather than taken as an
    /// argument, because the two can disagree and only one of them is the one the checkout reads:
    /// <c>repo/dev</c> is a worktree of the home's bare clone, while the project's recorded
    /// repository path may still name somewhere else entirely (<c>--keep-repo-path</c>,
    /// <c>h9k project set --repo</c>). A caller cannot pair them wrongly if it never pairs them.
    /// </para>
    /// <para>
    /// Internally takes both locks: the repository lock for the fetch (shared refs, not this
    /// checkout's own tree), and — nested inside it — <see cref="AcquireCheckoutLockAsync"/>'s own
    /// checkout lock around the rev-list and fast-forward that actually read and mutate
    /// <paramref name="checkoutPath"/>. That second acquisition is what keeps this call mutually
    /// exclusive with a gate command a caller is running in the identical checkout under its own
    /// <see cref="AcquireCheckoutLockAsync"/> hold; for a linked worktree the two locks resolve to
    /// different files, so without it this refresh could rewrite the tree out from under a gate
    /// spawn already reading it (independent pre-PR review, cycle 3, conformance and adversarial
    /// lenses, both high). A caller never needs to acquire either lock itself before calling this.
    /// </para>
    /// </summary>
    Task<CheckoutRefresh> RefreshReadingCheckoutAsync(
        string checkoutPath, string branch, CancellationToken cancellationToken);

    /// <summary>
    /// The same in-process-and-cross-process repository lock every method above already takes
    /// before touching a repository (Decisions Log #4, adversarial review cycle 4), exposed for a
    /// caller that runs git directly against the repository rather than through one of the
    /// operations above — closeout's mechanical rebase fast path, which fetches and rebases in a
    /// retained worktree with no worktree add/remove of its own to route through them. Dispose the
    /// result to release it.
    /// </summary>
    Task<IAsyncDisposable> AcquireRepositoryLockAsync(string repositoryPath, CancellationToken cancellationToken);

    /// <summary>
    /// A narrower lock than <see cref="AcquireRepositoryLockAsync"/>: scoped to exactly
    /// <paramref name="checkoutPath"/>'s own git-dir rather than the repository's shared
    /// git-common-dir, so it serializes command spawns against that one checkout only, never
    /// against <c>git worktree add</c>/<c>remove</c> for every other worktree the repository has
    /// (independent pre-PR review, cycle 1, adversarial lens, medium: a clean-base comparison
    /// budgeted off a gate's own recorded duration can now hold a lock for as long as that gate
    /// takes to run — up to <c>VerifyGateTimeout</c>, not the old fixed five-minute cap — and
    /// <see cref="AcquireRepositoryLockAsync"/> would have held that span against every other
    /// run's own worktree creation and closeout's own worktree removal on the same project, not
    /// just against the checkout the gate actually runs in). For a linked worktree this resolves
    /// to a directory unique to it; for a bare clone or an ordinary, non-worktree checkout it
    /// falls back to the same directory <see cref="AcquireRepositoryLockAsync"/> would use, since
    /// there the two scopes are identical anyway. Every caller that spawns a gate command
    /// directly against one checkout (a clean-base comparison, <c>h9k task verify</c>,
    /// <c>h9k project set --verify</c>) must use this lock rather than
    /// <see cref="AcquireRepositoryLockAsync"/> — all three share the identical checkout, and
    /// mixing lock scopes between them would let two of their gate spawns race the same
    /// checkout's build output unguarded, the exact corruption
    /// <see cref="AcquireRepositoryLockAsync"/> was first reused here to prevent. Dispose the
    /// result to release it.
    /// </summary>
    Task<IAsyncDisposable> AcquireCheckoutLockAsync(string checkoutPath, CancellationToken cancellationToken);
}
