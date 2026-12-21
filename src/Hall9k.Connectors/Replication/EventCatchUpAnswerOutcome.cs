namespace Hall9k.Connectors.Replication;

/// <summary>What one <see cref="EventCatchUpResponder.AnswerRequestAsync"/> call did:
/// <paramref name="BatchesQueued"/> events batches queued by this call,
/// <paramref name="AlreadyFinished"/> when an earlier attempt had already queued the request's
/// terminal envelope, so this call queued nothing, and <paramref name="InProgress"/> when this call
/// stopped at the per-round page limit before the end, leaving the rest for a later round.</summary>
public sealed record EventCatchUpAnswerOutcome(int BatchesQueued, bool AlreadyFinished, bool InProgress);
