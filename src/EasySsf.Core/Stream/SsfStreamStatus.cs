using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Support;

namespace EasySsf.Core.Stream;

/// <summary>
/// The status of an event stream (SSF 1.0, section 8.1.2).
/// </summary>
/// <param name="StreamId">the identifier of the stream</param>
/// <param name="Status">
/// <c>enabled</c>, <c>paused</c> or <c>disabled</c>; text, so that a status that is none of the
/// three can still be read, see <see cref="State"/>
/// </param>
/// <param name="Reason">why the stream has that status, may be <see langword="null"/></param>
public sealed record SsfStreamStatus(string? StreamId, string? Status, string? Reason)
{
    /// <summary>
    /// The transmitter delivers events over the stream.
    /// </summary>
    public const string Enabled = "enabled";

    /// <summary>
    /// The transmitter holds the events until the stream is enabled again.
    /// </summary>
    public const string Paused = "paused";

    /// <summary>
    /// The transmitter neither delivers nor holds events.
    /// </summary>
    public const string Disabled = "disabled";

    /// <summary>
    /// Reads a stream status a peer sent, leniently.
    /// </summary>
    /// <returns>the status, <see langword="null"/> if the claims are no object</returns>
    public static SsfStreamStatus? From(JsonElement? claims)
    {
        return (claims is { ValueKind: JsonValueKind.Object } members)
            ? new SsfStreamStatus(members.StringMember("stream_id"), members.StringMember("status"), members.StringMember("reason")) : null;
    }

    /// <summary>
    /// The members of the status, as they are sent.
    /// </summary>
    public JsonObject ToJsonObject()
    {
        JsonObject claims = new() { ["stream_id"] = StreamId, ["status"] = Status };
        if (Reason is not null)
        {
            claims["reason"] = Reason;
        }
        return claims;
    }

    /// <summary>
    /// The status as one of the three values of the specification, <see langword="null"/> for a
    /// status that is none of them.
    /// </summary>
    public SsfStreamState? State => SsfStreamStates.From(Status);

    /// <summary>
    /// Whether the transmitter delivers events over the stream.
    /// </summary>
    public bool IsEnabled => State == SsfStreamState.Enabled;

    /// <summary>
    /// Whether the transmitter holds the events of the stream.
    /// </summary>
    public bool IsPaused => State == SsfStreamState.Paused;

    /// <summary>
    /// Whether the transmitter neither delivers nor holds events of the stream.
    /// </summary>
    public bool IsDisabled => State == SsfStreamState.Disabled;
}
