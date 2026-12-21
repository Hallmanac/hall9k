using Hall9k.Domain.Features.Replication;
using Hall9k.Domain.Infrastructure.Persistence;
using JasperFx.Events;
using Marten.Linq.MatchesSql;

namespace Hall9k.Connectors.Replication;

/// <summary>
/// The database half of answering a gap-fill (<see cref="EventReplicationCodec.EventsRequestRecord"/>
/// with an origin node and neither a stream nor a global sequence bound): only events above this
/// node's switch-on point, whose origin is the requested node, and whose origin sequence is past the
/// requester's own bound. Origin and origin sequence follow
/// <see cref="ReplicationEventOriginResolver.Resolve"/> rule for rule, read from the stored event
/// headers: a parseable origin node header names the origin; otherwise a parseable, non-empty
/// stamped node id names it; otherwise this node is the origin. "Parseable" covers the D, N, B and
/// P formats, the only ones anything writes. A header the SQL cannot read the way
/// <see cref="Guid.TryParse(string?, out Guid)"/> does (the X format, whose components take any
/// width and a sign, or any non-ASCII character, which .NET may trim as whitespace) is never decided
/// here: the row passes through, and the caller's recheck of every row with
/// <see cref="ReplicationEventOriginResolver.Resolve"/> decides it. Passing a row the recheck drops
/// costs a little work; dropping a row the resolver keeps would lose it from the answer.
/// </summary>
internal static class GapFillEventFilter
{
    private const string EmptyGuidHex = "00000000000000000000000000000000";

    public static IQueryable<IEvent> Apply(
        IQueryable<IEvent> query, Guid originNodeId, long sinceOriginSequence, long switchOnSequence, Guid myNodeId)
    {
        string originHeaderIsGuid = IsGuid(ReplicationEventHeaders.OriginNodeId);
        string originHeaderIsUndecided = IsUndecided(ReplicationEventHeaders.OriginNodeId);
        string stampedIsRealGuid =
            $"({IsGuid(EventOriginStampingListener.NodeIdHeader)} AND {GuidHex(EventOriginStampingListener.NodeIdHeader)} <> '{EmptyGuidHex}')";
        string originSequenceText = $"(d.headers ->> '{ReplicationEventHeaders.OriginSequence}')";
        string originSequence =
            $"CASE WHEN COALESCE(jsonb_typeof(d.headers -> '{ReplicationEventHeaders.OriginSequence}') = 'string' "
            + $"AND {originSequenceText} ~ '^\\s*[+-]{{0,1}}[0-9]+\\s*$', false) "
            + $"THEN CASE WHEN {originSequenceText}::numeric BETWEEN -9223372036854775808 AND 9223372036854775807 "
            + $"THEN {originSequenceText}::numeric ELSE d.seq_id END "
            + "ELSE d.seq_id END";
        string sql =
            $"CASE WHEN {originHeaderIsUndecided} OR (NOT {originHeaderIsGuid} AND {IsUndecided(EventOriginStampingListener.NodeIdHeader)}) THEN true "
            + $"WHEN {originHeaderIsGuid} "
            + $"THEN {GuidHex(ReplicationEventHeaders.OriginNodeId)} = ? AND {originSequence} > ? "
            + $"ELSE (({stampedIsRealGuid} AND {GuidHex(EventOriginStampingListener.NodeIdHeader)} = ?) OR (? AND NOT {stampedIsRealGuid})) "
            + "AND d.seq_id > ? END";

        string requestedHex = originNodeId.ToString("N");
        bool requestedIsThisNode = originNodeId == myNodeId;
        return query
            .Where(e => e.Sequence > switchOnSequence)
            .Where(e => e.MatchesSql(sql, requestedHex, sinceOriginSequence, requestedHex, requestedIsThisNode, sinceOriginSequence));
    }

    /// <summary>A string header holding a GUID in the D, N, B or P format, as <see cref="Guid.TryParse(string?, out Guid)"/> reads it; false when missing.</summary>
    private static string IsGuid(string header) =>
        $"COALESCE(jsonb_typeof(d.headers -> '{header}') = 'string' "
        + $"AND (d.headers ->> '{header}') ~* '^\\s*([0-9a-f]{{32}}|[0-9a-f]{{8}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{12}}|\\{{[0-9a-f]{{8}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{12}}\\}}|\\([0-9a-f]{{8}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{4}}-[0-9a-f]{{12}}\\))\\s*$', false)";

    /// <summary>
    /// A string header the SQL cannot classify the way <see cref="Guid.TryParse(string?, out Guid)"/>
    /// does: one holding "0x" (any X-format GUID does) or a character outside ASCII. Disjoint from
    /// <see cref="IsGuid"/>; false when missing.
    /// </summary>
    private static string IsUndecided(string header) =>
        $"COALESCE(jsonb_typeof(d.headers -> '{header}') = 'string' "
        + $"AND (d.headers ->> '{header}') ~* '0x|[^\\x01-\\x7f]', false)";

    /// <summary>The header's 32 hex digits, lower-cased, to compare against <see cref="Guid.ToString(string?)"/> "N".</summary>
    private static string GuidHex(string header) =>
        $"lower(regexp_replace(d.headers ->> '{header}', '[^0-9a-fA-F]', '', 'g'))";
}
