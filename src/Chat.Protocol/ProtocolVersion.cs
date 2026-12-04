namespace Chat.Protocol;

/// <summary>
/// Protocol version constants and negotiation helpers.
/// </summary>
/// <remarks>
/// V1 is the legacy unversioned baseline already deployed on the wire.
/// Newer versions must remain readable by this library or be gated
/// behind explicit negotiation before use.
/// </remarks>
public static class ProtocolVersion
{
    /// <summary>Legacy unversioned baseline (field absent on the wire).</summary>
    public const int V1 = 1;

    /// <summary>Highest version this build can emit.</summary>
    public const int Current = V1;

    /// <summary>Highest version this build can read.</summary>
    public const int MaxSupported = V1;

    /// <summary>
    /// Returns true when a received envelope version can be processed
    /// by this build. V1 (and absent version, defaulted to V1) is
    /// always accepted.
    /// </summary>
    public static bool IsSupported(int version) =>
        version >= V1 && version <= MaxSupported;
}
