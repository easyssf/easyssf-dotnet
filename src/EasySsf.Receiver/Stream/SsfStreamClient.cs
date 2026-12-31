using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core;
using EasySsf.Core.Metadata;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Receiver.Transmitter;

namespace EasySsf.Receiver.Stream;

/// <summary>
/// Client for the stream management API of the transmitter (SSF 1.0, section 8.1). The endpoints
/// are discovered from the transmitter metadata. Every stream configuration the transmitter returns
/// is checked to carry the issuer of the metadata before it is accepted (section 8.1.1): the SETs of
/// a stream with another issuer would not verify.
/// </summary>
public sealed class SsfStreamClient
{
    private static readonly string[] ErrorCodeMembers = [SsfDeliveryProtocol.Err, "error"];

    private static readonly MediaTypeWithQualityHeaderValue JsonMediaType = new("application/json");

    private readonly HttpClient _httpClient;

    private readonly ISsfTransmitterTokenProvider _tokenProvider;

    private readonly SsfTransmitterMetadataResolver _metadataResolver;

    /// <param name="httpClient">used to call the transmitter</param>
    /// <param name="tokenProvider">provides the access token to authenticate with</param>
    /// <param name="metadataResolver">resolves the endpoints of the transmitter</param>
    public SsfStreamClient(HttpClient httpClient, ISsfTransmitterTokenProvider tokenProvider, SsfTransmitterMetadataResolver metadataResolver)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        ArgumentNullException.ThrowIfNull(metadataResolver);
        _httpClient = httpClient;
        _tokenProvider = tokenProvider;
        _metadataResolver = metadataResolver;
    }

    /// <summary>
    /// The streams of this receiver.
    /// </summary>
    /// <exception cref="SsfStreamIssuerMismatchException">if a stream has another issuer than the transmitter</exception>
    public async Task<IReadOnlyList<SsfStreamConfiguration>> GetStreamsAsync(CancellationToken cancellationToken = default)
    {
        Uri endpoint = await ConfigurationEndpointAsync(cancellationToken).ConfigureAwait(false);
        JsonElement? body = await ExchangeAsync(HttpMethod.Get, endpoint, null, cancellationToken).ConfigureAwait(false);
        List<SsfStreamConfiguration> streams = [];
        if (body is null)
        {
            return streams;
        }
        if (body.Value.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement stream in body.Value.EnumerateArray())
            {
                if (stream.ValueKind == JsonValueKind.Object)
                {
                    streams.Add(new SsfStreamConfiguration(stream));
                }
            }
        }
        else if (body.Value.ValueKind == JsonValueKind.Object)
        {
            streams.Add(new SsfStreamConfiguration(body));
        }
        else
        {
            throw new SsfStreamException("The transmitter returned an invalid list of streams", 0, null);
        }
        foreach (SsfStreamConfiguration stream in streams)
        {
            await CheckIssuerAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        return streams;
    }

    /// <summary>
    /// The stream with the given identifier.
    /// </summary>
    /// <exception cref="SsfStreamIssuerMismatchException">if the stream has another issuer than the transmitter</exception>
    public async Task<SsfStreamConfiguration> GetStreamAsync(string streamId, CancellationToken cancellationToken = default)
    {
        Uri endpoint = WithStreamId(await ConfigurationEndpointAsync(cancellationToken).ConfigureAwait(false), streamId);
        SsfStreamConfiguration stream = new(await ExchangeObjectAsync(HttpMethod.Get, endpoint, null, cancellationToken).ConfigureAwait(false));
        return await CheckIssuerAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a stream (SSF 1.0, section 8.1.1.1). The members the request names are sent, its
    /// additional properties as they are.
    /// </summary>
    /// <exception cref="SsfStreamIssuerMismatchException">
    /// if the transmitter created the stream with another issuer than its own, the stream must not
    /// be used then
    /// </exception>
    /// <seealso cref="SsfStreamRequest.Push"/>
    /// <seealso cref="SsfStreamRequest.Poll"/>
    public Task<SsfStreamConfiguration> CreateStreamAsync(SsfStreamRequest stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return SendStreamAsync(HttpMethod.Post, null, stream.ToJsonObject(), cancellationToken);
    }

    /// <summary>
    /// Creates a stream from a configuration, all its members sent as they are.
    /// </summary>
    /// <exception cref="SsfStreamIssuerMismatchException">if the stream has another issuer than the transmitter</exception>
    [Obsolete("What a receiver asks of a stream is a SsfStreamRequest: use CreateStreamAsync(SsfStreamRequest). Removed in a release after 0.10.0.")]
    public Task<SsfStreamConfiguration> CreateStreamAsync(SsfStreamConfiguration stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return SendStreamAsync(HttpMethod.Post, null, stream.ToJsonObject(), cancellationToken);
    }

    /// <summary>
    /// Updates the members of a stream the request names, the others are left as they are (SSF
    /// 1.0, section 8.1.1.3).
    /// </summary>
    /// <param name="streamId">the stream</param>
    /// <param name="changes">the members to change: <c>SsfStreamRequest.CreateBuilder().Description("...").Build()</c></param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="SsfStreamIssuerMismatchException">if the stream has another issuer than the transmitter</exception>
    public Task<SsfStreamConfiguration> UpdateStreamAsync(string streamId, SsfStreamRequest changes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return SendStreamAsync(HttpMethod.Patch, streamId, changes.ToJsonObject(), cancellationToken);
    }

    /// <summary>
    /// Updates the given members of a stream, the others are left as they are.
    /// </summary>
    /// <param name="streamId">the stream</param>
    /// <param name="changes">the members to change</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="SsfStreamIssuerMismatchException">if the stream has another issuer than the transmitter</exception>
    [Obsolete("What a receiver asks of a stream is a SsfStreamRequest: use UpdateStreamAsync(string, SsfStreamRequest). Removed in a release after 0.10.0.")]
    public Task<SsfStreamConfiguration> UpdateStreamAsync(string streamId, JsonObject changes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        return SendStreamAsync(HttpMethod.Patch, streamId, changes, cancellationToken);
    }

    /// <summary>
    /// Replaces the configuration of a stream with what the request names (SSF 1.0, section
    /// 8.1.1.4).
    /// </summary>
    /// <exception cref="SsfStreamIssuerMismatchException">if the stream has another issuer than the transmitter</exception>
    public Task<SsfStreamConfiguration> ReplaceStreamAsync(string streamId, SsfStreamRequest stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return SendStreamAsync(HttpMethod.Put, streamId, stream.ToJsonObject(), cancellationToken);
    }

    /// <summary>
    /// Replaces the configuration of a stream, all members of the given one sent as they are.
    /// </summary>
    /// <exception cref="SsfStreamIssuerMismatchException">if the stream has another issuer than the transmitter</exception>
    [Obsolete("What a receiver asks of a stream is a SsfStreamRequest: use ReplaceStreamAsync(string, SsfStreamRequest). Removed in a release after 0.10.0.")]
    public Task<SsfStreamConfiguration> ReplaceStreamAsync(string streamId, SsfStreamConfiguration stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        return SendStreamAsync(HttpMethod.Put, streamId, stream.ToJsonObject(), cancellationToken);
    }

    /// <summary>
    /// Sends a body to the configuration endpoint, for a stream that exists with its identifier.
    /// </summary>
    internal async Task<SsfStreamConfiguration> SendStreamAsync(HttpMethod method, string? streamId, JsonObject body, CancellationToken cancellationToken)
    {
        Uri endpoint = await ConfigurationEndpointAsync(cancellationToken).ConfigureAwait(false);
        JsonObject sent = (streamId is null) ? body : WithStreamId(body, streamId);
        SsfStreamConfiguration stream = new(await ExchangeObjectAsync(method, endpoint, sent, cancellationToken).ConfigureAwait(false));
        return await CheckIssuerAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A stream belongs to the transmitter the metadata was obtained from (SSF 1.0, section 8.1.1,
    /// <c>iss</c>); SETs of a stream with another issuer would not verify against that
    /// transmitter's keys and issuer, so such a stream is refused wherever it comes from.
    /// </summary>
    private async Task<SsfStreamConfiguration> CheckIssuerAsync(SsfStreamConfiguration stream, CancellationToken cancellationToken)
    {
        string issuer = (await _metadataResolver.ResolveAsync(cancellationToken).ConfigureAwait(false)).Issuer;
        if (issuer != stream.Issuer)
        {
            throw new SsfStreamIssuerMismatchException(issuer, stream);
        }
        return stream;
    }

    public async Task DeleteStreamAsync(string streamId, CancellationToken cancellationToken = default)
    {
        Uri endpoint = WithStreamId(await ConfigurationEndpointAsync(cancellationToken).ConfigureAwait(false), streamId);
        await ExchangeAsync(HttpMethod.Delete, endpoint, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<SsfStreamStatus> GetStatusAsync(string streamId, CancellationToken cancellationToken = default)
    {
        Uri endpoint = WithStreamId(await StatusEndpointAsync(cancellationToken).ConfigureAwait(false), streamId);
        return ToStatus(await ExchangeObjectAsync(HttpMethod.Get, endpoint, null, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Enables, pauses or disables a stream.
    /// </summary>
    /// <param name="streamId">the stream</param>
    /// <param name="status">one of <see cref="SsfStreamStatus.Enabled"/>, <see cref="SsfStreamStatus.Paused"/> and <see cref="SsfStreamStatus.Disabled"/></param>
    /// <param name="reason">why the status is changed, may be <see langword="null"/></param>
    /// <param name="cancellationToken">cancels the call</param>
    public async Task<SsfStreamStatus> UpdateStatusAsync(string streamId, string status, string? reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        JsonObject body = new() { ["status"] = status };
        if (reason is not null)
        {
            body["reason"] = reason;
        }
        Uri endpoint = await StatusEndpointAsync(cancellationToken).ConfigureAwait(false);
        return ToStatus(await ExchangeObjectAsync(HttpMethod.Post, endpoint, WithStreamId(body, streamId), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Asks the transmitter to send events about the given subject.
    /// </summary>
    /// <param name="streamId">the stream</param>
    /// <param name="subject">a subject identifier, see <see cref="Core.Event.SsfSubjectIdentifiers"/></param>
    /// <param name="verified">whether the receiver has verified the subject</param>
    /// <param name="cancellationToken">cancels the call</param>
    public async Task AddSubjectAsync(string streamId, JsonObject subject, bool verified, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        JsonObject body = new() { ["subject"] = subject.DeepClone(), ["verified"] = verified };
        Uri endpoint = await EndpointAsync(metadata => metadata.AddSubjectEndpoint, "add_subject_endpoint", cancellationToken).ConfigureAwait(false);
        await ExchangeAsync(HttpMethod.Post, endpoint, WithStreamId(body, streamId), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the transmitter to no longer send events about the given subject.
    /// </summary>
    public async Task RemoveSubjectAsync(string streamId, JsonObject subject, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject);
        JsonObject body = new() { ["subject"] = subject.DeepClone() };
        Uri endpoint = await EndpointAsync(metadata => metadata.RemoveSubjectEndpoint, "remove_subject_endpoint", cancellationToken).ConfigureAwait(false);
        await ExchangeAsync(HttpMethod.Post, endpoint, WithStreamId(body, streamId), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the transmitter to send a verification event on the stream.
    /// </summary>
    /// <param name="streamId">the stream</param>
    /// <param name="state">echoed in the verification event, may be <see langword="null"/></param>
    /// <param name="cancellationToken">cancels the call</param>
    public async Task RequestVerificationAsync(string streamId, string? state, CancellationToken cancellationToken = default)
    {
        JsonObject body = new();
        if (state is not null)
        {
            body["state"] = state;
        }
        Uri endpoint = await EndpointAsync(metadata => metadata.VerificationEndpoint, "verification_endpoint", cancellationToken).ConfigureAwait(false);
        await ExchangeAsync(HttpMethod.Post, endpoint, WithStreamId(body, streamId), cancellationToken).ConfigureAwait(false);
    }

    private Task<Uri> ConfigurationEndpointAsync(CancellationToken cancellationToken)
    {
        return EndpointAsync(metadata => metadata.ConfigurationEndpoint, "configuration_endpoint", cancellationToken);
    }

    private Task<Uri> StatusEndpointAsync(CancellationToken cancellationToken)
    {
        return EndpointAsync(metadata => metadata.StatusEndpoint, "status_endpoint", cancellationToken);
    }

    private async Task<Uri> EndpointAsync(Func<SsfTransmitterMetadata, Uri?> endpoint, string name, CancellationToken cancellationToken)
    {
        SsfTransmitterMetadata metadata;
        try
        {
            metadata = await _metadataResolver.ResolveAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SsfTransmitterUnavailableException ex)
        {
            throw new SsfStreamException(ex.Message, 0, ex);
        }
        return endpoint(metadata) ?? throw new SsfStreamException("The SSF transmitter metadata has no " + name, 0, null);
    }

    private async Task<JsonElement> ExchangeObjectAsync(HttpMethod method, Uri uri, JsonObject? body, CancellationToken cancellationToken)
    {
        JsonElement? response = await ExchangeAsync(method, uri, body, cancellationToken).ConfigureAwait(false);
        if (response is not { ValueKind: JsonValueKind.Object } result)
        {
            throw new SsfStreamException("The transmitter returned an invalid response", 0, null);
        }
        return result;
    }

    /// <summary>
    /// What the transmitter says about a failed call, for the message of the exception, which is
    /// logged and shown by health checks: its error code and nothing else (SSF 1.0 leaves the body
    /// of an error response open, transmitters answer with <c>err</c> or with the <c>error</c> of
    /// OAuth 2.0), if it is one easyssf knows, see <see cref="SsfDeliveryProtocol.KnownErrorCode"/>:
    /// a transmitter may put anything where a code belongs, the <c>authorization_header</c> it was
    /// sent for instance. The description is text of the transmitter, which may quote the request
    /// with the <c>authorization_header</c> of the push endpoint, or a URL with a token in its
    /// query, and what such a text holds cannot be told for certain: it is not part of the
    /// message, and is logged nowhere.
    /// </summary>
    private static string ErrorOf(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return "";
        }
        JsonElement error;
        try
        {
            error = SsfJson.Parse(responseBody);
        }
        catch (JsonException)
        {
            return "";
        }
        if (error.ValueKind != JsonValueKind.Object)
        {
            return "";
        }
        foreach (string member in ErrorCodeMembers)
        {
            if (SsfDeliveryProtocol.KnownErrorCode(error.StringMember(member)) is { } code)
            {
                return ": " + code;
            }
        }
        return "";
    }

    /// <summary>
    /// The access token of the provider, which may be one of the application: what it throws is
    /// said here, see <see cref="SsfTransmitterTokenProviders.ReasonOf"/>.
    /// </summary>
    private async Task<string?> AccessTokenAsync(HttpMethod method, bool invalidatePrevious, CancellationToken cancellationToken)
    {
        try
        {
            if (invalidatePrevious)
            {
                _tokenProvider.Invalidate();
            }
            return await _tokenProvider.GetAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new SsfStreamException($"Stream management request ({method}) failed: {SsfTransmitterTokenProviders.ReasonOf(_tokenProvider, ex)}", 0, ex);
        }
    }

    /// <returns>the parsed response body, <see langword="null"/> if the response had none</returns>
    private async Task<JsonElement?> ExchangeAsync(HttpMethod method, Uri uri, JsonObject? body, CancellationToken cancellationToken)
    {
        string? json = body?.ToJsonString();
        HttpResponseMessage response;
        try
        {
            string? accessToken = await AccessTokenAsync(method, false, cancellationToken).ConfigureAwait(false);
            response = await SendAsync(method, uri, json, accessToken, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                // the access token expired or was revoked: try once more with a new one. A provider
                // that has no other token, a configured one for example, is not asked the same
                // question twice
                string? newAccessToken = await AccessTokenAsync(method, true, cancellationToken).ConfigureAwait(false);
                if (newAccessToken != accessToken)
                {
                    response.Dispose();
                    response = await SendAsync(method, uri, json, newAccessToken, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SsfStreamException)
        {
            // the token provider, already in the words of the client
            throw;
        }
        catch (Exception ex)
        {
            // without the endpoint, which is a URL of the transmitter and may hold a token, and
            // whatever the type: an HTTP handler of the application that fails with another
            // exception than HttpRequestException is a call that failed as well
            throw new SsfStreamException($"Stream management request ({method}) failed: {SsfUris.ReasonOf(ex)}", 0, ex);
        }
        using (response)
        {
            string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new SsfStreamException($"Stream management request ({method}) failed with status {(int)response.StatusCode}{ErrorOf(text)}",
                    (int)response.StatusCode, null);
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }
            try
            {
                return SsfJson.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new SsfStreamException("The transmitter returned an invalid response", 0, ex);
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri uri, string? json, string? accessToken, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(method, uri);
        request.Headers.Accept.Add(JsonMediaType);
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }
        return await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static SsfStreamStatus ToStatus(JsonElement claims)
    {
        return SsfStreamStatus.From(claims) ?? new SsfStreamStatus(null, null, null);
    }

    private static Uri WithStreamId(Uri endpoint, string streamId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        string separator = string.IsNullOrEmpty(endpoint.Query) ? "?" : "&";
        return new Uri(endpoint + separator + "stream_id=" + Uri.EscapeDataString(streamId));
    }

    private static JsonObject WithStreamId(JsonObject body, string streamId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        JsonObject withStreamId = new() { ["stream_id"] = streamId };
        foreach ((string name, JsonNode? value) in body)
        {
            if (name != "stream_id")
            {
                withStreamId[name] = value?.DeepClone();
            }
        }
        return withStreamId;
    }
}
