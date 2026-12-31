using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Auth;

namespace EasySsf.Transmitter.Registration;

/// <summary>
/// What a transmitter knows of one of its receivers apart from its streams: who it is and what it
/// may have. A receiver need not be registered; one that is not gets what the transmitter offers
/// to everybody.
/// <para>
/// A registration is the transmitter's, not the receiver's: the receiver cannot read or change it
/// through the stream management API, where it shows only in what a stream configuration says the
/// stream can deliver.
/// </para>
/// </summary>
public sealed class SsfReceiverRegistration
{
    private readonly IReadOnlyList<string> _audience = [];

    private readonly IReadOnlyList<string>? _events;

    private readonly IReadOnlySet<SsfDeliveryMethod>? _deliveryMethods;

    private readonly IReadOnlyList<string> _pushEndpointPatterns = [];

    private readonly TimeSpan? _minVerificationInterval;

    private readonly JsonElement _attributes = SsfJson.EmptyObject;

    /// <param name="name">
    /// the name of the receiver at its transmitter: what the
    /// <see cref="ISsfReceiverAuthenticator"/> calls it, and what its streams are kept under
    /// </param>
    public SsfReceiverRegistration(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
    }

    /// <summary>
    /// The name of the receiver at its transmitter.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The OAuth 2.0 client the receiver is, if it is known as one: the client its access tokens
    /// are issued to.
    /// </summary>
    public string? ClientId { get; init; }

    /// <summary>
    /// What the receiver is, for whoever operates the transmitter.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// The audiences of the SETs for the receiver, the <c>aud</c> of its streams; empty for the
    /// ones the transmitter gives every receiver.
    /// </summary>
    public IReadOnlyList<string> Audience
    {
        get => _audience;
        init => _audience = [.. value ?? []];
    }

    /// <summary>
    /// The event types the receiver may get, as aliases or URIs; <see langword="null"/> if it may
    /// get all the transmitter supports.
    /// </summary>
    public IReadOnlyList<string>? Events
    {
        get => _events;
        init => _events = (value is null) ? null : SsfEventTypes.ResolveAll(value);
    }

    /// <summary>
    /// The delivery methods the receiver may ask for; <see langword="null"/> if it may ask for all
    /// the transmitter offers.
    /// </summary>
    public IReadOnlySet<SsfDeliveryMethod>? DeliveryMethods
    {
        get => _deliveryMethods;
        init => _deliveryMethods = (value is null) ? null : new HashSet<SsfDeliveryMethod>(value);
    }

    /// <summary>
    /// The most the receiver may do, whatever its credentials allow; everything by default.
    /// </summary>
    public SsfReceiverAccess Access { get; init; } = SsfReceiverAccess.Manage;

    /// <summary>
    /// Where the transmitter may push the SETs of the receiver, as <see cref="SsfUrlPatterns"/>
    /// reads them: a URL with a path, or such a URL with <c>*</c> at its end. Scheme, host and
    /// port are always the ones of a pattern, and a URL that names another place than it looks
    /// like fits none. Empty if it may push wherever the
    /// receiver says, within what the transmitter pushes to at all.
    /// </summary>
    public IReadOnlyList<string> PushEndpointPatterns
    {
        get => _pushEndpointPatterns;
        init
        {
            string[] patterns = [.. value ?? []];
            SsfUrlPatterns.Validate(patterns);
            _pushEndpointPatterns = patterns;
        }
    }

    /// <summary>
    /// How long this receiver has to wait between two verification requests for a stream
    /// (<c>min_verification_interval</c>, SSF 1.0, section 8.1.1), in place of what the transmitter
    /// says for all receivers; <see cref="TimeSpan.Zero"/> for no limit, <see langword="null"/> if
    /// the interval of the transmitter holds.
    /// </summary>
    public TimeSpan? MinVerificationInterval
    {
        get => _minVerificationInterval;
        init
        {
            if (value is { } interval)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.Zero);
            }
            _minVerificationInterval = value;
        }
    }

    /// <summary>
    /// After how long without activity of this receiver its stream is paused, disabled or deleted
    /// (<c>inactivity_timeout</c>, SSF 1.0, section 8.1.1), in place of what the transmitter says
    /// for all receivers; <see cref="TimeSpan.Zero"/> for never, <see langword="null"/> if the
    /// timeout of the transmitter holds. What becomes of the stream then is the transmitter's to
    /// say for all of them.
    /// </summary>
    public TimeSpan? InactivityTimeout
    {
        get => _inactivityTimeout;
        init
        {
            if (value is { } timeout && timeout != TimeSpan.Zero)
            {
                ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.FromSeconds(1));
            }
            _inactivityTimeout = value;
        }
    }

    private readonly TimeSpan? _inactivityTimeout;

    /// <summary>
    /// Whether a stream of this receiver gets a verification event when it was created, without
    /// the receiver asking for one (SSF 1.0, section 8.1.4.1), in place of what the transmitter
    /// says for all receivers; <see langword="null"/> if the setting of the transmitter holds.
    /// </summary>
    public bool? VerifyStreamAfterCreation { get; init; }

    /// <summary>
    /// Whether a stream of this receiver gets a verification event whatever its status, paused or
    /// disabled included. It does not unless this says so: SSF 1.0, section 8.1.2 has a paused or
    /// disabled stream transmit nothing and exempts no event, which is how the conformance suite
    /// of the OpenID Foundation reads it. A paused stream keeps the verification event for when it
    /// is enabled, and a disabled one gets none.
    /// <para>
    /// With <see langword="true"/> a receiver that asks whether its stream delivers gets an answer
    /// for a paused and a disabled stream too, going by section 8.1.4, which lets a transmitter
    /// send a verification event at any time; Keycloak does so. It is something a transmitter and
    /// a receiver agree on before the receiver creates its stream, which is why it is said here
    /// and not for all receivers of a transmitter. <see langword="null"/> for the letter of
    /// section 8.1.2.
    /// </para>
    /// </summary>
    public bool? VerificationRegardlessOfStatus { get; init; }

    /// <summary>
    /// Whether the pushes to this receiver carry the trace context of the transmitter (W3C Trace
    /// Context, <c>traceparent</c> and <c>tracestate</c>), so that what the receiver does with a
    /// SET shows in the same trace as its publication. It tells the receiver the identifiers of
    /// the traces of the transmitter, which is why it is said here, for a receiver of the same
    /// organisation, and not for all of them: without it, <see langword="null"/> or
    /// <see langword="false"/>, a push carries nothing of a trace, whatever is traced.
    /// </summary>
    public bool? TracePropagation { get; init; }

    /// <summary>
    /// The version of the protocol the receiver speaks, SSF 1.0 by default. A receiver of
    /// <see cref="SsfProfile.SseCaep"/> names the delivery methods as the drafts did and gets
    /// its SETs in their shape, from a transmitter that speaks that profile
    /// (<c>SsfTransmitterSettings.Profiles</c>); from any other it is a receiver of SSF 1.0.
    /// </summary>
    public SsfProfile Profile { get; init; } = SsfProfile.Ssf10;

    /// <summary>
    /// The status a stream of this receiver has when it was created. A stream is enabled then, so
    /// that it delivers from the start, unless this says otherwise: paused for a receiver whose
    /// stream is looked at before it is delivered to, which keeps what is published meanwhile, or
    /// disabled, which does not (SSF 1.0, section 8.1.2). <see langword="null"/> for enabled.
    /// </summary>
    public SsfStreamState? DefaultStreamStatus { get; init; }

    /// <summary>
    /// What the application keeps with the receiver, a JSON object: a tenant, a contact, a plan.
    /// The transmitter does not look at it.
    /// </summary>
    public JsonElement Attributes
    {
        get => _attributes;
        init => _attributes = (value.ValueKind == JsonValueKind.Object) ? value.Clone()
            : throw new ArgumentException("The attributes of a receiver are a JSON object", nameof(value));
    }

    /// <summary>
    /// Whether the transmitter may push the SETs of this receiver to the URL: the
    /// <c>endpoint_url</c> of a stream is chosen by the receiver (RFC 8935, section 2), and a
    /// receiver whose credentials are in the wrong hands would have the events of its stream sent
    /// anywhere, or the transmitter call whatever it can reach.
    /// </summary>
    /// <returns>whether it fits one of the patterns, or there are none</returns>
    public bool AllowsPushEndpoint(Uri endpointUrl)
    {
        ArgumentNullException.ThrowIfNull(endpointUrl);
        return PushEndpointPatterns.Count == 0 || SsfUrlPatterns.Matches(PushEndpointPatterns, endpointUrl);
    }

    /// <summary>
    /// The event types of the transmitter the streams of this receiver can deliver, in that
    /// order: the <c>events_supported</c> of its stream configurations (SSF 1.0, section 8.1.1).
    /// </summary>
    public IReadOnlyList<string> EventsOutOf(IReadOnlyList<string> supported)
    {
        ArgumentNullException.ThrowIfNull(supported);
        return (Events is { } events) ? supported.Where(events.Contains).ToArray() : supported;
    }

    /// <summary>
    /// The delivery methods of the transmitter this receiver may ask for.
    /// </summary>
    public IReadOnlyCollection<SsfDeliveryMethod> DeliveryMethodsOutOf(IReadOnlyCollection<SsfDeliveryMethod> offered)
    {
        ArgumentNullException.ThrowIfNull(offered);
        return (DeliveryMethods is { } methods) ? offered.Where(methods.Contains).ToArray() : offered;
    }

    /// <summary>
    /// The registration as JSON, as a store keeps it, with the member names of the Java library.
    /// </summary>
    public JsonObject ToJsonObject()
    {
        JsonObject json = new() { ["name"] = Name };
        if (ClientId is not null)
        {
            json["client_id"] = ClientId;
        }
        if (Description is not null)
        {
            json["description"] = Description;
        }
        json["audience"] = new JsonArray([.. Audience.Select(one => (JsonNode)one)]);
        if (Events is { } events)
        {
            json["events"] = new JsonArray([.. events.Select(one => (JsonNode)one)]);
        }
        if (DeliveryMethods is { } methods)
        {
            json["delivery_methods"] = new JsonArray([.. methods.Order().Select(method => (JsonNode)((method == SsfDeliveryMethod.Push) ? "PUSH" : "POLL"))]);
        }
        json["access"] = (Access == SsfReceiverAccess.Manage) ? "MANAGE" : "READ";
        json["push_endpoint_patterns"] = new JsonArray([.. PushEndpointPatterns.Select(one => (JsonNode)one)]);
        if (MinVerificationInterval is { } interval)
        {
            json["min_verification_interval"] = (long)interval.TotalSeconds;
        }
        if (VerifyStreamAfterCreation is { } verify)
        {
            json["verify_stream_after_creation"] = verify;
        }
        if (InactivityTimeout is { } timeout)
        {
            json["inactivity_timeout"] = (long)timeout.TotalSeconds;
        }
        if (DefaultStreamStatus is { } status)
        {
            json["default_stream_status"] = status.Value();
        }
        if (VerificationRegardlessOfStatus is { } regardless)
        {
            json["verification_regardless_of_status"] = regardless;
        }
        if (TracePropagation is { } propagated)
        {
            json["trace_propagation"] = propagated;
        }
        // always, in the words of the Java library, which reads the registrations of a table both share
        json["profile"] = Profile.Value();
        json["attributes"] = JsonObject.Create(Attributes);
        return json;
    }

    private static bool? Flag(JsonElement json, string name)
    {
        return json.Member(name) switch
        {
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            _ => null,
        };
    }

    /// <summary>
    /// A registration from the JSON of <see cref="ToJsonObject"/>. What this library does not have
    /// is passed over.
    /// </summary>
    /// <exception cref="ArgumentException">if it is no registration: no object, or without a name</exception>
    public static SsfReceiverRegistration Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object || json.StringMember("name") is not { Length: > 0 } name)
        {
            throw new ArgumentException("A registration is a JSON object with a name", nameof(json));
        }
        return new SsfReceiverRegistration(name)
        {
            ClientId = json.StringMember("client_id"),
            Description = json.StringMember("description"),
            Audience = json.StringArrayMember("audience"),
            Events = (json.Member("events") is { ValueKind: JsonValueKind.Array }) ? json.StringArrayMember("events") : null,
            DeliveryMethods = (json.Member("delivery_methods") is { ValueKind: JsonValueKind.Array })
                ? json.StringArrayMember("delivery_methods").Select(method => string.Equals(method, "PUSH", StringComparison.OrdinalIgnoreCase)
                    ? SsfDeliveryMethod.Push : SsfDeliveryMethod.Poll).ToHashSet()
                : null,
            Access = string.Equals(json.StringMember("access"), "READ", StringComparison.OrdinalIgnoreCase) ? SsfReceiverAccess.Read : SsfReceiverAccess.Manage,
            PushEndpointPatterns = json.StringArrayMember("push_endpoint_patterns"),
            MinVerificationInterval = (json.Member("min_verification_interval") is { ValueKind: JsonValueKind.Number } interval
                    && interval.TryGetInt64(out long seconds) && seconds >= 0)
                ? TimeSpan.FromSeconds(seconds) : null,
            VerifyStreamAfterCreation = Flag(json, "verify_stream_after_creation"),
            // zero is never; a value that is no timeout is none
            InactivityTimeout = (json.Member("inactivity_timeout") is { ValueKind: JsonValueKind.Number } inactivity
                    && inactivity.TryGetInt64(out long quiet) && quiet >= 0)
                ? TimeSpan.FromSeconds(quiet) : null,
            DefaultStreamStatus = SsfStreamStates.From(json.StringMember("default_stream_status")),
            VerificationRegardlessOfStatus = Flag(json, "verification_regardless_of_status"),
            TracePropagation = Flag(json, "trace_propagation"),
            // one that was stored before there were profiles, or with one this library does not know
            Profile = SsfProfiles.From(json.StringMember("profile")) ?? SsfProfile.Ssf10,
            Attributes = (json.Member("attributes") is { ValueKind: JsonValueKind.Object } attributes) ? attributes : SsfJson.EmptyObject,
        };
    }

    /// <summary>
    /// The name and the client: no audience, no pattern and no attribute, which may be nobody
    /// else's business.
    /// </summary>
    public override string ToString()
    {
        return "SsfReceiverRegistration[" + Name + ((ClientId is null) ? "" : ", client " + ClientId) + "]";
    }
}

/// <summary>
/// Where the registrations of the receivers of one transmitter are kept. The name of a receiver
/// and the identifier of a client are unique for that transmitter.
/// <para>
/// It is asked from two sides. What authenticates a request asks with what the credentials say,
/// the client an access token was issued to for example, and learns which receiver that is. The
/// transmitter asks with the name of the receiver, and learns what its streams may have.
/// </para>
/// </summary>
public interface ISsfReceiverRegistrationStore
{
    /// <summary>
    /// The registration of the receiver with a name, <see langword="null"/> if it has none.
    /// </summary>
    ValueTask<SsfReceiverRegistration?> FindByNameAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// The registration of the receiver that is an OAuth 2.0 client, <see langword="null"/> if none is.
    /// </summary>
    ValueTask<SsfReceiverRegistration?> FindByClientIdAsync(string clientId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The registrations of the receivers of the transmitter, by name.
    /// </summary>
    ValueTask<IReadOnlyList<SsfReceiverRegistration>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a registration, or replaces the one of that name.
    /// </summary>
    /// <exception cref="ArgumentException">if another receiver of the transmitter is the client of this registration already</exception>
    ValueTask SaveAsync(SsfReceiverRegistration registration, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a registration. The streams of the receiver stay: it is a receiver as every one
    /// that is not registered from then on.
    /// </summary>
    /// <returns>whether there was such a registration</returns>
    ValueTask<bool> DeleteAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="ISsfReceiverRegistrationStore"/> that keeps the registrations in memory.
/// </summary>
public sealed class InMemorySsfReceiverRegistrationStore : ISsfReceiverRegistrationStore
{
    private readonly Lock _lock = new();

    private readonly SortedDictionary<string, SsfReceiverRegistration> _byName = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public ValueTask<SsfReceiverRegistration?> FindByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        lock (_lock)
        {
            return ValueTask.FromResult(_byName.GetValueOrDefault(name));
        }
    }

    /// <inheritdoc/>
    public ValueTask<SsfReceiverRegistration?> FindByClientIdAsync(string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        lock (_lock)
        {
            return ValueTask.FromResult(_byName.Values.FirstOrDefault(registration => registration.ClientId == clientId));
        }
    }

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<SsfReceiverRegistration>> ListAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return ValueTask.FromResult<IReadOnlyList<SsfReceiverRegistration>>([.. _byName.Values]);
        }
    }

    /// <inheritdoc/>
    public ValueTask SaveAsync(SsfReceiverRegistration registration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        lock (_lock)
        {
            if (registration.ClientId is { } clientId && _byName.Values.Any(other => other.ClientId == clientId && other.Name != registration.Name))
            {
                // the client is named, as the configuration names it; whose it is already is not
                throw new ArgumentException("The client " + clientId + " is another receiver of the transmitter already", nameof(registration));
            }
            _byName[registration.Name] = registration;
        }
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc/>
    public ValueTask<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        lock (_lock)
        {
            return ValueTask.FromResult(_byName.Remove(name));
        }
    }
}
