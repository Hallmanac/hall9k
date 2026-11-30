using Hall9k.Connectors.Processes;
using Hall9k.Domain.Features.Run;

namespace Hall9k.Daemon.Closeout;

/// <summary>
/// Which closeout read found a branch that GitHub reports mergeable but that cannot be replayed
/// commit by commit onto its base. In-process only; the event records just that it was a replay
/// conflict.
/// </summary>
internal enum ReplayConflictTrigger
{
    /// <summary>GitHub refused the rebase merge method with "This branch can't be rebased".</summary>
    GitHubRebaseRefusal,

    /// <summary>The daemon's own behind-base rebase, on the semi-linear method, stopped on unmerged paths.</summary>
    BehindBaseRebase,
}

/// <summary>
/// The pure decisions behind a replay conflict: a branch whose tip merges cleanly, so GitHub reads it
/// as mergeable, while one of its commits conflicts when replayed onto the base on its own. Both merge
/// methods that replay the branch send it down the openly conflicting path's rebase follow-up rather
/// than spending merge attempts or parking.
/// </summary>
internal static class ReplayConflict
{
    /// <summary>
    /// Whether a failed rebase merge is GitHub's refusal to replay the branch. GraphQL answers
    /// <c>This branch can't be rebased (mergePullRequest)</c>; the curly apostrophe is accepted too,
    /// since nothing guarantees which one a future response carries.
    /// </summary>
    public static bool IsRebaseRefusal(string? failureMessage) =>
        failureMessage is not null
        && (failureMessage.Contains("This branch can't be rebased", StringComparison.OrdinalIgnoreCase)
            || failureMessage.Contains("This branch can’t be rebased", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether a failed <c>git rebase</c> stopped on a conflict, read before it is aborted:
    /// <paramref name="unmergedPaths"/> is <c>git diff --name-only --diff-filter=U</c> in the same
    /// worktree. Any other non-zero exit (a rebase that refused to start, a dirty tree, a bad ref)
    /// leaves no unmerged path, so it is not a conflict.
    /// </summary>
    public static bool StoppedOnUnmergedPaths(ProcessResult rebase, ProcessResult unmergedPaths) =>
        rebase.ExitCode != 0
        && unmergedPaths.ExitCode == 0
        && unmergedPaths.StandardOutput.Trim().Length > 0;

    /// <summary>
    /// What follows a semi-linear behind-base rebase: nothing on a clean push, the abandon when the
    /// fence moved, the review lap (the replay-conflict follow-up) when the rebase stopped on unmerged
    /// paths, and a park for every other fallback.
    /// </summary>
    public static MechanicalRebaseFallback? BehindBaseFallback(bool succeeded, bool abandoned, bool conflicted) =>
        (succeeded, abandoned, conflicted) switch
        {
            (true, _, _) => null,
            (_, true, _) => MechanicalRebaseFallback.Abandoned,
            (_, _, true) => MechanicalRebaseFallback.ReviewLap,
            _ => MechanicalRebaseFallback.Parked,
        };

    /// <summary>
    /// The sentence a replay-conflict follow-up records, and the head of the park reason when a cap
    /// refuses it. <paramref name="detail"/> is what the rebase that fell back reported.
    /// </summary>
    public static string Reason(ReplayConflictTrigger trigger, string taskShortId, string detail) =>
        "The pull request's branch could not be replayed commit by commit onto its base, although GitHub "
        + "reports it mergeable: "
        + trigger switch
        {
            ReplayConflictTrigger.GitHubRebaseRefusal =>
                "GitHub refused the rebase merge with \"This branch can't be rebased\"",
            _ => "the daemon's own behind-base rebase stopped on a conflict",
        }
        + $". The mechanical rebase fell back to a full review lap: {detail}. "
        + $"h9k pr resolve {taskShortId} --rebase dispatches the same rebase by hand.";

    /// <summary>What a park or a reopen reads back as the obstruction, in place of the branch conflicting with its base.</summary>
    public const string ObstructionSummary =
        "the pull request's branch failing to replay commit by commit onto its base";
}
