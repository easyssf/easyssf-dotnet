namespace EasySsf.Core.Stream;

/// <summary>
/// The values of a stream status (SSF 1.0, section 8.1.2).
/// </summary>
public enum SsfStreamState
{
    /// <summary>
    /// The transmitter delivers events over the stream, <c>enabled</c>.
    /// </summary>
    Enabled,

    /// <summary>
    /// The transmitter does not deliver events but holds them until the stream is enabled again,
    /// as far as it can, <c>paused</c>.
    /// </summary>
    Paused,

    /// <summary>
    /// The transmitter does not deliver events and does not hold any, <c>disabled</c>.
    /// </summary>
    Disabled,
}

/// <summary>
/// The values of <see cref="SsfStreamState"/> as a stream status carries them.
/// </summary>
public static class SsfStreamStates
{
    /// <summary>
    /// The three values, as they are written: <c>enabled</c>, <c>paused</c>, <c>disabled</c>.
    /// </summary>
    public static IReadOnlyList<string> Names { get; } = [SsfStreamStatus.Enabled, SsfStreamStatus.Paused, SsfStreamStatus.Disabled];

    /// <summary>
    /// The value of the <c>status</c> member.
    /// </summary>
    public static string Value(this SsfStreamState state)
    {
        return state switch
        {
            SsfStreamState.Enabled => SsfStreamStatus.Enabled,
            SsfStreamState.Paused => SsfStreamStatus.Paused,
            SsfStreamState.Disabled => SsfStreamStatus.Disabled,
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown stream state"),
        };
    }

    /// <summary>
    /// The state of a value of the <c>status</c> member.
    /// </summary>
    /// <returns>the state, <see langword="null"/> for a status that is none of the three</returns>
    public static SsfStreamState? From(string? status)
    {
        return status switch
        {
            SsfStreamStatus.Enabled => SsfStreamState.Enabled,
            SsfStreamStatus.Paused => SsfStreamState.Paused,
            SsfStreamStatus.Disabled => SsfStreamState.Disabled,
            _ => null,
        };
    }
}
