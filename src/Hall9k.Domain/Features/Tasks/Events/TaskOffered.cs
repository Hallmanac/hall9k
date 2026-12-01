namespace Hall9k.Domain.Features.Tasks.Events;

/// <summary>
/// The member a pr-review task is assigned to offered it to one named teammate
/// (<c>h9k task grant &lt;id&gt; --to &lt;member&gt; --reason</c>). The offer is a standing grant
/// for one requester: the node that answers a take request for this review grants it under either
/// take policy when the request's verified requester owner root equals
/// <see cref="OfferedToOwnerFingerprint"/>. The owner id a request declares is never compared.
/// A later offer replaces this one, and a grant, a forced takeover, or the review closing ends it
/// (<see cref="TaskAggregate.HasOpenOffer"/>).
/// </summary>
/// <param name="OfferedToOwnerFingerprint">The named teammate's owner root fingerprint, the only fact the offer is honoured on.</param>
/// <param name="OfferedByOwnerFingerprint">The offering member's owner root, so the teammate's <c>h9k status</c> can name who offered it.</param>
public sealed record TaskOffered(
    Guid Id,
    string OfferedToOwnerFingerprint,
    Guid OfferedByOwnerId,
    string OfferedByOwnerFingerprint,
    string Reason,
    DateTimeOffset OfferedAt);
