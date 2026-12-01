using Hall9k.Domain.Features.Tasks;

namespace Hall9k.Cli.Commands;

/// <summary>
/// Pure display logic for an outstanding cooperative take request (idea 202383dc, item 5) —
/// factored out of <see cref="StatusCommand"/>/<see cref="TaskShowCommand"/> so the overdue
/// computation and its wording are tested directly rather than only through a full command's own
/// console output, the same <c>ComposePassageLines</c> idiom <see cref="TaskShowCommand"/> already
/// uses for its own passage rendering.
/// </summary>
internal static class CooperativeTakeAttention
{
    /// <summary>Whether a request sent at <paramref name="requestedAt"/> has gone unanswered past the project's own take-timeout.</summary>
    public static bool IsOverdue(DateTimeOffset requestedAt, int timeoutMinutes, DateTimeOffset now) =>
        now - requestedAt > TimeSpan.FromMinutes(timeoutMinutes);

    /// <summary>
    /// Whether a task's own domain stream already recorded a grant or refusal at or after
    /// <paramref name="requestedAt"/> — the check <c>StatusCommand</c>'s and <c>TaskShowCommand</c>'s
    /// own <c>PendingOwnAskLookup</c> fallback both need alongside that lookup's own "no reply
    /// message received yet" check, not instead of it: message-layer replication (a
    /// <c>ClaimGranted</c>/<c>ClaimRefused</c> reply) and domain-stream replication (the task's own
    /// <c>TaskHolderReleased</c>/<c>TaskTakeRefused</c>) are two independent paths with no ordering
    /// guarantee relative to each other, so a request already resolved on the domain stream can
    /// still show as "no reply yet" by the message layer alone (self-review, this branch).
    /// </summary>
    public static bool IsResolvedByDomainStream(
        DateTimeOffset? lastGrantedAt, DateTimeOffset? lastTakeRefusedAt, DateTimeOffset requestedAt) =>
        (lastGrantedAt is { } grantedAt && grantedAt >= requestedAt)
        || (lastTakeRefusedAt is { } refusedAt && refusedAt >= requestedAt);

    /// <summary>
    /// Whether <c>h9k task take --force</c> would get past its own guards on this task: it names a
    /// ledger holder (<see cref="TaskAggregate.HolderNodeId"/>, the field the forced take reads) and
    /// is in a state the takeover accepts. Read from the aggregate rather than the claim, because a
    /// queue-dispatched review that a now-speed follow-up reclaimed carries the sentinel claim and
    /// still names its ledger holder, and <c>--force</c> overrides that holder.
    /// </summary>
    public static bool ForceApplies(TaskAggregate task) =>
        task.HolderNodeId is not null
        && (task.State == TaskState.Claimed || task.State == TaskState.NeedsHuman);

    /// <summary>
    /// The one-line h9k status row for an outstanding request — scoped to the one node that reads
    /// it (the caller only ever composes this for the holder or the requester, never a third node
    /// that merely replicated the same <c>TaskTakeRequested</c>, independent pre-PR review, cycle
    /// 1, adversarial lens), and worded for that side alone: the holder always gets the grant/
    /// refuse levers, since only the holder can pull them, and the requester gets <c>--force</c>
    /// only once overdue — never a lever that would grant the requester's own request, and never a
    /// line blaming the requester for the holder's own silence. <paramref name="forceApplies"/> is
    /// false when the task names no ledger holder (a review claimed at the now speed, or a queued
    /// task asked of the node it is placed on): <c>--force</c> refuses such a task, so the overdue
    /// line points at asking again instead.
    /// </summary>
    public static string ComposeStatusLine(
        string id, string objective, string counterpartLabel, string reason, bool isHolder, bool overdue,
        int timeoutMinutes, bool forceApplies) =>
        isHolder
            ? $"[red bold]Take requested[/] {id} {objective} [dim]— {counterpartLabel} asks: {reason}"
                + (overdue ? $" (no answer for {timeoutMinutes} minute(s) already)" : string.Empty) + "[/] "
                + $"[dim]→[/] h9k task grant {id} / h9k task refuse {id} --reason \"<why>\""
            : overdue
                ? $"[red bold]Take timed out[/] {id} {objective} [dim]— no answer from {counterpartLabel} after "
                    + $"{timeoutMinutes} minute(s)[/] [dim]→[/] "
                    + (forceApplies
                        ? $"h9k task take {id} --force --reason \"<why>\""
                        : $"h9k task take {id} --reason \"<why>\" again once that node is reachable [dim](no ledger "
                            + "holder for --force to override)[/]")
                : $"[red bold]Take requested[/] {id} {objective} [dim]— waiting on {counterpartLabel} to answer: "
                    + $"{reason}[/]";

    /// <summary>
    /// The h9k task show line for the same overdue fact, on a task's own detail page, with the same
    /// <paramref name="forceApplies"/> reading as <see cref="ComposeStatusLine"/>.
    /// </summary>
    public static string ComposeTaskShowLine(string id, bool overdue, int timeoutMinutes, bool forceApplies) =>
        overdue
            ? $"  [red]No answer within {timeoutMinutes} minute(s)[/] — the holder answers with "
                + $"h9k task grant {id} / h9k task refuse {id} --reason, or the requester "
                + (forceApplies
                    ? $"takes over with h9k task take {id} --force --reason \"<why>\"."
                    : $"asks again with h9k task take {id} --reason \"<why>\" once that node is reachable; there "
                        + "is no ledger holder for --force to override.")
            : $"  [dim]The holder answers with h9k task grant {id} / h9k task refuse {id} --reason.[/]";
}
