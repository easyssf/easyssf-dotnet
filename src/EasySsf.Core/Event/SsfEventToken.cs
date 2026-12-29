using System.Collections.ObjectModel;
using System.Text.Json;

namespace EasySsf.Core.Event;

/// <summary>
/// A verified Security Event Token (SET, RFC 8417) with the SSF profile claims.
/// </summary>
public sealed record SsfEventToken
{
    private static readonly ReadOnlyCollection<string> NoAudience = new([]);

    /// <param name="jti">unique identifier of the SET</param>
    /// <param name="iss">issuer of the SET (the transmitter)</param>
    /// <param name="iat">time the SET was issued</param>
    /// <param name="aud">audiences of the SET, empty if the claim was absent</param>
    /// <param name="events">event payloads keyed by event type URI</param>
    /// <param name="subjectId">the top-level <c>sub_id</c> claim, <see langword="null"/> if absent</param>
    /// <param name="txn">transaction identifier, <see langword="null"/> if absent</param>
    /// <param name="claims">all claims of the SET, a JSON object</param>
    public SsfEventToken(string jti, string iss, DateTimeOffset iat, IEnumerable<string>? aud,
            IEnumerable<KeyValuePair<string, JsonElement>> events, JsonElement? subjectId, string? txn,
            JsonElement claims)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jti);
        ArgumentException.ThrowIfNullOrWhiteSpace(iss);
        ArgumentNullException.ThrowIfNull(events);
        if (claims.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("claims must be a JSON object", nameof(claims));
        }
        Jti = jti;
        Iss = iss;
        Iat = iat;
        Aud = (aud is null) ? NoAudience : new ReadOnlyCollection<string>([.. aud]);
        OrderedDictionary<string, JsonElement> copies = new(StringComparer.Ordinal);
        foreach ((string eventType, JsonElement payload) in events)
        {
            copies[eventType] = payload.Clone();
        }
        Events = new ReadOnlyDictionary<string, JsonElement>(copies);
        SubjectId = subjectId?.Clone();
        Txn = txn;
        Claims = claims.Clone();
    }

    /// <summary>
    /// Reads a SET from its claims: <c>iat</c> from the NumericDate, <c>aud</c> from a string or an
    /// array. Nothing is verified; a verifier and a transmitter build their tokens with it, so that
    /// the components of a token cannot differ from its claims.
    /// </summary>
    /// <param name="claims">the claims of the SET, a JSON object</param>
    /// <exception cref="ArgumentException">
    /// if the claims are without <c>iss</c>, <c>jti</c>, <c>iat</c> or an event, or <c>aud</c> is
    /// neither a string nor an array of strings
    /// </exception>
    public static SsfEventToken Parse(JsonElement claims)
    {
        if (claims.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("claims must be a JSON object", nameof(claims));
        }
        string jti = Text(claims, "jti") ?? throw new ArgumentException("jti must be a string", nameof(claims));
        string iss = Text(claims, "iss") ?? throw new ArgumentException("iss must be a string", nameof(claims));
        if (!claims.TryGetProperty("iat", out JsonElement issuedAt) || issuedAt.ValueKind != JsonValueKind.Number)
        {
            throw new ArgumentException("iat must be a number of seconds", nameof(claims));
        }
        // a NumericDate may have a fraction; a SET is issued at a second
        long seconds;
        if (!issuedAt.TryGetInt64(out seconds))
        {
            if (!issuedAt.TryGetDouble(out double fraction) || !double.IsFinite(fraction))
            {
                throw new ArgumentException("iat must be a number of seconds", nameof(claims));
            }
            seconds = (long)Math.Floor(fraction);
        }
        if (seconds < DateTimeOffset.MinValue.ToUnixTimeSeconds() || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            throw new ArgumentException("iat must be a number of seconds", nameof(claims));
        }
        if (!claims.TryGetProperty("events", out JsonElement events) || events.ValueKind != JsonValueKind.Object || !events.EnumerateObject().Any())
        {
            throw new ArgumentException("events must be an object with an event at least", nameof(claims));
        }
        List<string> aud = [];
        if (claims.TryGetProperty("aud", out JsonElement audience) && audience.ValueKind != JsonValueKind.Null)
        {
            if (audience.ValueKind == JsonValueKind.String)
            {
                aud.Add(audience.GetString()!);
            }
            else if (audience.ValueKind == JsonValueKind.Array && audience.EnumerateArray().All(one => one.ValueKind == JsonValueKind.String))
            {
                aud.AddRange(audience.EnumerateArray().Select(one => one.GetString()!));
            }
            else
            {
                throw new ArgumentException("aud must be a string or an array of strings", nameof(claims));
            }
        }
        JsonElement? subjectId = (claims.TryGetProperty("sub_id", out JsonElement subject) && subject.ValueKind == JsonValueKind.Object) ? subject : null;
        return new SsfEventToken(jti, iss, DateTimeOffset.FromUnixTimeSeconds(seconds), aud,
            events.EnumerateObject().Select(one => new KeyValuePair<string, JsonElement>(one.Name, one.Value)), subjectId, Text(claims, "txn"), claims);
    }

    private static string? Text(JsonElement claims, string name)
    {
        return (claims.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())) ? value.GetString() : null;
    }

    /// <summary>
    /// Unique identifier of the SET.
    /// </summary>
    public string Jti { get; }

    /// <summary>
    /// Issuer of the SET (the transmitter).
    /// </summary>
    public string Iss { get; }

    /// <summary>
    /// Time the SET was issued.
    /// </summary>
    public DateTimeOffset Iat { get; }

    /// <summary>
    /// Audiences of the SET, empty if the claim was absent.
    /// </summary>
    public IReadOnlyList<string> Aud { get; }

    /// <summary>
    /// Event payloads keyed by event type URI, in the order of the SET.
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement> Events { get; }

    /// <summary>
    /// The top-level <c>sub_id</c> claim, <see langword="null"/> if absent.
    /// </summary>
    public JsonElement? SubjectId { get; }

    /// <summary>
    /// Transaction identifier, <see langword="null"/> if absent.
    /// </summary>
    public string? Txn { get; }

    /// <summary>
    /// All claims of the SET, a JSON object.
    /// </summary>
    public JsonElement Claims { get; }

    /// <summary>
    /// The key that identifies this SET across deliveries: the issuer and the <c>jti</c>, which is
    /// only unique per issuer (RFC 8417, section 2.2). A handler that has side effects outside the
    /// receiver's stores uses it to make them idempotent, because a SET may be handled more than
    /// once: after a handler failed, or on another instance after the one that handled it died
    /// before recording the success.
    /// <para>
    /// The two are joined with <c>::</c>, so the key is the same text for the issuer
    /// <c>https://a</c> with the <c>jti</c> <c>b::c</c> and the issuer <c>https://a::b</c> with the
    /// <c>jti</c> <c>c</c>. A handler that takes SETs of several transmitters whose issuers it does
    /// not choose keys by <see cref="Iss"/> and <see cref="Jti"/>.
    /// </para>
    /// </summary>
    public string IdempotencyKey => Iss + "::" + Jti;

    public bool Equals(SsfEventToken? other)
    {
        return other is not null && Jti == other.Jti && Iss == other.Iss && Iat == other.Iat && Txn == other.Txn
            && Aud.SequenceEqual(other.Aud) && JsonElement.DeepEquals(Claims, other.Claims);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Jti, Iss);
    }

    public override string ToString()
    {
        return $"SET {IdempotencyKey} [{string.Join(", ", Events.Keys.Select(SsfEventTypes.AliasOf))}]";
    }
}
