using Hall9k.Domain.Features.Project.Queries;
using Hall9k.Domain.Shared.Exceptions;
using Marten;

namespace Hall9k.Domain.Features.Project;

/// <summary>
/// One project's effective auto-pr-review speed and where it came from — the resolution every
/// reader of this setting goes through (Decisions Log #161), rather than reading
/// <see cref="Projections.ProjectDetails.AutoPrReview"/>, which carries the last value the
/// stream recorded and cannot say whether anything recorded one at all.
/// <para>
/// <see cref="Default"/> is <see cref="AutoPrReviewSpeed.Normal"/>: a project that never chose
/// mints, publishes and queues a pr-review task for every review GitHub requests of this
/// install's own login, at the ordinary queue speed. Origin incident (2026-09-08): the feature
/// sat installed and silent on both nodes for three days because it was a per-project opt-in
/// defaulting to off and nothing surfaced that state — four review requests, two of them from
/// August, had accumulated on Brian unnoticed. <c>h9k project set &lt;project&gt;
/// --auto-pr-review off</c> still records an explicit opt-out, and
/// <see cref="Recorded"/> is what tells that apart from a project that simply never chose.
/// </para>
/// <para>
/// <see cref="OnHere"/> is the second, node-local half: <c>h9k project set &lt;project&gt;
/// --auto-pr-review-here off</c> takes this node out of automatic reviews for the project while the
/// team <see cref="Speed"/> still governs every other node. It is read from the node-scoped half of
/// the stream only (<see cref="ProjectSettingsHistory.LastRecorded{T}"/>), so it never replicates,
/// and a project that never set it resolves on. <see cref="IsOn"/> stays the team answer; a caller
/// deciding whether this node mints or dispatches asks <see cref="RunsHere"/>.
/// </para>
/// </summary>
public sealed record AutoPrReviewSetting(
    AutoPrReviewSpeed Speed, bool Recorded, bool OnHere = true, bool HereRecorded = false)
{
    /// <summary>What a project with nothing recorded resolves to (Decisions Log #161).</summary>
    public static readonly AutoPrReviewSpeed Default = AutoPrReviewSpeed.Normal;

    /// <summary>The default resolution itself, for a caller with no stream to read (a fresh project, a test).</summary>
    public static readonly AutoPrReviewSetting Unrecorded = new(Default, Recorded: false);

    /// <summary>Whether the project's team speed is on, whatever this node's own switch says.</summary>
    public bool IsOn => Speed != AutoPrReviewSpeed.Off;

    /// <summary>Whether this node mints a pr-review task and dispatches a follow-up lap on its own.</summary>
    public bool RunsHere => IsOn && OnHere;

    /// <summary>The team speed is on but this node's own switch takes it out.</summary>
    public bool IsOffOnThisNodeOnly => IsOn && !OnHere;

    /// <summary>How this node's own switch is described wherever origin is printed: 'explicit' or 'default'.</summary>
    public string HereOrigin => HereRecorded
        ? "explicit"
        : "default";

    /// <summary>The one-word state of this node's own switch.</summary>
    public string HereOnOff => OnHere
        ? "on"
        : "off";

    /// <summary>The one-word state that holds on this node: on only when both the team speed and this node's switch are.</summary>
    public string OnOffHere => RunsHere
        ? "on"
        : "off";

    /// <summary>
    /// The team speed and this node's switch side by side, the shape the start-up line, the status
    /// line and the settings row all print: "team normal (default); this node off (explicit)".
    /// </summary>
    public string SideBySide =>
        $"team {Speed.Value.ToLowerInvariant()} ({Origin}); this node {HereOnOff} ({HereOrigin})";

    /// <summary>How the effective value is described wherever origin is printed: 'explicit' or 'default'.</summary>
    public string Origin => Recorded ? "explicit" : "default";

    /// <summary>The one-word state a log line, a status line and a settings row all say.</summary>
    public string OnOff => IsOn ? "on" : "off";

    public static AutoPrReviewSetting From(ProjectSettingsHistory history)
    {
        AutoPrReviewSetting team =
            history.LastRecordedTeamField(change => change.AutoPrReview, change => change.AutoPrReview) is { HasValue: true } recorded
                ? new AutoPrReviewSetting(recorded.Value ?? AutoPrReviewSpeed.Off, Recorded: true)
                : Unrecorded;
        return history.LastRecorded(change => change.AutoPrReviewHere) is { HasValue: true } here
            ? team with { OnHere = here.Value, HereRecorded = true }
            : team;
    }

    /// <summary>
    /// The <c>on</c>/<c>off</c> word a human types for <c>--auto-pr-review-here</c>, refused by name
    /// rather than silently read as off.
    /// </summary>
    public static bool ParseOnOffHere(string? value, string optionName) => value?.Trim().ToLowerInvariant() switch
    {
        "on" => true,
        "off" => false,
        _ => throw new DomainValidationException(
            $"{optionName} takes 'on' or 'off': whether this node mints pr-review tasks and dispatches mention "
            + "follow-up laps for this project on its own. It is recorded on this node only and never "
            + "replicates; the team speed stays --auto-pr-review."),
    };

    public static async Task<AutoPrReviewSetting> ResolveAsync(
        IQuerySession session, Guid projectId, CancellationToken cancellationToken) =>
        From(await ProjectSettingsHistory.ReadAsync(session, projectId, cancellationToken));

    /// <summary>
    /// Every named project's own resolution, one stream read each — the shape the daemon's
    /// start-up announcement, its sweep, and <c>h9k status</c> all need, since each of the three
    /// speaks about every project rather than one.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, AutoPrReviewSetting>> ResolveAllAsync(
        IQuerySession session, IEnumerable<Guid> projectIds, CancellationToken cancellationToken)
    {
        Dictionary<Guid, AutoPrReviewSetting> resolved = [];
        foreach (Guid projectId in projectIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            resolved[projectId] = await ResolveAsync(session, projectId, cancellationToken);
        }

        return resolved;
    }
}
