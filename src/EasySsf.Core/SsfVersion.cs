namespace EasySsf.Core;

/// <summary>
/// The versions of the Shared Signals Framework a transmitter names in the <c>spec_version</c> of
/// its metadata (SSF 1.0, section 7.1): the final specification and the implementer's drafts
/// before it.
/// </summary>
public enum SsfVersion
{
    /// <summary>
    /// Implementer's draft 1, <c>1_0-ID1</c>; also what a transmitter is that names no version.
    /// </summary>
    Ssf10Id1,

    /// <summary>
    /// Implementer's draft 2, <c>1_0-ID2</c>.
    /// </summary>
    Ssf10Id2,

    /// <summary>
    /// Implementer's draft 3, <c>1_0-ID3</c>.
    /// </summary>
    Ssf10Id3,

    /// <summary>
    /// SSF 1.0, <c>1_0</c>.
    /// </summary>
    Ssf10,
}

/// <summary>
/// The values of <see cref="SsfVersion"/> as the metadata of a transmitter carries them.
/// </summary>
public static class SsfVersions
{
    /// <summary>
    /// The value of the <c>spec_version</c> member.
    /// </summary>
    public static string Value(this SsfVersion version)
    {
        return version switch
        {
            SsfVersion.Ssf10Id1 => "1_0-ID1",
            SsfVersion.Ssf10Id2 => "1_0-ID2",
            SsfVersion.Ssf10Id3 => "1_0-ID3",
            SsfVersion.Ssf10 => "1_0",
            _ => throw new ArgumentOutOfRangeException(nameof(version), version, "Unknown version"),
        };
    }

    /// <summary>
    /// Whether the version is one of the implementer's drafts.
    /// </summary>
    public static bool IsDraft(this SsfVersion version)
    {
        return version != SsfVersion.Ssf10;
    }

    /// <summary>
    /// The version a <c>spec_version</c> names.
    /// </summary>
    /// <returns>
    /// the version; the first draft if none is named (SSF 1.0, section 7.1: "If not present, the
    /// Transmitter is assumed to be conformant to 1_0-ID1"), <see langword="null"/> for a version
    /// easyssf does not know
    /// </returns>
    public static SsfVersion? From(string? specVersion)
    {
        return specVersion switch
        {
            null => SsfVersion.Ssf10Id1,
            "1_0-ID1" => SsfVersion.Ssf10Id1,
            "1_0-ID2" => SsfVersion.Ssf10Id2,
            "1_0-ID3" => SsfVersion.Ssf10Id3,
            "1_0" => SsfVersion.Ssf10,
            _ => null,
        };
    }
}
