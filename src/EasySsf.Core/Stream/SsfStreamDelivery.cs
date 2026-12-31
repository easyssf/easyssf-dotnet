using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Support;

namespace EasySsf.Core.Stream;

/// <summary>
/// How the SETs of a stream are delivered, the <c>delivery</c> member of a stream configuration
/// (SSF 1.0, section 8.1.1): the method, the endpoint, the <c>Authorization</c> header a
/// transmitter sends with a push, and what a transmitter defines for itself besides.
/// </summary>
public sealed record SsfStreamDelivery
{
    private static readonly HashSet<string> KnownProperties = new(StringComparer.Ordinal) { "method", "endpoint_url", "authorization_header" };

    private static readonly ReadOnlyDictionary<string, JsonElement> NoProperties = new(new Dictionary<string, JsonElement>());

    /// <param name="method">the identifier of the delivery method, see <see cref="SsfDeliveryMethods"/></param>
    /// <param name="endpointUrl">the push endpoint of the receiver or the poll endpoint of the transmitter, may be <see langword="null"/></param>
    /// <param name="authorizationHeader">the <c>Authorization</c> header the transmitter sends with a push, may be <see langword="null"/></param>
    /// <param name="additionalProperties">
    /// the members the specification does not define, none if <see langword="null"/>. A member whose
    /// value is JSON <c>null</c> is left out: the specification gives it no meaning, and
    /// <see cref="WithProperty"/> takes a member out with it
    /// </param>
    public SsfStreamDelivery(string method, Uri? endpointUrl, string? authorizationHeader,
            IEnumerable<KeyValuePair<string, JsonElement>>? additionalProperties = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);
        Method = method;
        EndpointUrl = endpointUrl;
        AuthorizationHeader = authorizationHeader;
        if (additionalProperties is null)
        {
            AdditionalProperties = NoProperties;
            return;
        }
        OrderedDictionary<string, JsonElement> members = new(StringComparer.Ordinal);
        foreach ((string name, JsonElement value) in additionalProperties)
        {
            if (string.IsNullOrWhiteSpace(name) || KnownProperties.Contains(name))
            {
                throw new ArgumentException($"'{name}' is no additional property of a delivery", nameof(additionalProperties));
            }
            if (value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                members[name] = value.Clone();
            }
        }
        AdditionalProperties = new ReadOnlyDictionary<string, JsonElement>(members);
    }

    /// <summary>
    /// The identifier of the delivery method, as it is written: <c>urn:ietf:rfc:8935</c>, or a name
    /// of the drafts.
    /// </summary>
    public string Method { get; }

    /// <summary>
    /// The push endpoint of the receiver or the poll endpoint of the transmitter.
    /// </summary>
    public Uri? EndpointUrl { get; }

    /// <summary>
    /// The <c>Authorization</c> header the transmitter sends with a push: a secret of the receiver.
    /// </summary>
    public string? AuthorizationHeader { get; }

    /// <summary>
    /// The members the specification does not define, which a transmitter defines for itself, by
    /// their names. They are sent as they are.
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement> AdditionalProperties { get; }

    /// <summary>
    /// A delivery the receiver polls (RFC 8936); the transmitter tells the endpoint.
    /// </summary>
    public static SsfStreamDelivery Poll()
    {
        return new SsfStreamDelivery(SsfDeliveryMethods.PollUri, null, null);
    }

    /// <summary>
    /// Whether a URL has user information, a name and perhaps a password before its host.
    /// </summary>
    internal static bool HasUserInformation(Uri? url)
    {
        return url is { IsAbsoluteUri: true, UserInfo.Length: > 0 }
            // not what .NET made of the URL only: an empty name before the @ is user information as well
            || (url is not null && Authority(url.OriginalString).Contains('@'));
    }

    private static string Authority(string url)
    {
        int start = url.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
        {
            return "";
        }
        int end = url.AsSpan(start + 3).IndexOfAny('/', '?', '#');
        return (end < 0) ? url[(start + 3)..] : url.Substring(start + 3, end);
    }

    internal static void RequireNoUserInformation(Uri? endpointUrl)
    {
        if (HasUserInformation(endpointUrl))
        {
            throw new ArgumentException("The endpoint of a delivery must not have user information", nameof(endpointUrl));
        }
    }

    /// <summary>
    /// A delivery the transmitter pushes to (RFC 8935).
    /// </summary>
    /// <param name="endpointUrl">the push endpoint of the receiver, as the transmitter reaches it</param>
    public static SsfStreamDelivery Push(Uri endpointUrl)
    {
        ArgumentNullException.ThrowIfNull(endpointUrl);
        // a push is authorized with the authorization_header of the stream (SSF 1.0, section
        // 6.1.1), not with a password in the URL, which RFC 9110, section 4.2.4 deprecates and
        // which ends up wherever the URL of a stream does
        RequireNoUserInformation(endpointUrl);
        return new SsfStreamDelivery(SsfDeliveryMethods.PushUri, endpointUrl, null);
    }

    /// <summary>
    /// Reads a delivery a peer sent, leniently: a member that cannot be read counts as not named,
    /// and what the specification does not define is left out.
    /// </summary>
    /// <returns>the delivery, <see langword="null"/> if it is no object or names no method</returns>
    public static SsfStreamDelivery? From(JsonElement? delivery)
    {
        if (delivery is not { ValueKind: JsonValueKind.Object } claims || claims.StringMember("method") is not { } method)
        {
            return null;
        }
        Uri? endpointUrl = null;
        if (claims.StringMember("endpoint_url") is { } value && Uri.TryCreate(value, UriKind.RelativeOrAbsolute, out Uri? parsed))
        {
            endpointUrl = parsed;
        }
        return new SsfStreamDelivery(method, endpointUrl,
            (claims.Member("authorization_header") is { ValueKind: JsonValueKind.String } header) ? header.GetString() : null);
    }

    /// <summary>
    /// Reads a delivery a receiver sent, strictly: for a transmitter, which has to refuse what it
    /// cannot read. What the specification does not define is left out.
    /// </summary>
    /// <exception cref="SsfStreamRequestException">
    /// if the delivery is no object, names no method, has an <c>endpoint_url</c> that is no
    /// absolute URL or has user information, none for a push, or an <c>authorization_header</c>
    /// that is no string
    /// </exception>
    public static SsfStreamDelivery Parse(JsonElement delivery)
    {
        if (delivery.ValueKind != JsonValueKind.Object)
        {
            throw new SsfStreamRequestException("delivery", "must be an object");
        }
        if (delivery.Member("method") is not { ValueKind: JsonValueKind.String } methodMember || string.IsNullOrWhiteSpace(methodMember.GetString()))
        {
            throw new SsfStreamRequestException("delivery.method", "is required");
        }
        string method = methodMember.GetString()!;
        Uri? endpointUrl = null;
        if (delivery.Member("endpoint_url") is { ValueKind: not JsonValueKind.Null } url)
        {
            if (url.ValueKind != JsonValueKind.String || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out endpointUrl)
                    || string.IsNullOrEmpty(endpointUrl.Host) || endpointUrl.IsFile)
            {
                throw new SsfStreamRequestException("delivery.endpoint_url", "must be an absolute URL");
            }
            if (HasUserInformation(endpointUrl))
            {
                // the authorization_header is what a push is authorized with
                throw new SsfStreamRequestException("delivery.endpoint_url", "must not have user information");
            }
        }
        // by either name of the method: the one of SSF 1.0 and the one the drafts had
        else if (SsfDeliveryMethods.FromUri(method) == SsfDeliveryMethod.Push)
        {
            throw new SsfStreamRequestException("delivery.endpoint_url", "is required for push delivery");
        }
        string? authorizationHeader = null;
        if (delivery.Member("authorization_header") is { ValueKind: not JsonValueKind.Null } header)
        {
            if (header.ValueKind != JsonValueKind.String)
            {
                throw new SsfStreamRequestException("delivery.authorization_header", "must be a string");
            }
            authorizationHeader = header.GetString();
        }
        return new SsfStreamDelivery(method, endpointUrl, authorizationHeader);
    }

    /// <summary>
    /// This delivery with another endpoint, the poll endpoint of the transmitter for instance.
    /// </summary>
    /// <param name="endpointUrl">the endpoint, <see langword="null"/> for none; without user information, as with <see cref="Push"/></param>
    public SsfStreamDelivery WithEndpointUrl(Uri? endpointUrl)
    {
        RequireNoUserInformation(endpointUrl);
        return new SsfStreamDelivery(Method, endpointUrl, AuthorizationHeader, AdditionalProperties);
    }

    /// <summary>
    /// This delivery with the <c>Authorization</c> header the transmitter is to send.
    /// </summary>
    public SsfStreamDelivery WithAuthorizationHeader(string? authorizationHeader)
    {
        return new SsfStreamDelivery(Method, EndpointUrl, authorizationHeader, AdditionalProperties);
    }

    /// <summary>
    /// This delivery without the <c>Authorization</c> header, as a transmitter returns it.
    /// </summary>
    public SsfStreamDelivery WithoutAuthorizationHeader()
    {
        return WithAuthorizationHeader(null);
    }

    /// <summary>
    /// This delivery with a member the specification does not define, an option of the delivery a
    /// transmitter offers for itself.
    /// </summary>
    /// <param name="name">the name of the member, none of <c>method</c>, <c>endpoint_url</c> and <c>authorization_header</c></param>
    /// <param name="value">its value; <see langword="null"/> or JSON <c>null</c> to take the member out</param>
    public SsfStreamDelivery WithProperty(string name, JsonElement? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        OrderedDictionary<string, JsonElement> members = new(AdditionalProperties, StringComparer.Ordinal);
        if (value is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } member)
        {
            members[name] = member;
        }
        else
        {
            members.Remove(name);
        }
        return new SsfStreamDelivery(Method, EndpointUrl, AuthorizationHeader, members);
    }

    /// <summary>
    /// The delivery method, also for a name the drafts had for it; <see langword="null"/> for a
    /// method that is neither push nor poll.
    /// </summary>
    public SsfDeliveryMethod? DeliveryMethod => SsfDeliveryMethods.FromUri(Method);

    /// <summary>
    /// Whether the transmitter pushes the SETs (RFC 8935).
    /// </summary>
    public bool IsPush => DeliveryMethod == SsfDeliveryMethod.Push;

    /// <summary>
    /// Whether the receiver polls the SETs (RFC 8936).
    /// </summary>
    public bool IsPoll => DeliveryMethod == SsfDeliveryMethod.Poll;

    /// <summary>
    /// Whether the method is written with the name the drafts before SSF 1.0 had for it.
    /// </summary>
    public bool HasLegacyMethod => DeliveryMethod is { } method && method.LegacyUri() == Method;

    /// <summary>
    /// Whether the other delivery goes the same way to the same place: the same method, and for a
    /// push the same endpoint. The endpoint of a polled delivery is the transmitter's to say.
    /// </summary>
    public bool HasSameTargetAs(SsfStreamDelivery? other)
    {
        if (other is null || Method != other.Method)
        {
            return false;
        }
        return IsPoll || Equals(EndpointUrl, other.EndpointUrl);
    }

    /// <summary>
    /// The members of the delivery, as they are sent.
    /// </summary>
    public JsonObject ToJsonObject()
    {
        JsonObject claims = new() { ["method"] = Method };
        if (EndpointUrl is not null)
        {
            claims["endpoint_url"] = EndpointUrl.OriginalString;
        }
        if (AuthorizationHeader is not null)
        {
            claims["authorization_header"] = AuthorizationHeader;
        }
        foreach ((string name, JsonElement value) in AdditionalProperties)
        {
            claims[name] = SsfStreamRequest.Node(value);
        }
        return claims;
    }

    /// <inheritdoc/>
    public bool Equals(SsfStreamDelivery? other)
    {
        return other is not null && Method == other.Method && Equals(EndpointUrl, other.EndpointUrl)
            && AuthorizationHeader == other.AuthorizationHeader && SsfStreamRequest.Same(AdditionalProperties, other.AdditionalProperties);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        return HashCode.Combine(Method, EndpointUrl);
    }

    /// <summary>
    /// Without the <c>Authorization</c> header, which is a secret.
    /// </summary>
    public override string ToString()
    {
        return $"SsfStreamDelivery[method={Method}, endpointUrl={EndpointUrl}, authorizationHeader={((AuthorizationHeader is not null) ? "(set)" : "(none)")}"
            + $", additionalProperties=[{string.Join(", ", AdditionalProperties.Keys)}]]";
    }
}
