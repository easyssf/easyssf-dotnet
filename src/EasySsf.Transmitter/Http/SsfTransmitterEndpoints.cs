using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Auth;
using EasySsf.Transmitter.Registry;

namespace EasySsf.Transmitter.Http;

/// <summary>
/// A request to a transmitter, as whatever serves HTTP hands it over.
/// </summary>
/// <param name="Method">the HTTP method</param>
/// <param name="Url">the URL as the receiver called it, with scheme and host</param>
/// <param name="AuthorizationHeader">the <c>Authorization</c> header, may be <see langword="null"/></param>
/// <param name="Body">the body, may be <see langword="null"/>; an adapter reads no more than <see cref="SsfTransmitterEndpoints.MaxRequestSize"/> and one byte</param>
/// <param name="DpopProof">the <c>DPoP</c> header (RFC 9449), may be <see langword="null"/></param>
/// <param name="ClientCertificate">the certificate the client presented in the TLS handshake (RFC 8705), may be <see langword="null"/></param>
/// <param name="Headers">
/// the headers of the request a page of another origin is told by, <c>Origin</c>,
/// <c>Access-Control-Request-Method</c> and <c>Access-Control-Request-Headers</c> (Fetch Standard,
/// "CORS protocol"), by their names in any case; may be <see langword="null"/>. Whatever serves
/// HTTP passes them on, or answers preflight requests itself with
/// <see cref="SsfTransmitterEndpoints.PermitsCrossOriginAsync"/>
/// </param>
public sealed record SsfEndpointRequest(string Method, Uri Url, string? AuthorizationHeader, ReadOnlyMemory<byte>? Body, string? DpopProof = null,
        System.Security.Cryptography.X509Certificates.X509Certificate2? ClientCertificate = null, IReadOnlyDictionary<string, string>? Headers = null)
{
    /// <summary>
    /// The method, the URL without its query, where a receiver may have put a token (RFC 6750,
    /// section 2.3), and what else there is by its name: never the credentials, nor the body.
    /// </summary>
    public override string ToString()
    {
        return "SsfEndpointRequest[method=" + Method + ", url=" + SsfUris.ForMessage(Url) + ", authorization=" + (AuthorizationHeader is not null)
            + ", dpopProof=" + (DpopProof is not null) + ", clientCertificate=" + (ClientCertificate is not null) + ", body=" + (Body is not null)
            + ", headers=[" + string.Join(", ", Headers?.Keys ?? []) + "]]";
    }

    internal string? Header(string name)
    {
        if (Headers is null)
        {
            return null;
        }
        foreach ((string header, string value) in Headers)
        {
            if (header.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }
        return null;
    }
}

/// <summary>
/// The answer of a transmitter.
/// </summary>
/// <param name="Status">the HTTP status</param>
/// <param name="Headers">the headers besides the content type</param>
/// <param name="Body">the body, JSON, or <see langword="null"/> for none</param>
public sealed record SsfEndpointResponse(int Status, IReadOnlyDictionary<string, string> Headers, string? Body)
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    internal static SsfEndpointResponse Empty(int status)
    {
        return new SsfEndpointResponse(status, NoHeaders, null);
    }

    internal static SsfEndpointResponse Json(int status, JsonNode body)
    {
        return new SsfEndpointResponse(status, NoHeaders, body.ToJsonString());
    }
}

/// <summary>
/// Maps HTTP requests onto a transmitter, or onto several, one per tenant, without a web
/// framework: whatever serves HTTP hands <see cref="HandleAsync"/> every request below an issuer
/// and the one for its metadata. A request goes to the transmitter whose issuer its URL is below.
/// <para>
/// Below the issuer: <c>/jwks</c>, <c>/streams</c> (POST, GET, PATCH, PUT, DELETE),
/// <c>/status</c> (GET, POST), <c>/subjects/add</c>, <c>/subjects/remove</c>, <c>/verify</c> and
/// <c>/poll/{stream_id}</c>. The metadata is at <c>/.well-known/ssf-configuration</c>, before the
/// path of the issuer (SSF 1.0, section 7.2). Metadata and keys are public; everything else asks
/// the <see cref="ISsfReceiverAuthenticator"/> who is calling.
/// </para>
/// </summary>
public sealed class SsfTransmitterEndpoints
{
    /// <summary>
    /// The largest request body in bytes; a larger one is answered with 413.
    /// </summary>
    public const int MaxRequestSize = 256 * 1024;

    private const string WellKnown = "/.well-known/ssf-configuration";

    /// <summary>
    /// Where the metadata of the legacy profile is published, before the path of the issuer, by a
    /// transmitter that speaks it.
    /// </summary>
    public const string SseWellKnownPath = "/.well-known/sse-configuration";

    /// <summary>
    /// The endpoints below an issuer, but for the poll endpoint, which ends with the identifier
    /// of a stream.
    /// </summary>
    private static readonly string[] Endpoints = [SsfTransmitterEndpointPaths.Jwks, SsfTransmitterEndpointPaths.Configuration, SsfTransmitterEndpointPaths.Status, SsfTransmitterEndpointPaths.AddSubject,
        SsfTransmitterEndpointPaths.RemoveSubject, SsfTransmitterEndpointPaths.Verification];

    private const string PollPath = SsfTransmitterEndpointPaths.Poll;

    private readonly ISsfTransmitterResolver _transmitters;

    private readonly ISsfReceiverAuthenticator _authenticator;

    /// <summary>
    /// The endpoints of one transmitter.
    /// </summary>
    /// <param name="transmitter">the transmitter</param>
    /// <param name="authenticator">tells which receiver is calling</param>
    public SsfTransmitterEndpoints(SsfTransmitter transmitter, ISsfReceiverAuthenticator authenticator)
        : this(new Single(transmitter ?? throw new ArgumentNullException(nameof(transmitter))), authenticator)
    {
    }

    /// <summary>
    /// The endpoints of several transmitters, one per tenant: a request goes to the transmitter
    /// whose issuer its URL is below.
    /// </summary>
    /// <param name="transmitters">
    /// finds the transmitter with an issuer: <see cref="SsfTransmitters"/> for transmitters that
    /// are known, or the application's own for tenants it looks up
    /// </param>
    /// <param name="authenticator">
    /// tells which receiver is calling which transmitter, see
    /// <see cref="SsfAuthenticationRequest.Issuer"/>: one that does not look at the issuer makes
    /// the credentials of one tenant credentials for all
    /// </param>
    public SsfTransmitterEndpoints(ISsfTransmitterResolver transmitters, ISsfReceiverAuthenticator authenticator)
    {
        ArgumentNullException.ThrowIfNull(transmitters);
        ArgumentNullException.ThrowIfNull(authenticator);
        _transmitters = transmitters;
        _authenticator = authenticator;
    }

    /// <summary>
    /// One transmitter, found by its issuer as a URL: the host in any case, and the port of its
    /// scheme named or not, whichever way the settings have it.
    /// </summary>
    private sealed class Single(SsfTransmitter transmitter) : ISsfTransmitterResolver
    {
        public ValueTask<SsfTransmitter?> ResolveAsync(string issuer, CancellationToken cancellationToken = default)
        {
            Uri own = transmitter.Settings.IssuerUri;
            bool same = Uri.TryCreate(issuer, UriKind.Absolute, out Uri? asked) && asked.Scheme == own.Scheme
                && asked.Host.Equals(own.Host, StringComparison.OrdinalIgnoreCase) && asked.Port == own.Port
                && string.Equals(asked.AbsolutePath.TrimEnd('/'), own.AbsolutePath.TrimEnd('/'), StringComparison.Ordinal);
            return ValueTask.FromResult(same ? transmitter : null);
        }
    }

    /// <summary>
    /// The path of the metadata document of an issuer: the well-known path, followed by the path
    /// of the issuer (SSF 1.0, section 7.2).
    /// </summary>
    /// <param name="issuer">the issuer of a transmitter</param>
    public static string MetadataPath(string issuer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        return WellKnown + new Uri(issuer).AbsolutePath.TrimEnd('/');
    }

    /// <summary>
    /// Whether a path has the shape of one of these endpoints, whatever the transmitters are: the
    /// well-known path of the metadata (SSF 1.0, section 7.2), a path that ends with one of the
    /// endpoints, or a poll endpoint with the identifier of a stream. Nothing is looked up; a path
    /// this accepts is one of an endpoint only if <see cref="HandlesAsync"/> says so too.
    /// </summary>
    /// <param name="path">the path of the request as it was sent, not decoded; may be <see langword="null"/></param>
    public static bool MayHandle(string? path)
    {
        if (path is null)
        {
            return false;
        }
        foreach (string wellKnown in new[] { WellKnown, SseWellKnownPath })
        {
            if (path.StartsWith(wellKnown, StringComparison.Ordinal))
            {
                return path.Length == wellKnown.Length || path[wellKnown.Length] == '/';
            }
        }
        foreach (string endpoint in Endpoints)
        {
            if (path.EndsWith(endpoint, StringComparison.Ordinal))
            {
                return true;
            }
        }
        int stream = path.LastIndexOf('/');
        return stream > 0 && stream < path.Length - 1 && path[..stream].EndsWith(PollPath, StringComparison.Ordinal);
    }

    /// <summary>
    /// The transmitter a request is for and the endpoint below its issuer, or which metadata.
    /// </summary>
    /// <param name="Transmitter">the transmitter</param>
    /// <param name="Endpoint">the path below the issuer, <see langword="null"/> for the metadata</param>
    /// <param name="Legacy">whether it is the metadata of the legacy profile</param>
    private sealed record Target(SsfTransmitter Transmitter, string? Endpoint, bool Legacy)
    {
        internal bool IsPublic => Endpoint is null or SsfTransmitterEndpointPaths.Jwks;
    }

    /// <summary>
    /// Finds the transmitter a request is for. The URL of an endpoint is the issuer followed by
    /// the path of the endpoint, and that of the metadata has the well-known path before the path
    /// of the issuer (SSF 1.0, section 7.2), so the issuer can be read off the URL and need not
    /// be searched for: one transmitter is asked for, however many there are.
    /// </summary>
    private async ValueTask<Target?> ResolveAsync(Uri url, CancellationToken cancellationToken)
    {
        if (!url.IsAbsoluteUri || url.Host.Length == 0)
        {
            return null;
        }
        // the path of an issuer is compared with what is in front of the endpoint as it is in
        // the URL, so that two issuers that differ in how a character is written stay two
        string path = url.AbsolutePath;
        foreach (string wellKnown in new[] { WellKnown, SseWellKnownPath })
        {
            if (!path.StartsWith(wellKnown, StringComparison.Ordinal))
            {
                continue;
            }
            string below = path[wellKnown.Length..];
            if (below.Length > 0 && below[0] != '/')
            {
                return null;
            }
            bool legacy = wellKnown != WellKnown;
            SsfTransmitter? transmitter = await TransmitterAsync(url, below, cancellationToken).ConfigureAwait(false);
            // the legacy metadata of a transmitter that speaks the legacy profile only
            return (transmitter is null || (legacy && !transmitter.Settings.Profiles.Contains(SsfProfile.SseCaep))) ? null
                : new Target(transmitter, null, legacy);
        }
        foreach (string endpoint in Endpoints)
        {
            if (path.EndsWith(endpoint, StringComparison.Ordinal))
            {
                return await TransmitterAsync(url, path[..^endpoint.Length], cancellationToken).ConfigureAwait(false) is { } transmitter
                    ? new Target(transmitter, endpoint, false) : null;
            }
        }
        // a poll endpoint: the identifier of the stream is the last segment
        int stream = path.LastIndexOf('/');
        if (stream > 0 && stream < path.Length - 1 && path[..stream].EndsWith(PollPath, StringComparison.Ordinal))
        {
            string issuerPath = path[..(stream - PollPath.Length)];
            return await TransmitterAsync(url, issuerPath, cancellationToken).ConfigureAwait(false) is { } transmitter
                ? new Target(transmitter, path[issuerPath.Length..], false) : null;
        }
        return null;
    }

    /// <summary>
    /// The transmitter whose issuer has the scheme and the host of the request and the given
    /// path. A host is not case-sensitive and is tried in lower case; the port of the scheme may
    /// be named in an issuer or left out, and the issuer is tried without it first. An issuer
    /// without TLS is one on a loopback address only, the machine of a developer.
    /// </summary>
    private async ValueTask<SsfTransmitter?> TransmitterAsync(Uri url, string issuerPath, CancellationToken cancellationToken)
    {
        if (url.Scheme != Uri.UriSchemeHttps && !(url.Scheme == Uri.UriSchemeHttp && SsfUris.IsLoopback(url)))
        {
            return null;
        }
        string origin = url.Scheme + "://" + url.IdnHost.ToLowerInvariant();
        if (!url.IsDefaultPort)
        {
            return await _transmitters.ResolveAsync(origin + ":" + url.Port + issuerPath, cancellationToken).ConfigureAwait(false);
        }
        return await _transmitters.ResolveAsync(origin + issuerPath, cancellationToken).ConfigureAwait(false)
            ?? await _transmitters.ResolveAsync(origin + ":" + url.Port + issuerPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the metadata and the JWK Set may be read from a page of another origin with
    /// Cross-Origin Resource Sharing (Fetch Standard, "CORS protocol"); <see langword="true"/> by
    /// default. Both are public documents, and OpenID Connect Discovery 1.0, sections 3 and 4, and
    /// the draft of SSF 1.1, section 7.2, recommend it, so that a client in a browser can read
    /// them: they are answered with <c>Access-Control-Allow-Origin: *</c>, and a preflight request
    /// for them is answered. The endpoints a receiver has to authenticate for never permit it,
    /// whatever is set here.
    /// </summary>
    public bool CorsEnabled { get; init; } = true;

    /// <summary>
    /// Whether a request from a page of another origin to the URL is permitted
    /// (<see cref="CorsEnabled"/>): it is the metadata or the JWK Set of a transmitter that is
    /// known. For whatever serves HTTP and answers preflight requests itself.
    /// </summary>
    /// <param name="url">the URL as it was called, with its host</param>
    /// <param name="cancellationToken">cancels the call</param>
    public async ValueTask<bool> PermitsCrossOriginAsync(Uri url, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        return CorsEnabled && url.IsAbsoluteUri && MayHandle(url.AbsolutePath)
            && await ResolveAsync(url, cancellationToken).ConfigureAwait(false) is { IsPublic: true };
    }

    /// <summary>
    /// The metadata or the JWK Set, which anyone may read, also a page of another origin unless
    /// <see cref="CorsEnabled"/> says otherwise: the response permits every origin, as it is the
    /// same for all and no credentials are involved, and a preflight request (Fetch Standard,
    /// "CORS-preflight request": <c>OPTIONS</c> with <c>Origin</c> and
    /// <c>Access-Control-Request-Method</c>) is answered for <c>GET</c>, with the headers it asks
    /// for.
    /// </summary>
    private SsfEndpointResponse PublicDocument(SsfEndpointRequest request, string method, Func<JsonNode> document)
    {
        if (!CorsEnabled)
        {
            return (method == "GET") ? Json(200, document()) : NotAllowed("GET");
        }
        if (method == "OPTIONS" && request.Header("Origin") is not null && request.Header("Access-Control-Request-Method") is not null)
        {
            Dictionary<string, string> preflight = new()
            {
                ["Access-Control-Allow-Origin"] = "*",
                ["Access-Control-Allow-Methods"] = "GET",
            };
            if (request.Header("Access-Control-Request-Headers") is { } requested)
            {
                preflight["Access-Control-Allow-Headers"] = requested;
                preflight["Vary"] = "Access-Control-Request-Headers";
            }
            preflight["Access-Control-Max-Age"] = "86400";
            return new SsfEndpointResponse(204, preflight, null);
        }
        if (method != "GET")
        {
            return NotAllowed("GET");
        }
        return new SsfEndpointResponse(200, new Dictionary<string, string> { ["Access-Control-Allow-Origin"] = "*" }, document().ToJsonString());
    }

    /// <summary>
    /// Whether a request to the URL is one for these endpoints: it names an endpoint of a
    /// transmitter that is known. For whatever serves HTTP to tell the requests of the
    /// transmitters from the ones of the application without knowing the issuers, which may come
    /// and go. This asks the <see cref="ISsfTransmitterResolver"/>, which may look into a
    /// database; <see cref="MayHandle"/> looks nothing up.
    /// </summary>
    /// <param name="url">the URL as the receiver called it, with its host</param>
    /// <param name="cancellationToken">cancels the call</param>
    public async ValueTask<bool> HandlesAsync(Uri url, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        return url.IsAbsoluteUri && MayHandle(url.AbsolutePath) && await ResolveAsync(url, cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <summary>
    /// Answers a request.
    /// </summary>
    public async Task<SsfEndpointResponse> HandleAsync(SsfEndpointRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await ResolveAsync(request.Url, cancellationToken).ConfigureAwait(false) is not { } target)
        {
            return SsfEndpointResponse.Empty(404);
        }
        SsfTransmitter transmitter = target.Transmitter;
        string method = request.Method.ToUpperInvariant();
        if (target.Legacy)
        {
            // the metadata of the legacy profile, public like the one of SSF 1.0
            return PublicDocument(request, method, () => transmitter.SseMetadata!);
        }
        if (!transmitter.Settings.SubjectManagementEnabled && target.Endpoint is SsfTransmitter.AddSubjectPath or SsfTransmitter.RemoveSubjectPath)
        {
            // not there, as the metadata says, whoever asks and whatever is sent: before the
            // request is looked at, as for any other path that is no endpoint
            return new SsfEndpointResponse(404, new Dictionary<string, string>(),
                new JsonObject { ["error"] = "not_found", ["error_description"] = "There is no such endpoint" }.ToJsonString());
        }
        if (request.Body is { Length: > MaxRequestSize })
        {
            return SsfEndpointResponse.Empty(413);
        }
        if (target.Endpoint is not { } endpoint)
        {
            return PublicDocument(request, method, () => JsonObject.Create(transmitter.Metadata.Claims)!);
        }
        if (endpoint == SsfTransmitterEndpointPaths.Jwks)
        {
            return PublicDocument(request, method, () => transmitter.JwkSet);
        }
        SsfReceiverIdentity? receiver;
        try
        {
            receiver = await _authenticator.AuthenticateAsync(new SsfAuthenticationRequest(method, request.Url, request.AuthorizationHeader,
                request.DpopProof, request.ClientCertificate)
            { Issuer = transmitter.Settings.Issuer }, cancellationToken).ConfigureAwait(false);
        }
        catch (SsfAccessDeniedException)
        {
            return Forbidden();
        }
        if (receiver is null)
        {
            // RFC 6750, section 3: credentials nobody knows
            return new SsfEndpointResponse(401, new Dictionary<string, string>
            {
                ["WWW-Authenticate"] = (request.AuthorizationHeader is null) ? "Bearer" : "Bearer error=\"invalid_token\"",
            }, null);
        }
        try
        {
            return await RouteAsync(transmitter, receiver, method, endpoint, request, cancellationToken).ConfigureAwait(false);
        }
        catch (SsfTransmitterException ex)
        {
            Dictionary<string, string> headers = [];
            if (ex.RetryAfter is { } retryAfter)
            {
                headers["Retry-After"] = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            return new SsfEndpointResponse(ex.Status, headers, new JsonObject { ["error"] = ErrorCode(ex.Status), ["error_description"] = ex.Message }.ToJsonString());
        }
    }

    private static async Task<SsfEndpointResponse> RouteAsync(SsfTransmitter transmitter, SsfReceiverIdentity receiver, string method, string endpoint, SsfEndpointRequest request,
            CancellationToken cancellationToken)
    {
        string name = receiver.Name;
        // the most the receiver may do, whatever its credentials allow
        bool manage = receiver.Access == SsfReceiverAccess.Manage
            && (await transmitter.Registrations.FindByNameAsync(name, cancellationToken).ConfigureAwait(false))?.Access != SsfReceiverAccess.Read;
        string? streamId = Query(request.Url, "stream_id");
        switch (endpoint)
        {
            case SsfTransmitterEndpointPaths.Configuration:
                switch (method)
                {
                    case "GET":
                        if (streamId is not null)
                        {
                            return Json(200, (await transmitter.GetStreamAsync(name, streamId, cancellationToken).ConfigureAwait(false)).ToJsonObject());
                        }
                        JsonArray streams = [];
                        foreach (SsfStreamConfiguration stream in await transmitter.GetStreamsAsync(name, cancellationToken).ConfigureAwait(false))
                        {
                            streams.Add((JsonNode)stream.ToJsonObject());
                        }
                        return Json(200, streams);
                    case "POST":
                        return !manage ? Forbidden()
                            : Json(201, (await transmitter.CreateStreamAsync(name, receiver.ClientId, Body(request), cancellationToken).ConfigureAwait(false)).ToJsonObject());
                    case "PATCH":
                    case "PUT":
                        return !manage ? Forbidden()
                            : Json(200, (await transmitter.UpdateStreamAsync(name, Body(request), method == "PUT", cancellationToken).ConfigureAwait(false)).ToJsonObject());
                    case "DELETE":
                        if (!manage)
                        {
                            return Forbidden();
                        }
                        await transmitter.DeleteStreamAsync(name, streamId ?? throw new SsfTransmitterException(400, "stream_id is required"), cancellationToken)
                            .ConfigureAwait(false);
                        return SsfEndpointResponse.Empty(204);
                    default:
                        return NotAllowed("GET, POST, PATCH, PUT, DELETE");
                }
            case SsfTransmitterEndpointPaths.Status:
                if (method == "GET")
                {
                    return Json(200, (await transmitter.GetStatusAsync(name, streamId ?? throw new SsfTransmitterException(400, "stream_id is required"),
                        cancellationToken).ConfigureAwait(false)).ToJsonObject());
                }
                if (method != "POST")
                {
                    return NotAllowed("GET, POST");
                }
                return !manage ? Forbidden() : Json(200, (await transmitter.UpdateStatusAsync(name, Body(request), cancellationToken).ConfigureAwait(false)).ToJsonObject());
            case SsfTransmitter.AddSubjectPath:
            case SsfTransmitter.RemoveSubjectPath:
            case SsfTransmitterEndpointPaths.Verification:
                if (method != "POST")
                {
                    return NotAllowed("POST");
                }
                if (!manage)
                {
                    return Forbidden();
                }
                if (endpoint == SsfTransmitterEndpointPaths.Verification)
                {
                    await transmitter.VerifyAsync(name, Body(request), cancellationToken).ConfigureAwait(false);
                    return SsfEndpointResponse.Empty(204);
                }
                if (endpoint == SsfTransmitter.AddSubjectPath)
                {
                    await transmitter.AddSubjectAsync(name, Body(request), cancellationToken).ConfigureAwait(false);
                    return SsfEndpointResponse.Empty(200);
                }
                await transmitter.RemoveSubjectAsync(name, Body(request), cancellationToken).ConfigureAwait(false);
                return SsfEndpointResponse.Empty(204);
            default:
                if (endpoint.StartsWith((PollPath + "/"), StringComparison.Ordinal) && endpoint.Length > (PollPath + "/").Length)
                {
                    return (method != "POST") ? NotAllowed("POST")
                        : Json(200, await transmitter.PollAsync(name, Uri.UnescapeDataString(endpoint[(PollPath + "/").Length..]), Body(request), cancellationToken)
                            .ConfigureAwait(false));
                }
                return SsfEndpointResponse.Empty(404);
        }
    }

    private static JsonElement Body(SsfEndpointRequest request)
    {
        if (request.Body is not { Length: > 0 } body)
        {
            throw new SsfTransmitterException(400, "The request has no body");
        }
        try
        {
            return SsfJson.Parse(body);
        }
        catch (JsonException)
        {
            throw new SsfTransmitterException(400, "The body of the request is not JSON");
        }
    }

    private static string? Query(Uri url, string name)
    {
        foreach (string pair in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] parts = pair.Split('=', 2);
            if (Uri.UnescapeDataString(parts[0]) == name)
            {
                return (parts.Length == 2) ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : "";
            }
        }
        return null;
    }

    private static string ErrorCode(int status)
    {
        return status switch
        {
            404 => "not_found",
            409 => "conflict",
            429 => "too_many_requests",
            503 => "temporarily_unavailable",
            _ => "invalid_request",
        };
    }

    private static SsfEndpointResponse Json(int status, JsonNode body)
    {
        return SsfEndpointResponse.Json(status, body);
    }

    private static SsfEndpointResponse NotAllowed(string allowed)
    {
        return new SsfEndpointResponse(405, new Dictionary<string, string> { ["Allow"] = allowed }, null);
    }

    private static SsfEndpointResponse Forbidden()
    {
        // RFC 6750, section 3.1
        return new SsfEndpointResponse(403, new Dictionary<string, string> { ["WWW-Authenticate"] = "Bearer error=\"insufficient_scope\"" }, null);
    }
}

/// <summary>
/// Serves a transmitter to an <see cref="HttpClient"/> in the same process, without a socket: for
/// tests of a receiver against the transmitter, and for a transmitter that pushes to a receiver
/// in a test.
/// </summary>
public sealed class SsfTransmitterHttpMessageHandler(SsfTransmitterEndpoints endpoints) : HttpMessageHandler
{
    /// <inheritdoc/>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        byte[]? body = (request.Content is null) ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        string? authorization = request.Headers.TryGetValues("Authorization", out IEnumerable<string>? values) ? values.FirstOrDefault() : null;
        // several DPoP headers are one too many (RFC 9449, section 4.3), which the comma tells
        string? dpop = request.Headers.TryGetValues("DPoP", out IEnumerable<string>? proofs) ? string.Join(",", proofs) : null;
        SsfEndpointResponse answer = await endpoints.HandleAsync(
            new SsfEndpointRequest(request.Method.Method, request.RequestUri!, authorization, (body is null) ? null : body, dpop), cancellationToken)
            .ConfigureAwait(false);
        HttpResponseMessage response = new((HttpStatusCode)answer.Status) { RequestMessage = request };
        // also an answer without a body has content, as one that came over a socket has
        response.Content = (answer.Body is null) ? new ByteArrayContent([]) : new StringContent(answer.Body, Encoding.UTF8, "application/json");
        foreach ((string name, string value) in answer.Headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }
        return response;
    }
}
