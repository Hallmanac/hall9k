namespace Hall9k.Domain.Features.Replication;

/// <summary>
/// How far this node's answer to one peer's events-request got: the resume point a restart picks up
/// from instead of answering the request again from the start. Written in the same commit as every
/// envelope the answer queues, so no committed envelope exists without the progress that accounts
/// for it, and removed only in the commit that moves the requester's catch-up inbox cursor past the
/// request. A plain document, purely local bookkeeping like <see cref="EventCatchUpInboxCursor"/>.
/// <see cref="Id"/> is <see cref="EventReplicationStreamId.ForCatchUpAnswerProgress"/>.
/// </summary>
public sealed class EventCatchUpAnswerProgress
{
    public Guid Id { get; set; }

    public Guid RequesterNodeId { get; set; }

    public Guid RequestId { get; set; }

    /// <summary>This node's global sequence after which the answer resumes: the last event in the
    /// last batch queued, or the end of the last page read when a round stopped at its page limit.
    /// A resumed answer reads only events after it.</summary>
    public long ResumeAfterSequence { get; set; }

    /// <summary>Events batches queued so far across every attempt; the terminal
    /// <c>events-answer-complete</c> envelope carries this total.</summary>
    public int BatchesQueued { get; set; }

    /// <summary>True once the answer's terminal envelope (<c>events-answer-complete</c>, or
    /// <c>events-unavailable</c> when nothing matched) is queued, so reading the request again does
    /// not answer it a second time.</summary>
    public bool TerminalQueued { get; set; }
}
