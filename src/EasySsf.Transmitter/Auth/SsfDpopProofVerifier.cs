using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using EasySsf.Core.Support;

namespace EasySsf.Transmitter.Auth;

/// <summary>
/// A DPoP proof that was verified (RFC 9449, section 4.3).
/// </summary>
/// <param name="Jwk">the public key the proof was signed with</param>
/// <param name="Claims">the claims of the proof</param>
public sealed record SsfDpopProof(JsonElement Jwk, JsonElement Claims);

/// <summary>
/// Remembers the proofs that were used, so that a proof is taken once (RFC 9449, section 11.1).
/// In memory by default; several nodes need one they share.
/// </summary>
public interface ISsfDpopProofStore
{
    /// <summary>
    /// Notes that a proof was used.
    /// </summary>
    /// <param name="proofId">identifies the proof: its key and its <c>jti</c></param>
    /// <param name="until">until when it has to be remembered: afterwards it is too old to be accepted anyway</param>
    /// <returns>whether this is its first use; <see langword="false"/> also where no more proofs can be remembered</returns>
    bool FirstUse(string proofId, DateTimeOffset until);
}

/// <summary>
/// <see cref="ISsfDpopProofStore"/> in memory, bounded: when it is full, proofs are refused until
/// some are old enough to be forgotten, rather than accepted without being remembered.
/// </summary>
public sealed class InMemorySsfDpopProofStore(TimeProvider? timeProvider = null, int maxProofs = 100_000) : ISsfDpopProofStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _used = new(StringComparer.Ordinal);

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private long _tidiedAtTicks;

    /// <summary>
    /// The number of proofs that are remembered.
    /// </summary>
    public int Count => _used.Count;

    /// <inheritdoc/>
    public bool FirstUse(string proofId, DateTimeOffset until)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proofId);
        DateTimeOffset now = _timeProvider.GetUtcNow();
        long last = Interlocked.Read(ref _tidiedAtTicks);
        // once a second at most, and whenever there is no room
        if ((_used.Count >= maxProofs || now.UtcTicks - last > TimeSpan.TicksPerSecond)
                && Interlocked.CompareExchange(ref _tidiedAtTicks, now.UtcTicks, last) == last)
        {
            foreach (KeyValuePair<string, DateTimeOffset> used in _used)
            {
                if (used.Value <= now)
                {
                    // the entry that was seen, not whatever is there by then
                    _used.TryRemove(used);
                }
            }
        }
        return _used.Count < maxProofs && _used.TryAdd(proofId, until);
    }
}

/// <summary>
/// Verifies the proof a client sends with an access token that is bound to its key (DPoP, RFC
/// 9449, section 4.3): typed <c>dpop+jwt</c>, signed with the public key it carries, made for this
/// request (<c>htm</c>, <c>htu</c>) a moment ago (<c>iat</c>), and not used before (<c>jti</c>).
/// Whether the key is the one of the token, and the proof is one for that token (<c>ath</c>), is
/// checked by the authenticator as well.
/// </summary>
public sealed class SsfDpopProofVerifier
{
    /// <summary>
    /// How old a proof may be, and how far in the future by the clock of its client.
    /// </summary>
    public static readonly TimeSpan DefaultMaxAge = TimeSpan.FromSeconds(60);

    private const int MaxProofLength = 16 * 1024;

    private readonly ISsfDpopProofStore _proofs;

    private readonly TimeProvider _timeProvider;

    private readonly TimeSpan _maxAge;

    /// <param name="proofs">remembers the proofs that were used, in memory if <see langword="null"/></param>
    /// <param name="timeProvider">the clock, the system clock if <see langword="null"/></param>
    /// <param name="maxAge">how old a proof may be, <see cref="DefaultMaxAge"/> if <see langword="null"/></param>
    public SsfDpopProofVerifier(ISsfDpopProofStore? proofs = null, TimeProvider? timeProvider = null, TimeSpan? maxAge = null)
    {
        if (maxAge is { } age && age <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxAge), maxAge, "maxAge must be positive");
        }
        _timeProvider = timeProvider ?? TimeProvider.System;
        _proofs = proofs ?? new InMemorySsfDpopProofStore(_timeProvider);
        _maxAge = maxAge ?? DefaultMaxAge;
    }

    /// <summary>
    /// Verifies a proof.
    /// </summary>
    /// <param name="proof">the value of the <c>DPoP</c> header</param>
    /// <param name="method">the HTTP method of the request</param>
    /// <param name="targetUri">the URL of the request without query and fragment (RFC 9449, section 4.2)</param>
    /// <param name="keyThumbprint">the <c>jkt</c> of the access token, so that nobody fills the memory of proofs with proofs of keys of their own</param>
    /// <returns>the proof, <see langword="null"/> if it is refused</returns>
    public SsfDpopProof? Verify(string? proof, string method, string targetUri, string? keyThumbprint)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(targetUri);
        if (proof is null || proof.Length > MaxProofLength)
        {
            return null;
        }
        string[] parts = proof.Trim().Split('.');
        if (parts.Length != 3 || parts[2].Length == 0)
        {
            return null;
        }
        JsonElement header;
        JsonElement claims;
        byte[] signature;
        try
        {
            header = SsfJson.Parse(Base64Url.DecodeFromChars(parts[0]));
            claims = SsfJson.Parse(Base64Url.DecodeFromChars(parts[1]));
            signature = Base64Url.DecodeFromChars(parts[2]);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
        string? algorithm = header.StringMember("alg");
        if (header.StringMember("typ") != "dpop+jwt" || algorithm is null || !SsfJwk.Algorithms.Contains(algorithm)
                || header.Member("jwk") is not { ValueKind: JsonValueKind.Object } key || SsfJwk.IsPrivate(key))
        {
            return null;
        }
        if (!SsfJwk.Verify(key, algorithm, Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature))
        {
            return null;
        }
        string? jti = claims.StringMember("jti");
        if (jti is null || claims.Member("iat") is not { ValueKind: JsonValueKind.Number } iat || !iat.TryGetInt64(out long issuedAt)
                || claims.StringMember("htm") != method || !IsSameUri(claims.StringMember("htu"), targetUri))
        {
            return null;
        }
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (issuedAt < (now - _maxAge).ToUnixTimeSeconds() || issuedAt > (now + _maxAge).ToUnixTimeSeconds())
        {
            return null;
        }
        string? thumbprint = SsfJwk.Thumbprint(key);
        if (thumbprint is null || (keyThumbprint is not null && keyThumbprint != thumbprint))
        {
            return null;
        }
        // last, so that only a proof that is good otherwise is remembered; until it is too old to
        // be accepted anyway
        if (!_proofs.FirstUse(ProofId(thumbprint, jti), DateTimeOffset.FromUnixTimeSeconds(issuedAt) + _maxAge + TimeSpan.FromSeconds(1)))
        {
            return null;
        }
        return new SsfDpopProof(key, claims);
    }

    private static bool IsSameUri(string? htu, string targetUri)
    {
        return htu is not null && Normalized(htu) is { } one && one == Normalized(targetUri);
    }

    /// <summary>
    /// Scheme and host in lower case, without the default port, with the path as it is written
    /// (RFC 9449, section 4.3: after syntax and scheme based normalization).
    /// </summary>
    private static string? Normalized(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host) || uri.IsFile)
        {
            return null;
        }
        string path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        return uri.Scheme.ToLowerInvariant() + "://" + uri.Host.ToLowerInvariant() + (uri.IsDefaultPort ? "" : ":" + uri.Port) + "/" + path;
    }

    private static string ProofId(string thumbprint, string jti)
    {
        // each part with its length, so that no two lists of parts make the same input
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(thumbprint.Length + ":" + thumbprint + jti.Length + ":" + jti)));
    }
}
