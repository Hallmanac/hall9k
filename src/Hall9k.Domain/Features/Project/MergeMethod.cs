using System.Text.Json;
using System.Text.Json.Serialization;
using Hall9k.Domain.Shared.Exceptions;

namespace Hall9k.Domain.Features.Project;

/// <summary>
/// How the daemon's pre-approved merge lands a pull request on its base branch, as
/// <c>h9k project set --merge-method</c> records it. A team setting, like <see cref="CiPolicy"/>:
/// the shape of a shared base branch is a fact about the team, not about one node.
/// <para>
/// <see cref="Rebase"/> is the default and the reading of every project stream recorded before
/// this setting existed. <see cref="SemiLinear"/> keeps the base a straight line of branches, each
/// closed by its own merge commit: GitHub merges with a merge commit, and only once the inspected
/// head already contains the base branch's tip. <see cref="Squash"/> collapses each pull request
/// into one commit on the base, which GitHub writes onto the base's current tip.
/// </para>
/// </summary>
[JsonConverter(typeof(MergeMethodJsonConverter))]
public sealed record MergeMethod
{
    /// <summary>The default: GitHub rebase-merges the pull request (<c>gh pr merge --rebase</c>).</summary>
    public static readonly MergeMethod Rebase = new("Rebase");

    /// <summary>
    /// GitHub merges with a merge commit (<c>gh pr merge --merge</c>), and only when the head
    /// already contains the base branch's tip, so the branch's commits sit in a straight line
    /// closed by the merge commit.
    /// </summary>
    public static readonly MergeMethod SemiLinear = new("SemiLinear");

    /// <summary>
    /// GitHub squash-merges the pull request (<c>gh pr merge --squash</c>) into one commit on the
    /// base, carrying the same subject and body a semi-linear merge commit does.
    /// </summary>
    public static readonly MergeMethod Squash = new("Squash");

    /// <summary>
    /// Not recognized, or not recorded at all. Never a method a human can set; it reads as
    /// <see cref="Rebase"/> through <see cref="Resolve"/>. Serializes as an empty string.
    /// </summary>
    public static readonly MergeMethod Unknown = new("");

    public string Value { get; }

    private MergeMethod(string value) => Value = value;

    /// <summary>Whether this is the semi-linear method.</summary>
    public bool IsSemiLinear => this == SemiLinear;

    /// <summary>Whether this is the squash method.</summary>
    public bool IsSquash => this == Squash;

    /// <summary>The CLI's own word for this method, the one a human types back.</summary>
    public string Word => Value switch
    {
        "Rebase" => "rebase",
        "SemiLinear" => "semi-linear",
        "Squash" => "squash",
        _ => Value,
    };

    public static implicit operator string(MergeMethod? method) => method?.Value ?? string.Empty;

    /// <summary>
    /// Raw wrapping, not validation, per TASK-MODEL.md §8: <see cref="Handlers.ProjectDecider.ChangeSettings"/>
    /// is the one place that enforces the closed set.
    /// </summary>
    public static implicit operator MergeMethod(string? value) =>
        value.IsBlank() ? Unknown : new MergeMethod(value);

    /// <summary>What a recorded value means: nothing recorded, or an unrecognized value, reads as <see cref="Rebase"/>.</summary>
    public static MergeMethod Resolve(MergeMethod? recorded) => recorded?.Value switch
    {
        "SemiLinear" => SemiLinear,
        "Squash" => Squash,
        _ => Rebase,
    };

    /// <summary>The strict form a human's own input goes through: anything outside the closed set is refused.</summary>
    public static MergeMethod Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "rebase" => Rebase,
        "semi-linear" => SemiLinear,
        "squash" => Squash,
        _ => throw new DomainValidationException(
            $"'{Relayed(value?.Trim() ?? string.Empty)}' is not a merge method. Use rebase, semi-linear, or squash."),
    };

    /// <summary>
    /// What a refused value is safe to be quoted as, the <see cref="CiPolicy"/> convention: no
    /// control or bidirectional character reaches the terminal, and a long argument is cut.
    /// </summary>
    private const int MaximumRelayedLength = 40;

    private static string Relayed(string value)
    {
        string visible = new([.. value.Take(MaximumRelayedLength).Select(Legible)]);
        return value.Length > MaximumRelayedLength ? visible + "…" : visible;
    }

    private static char Legible(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '-' or '_' ? character : '?';

    public bool Equals(MergeMethod? other) => other is not null && Value == other.Value;

    public bool Equals(string? other) => other is not null && Value == other;

    public override int GetHashCode() => Value.GetHashCode();

    public override string ToString() => Value;

    private sealed class MergeMethodJsonConverter : JsonConverter<MergeMethod>
    {
        public override MergeMethod Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString();

        public override void Write(Utf8JsonWriter writer, MergeMethod value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Value);
    }
}
