using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Support;

namespace EasySsf.Core.Stream;

/// <summary>
/// What a receiver supplies for an event stream (SSF 1.0, section 8.1.1, the members marked
/// Receiver-Supplied): how the SETs are delivered, which events it asks for and a description. It
/// is the body of a request to create (section 8.1.1.1), update (section 8.1.1.3) or replace
/// (section 8.1.1.4) a stream; the transmitter answers with a <see cref="SsfStreamConfiguration"/>.
/// <para>
/// Every member is optional, and one that is not named is not the same as an empty one: an update
/// changes only what it names.
/// </para>
/// </summary>
public sealed record SsfStreamRequest
{
    /// <summary>
    /// The members of a stream configuration the specification defines (SSF 1.0, section 8.1.1),
    /// which are no additional properties.
    /// </summary>
    private static readonly HashSet<string> KnownProperties = new(StringComparer.Ordinal)
    {
        "stream_id", "iss", "aud", "events_supported", "events_requested", "events_delivered", "delivery",
        "min_verification_interval", "inactivity_timeout", "description",
    };

    private SsfStreamRequest(SsfStreamDelivery? delivery, IReadOnlyList<string>? eventsRequested, string? description,
            IEnumerable<KeyValuePair<string, JsonElement>> additionalProperties)
    {
        Delivery = delivery;
        EventsRequested = eventsRequested;
        Description = description;
        AdditionalProperties = new ReadOnlyDictionary<string, JsonElement>(
            new OrderedDictionary<string, JsonElement>(additionalProperties.Select(p => KeyValuePair.Create(p.Key, p.Value.Clone())), StringComparer.Ordinal));
    }

    /// <summary>
    /// Starts a request that names nothing yet.
    /// </summary>
    public static Builder CreateBuilder()
    {
        return new Builder();
    }

    /// <summary>
    /// A stream the transmitter pushes events to.
    /// </summary>
    /// <param name="endpointUrl">the push endpoint of the receiver, as the transmitter reaches it</param>
    /// <param name="authorizationHeader">the <c>Authorization</c> header the transmitter has to send, may be <see langword="null"/></param>
    /// <param name="eventsRequested">the requested event types (alias or URI)</param>
    /// <param name="description">describes the stream, may be <see langword="null"/></param>
    public static SsfStreamRequest Push(Uri endpointUrl, string? authorizationHeader, IEnumerable<string> eventsRequested, string? description)
    {
        ArgumentNullException.ThrowIfNull(eventsRequested);
        return CreateBuilder().Delivery(SsfStreamDelivery.Push(endpointUrl).WithAuthorizationHeader(authorizationHeader))
            .EventsRequested(eventsRequested)
            .Description(description)
            .Build();
    }

    /// <summary>
    /// A stream the receiver polls events from.
    /// </summary>
    /// <param name="eventsRequested">the requested event types (alias or URI)</param>
    /// <param name="description">describes the stream, may be <see langword="null"/></param>
    public static SsfStreamRequest Poll(IEnumerable<string> eventsRequested, string? description)
    {
        ArgumentNullException.ThrowIfNull(eventsRequested);
        return CreateBuilder().Delivery(SsfStreamDelivery.Poll()).EventsRequested(eventsRequested).Description(description).Build();
    }

    /// <summary>
    /// Reads what a receiver sent, strictly: for a transmitter, which has to refuse what it cannot
    /// read. Members a receiver does not supply (<c>stream_id</c>, <c>iss</c>, ...) are not looked
    /// at, and neither is what the specification does not define.
    /// </summary>
    /// <param name="claims">the body of the request</param>
    /// <exception cref="SsfStreamRequestException">
    /// if the body is no object or a member is of the wrong type; it names the member, see
    /// <see cref="SsfStreamDelivery.Parse"/> for the delivery
    /// </exception>
    public static SsfStreamRequest Parse(JsonElement claims)
    {
        if (claims.ValueKind != JsonValueKind.Object)
        {
            throw new SsfStreamRequestException("request", "must be a JSON object");
        }
        Builder builder = CreateBuilder();
        if (claims.Member("delivery") is { ValueKind: not JsonValueKind.Null } delivery)
        {
            builder.Delivery(SsfStreamDelivery.Parse(delivery));
        }
        if (claims.Member("events_requested") is { ValueKind: not JsonValueKind.Null } events)
        {
            if (events.ValueKind != JsonValueKind.Array || events.EnumerateArray().Any(eventType => eventType.ValueKind != JsonValueKind.String))
            {
                throw new SsfStreamRequestException("events_requested", "must be an array of strings");
            }
            builder.Requested = AsSent(events.EnumerateArray().Select(eventType => eventType.GetString()!));
        }
        if (claims.Member("description") is { ValueKind: not JsonValueKind.Null } description)
        {
            if (description.ValueKind != JsonValueKind.String)
            {
                throw new SsfStreamRequestException("description", "must be a string");
            }
            builder.Description(description.GetString());
        }
        return builder.Build();
    }

    /// <summary>
    /// Reads the members a receiver supplies out of what a peer sent, leniently: a member that
    /// cannot be read counts as not named. So does the endpoint of a delivery that has user
    /// information, which no request is made with.
    /// </summary>
    /// <param name="claims">a stream configuration or a request, may be <see langword="null"/></param>
    public static SsfStreamRequest From(JsonElement? claims)
    {
        Builder builder = CreateBuilder();
        if (claims is not { ValueKind: JsonValueKind.Object } members)
        {
            return builder.Build();
        }
        SsfStreamDelivery? delivery = SsfStreamDelivery.From(members.Member("delivery"));
        if (delivery is not null && SsfStreamDelivery.HasUserInformation(delivery.EndpointUrl))
        {
            // no request is made with such an endpoint, see SsfStreamDelivery.Push: it counts as
            // not named. A transmitter may have kept such a stream from before that was so, and
            // reads its streams with this
            delivery = new SsfStreamDelivery(delivery.Method, null, delivery.AuthorizationHeader, delivery.AdditionalProperties);
        }
        builder.Delivery(delivery);
        if (members.Member("events_requested") is { ValueKind: JsonValueKind.Array })
        {
            builder.Requested = AsSent(members.StringArrayMember("events_requested"));
        }
        if (members.Member("description") is { ValueKind: JsonValueKind.String } description)
        {
            builder.Description(description.GetString());
        }
        return builder.Build();
    }

    /// <summary>
    /// How the SETs are delivered, <see langword="null"/> if the request does not say. A
    /// transmitter creates a stream without delivery as one that is polled.
    /// </summary>
    public SsfStreamDelivery? Delivery { get; }

    /// <summary>
    /// The event types the receiver asks for, as URIs; <see langword="null"/> if the request does
    /// not say, which is not the same as asking for none.
    /// </summary>
    public IReadOnlyList<string>? EventsRequested { get; }

    /// <summary>
    /// Describes the stream, <see langword="null"/> if the request does not say.
    /// </summary>
    public string? Description { get; }

    /// <summary>
    /// The members of the request the specification does not define, which a transmitter defines
    /// for itself, by their names; empty if there are none. They are sent as they are. What a peer
    /// sent is read without them, see <see cref="From"/> and <see cref="Parse"/>.
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement> AdditionalProperties { get; }

    /// <summary>
    /// This request with a member the specification does not define.
    /// </summary>
    /// <param name="name">the name of the member, none of the ones of a stream configuration</param>
    /// <param name="value">its value; <see langword="null"/> or JSON <c>null</c> to take the member out</param>
    /// <seealso cref="Builder.Property(string, JsonElement?)"/>
    public SsfStreamRequest WithProperty(string name, JsonElement? value)
    {
        Builder builder = new() { Requested = EventsRequested };
        builder.Delivery(Delivery).Description(Description);
        foreach ((string member, JsonElement there) in AdditionalProperties)
        {
            builder.Property(member, there);
        }
        return builder.Property(name, value).Build();
    }

    /// <summary>
    /// This request with what the given one names in place of what this one holds: the outcome of
    /// an update (SSF 1.0, section 8.1.1.3). The delivery is replaced as a whole, and so is each
    /// additional property the given request names.
    /// </summary>
    public SsfStreamRequest Merge(SsfStreamRequest changes)
    {
        ArgumentNullException.ThrowIfNull(changes);
        OrderedDictionary<string, JsonElement> members = new(AdditionalProperties, StringComparer.Ordinal);
        foreach ((string name, JsonElement value) in changes.AdditionalProperties)
        {
            members[name] = value;
        }
        return new SsfStreamRequest(changes.Delivery ?? Delivery, changes.EventsRequested ?? EventsRequested,
            changes.Description ?? Description, members);
    }

    /// <summary>
    /// The members this request names, as they are sent.
    /// </summary>
    public JsonObject ToJsonObject()
    {
        JsonObject claims = [];
        if (Delivery is not null)
        {
            claims["delivery"] = Delivery.ToJsonObject();
        }
        if (EventsRequested is not null)
        {
            JsonArray events = [];
            foreach (string eventType in EventsRequested)
            {
                events.Add((JsonNode)eventType);
            }
            claims["events_requested"] = events;
        }
        if (Description is not null)
        {
            claims["description"] = Description;
        }
        foreach ((string name, JsonElement value) in AdditionalProperties)
        {
            claims[name] = Node(value);
        }
        return claims;
    }

    /// <inheritdoc/>
    public bool Equals(SsfStreamRequest? other)
    {
        return other is not null && Equals(Delivery, other.Delivery) && Description == other.Description
            && ((EventsRequested is null) ? other.EventsRequested is null : other.EventsRequested is not null && EventsRequested.SequenceEqual(other.EventsRequested))
            && Same(AdditionalProperties, other.AdditionalProperties);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        return HashCode.Combine(Delivery, Description, EventsRequested?.Count);
    }

    /// <summary>
    /// Without the <c>Authorization</c> header of the delivery, which is a secret.
    /// </summary>
    public override string ToString()
    {
        return $"SsfStreamRequest[delivery={Delivery}, eventsRequested=[{((EventsRequested is null) ? "" : string.Join(", ", EventsRequested))}]"
            + $", description={Description}, additionalProperties=[{string.Join(", ", AdditionalProperties.Keys)}]]";
    }

    /// <summary>
    /// A value as a node of a document that is written.
    /// </summary>
    internal static JsonNode? Node(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.Object => JsonObject.Create(value),
            JsonValueKind.Array => JsonArray.Create(value),
            _ => JsonValue.Create(value),
        };
    }

    internal static bool Same(IReadOnlyDictionary<string, JsonElement> one, IReadOnlyDictionary<string, JsonElement> other)
    {
        return one.Count == other.Count && one.All(member => other.TryGetValue(member.Key, out JsonElement value) && JsonElement.DeepEquals(member.Value, value));
    }

    /// <summary>
    /// The event types a peer named, as it sent them: an alias is the event type it stands for, as
    /// it always was, and the name of an event family is no event type. Families are for what an
    /// application says, see <see cref="Builder.EventsRequested(IEnumerable{string}?)"/>.
    /// </summary>
    private static System.Collections.ObjectModel.ReadOnlyCollection<string> AsSent(IEnumerable<string> eventsRequested)
    {
        return eventsRequested.Select(SsfEventTypes.Resolve).Distinct(StringComparer.Ordinal).ToList().AsReadOnly();
    }

    /// <summary>
    /// Builds a <see cref="SsfStreamRequest"/>; what is not set is not named by the request.
    /// </summary>
    public sealed class Builder
    {
        private SsfStreamDelivery? _delivery;

        private string? _description;

        private readonly OrderedDictionary<string, JsonElement> _additionalProperties = new(StringComparer.Ordinal);

        internal Builder()
        {
        }

        internal IReadOnlyList<string>? Requested { get; set; }

        /// <summary>
        /// How the SETs are delivered, <see langword="null"/> to leave it open.
        /// </summary>
        /// <exception cref="ArgumentException">if the endpoint of the delivery has user information, see <see cref="SsfStreamDelivery.Push"/></exception>
        public Builder Delivery(SsfStreamDelivery? delivery)
        {
            // also for a delivery that was made with its constructor: what a receiver asks a
            // transmitter to push to has no user information
            SsfStreamDelivery.RequireNoUserInformation(delivery?.EndpointUrl);
            _delivery = delivery;
            return this;
        }

        /// <summary>
        /// The requested event types, <see langword="null"/> to leave it open: an alias, a URI, or
        /// the name of an event family for all its event types, see
        /// <see cref="SsfEventTypes.ResolveAll"/>.
        /// </summary>
        /// <exception cref="ArgumentException">if a family is named that has no event types known by name</exception>
        public Builder EventsRequested(IEnumerable<string>? eventsRequested)
        {
            Requested = (eventsRequested is null) ? null : SsfEventTypes.ResolveAll(eventsRequested).ToList().AsReadOnly();
            return this;
        }

        /// <summary>
        /// The requested event types: aliases, URIs, or names of event families.
        /// </summary>
        public Builder EventsRequested(params string[] eventsRequested)
        {
            return EventsRequested((IEnumerable<string>)eventsRequested);
        }

        /// <summary>
        /// Describes the stream, <see langword="null"/> to leave it open.
        /// </summary>
        public Builder Description(string? description)
        {
            _description = description;
            return this;
        }

        /// <summary>
        /// Adds a member the specification does not define, an extension a transmitter offers for
        /// itself. It is sent as it is, with a create, an update and a replace alike.
        /// </summary>
        /// <param name="name">
        /// the name of the member, none of the ones of a stream configuration (SSF 1.0, section
        /// 8.1.1); a URI the transmitter owns is a name nobody else uses
        /// </param>
        /// <param name="value">
        /// its value; <see langword="null"/> or JSON <c>null</c> to take the member out: SSF gives
        /// JSON <c>null</c> no meaning, so a member that is <c>null</c> is one that is not there
        /// </param>
        /// <exception cref="ArgumentException">if the name is one the specification defines</exception>
        public Builder Property(string name, JsonElement? value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (KnownProperties.Contains(name))
            {
                throw new ArgumentException($"'{name}' is a property of a stream configuration, no additional one", nameof(name));
            }
            if (value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } member)
            {
                _additionalProperties[name] = member.Clone();
            }
            else
            {
                _additionalProperties.Remove(name);
            }
            return this;
        }

        /// <summary>
        /// Adds a member the specification does not define, from a node built in code.
        /// </summary>
        /// <param name="name">the name of the member</param>
        /// <param name="value">its value, <see langword="null"/> to take the member out</param>
        public Builder Property(string name, JsonNode? value)
        {
            return Property(name, (value is null) ? null : SsfJson.ToElement(value));
        }

        /// <summary>
        /// The request with what was set.
        /// </summary>
        public SsfStreamRequest Build()
        {
            return new SsfStreamRequest(_delivery, Requested, _description, _additionalProperties);
        }
    }
}
