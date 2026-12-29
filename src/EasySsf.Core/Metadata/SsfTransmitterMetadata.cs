using System.Text.Json;

using EasySsf.Core.Support;

namespace EasySsf.Core.Metadata;

/// <summary>
/// The transmitter configuration metadata published at <c>.well-known/ssf-configuration</c> (SSF
/// 1.0, section 7.1).
/// </summary>
public sealed record SsfTransmitterMetadata
{
    /// <summary>
    /// The <c>spec_version</c> of the final SSF 1.0 specification.
    /// </summary>
    public const string SpecVersion10 = "1_0";

    /// <param name="issuer">the transmitter issuer</param>
    /// <param name="jwksUri">location of the transmitter's JWK Set, may be <see langword="null"/></param>
    /// <param name="claims">all members of the metadata document, an empty object if <see langword="null"/></param>
    public SsfTransmitterMetadata(string issuer, Uri? jwksUri, JsonElement? claims)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        if (claims is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            throw new ArgumentException("claims must be a JSON object", nameof(claims));
        }
        Issuer = issuer;
        JwksUri = jwksUri;
        Claims = (claims is { ValueKind: JsonValueKind.Object } value) ? value.Clone() : SsfJson.EmptyObject;
    }

    /// <summary>
    /// The transmitter issuer.
    /// </summary>
    public string Issuer { get; }

    /// <summary>
    /// Location of the transmitter's JWK Set, may be <see langword="null"/>.
    /// </summary>
    public Uri? JwksUri { get; }

    /// <summary>
    /// All members of the metadata document, a JSON object.
    /// </summary>
    public JsonElement Claims { get; }

    /// <summary>
    /// The version of the specification the transmitter implements (<c>spec_version</c>),
    /// <see langword="null"/> if the transmitter does not say.
    /// </summary>
    public string? SpecVersion => Claims.StringMember("spec_version");

    /// <summary>
    /// The delivery method URIs the transmitter supports (<c>delivery_methods_supported</c>), empty
    /// if the transmitter does not say.
    /// </summary>
    public IReadOnlyList<string> DeliveryMethodsSupported => Claims.StringArrayMember("delivery_methods_supported");

    /// <summary>
    /// Whether the transmitter supports the delivery method; <see langword="true"/> as well if it
    /// does not say which methods it supports.
    /// </summary>
    public bool SupportsDeliveryMethod(SsfDeliveryMethod method)
    {
        IReadOnlyList<string> supported = DeliveryMethodsSupported;
        return supported.Count == 0 || supported.Contains(method.Uri());
    }

    /// <summary>
    /// The members of a complex subject the transmitter requires to be understood
    /// (<c>critical_subject_members</c>), empty if none.
    /// </summary>
    public IReadOnlyList<string> CriticalSubjectMembers => Claims.StringArrayMember("critical_subject_members");

    /// <summary>
    /// The authorization schemes of the management endpoints (<c>authorization_schemes</c>), each a
    /// JSON object with a <c>spec_urn</c>, empty if the transmitter does not say.
    /// </summary>
    public IReadOnlyList<JsonElement> AuthorizationSchemes
    {
        get
        {
            if (Claims.Member("authorization_schemes") is not { ValueKind: JsonValueKind.Array } schemes)
            {
                return [];
            }
            return schemes.EnumerateArray().Where(scheme => scheme.ValueKind == JsonValueKind.Object).ToList().AsReadOnly();
        }
    }

    /// <summary>
    /// Which subjects a stream receives events for by default (<c>default_subjects</c>): <c>ALL</c>
    /// or <c>NONE</c>, <see langword="null"/> if the transmitter does not say.
    /// </summary>
    public string? DefaultSubjects => Claims.StringMember("default_subjects");

    /// <summary>
    /// Endpoint to create, read, update and delete streams, may be <see langword="null"/>.
    /// </summary>
    public Uri? ConfigurationEndpoint => Endpoint("configuration_endpoint");

    /// <summary>
    /// Endpoint to read and update the status of a stream, may be <see langword="null"/>.
    /// </summary>
    public Uri? StatusEndpoint => Endpoint("status_endpoint");

    /// <summary>
    /// Endpoint to add subjects to a stream, may be <see langword="null"/>.
    /// </summary>
    public Uri? AddSubjectEndpoint => Endpoint("add_subject_endpoint");

    /// <summary>
    /// Endpoint to remove subjects from a stream, may be <see langword="null"/>.
    /// </summary>
    public Uri? RemoveSubjectEndpoint => Endpoint("remove_subject_endpoint");

    /// <summary>
    /// Endpoint to request a verification event, may be <see langword="null"/>.
    /// </summary>
    public Uri? VerificationEndpoint => Endpoint("verification_endpoint");

    /// <exception cref="UriFormatException">if the member is not a URI</exception>
    private Uri? Endpoint(string name)
    {
        string? value = Claims.StringMember(name);
        return (value is not null) ? new Uri(value, UriKind.RelativeOrAbsolute) : null;
    }

    /// <summary>
    /// The version of the specification the transmitter names, see <see cref="SpecVersion"/>: the
    /// first implementer's draft if it names none (SSF 1.0, section 7.1), <see langword="null"/>
    /// for a version easyssf does not know.
    /// </summary>
    public SsfVersion? Version => SsfVersions.From(SpecVersion);

    /// <summary>
    /// Reads the metadata of a transmitter from its claims, strictly.
    /// </summary>
    /// <exception cref="ArgumentException">if the claims are no object, have no <c>issuer</c>, or a <c>jwks_uri</c> that is no URI</exception>
    public static SsfTransmitterMetadata Parse(JsonElement claims)
    {
        if (claims.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("The transmitter metadata must be a JSON object", nameof(claims));
        }
        string issuer = claims.StringMember("issuer") ?? throw new ArgumentException("The transmitter metadata has no issuer", nameof(claims));
        Uri? jwksUri = null;
        if (claims.Member("jwks_uri") is { ValueKind: not JsonValueKind.Null } jwks
                && (jwks.ValueKind != JsonValueKind.String || !Uri.TryCreate(jwks.GetString(), UriKind.Absolute, out jwksUri)))
        {
            throw new ArgumentException("The jwks_uri of the transmitter metadata is no URI", nameof(claims));
        }
        return new SsfTransmitterMetadata(issuer, jwksUri, claims);
    }

    /// <summary>
    /// The lenient counterpart of <see cref="Parse"/>.
    /// </summary>
    /// <returns>the metadata, <see langword="null"/> if the claims cannot be read as such</returns>
    public static SsfTransmitterMetadata? From(JsonElement? claims)
    {
        try
        {
            return (claims is { } value) ? Parse(value) : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Starts the metadata of a transmitter, for the one that publishes it.
    /// </summary>
    /// <param name="issuer">the issuer of the transmitter</param>
    public static Builder CreateBuilder(string issuer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        return new Builder(issuer);
    }

    /// <summary>
    /// Writes the metadata of a transmitter: a method for each member of SSF 1.0, section 7.1, and
    /// <see cref="Claim"/> for any other.
    /// </summary>
    public sealed class Builder
    {
        private readonly string _issuer;

        private readonly System.Text.Json.Nodes.JsonObject _known = [];

        private readonly System.Text.Json.Nodes.JsonObject _further = [];

        private Uri? _jwksUri;

        internal Builder(string issuer)
        {
            _issuer = issuer;
        }

        /// <summary>
        /// The version of the specification the transmitter follows, <c>spec_version</c>.
        /// </summary>
        public Builder SpecVersion(SsfVersion? version)
        {
            return Set("spec_version", version?.Value());
        }

        /// <summary>
        /// Where the keys of the transmitter are, <c>jwks_uri</c>.
        /// </summary>
        public Builder JwksUri(Uri? jwksUri)
        {
            _jwksUri = jwksUri;
            return Set("jwks_uri", jwksUri?.ToString());
        }

        /// <summary>
        /// The delivery methods the transmitter offers, <c>delivery_methods_supported</c>.
        /// </summary>
        public Builder DeliveryMethodsSupported(IEnumerable<SsfDeliveryMethod>? deliveryMethods)
        {
            return Set("delivery_methods_supported", deliveryMethods?.Select(method => method.Uri()));
        }

        /// <summary>
        /// The endpoint of the stream configuration, <c>configuration_endpoint</c>.
        /// </summary>
        public Builder ConfigurationEndpoint(Uri? endpoint)
        {
            return Set("configuration_endpoint", endpoint?.ToString());
        }

        /// <summary>
        /// The endpoint of the stream status, <c>status_endpoint</c>.
        /// </summary>
        public Builder StatusEndpoint(Uri? endpoint)
        {
            return Set("status_endpoint", endpoint?.ToString());
        }

        /// <summary>
        /// The endpoint that adds a subject to a stream, <c>add_subject_endpoint</c>.
        /// </summary>
        public Builder AddSubjectEndpoint(Uri? endpoint)
        {
            return Set("add_subject_endpoint", endpoint?.ToString());
        }

        /// <summary>
        /// The endpoint that removes a subject from a stream, <c>remove_subject_endpoint</c>.
        /// </summary>
        public Builder RemoveSubjectEndpoint(Uri? endpoint)
        {
            return Set("remove_subject_endpoint", endpoint?.ToString());
        }

        /// <summary>
        /// The endpoint a receiver asks for a verification event at, <c>verification_endpoint</c>.
        /// </summary>
        public Builder VerificationEndpoint(Uri? endpoint)
        {
            return Set("verification_endpoint", endpoint?.ToString());
        }

        /// <summary>
        /// The members of a complex subject a receiver has to understand, <c>critical_subject_members</c>.
        /// </summary>
        public Builder CriticalSubjectMembers(IEnumerable<string>? members)
        {
            return Set("critical_subject_members", members);
        }

        /// <summary>
        /// How a receiver is authorized, <c>authorization_schemes</c>, each by its <c>spec_urn</c>:
        /// <c>urn:ietf:rfc:6749</c> for OAuth 2.0.
        /// </summary>
        public Builder AuthorizationSchemes(IEnumerable<string>? specUrns)
        {
            if (specUrns is null)
            {
                _known.Remove("authorization_schemes");
                return this;
            }
            System.Text.Json.Nodes.JsonArray schemes = [];
            foreach (string specUrn in specUrns)
            {
                schemes.Add((System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject { ["spec_urn"] = specUrn });
            }
            _known["authorization_schemes"] = schemes;
            return this;
        }

        /// <summary>
        /// Whether a new stream has all subjects or none, <c>default_subjects</c>: <c>ALL</c> or <c>NONE</c>.
        /// </summary>
        public Builder DefaultSubjects(string? defaultSubjects)
        {
            return Set("default_subjects", defaultSubjects);
        }

        /// <summary>
        /// Any other member of the metadata.
        /// </summary>
        /// <param name="name">the name of the member</param>
        /// <param name="value">its value, <see langword="null"/> to take the member out</param>
        public Builder Claim(string name, System.Text.Json.Nodes.JsonNode? value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            _further.Remove(name);
            if (value is not null)
            {
                _further[name] = value.DeepClone();
            }
            return this;
        }

        /// <summary>
        /// The metadata with what was set, in the order of the specification.
        /// </summary>
        public SsfTransmitterMetadata Build()
        {
            System.Text.Json.Nodes.JsonObject claims = [];
            foreach (string name in new[]
            {
                "spec_version", "issuer", "jwks_uri", "delivery_methods_supported", "configuration_endpoint", "status_endpoint",
                "add_subject_endpoint", "remove_subject_endpoint", "verification_endpoint", "critical_subject_members",
                "authorization_schemes", "default_subjects",
            })
            {
                if (name == "issuer")
                {
                    claims[name] = _issuer;
                }
                else if (_known[name] is { } value)
                {
                    claims[name] = value.DeepClone();
                }
            }
            foreach ((string name, System.Text.Json.Nodes.JsonNode? value) in _further)
            {
                claims[name] = value?.DeepClone();
            }
            return new SsfTransmitterMetadata(_issuer, _jwksUri, SsfJson.ToElement(claims));
        }

        private Builder Set(string name, string? value)
        {
            _known.Remove(name);
            if (value is not null)
            {
                _known[name] = value;
            }
            return this;
        }

        private Builder Set(string name, IEnumerable<string>? values)
        {
            _known.Remove(name);
            if (values is not null)
            {
                System.Text.Json.Nodes.JsonArray array = [];
                foreach (string value in values)
                {
                    array.Add((System.Text.Json.Nodes.JsonNode)value);
                }
                _known[name] = array;
            }
            return this;
        }
    }

    public bool Equals(SsfTransmitterMetadata? other)
    {
        return other is not null && Issuer == other.Issuer && JwksUri == other.JwksUri && JsonElement.DeepEquals(Claims, other.Claims);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Issuer, JwksUri);
    }

    public override string ToString()
    {
        return Claims.GetRawText();
    }
}
