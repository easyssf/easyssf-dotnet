using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Support;

namespace EasySsf.Core.Stream;

/// <summary>
/// The configuration of an event stream (SSF 1.0, section 8.1.1), as a transmitter returns it:
/// what the receiver supplied and what the transmitter supplies. What a receiver asks of a stream
/// is a <see cref="SsfStreamRequest"/>; a transmitter completes one to a configuration with
/// <see cref="CreateBuilder"/>.
/// </summary>
public sealed record SsfStreamConfiguration
{
    /// <param name="claims">the members of the stream configuration, an empty object if <see langword="null"/></param>
    public SsfStreamConfiguration(JsonElement? claims)
    {
        if (claims is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            throw new ArgumentException("claims must be a JSON object", nameof(claims));
        }
        Claims = (claims is { ValueKind: JsonValueKind.Object } value) ? value.Clone() : SsfJson.EmptyObject;
    }

    /// <summary>
    /// The members of the stream configuration, a JSON object.
    /// </summary>
    public JsonElement Claims { get; }

    /// <param name="claims">the members of the stream configuration, may be <see langword="null"/></param>
    public static SsfStreamConfiguration From(JsonNode? claims)
    {
        return new SsfStreamConfiguration((claims is JsonObject) ? SsfJson.ToElement(claims) : null);
    }

    /// <summary>
    /// A stream the transmitter pushes events to.
    /// </summary>
    /// <param name="endpointUrl">the push endpoint of the receiver, as the transmitter reaches it</param>
    /// <param name="authorizationHeader">the <c>Authorization</c> header the transmitter has to send, may be <see langword="null"/></param>
    /// <param name="eventsRequested">the requested event types (alias or URI)</param>
    /// <param name="description">describes the stream, may be <see langword="null"/></param>
    [Obsolete("What a receiver asks of a stream is a SsfStreamRequest: use SsfStreamRequest.Push. Removed in a release after 0.10.0.")]
    public static SsfStreamConfiguration Push(Uri endpointUrl, string? authorizationHeader, IEnumerable<string> eventsRequested,
            string? description)
    {
        ArgumentNullException.ThrowIfNull(endpointUrl);
        JsonObject delivery = new()
        {
            ["method"] = SsfDeliveryMethod.Push.Uri(),
            ["endpoint_url"] = endpointUrl.ToString(),
        };
        if (authorizationHeader is not null)
        {
            delivery["authorization_header"] = authorizationHeader;
        }
        return Create(delivery, eventsRequested, description);
    }

    /// <summary>
    /// A stream the receiver polls events from.
    /// </summary>
    /// <param name="eventsRequested">the requested event types (alias or URI)</param>
    /// <param name="description">describes the stream, may be <see langword="null"/></param>
    [Obsolete("What a receiver asks of a stream is a SsfStreamRequest: use SsfStreamRequest.Poll. Removed in a release after 0.10.0.")]
    public static SsfStreamConfiguration Poll(IEnumerable<string> eventsRequested, string? description)
    {
        return Create(new JsonObject { ["method"] = SsfDeliveryMethod.Poll.Uri() }, eventsRequested, description);
    }

    private static SsfStreamConfiguration Create(JsonObject delivery, IEnumerable<string> eventsRequested, string? description)
    {
        ArgumentNullException.ThrowIfNull(eventsRequested);
        JsonArray events = [];
        foreach (string eventType in eventsRequested)
        {
            events.Add((JsonNode)SsfEventTypes.Resolve(eventType));
        }
        JsonObject claims = new() { ["delivery"] = delivery, ["events_requested"] = events };
        if (description is not null)
        {
            claims["description"] = description;
        }
        return From(claims);
    }

    /// <summary>
    /// The claims as a mutable node, for a request to the transmitter.
    /// </summary>
    public JsonObject ToJsonObject()
    {
        return JsonObject.Create(Claims)!;
    }

    public string? StreamId => Claims.StringMember("stream_id");

    public string? Issuer => Claims.StringMember("iss");

    /// <summary>
    /// The audiences of the SETs of this stream, empty if unknown.
    /// </summary>
    public IReadOnlyList<string> Audience
    {
        get
        {
            JsonElement? audience = Claims.Member("aud");
            return (audience is { ValueKind: JsonValueKind.String } single) ? [single.GetString()!] : Claims.StringArrayMember("aud");
        }
    }

    public IReadOnlyList<string> EventsSupported => Claims.StringArrayMember("events_supported");

    public IReadOnlyList<string> EventsRequested => Claims.StringArrayMember("events_requested");

    public IReadOnlyList<string> EventsDelivered => Claims.StringArrayMember("events_delivered");

    public string? Description => Claims.StringMember("description");

    /// <summary>
    /// The <c>delivery</c> member, <see langword="null"/> if absent or not an object.
    /// </summary>
    public JsonElement? Delivery => (Claims.Member("delivery") is { ValueKind: JsonValueKind.Object } delivery) ? delivery : null;

    /// <summary>
    /// How the SETs are delivered, read leniently; <see langword="null"/> if the configuration
    /// does not say. What the specification does not define in the delivery is in
    /// <see cref="Delivery"/>.
    /// </summary>
    public SsfStreamDelivery? StreamDelivery => SsfStreamDelivery.From(Delivery);

    /// <summary>
    /// The identifier of the delivery method as it is written, see <see cref="SsfDeliveryMethods.Uri"/>
    /// and, for a name of the drafts, <see cref="SsfStreamDelivery.DeliveryMethod"/>.
    /// </summary>
    public string? DeliveryMethod => Delivery?.StringMember("method");

    /// <summary>
    /// The push endpoint of the receiver or the poll endpoint of the transmitter;
    /// <see langword="null"/> if absent or not a URI.
    /// </summary>
    public Uri? DeliveryEndpointUrl => StreamDelivery?.EndpointUrl;

    /// <summary>
    /// How long the receiver has to wait between two verification requests
    /// (<c>min_verification_interval</c>, in seconds), <see langword="null"/> if the transmitter
    /// does not say.
    /// </summary>
    public TimeSpan? MinVerificationInterval => Seconds("min_verification_interval");

    /// <summary>
    /// How long the receiver may stay away before the transmitter may pause, disable or delete the
    /// stream (<c>inactivity_timeout</c>, in seconds), <see langword="null"/> if the transmitter
    /// does not say.
    /// </summary>
    public TimeSpan? InactivityTimeout => Seconds("inactivity_timeout");

    /// <summary>
    /// What the receiver supplied for the stream, read leniently: the members a
    /// <see cref="SsfStreamRequest"/> has, without the additional properties.
    /// </summary>
    public SsfStreamRequest Request => SsfStreamRequest.From(Claims);

    private static bool SameSecret(string expected, string? actual)
    {
        return actual is not null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(actual));
    }

    /// <summary>
    /// Whether the stream is what a receiver asks for: the delivery goes the same way to the same
    /// place, with the <c>Authorization</c> header that is asked for, if one is; the events
    /// requested are the same, in any order; and every additional property of the request, of the
    /// stream and of its delivery, is there with the same value. Values are compared as JSON:
    /// <c>10</c> and <c>10.0</c> are one number. What is asked for is never <c>null</c>, so a
    /// member the transmitter leaves out or returns as <c>null</c> is another value. A transmitter that does not return the <c>Authorization</c> header, as it is
    /// a secret, does not satisfy a request that names one: the receiver sends it again, as a
    /// header that was changed would otherwise never reach the transmitter.
    /// </summary>
    public bool Satisfies(SsfStreamRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Delivery is { } requested)
        {
            SsfStreamDelivery? delivery = StreamDelivery;
            if (!requested.HasSameTargetAs(delivery))
            {
                return false;
            }
            // a secret: compared without saying how much of it is the same by the time it takes
            if (requested.AuthorizationHeader is { } header && !SameSecret(header, delivery!.AuthorizationHeader))
            {
                return false;
            }
            if (!Holds(Delivery, requested.AdditionalProperties))
            {
                return false;
            }
        }
        if (!Holds(Claims, request.AdditionalProperties))
        {
            return false;
        }
        return request.EventsRequested is null || EventTypes(request.EventsRequested).SetEquals(EventTypes(EventsRequested));
    }

    /// <summary>
    /// Compares the members a transmitter supplies that the given claims hold with the ones of
    /// this configuration: <c>iss</c>, <c>aud</c>, <c>events_supported</c> and
    /// <c>events_delivered</c>. A receiver may send them back with an update or replace, but they
    /// have to match (SSF 1.0, sections 8.1.1.3 and 8.1.1.4).
    /// </summary>
    /// <param name="claims">the body of the request</param>
    /// <returns>the name of the first member that does not match, <see langword="null"/> if all do</returns>
    public string? MismatchOfTransmitterSupplied(JsonElement claims)
    {
        if (claims.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        SsfStreamConfiguration other = new(claims);
        if (claims.TryGetProperty("iss", out _) && Issuer != other.Issuer)
        {
            return "iss";
        }
        if (claims.TryGetProperty("aud", out _) && !Audience.SequenceEqual(other.Audience))
        {
            return "aud";
        }
        if (claims.TryGetProperty("events_supported", out _) && !EventsSupported.SequenceEqual(other.EventsSupported))
        {
            return "events_supported";
        }
        if (claims.TryGetProperty("events_delivered", out _) && !EventsDelivered.SequenceEqual(other.EventsDelivered))
        {
            return "events_delivered";
        }
        return null;
    }

    /// <summary>
    /// Starts the configuration of a stream from the request of a receiver, to which a transmitter
    /// adds what it supplies.
    /// </summary>
    public static Builder CreateBuilder(SsfStreamRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new Builder(request);
    }

    private static bool Holds(JsonElement? members, IReadOnlyDictionary<string, JsonElement> expected)
    {
        foreach ((string name, JsonElement value) in expected)
        {
            // what is asked for is never null, see SsfStreamDelivery and SsfStreamRequest, so a
            // member the transmitter leaves out or returns as null is another value
            if (members is not { ValueKind: JsonValueKind.Object } there || !there.TryGetProperty(name, out JsonElement actual)
                    || !JsonElement.DeepEquals(value, actual))
            {
                return false;
            }
        }
        return true;
    }

    private TimeSpan? Seconds(string name)
    {
        return (Claims.Member(name) is { ValueKind: JsonValueKind.Number } seconds && seconds.TryGetInt64(out long value) && value >= 0
            && value <= TimeSpan.MaxValue.TotalSeconds) ? TimeSpan.FromSeconds(value) : null;
    }

    private static HashSet<string> EventTypes(IEnumerable<string> eventTypes)
    {
        return new HashSet<string>(eventTypes.Select(SsfEventTypes.Resolve), StringComparer.Ordinal);
    }

    public bool Equals(SsfStreamConfiguration? other)
    {
        return other is not null && JsonElement.DeepEquals(Claims, other.Claims);
    }

    public override int GetHashCode()
    {
        return StreamId?.GetHashCode(StringComparison.Ordinal) ?? 0;
    }

    /// <summary>
    /// Without the <c>Authorization</c> header of the delivery, which is a secret.
    /// </summary>
    public override string ToString()
    {
        return $"SsfStreamConfiguration[streamId={StreamId}, issuer={Issuer}, audience=[{string.Join(", ", Audience)}], delivery={StreamDelivery}"
            + $", eventsDelivered=[{string.Join(", ", EventsDelivered)}]]";
    }

    /// <summary>
    /// Builds the configuration of a stream from the request of a receiver and what the
    /// transmitter supplies.
    /// </summary>
    public sealed class Builder
    {
        private readonly SsfStreamRequest _request;

        private string? _streamId;

        private string? _issuer;

        private IReadOnlyList<string> _audience = [];

        private IReadOnlyList<string> _eventsSupported = [];

        private IReadOnlyList<string>? _eventsDelivered;

        private SsfStreamDelivery _delivery;

        private TimeSpan? _minVerificationInterval;

        private TimeSpan? _inactivityTimeout;

        internal Builder(SsfStreamRequest request)
        {
            _request = request;
            _delivery = request.Delivery ?? SsfStreamDelivery.Poll();
        }

        /// <summary>
        /// The identifier the transmitter gives the stream.
        /// </summary>
        public Builder StreamId(string streamId)
        {
            _streamId = streamId;
            return this;
        }

        /// <summary>
        /// The issuer of the transmitter.
        /// </summary>
        public Builder Issuer(string issuer)
        {
            _issuer = issuer;
            return this;
        }

        /// <summary>
        /// The audiences of the SETs of the stream.
        /// </summary>
        public Builder Audience(IEnumerable<string> audience)
        {
            ArgumentNullException.ThrowIfNull(audience);
            _audience = [.. audience];
            return this;
        }

        /// <summary>
        /// The event types the transmitter can send (alias or URI).
        /// </summary>
        public Builder EventsSupported(IEnumerable<string> eventsSupported)
        {
            ArgumentNullException.ThrowIfNull(eventsSupported);
            _eventsSupported = eventsSupported.Select(SsfEventTypes.Resolve).Distinct(StringComparer.Ordinal).ToArray();
            return this;
        }

        /// <summary>
        /// The event types the stream delivers (alias or URI). By default those of the requested
        /// ones the transmitter supports, and all it supports for a request that names none.
        /// </summary>
        public Builder EventsDelivered(IEnumerable<string> eventsDelivered)
        {
            ArgumentNullException.ThrowIfNull(eventsDelivered);
            _eventsDelivered = eventsDelivered.Select(SsfEventTypes.Resolve).Distinct(StringComparer.Ordinal).ToArray();
            return this;
        }

        /// <summary>
        /// The delivery of the stream, in place of the one the receiver asked for: with the poll
        /// endpoint of the transmitter. By default what the receiver asked for, polling if it did
        /// not say.
        /// </summary>
        public Builder Delivery(SsfStreamDelivery delivery)
        {
            ArgumentNullException.ThrowIfNull(delivery);
            _delivery = delivery;
            return this;
        }

        /// <summary>
        /// How long the receiver has to wait between two verification requests, <see langword="null"/> to leave it out.
        /// </summary>
        public Builder MinVerificationInterval(TimeSpan? minVerificationInterval)
        {
            _minVerificationInterval = minVerificationInterval;
            return this;
        }

        /// <summary>
        /// How long the receiver may stay away, <see langword="null"/> to leave it out.
        /// </summary>
        public Builder InactivityTimeout(TimeSpan? inactivityTimeout)
        {
            _inactivityTimeout = inactivityTimeout;
            return this;
        }

        /// <summary>
        /// The configuration as the transmitter returns it. The <c>Authorization</c> header of a
        /// push delivery is a secret of the receiver and left out; the transmitter keeps it with
        /// the request.
        /// </summary>
        /// <exception cref="InvalidOperationException">if the stream has no identifier or no issuer</exception>
        public SsfStreamConfiguration Build()
        {
            if (string.IsNullOrWhiteSpace(_streamId) || string.IsNullOrWhiteSpace(_issuer))
            {
                throw new InvalidOperationException("A stream configuration needs a stream id and an issuer");
            }
            IReadOnlyList<string>? requested = _request.EventsRequested;
            IReadOnlyList<string> delivered = _eventsDelivered
                ?? ((requested is not null) ? requested.Where(_eventsSupported.Contains).ToArray() : _eventsSupported);
            JsonObject claims = new()
            {
                ["stream_id"] = _streamId,
                ["iss"] = _issuer,
                ["aud"] = Array(_audience),
                ["delivery"] = _delivery.WithoutAuthorizationHeader().ToJsonObject(),
                ["events_supported"] = Array(_eventsSupported),
            };
            if (requested is not null)
            {
                claims["events_requested"] = Array(requested);
            }
            claims["events_delivered"] = Array(delivered);
            if (_request.Description is not null)
            {
                claims["description"] = _request.Description;
            }
            if (_minVerificationInterval is { } interval)
            {
                claims["min_verification_interval"] = (long)interval.TotalSeconds;
            }
            if (_inactivityTimeout is { } timeout)
            {
                claims["inactivity_timeout"] = (long)timeout.TotalSeconds;
            }
            return From(claims);
        }

        private static JsonArray Array(IEnumerable<string> values)
        {
            JsonArray array = [];
            foreach (string value in values)
            {
                array.Add((JsonNode)value);
            }
            return array;
        }
    }
}
