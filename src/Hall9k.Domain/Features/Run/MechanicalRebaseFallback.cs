using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hall9k.Domain.Features.Run;

/// <summary>
/// What closeout did after a mechanical rebase fell back, recorded on
/// <see cref="Events.PullRequestMechanicalRebaseAttempted"/> so <c>h9k task show</c> reads it as a
/// fact rather than inferring it from the detail text. The conflict path always takes the review
/// lap. A semi-linear project's behind-base rebase at the merge bar takes it too when the rebase
/// stopped on a conflict (a replay conflict); otherwise it parks, or abandons the attempt untouched
/// when the task moved while it waited for the repository lock.
/// </summary>
[JsonConverter(typeof(MechanicalRebaseFallbackJsonConverter))]
public sealed record MechanicalRebaseFallback
{
    /// <summary>The conflict path's fallback, and a behind-base rebase's that stopped on a conflict: the task reopens for a rebase follow-up. Every attempt recorded before this field existed reads as this.</summary>
    public static readonly MechanicalRebaseFallback ReviewLap = new("review-lap");

    /// <summary>A behind-base rebase that could not be completed: the run parked for a hand rebase.</summary>
    public static readonly MechanicalRebaseFallback Parked = new("parked");

    /// <summary>A behind-base rebase abandoned before touching anything, because the task advanced while it waited for the repository lock; the next sweep decides afresh.</summary>
    public static readonly MechanicalRebaseFallback Abandoned = new("abandoned");

    /// <summary>An unrecognized value off a stream.</summary>
    public static readonly MechanicalRebaseFallback Unknown = new(string.Empty);

    /// <summary>Every real value.</summary>
    public static readonly IReadOnlyList<MechanicalRebaseFallback> All = [ReviewLap, Parked, Abandoned];

    public string Value { get; }

    private MechanicalRebaseFallback(string value) => Value = value;

    public static implicit operator string(MechanicalRebaseFallback? fallback) => fallback?.Value ?? string.Empty;

    /// <summary>Lenient mapping for a value already on a stream; unrecognized reads as <see cref="Unknown"/>.</summary>
    public static MechanicalRebaseFallback FromInput(string? value) =>
        All.FirstOrDefault(fallback => fallback.Value == value?.Trim().ToLowerInvariant()) ?? Unknown;

    public bool Equals(MechanicalRebaseFallback? other) => other is not null && Value == other.Value;

    public override int GetHashCode() => Value.GetHashCode();

    public override string ToString() => Value;

    private sealed class MechanicalRebaseFallbackJsonConverter : JsonConverter<MechanicalRebaseFallback>
    {
        public override MechanicalRebaseFallback Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            FromInput(reader.GetString());

        public override void Write(Utf8JsonWriter writer, MechanicalRebaseFallback value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Value);
    }
}
