namespace Hall9k.Connectors.Replication;

/// <summary>What one <see cref="EventCatchUpResponder.AnswerRequestAsync"/> call did:
/// <paramref name="BatchesQueued"/> events batches queued by this call, and
/// <paramref name="AlreadyFinished"/> when an earlier attempt had already queued the request's
/// terminal envelope, so this call queued nothing.</summary>
public sealed record EventCatchUpAnswerOutcome(int BatchesQueued, bool AlreadyFinished);
