using Hall9k.Domain.Features.Run.Projections;
using Hall9k.Domain.Features.Tasks;
using Hall9k.Domain.Infrastructure.Ids;

namespace Hall9k.Cli.Commands;

/// <summary>
/// Which node a task is on, as a teammate reads it: the node whose claim holds it, the node a
/// now-speed review's run is on (a sentinel claim records no holder), or while it is Queued the node
/// it is placed on. A task in any other state still names the node its record places it on, and one
/// that is none of these says so rather than naming a guessed node. The claiming node a release leaves
/// recorded is never read as a holder.
/// </summary>
internal static class TaskNodeStanding
{
    public static string Describe(
        Guid? holderNodeId, bool isInteractiveClaim, TaskState state, RunDetails? currentRun, Guid? placedOnNodeId)
    {
        if (holderNodeId is { } holder)
        {
            return $"held on node {DomainId.Short(holder)}";
        }

        bool sentinelClaim = IsLiveNowSpeedClaim(isInteractiveClaim, state);
        if (sentinelClaim && RunNode(currentRun) is { } runNode)
        {
            return $"held on node {DomainId.Short(runNode)}, where its run is";
        }

        if (state == TaskState.Queued && placedOnNodeId is { } placed)
        {
            return $"queued, placed on node {DomainId.Short(placed)}";
        }

        if (sentinelClaim)
        {
            return "claimed, but its run names no node this node has heard of";
        }

        return placedOnNodeId is { } stillPlaced
            ? $"held by no node, still placed on node {DomainId.Short(stillPlaced)}"
            : "held by no node and placed on none";
    }

    /// <summary>
    /// Whether a now-speed claim is still live: the sentinel claim marker outlasts the claim itself,
    /// so it counts only while the task is Claimed or NeedsHuman.
    /// </summary>
    public static bool IsLiveNowSpeedClaim(bool isInteractiveClaim, TaskState state) =>
        isInteractiveClaim && (state == TaskState.Claimed || state == TaskState.NeedsHuman);

    private static Guid? RunNode(RunDetails? run) => run switch
    {
        { NodeId: var nodeId } when nodeId != Guid.Empty => nodeId,
        { DispatchingNodeId: var dispatchingNodeId } when dispatchingNodeId != Guid.Empty => dispatchingNodeId,
        _ => null,
    };
}
