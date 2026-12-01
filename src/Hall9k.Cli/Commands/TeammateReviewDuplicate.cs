using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Features.Tasks.Projections;
using Hall9k.Domain.Features.Tasks.Queries;
using Hall9k.Domain.Infrastructure.Ids;
using Hall9k.Domain.Shared.Exceptions;
using Marten;
using Marten.Linq.MatchesSql;

namespace Hall9k.Cli.Commands;

/// <summary>
/// A member never holds two live reviews of one pull request: before a teammate's review is asked
/// for, or one's own is offered, the member who would receive it is checked for a pr-review task of
/// the same pull request that is neither Done nor Abandoned, read by the ownership rule every task
/// command applies (<see cref="OwnerScopedCoverage"/>). Found, the take or offer is refused before
/// anything is sent, naming that task, so the duplicate convergence never has to abandon one of them.
/// </summary>
internal static class TeammateReviewDuplicate
{
    /// <summary>Refuses when the receiver already has a live review of the same pull request; <paramref name="teammateLabel"/> is null when the receiver is this node's own owner.</summary>
    public static async Task RefuseIfReceiverHasOneAsync(
        IQuerySession session, TaskAggregate review, string receiverRootFingerprint, string? teammateLabel,
        CancellationToken cancellationToken)
    {
        if (review.Type != TaskType.PrReview || review.ExternalReference is null)
        {
            return;
        }

        string reference = review.ExternalReference.ToString();
        IReadOnlyList<TaskListItem> live = await session.Query<TaskListItem>()
            .Where(task => task.Id != review.Id)
            .Where(task => task.MatchesSql("lower(d.data ->> 'externalReference') = lower(?)", reference))
            .Where(task => task.MatchesSql(
                "d.data ->> 'type' = ? AND d.data ->> 'state' NOT IN (?, ?)",
                TaskType.PrReview.Value, TaskState.Done.Value, TaskState.Abandoned.Value))
            .ToListAsync(cancellationToken);
        if (live.Count == 0)
        {
            return;
        }

        IReadOnlyList<CoveringTaskCandidate> candidates =
            await OwnerScopedCoverage.ReadAsync(session, receiverRootFingerprint, live, cancellationToken);
        if (OwnerScopedCoverage.NewestOwn(receiverRootFingerprint, candidates) is { } existing)
        {
            throw new DomainConflictException(
                $"{(teammateLabel is null ? "You already have" : $"{teammateLabel} already has")} a live review of "
                + $"{reference}: task {DomainId.Short(existing.Id)} ({existing.State.Value}). A member holds one "
                + "review of a pull request at a time, so nothing was sent and nothing moved.");
        }
    }
}
