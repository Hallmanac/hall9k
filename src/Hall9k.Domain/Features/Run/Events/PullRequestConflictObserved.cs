namespace Hall9k.Domain.Features.Run.Events;

/// <summary>
/// The closeout monitor observed the run's pull request reporting GitHub's CONFLICTING
/// mergeable state against its base branch — an observation, never an inference from
/// staleness (backlog 44): the provider's own <c>mergeable</c> field is what is recorded,
/// not a guess from how long the branch has sat open. A rebase follow-up dispatch (or a
/// CloseoutParked, when the automatic budget is spent) is appended in the same transaction,
/// exactly like <see cref="PullRequestChecksFailed"/>.
/// </summary>
/// <param name="ReplayConflict">
/// True when GitHub reported the pull request mergeable, but its branch could not be replayed
/// commit by commit onto its base: GitHub refused the rebase merge, or the daemon's own
/// behind-base rebase stopped on a conflict. False, and on every event recorded before this field
/// existed, for GitHub's own CONFLICTING read.
/// </param>
public sealed record PullRequestConflictObserved(Guid Id, DateTimeOffset ObservedAt, bool ReplayConflict = false);
