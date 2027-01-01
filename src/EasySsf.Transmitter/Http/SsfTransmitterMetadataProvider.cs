using EasySsf.Core;
using EasySsf.Core.Metadata;

namespace EasySsf.Transmitter.Http;

/// <summary>
/// The paths of the endpoints of a transmitter below its issuer: what
/// <see cref="SsfTransmitterEndpoints"/> serves and what
/// <see cref="DefaultSsfTransmitterMetadataProvider"/> publishes in the metadata.
/// </summary>
public static class SsfTransmitterEndpointPaths
{
    /// <summary>
    /// Where the JWK Set is published, below the issuer.
    /// </summary>
    public const string Jwks = "/jwks";

    /// <summary>
    /// The configuration endpoint (SSF 1.0, section 8.1.1), below the issuer.
    /// </summary>
    public const string Configuration = "/streams";

    /// <summary>
    /// The status endpoint (SSF 1.0, section 8.1.2), below the issuer.
    /// </summary>
    public const string Status = "/status";

    /// <summary>
    /// The endpoint to add a subject (SSF 1.0, section 8.1.3.2), below the issuer. The
    /// specification does not say where it is: a receiver has it from the metadata
    /// (<c>add_subject_endpoint</c>, section 7.1). Its examples have a colon in the path
    /// (<c>/subjects:add</c>), which this one has not: some HTTP clients and proxies send a colon
    /// percent-encoded, and a path without one is the same for all of them.
    /// </summary>
    public const string AddSubject = "/subjects/add";

    /// <summary>
    /// The endpoint to remove a subject (SSF 1.0, section 8.1.3.3), below the issuer, see
    /// <see cref="AddSubject"/>.
    /// </summary>
    public const string RemoveSubject = "/subjects/remove";

    /// <summary>
    /// The verification endpoint (SSF 1.0, section 8.1.4.2), below the issuer.
    /// </summary>
    public const string Verification = "/verify";

    /// <summary>
    /// The poll endpoints (RFC 8936), below the issuer; the identifier of the stream follows as a
    /// path segment.
    /// </summary>
    public const string Poll = "/poll";
}

/// <summary>
/// Makes the transmitter configuration metadata (SSF 1.0, section 7.1) a transmitter publishes
/// out of its settings, and says where its endpoints are. The transmitter itself knows nothing of
/// HTTP paths; an implementation belongs to whatever serves the endpoints: an application that
/// serves them itself, at paths of its own, replaces it, and <see cref="SsfTransmitterEndpoints"/>
/// goes with <see cref="DefaultSsfTransmitterMetadataProvider"/>. It keeps no state of a
/// transmitter and may be shared by several.
/// </summary>
public interface ISsfTransmitterMetadataProvider
{
    /// <summary>
    /// The metadata of a transmitter: the issuer, the endpoints, and what the settings say of
    /// delivery methods, authorization schemes and default subjects.
    /// </summary>
    /// <param name="settings">the settings of the transmitter</param>
    SsfTransmitterMetadata GetMetadata(SsfTransmitterSettings settings);

    /// <summary>
    /// The poll endpoint (RFC 8936) of a stream, which is not part of the metadata: a receiver
    /// learns it from the <c>delivery</c> of its stream (SSF 1.0, section 6.1.2).
    /// </summary>
    /// <param name="settings">the settings of the transmitter the stream belongs to</param>
    /// <param name="streamId">the identifier of the stream</param>
    /// <returns>where the receiver polls the stream, an https URL</returns>
    Uri GetPollEndpoint(SsfTransmitterSettings settings, string streamId);
}

/// <summary>
/// The metadata of a transmitter whose endpoints are at the default paths below its issuer
/// (<see cref="SsfTransmitterEndpointPaths"/>).
/// </summary>
public sealed class DefaultSsfTransmitterMetadataProvider : ISsfTransmitterMetadataProvider
{
    /// <summary>
    /// The one provider there needs to be: it keeps nothing.
    /// </summary>
    public static DefaultSsfTransmitterMetadataProvider Instance { get; } = new();

    /// <inheritdoc/>
    public Uri GetPollEndpoint(SsfTransmitterSettings settings, string streamId)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        return new Uri(settings.Issuer + SsfTransmitterEndpointPaths.Poll + "/" + streamId);
    }

    /// <inheritdoc/>
    public SsfTransmitterMetadata GetMetadata(SsfTransmitterSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string issuer = settings.Issuer;
        SsfTransmitterMetadata.Builder metadata = SsfTransmitterMetadata.CreateBuilder(issuer)
            .SpecVersion(SsfVersion.Ssf10)
            .JwksUri(new Uri(issuer + SsfTransmitterEndpointPaths.Jwks))
            .DeliveryMethodsSupported(settings.DeliveryMethods)
            .ConfigurationEndpoint(new Uri(issuer + SsfTransmitterEndpointPaths.Configuration))
            .StatusEndpoint(new Uri(issuer + SsfTransmitterEndpointPaths.Status))
            .VerificationEndpoint(new Uri(issuer + SsfTransmitterEndpointPaths.Verification))
            // how a receiver is authorized: a bearer token (RFC 6750) unless the settings say otherwise
            .AuthorizationSchemes(settings.AuthorizationSchemes)
            .DefaultSubjects(settings.DefaultSubjects);
        if (settings.SubjectManagementEnabled)
        {
            // both are optional (SSF 1.0, section 7.1): a transmitter whose receivers do not
            // manage subjects names neither
            metadata.AddSubjectEndpoint(new Uri(issuer + SsfTransmitterEndpointPaths.AddSubject))
                .RemoveSubjectEndpoint(new Uri(issuer + SsfTransmitterEndpointPaths.RemoveSubject));
        }
        return metadata.Build();
    }
}
