using Hall9k.Domain.Shared.ValueObjects;

namespace Hall9k.Connectors.Worktrees;

/// <summary>
/// Who deletes a merged pull request's head branch from origin — an unpersisted in-process
/// decision, so an enum is right here (TASK-MODEL.md §8).
/// </summary>
public enum RemoteBranchDeletionOwner
{
    /// <summary>
    /// This platform pushes the deletion itself, wherever the repository's own setting reads false
    /// or could not be read. Both cleanup sites settle for this only once the provider has shown no
    /// open pull request based on the branch; otherwise they answer with one of the two withheld values.
    /// </summary>
    Daemon,

    /// <summary>
    /// GitHub deletes it, because the repository has automatic head-branch deletion turned on
    /// (<c>delete_branch_on_merge</c>), and only GitHub's OWN deletion retargets the open pull
    /// requests stacked on that branch — a raw <c>git push --delete</c> closes them instead
    /// (Decisions Log #186).
    /// </summary>
    GitHub,

    /// <summary>
    /// Nobody: the deletion would have been this platform's, but an open pull request is based on
    /// the branch and the push would close it. The branch stays on origin for a person to delete.
    /// </summary>
    WithheldForOpenPullRequest,

    /// <summary>
    /// Nobody: the deletion would have been this platform's, but the open pull requests based on the
    /// branch could not be read. The branch stays on origin for a person to delete.
    /// </summary>
    WithheldForUnreadPullRequests,
}

/// <summary>
/// Which git call one step of the cleanup is, so the caller executing the plan can give each its
/// own reading of a nonzero exit without re-deriving the sequence. Unpersisted, in-process, so an
/// enum for the same reason <see cref="RemoteBranchDeletionOwner"/> is one.
/// </summary>
public enum MergedBranchCleanupStage
{
    /// <summary>
    /// <c>git branch -D</c>. Forced, not <c>-d</c>: pull requests land via rebase merge, so the
    /// branch tip is never an ancestor of the base branch, and the caller's merged-PR observation
    /// is the justification.
    /// </summary>
    DeleteLocalBranch,

    /// <summary>
    /// <c>git remote get-url origin</c> — the probe that tells a repository with a remote from one
    /// without. A nonzero exit ends the plan: every step after it is about origin.
    /// </summary>
    ReadOriginUrl,

    /// <summary>
    /// <c>git push origin --delete</c>. Present only when the deletion is
    /// <see cref="RemoteBranchDeletionOwner.Daemon"/>'s to make.
    /// </summary>
    DeleteRemoteBranch,

    /// <summary>
    /// <c>git fetch --prune origin</c>, which drops the stale remote-tracking ref. Always runs:
    /// a branch withheld from deletion simply keeps its tracking ref.
    /// </summary>
    PruneRemoteRefs,
}

/// <summary>One git invocation in the cleanup, as the argument string the runner is handed.</summary>
public sealed record MergedBranchCleanupStep(MergedBranchCleanupStage Stage, string Arguments);

/// <summary>
/// The git sequence <see cref="IWorktreeManager.DeleteBranchEverywhereAsync"/> runs to clean up a
/// merged run's branch, decided rather than executed — a pure function of the branch name and who
/// owns the deletion on origin, so the decision is readable (and testable) without a repository,
/// a branch, or GitHub.
/// <para>
/// It exists because of one asymmetry in GitHub's behaviour, found the hard way (origin incident
/// 2026-09-13 02:07 EDT, the first stacked pair on this board): GitHub retargets the open pull
/// requests stacked on a merged branch only when GitHub ITSELF deletes that branch — the delete
/// button after a merge, or the repository's own automatic head-branch deletion. A raw ref
/// deletion, which is what <c>git push origin --delete</c> and the REST delete-ref both are,
/// CLOSES those children instead, with <c>base_ref_deleted</c> on the timeline and no
/// <c>automatic_base_change_succeeded</c> anywhere. PR #338 was closed that way six hours after
/// its parent merged. So where the repository deletes head branches on merge, the honest thing is
/// to leave the remote deletion alone: GitHub has already made it, or is about to, and its
/// deletion is the one that carries the children with it.
/// </para>
/// <para>
/// Where the repository does not, this platform pushes the deletion, but only for a branch the
/// provider shows no open pull request based on. The callers make that read just before the
/// cleanup, and the cleanup asks again under the repository lock when the answer allowed the push.
/// Either of the two withheld <see cref="RemoteBranchDeletionOwner"/> values leaves the push out.
/// </para>
/// </summary>
public static class MergedBranchCleanup
{
    /// <summary>
    /// Who owns the remote deletion, from the repository's own <c>delete_branch_on_merge</c>
    /// setting as it was read — <see langword="null"/> for a read that could not be made at all.
    /// Only an observed <see langword="true"/> hands the deletion to GitHub: an unread setting is
    /// not evidence the repository has one turned on (AGENTS.md's never-guess rule), so an unknown
    /// falls back to the platform deleting it, subject to the read of open pull requests based on
    /// the branch that both cleanup sites supply.
    /// </summary>
    public static RemoteBranchDeletionOwner OwnerOf(bool? repositoryDeletesHeadBranchOnMerge) =>
        repositoryDeletesHeadBranchOnMerge == true
            ? RemoteBranchDeletionOwner.GitHub
            : RemoteBranchDeletionOwner.Daemon;

    /// <summary>
    /// The ordered sequence for <paramref name="branch"/>. The local deletion and the prune are
    /// unconditional; only <see cref="MergedBranchCleanupStage.DeleteRemoteBranch"/> turns on
    /// <paramref name="remoteDeletion"/>.
    /// <para>
    /// Refuses before building a single step when <paramref name="branch"/> is not a legal git ref
    /// name (security review idea 6be68ee2, process-injection finding 2): every step below
    /// interpolates it straight into an argument string, so an unvalidated caller would otherwise be
    /// the one entry point this cleanup's own predicate coverage would miss.
    /// </para>
    /// </summary>
    public static IReadOnlyList<MergedBranchCleanupStep> Plan(
        string branch, RemoteBranchDeletionOwner remoteDeletion)
    {
        if (!GitArgumentValidation.IsLegalBranchName(branch, out string? refusalReason))
        {
            throw new WorktreeException(
                $"'{GitArgumentValidation.Printable(branch)}' is not a legal branch name to clean up: {refusalReason}");
        }

        List<MergedBranchCleanupStep> plan =
        [
            new(MergedBranchCleanupStage.DeleteLocalBranch, $"branch -D \"{branch}\""),
            new(MergedBranchCleanupStage.ReadOriginUrl, "remote get-url origin"),
        ];

        if (remoteDeletion == RemoteBranchDeletionOwner.Daemon)
        {
            plan.Add(new MergedBranchCleanupStep(
                MergedBranchCleanupStage.DeleteRemoteBranch, $"push origin --delete \"{branch}\""));
        }

        plan.Add(new MergedBranchCleanupStep(MergedBranchCleanupStage.PruneRemoteRefs, "fetch --prune origin"));
        return plan;
    }
}
