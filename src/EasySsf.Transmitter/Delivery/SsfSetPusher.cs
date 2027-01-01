using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using EasySsf.Core;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Registration;

namespace EasySsf.Transmitter.Delivery;

/// <summary>
/// What a receiver answered to a push (RFC 8935, section 2).
/// </summary>
public enum SsfPushOutcome
{
    /// <summary>
    /// The receiver took the SET (202, RFC 8935, section 2.2).
    /// </summary>
    Delivered,

    /// <summary>
    /// The receiver refused the SET with an error (400, RFC 8935, section 2.3): it is not sent
    /// again, the same SET would be refused again.
    /// </summary>
    Rejected,

    /// <summary>
    /// The push did not get through, or the receiver cannot take it now: tried again later.
    /// </summary>
    Failed,
}

/// <summary>
/// The outcome of one push.
/// </summary>
/// <param name="Outcome">what became of the SET</param>
/// <param name="Error">why, for the outbox: the status and the error code of the receiver, never its response as it is</param>
/// <param name="RetryAfter">when the receiver wants to be asked again (<c>Retry-After</c>), if it said</param>
public sealed record SsfPushResult(SsfPushOutcome Outcome, string? Error, TimeSpan? RetryAfter);

/// <summary>
/// The stream a push is for.
/// </summary>
/// <param name="Issuer">the issuer of the transmitter</param>
/// <param name="Receiver">the name of the receiver of the stream</param>
/// <param name="StreamId">the identifier of the stream</param>
public sealed record SsfPushContext(string Issuer, string Receiver, string StreamId)
{
    /// <summary>
    /// What the transmitter knows of the receiver, <see langword="null"/> for one that is not
    /// registered.
    /// </summary>
    public SsfReceiverRegistration? Registration { get; init; }

    /// <summary>
    /// The <c>Authorization</c> header the receiver named for the stream (SSF 1.0, section
    /// 6.1.1), as the secret store of the transmitter has it; <see langword="null"/> if it named
    /// none. A secret.
    /// </summary>
    public string? AuthorizationHeader { get; init; }

    /// <summary>
    /// Without the <c>Authorization</c> header, which is a secret.
    /// </summary>
    public override string ToString()
    {
        return "SsfPushContext[issuer=" + SsfUris.ForMessage(Issuer) + ", receiver=" + Receiver + ", streamId=" + StreamId + ", authorizationHeader="
            + ((AuthorizationHeader is not null) ? "(set)" : "(none)") + "]";
    }
}

/// <summary>
/// Sends the request of a push in the way its receiver takes it for authorized. SSF knows one
/// way, the <c>Authorization</c> header the receiver names for its stream (SSF 1.0, section
/// 6.1.1), which <see cref="SsfPushAuthorizers.Header"/> adds and which is the default. RFC 8935,
/// section 3 leaves the rest to the two sides: a receiver may want an access token the
/// transmitter gets for itself, a proof of possession with a nonce it hands out (DPoP, RFC 9449),
/// or a client certificate of its own.
/// <para>
/// So an authorizer is handed the whole exchange: the request, as the pusher made it and without
/// any authorization, the stream it is for, and the client to send it with. It may add headers,
/// send with another client, and send again when the first answer asks for something, such as a
/// nonce; a request is sent once in .NET, so what is sent again is
/// <see cref="SsfPushAuthorizers.CopyOf"/> the request. What it returns is the answer the pusher
/// judges the push by (RFC 8935, sections 2.2 to 2.4), and what it throws is a push that failed,
/// told by its type.
/// </para>
/// <para>
/// It is called for every push of a stream by an <see cref="HttpSsfSetPusher"/>, within the time
/// a push may take.
/// </para>
/// </summary>
public interface ISsfPushAuthorizer
{
    /// <summary>
    /// Sends a push.
    /// </summary>
    /// <param name="request">the request to the push endpoint with the SET as its body, without authorization</param>
    /// <param name="context">the stream the push is for</param>
    /// <param name="client">the client of the pusher</param>
    /// <param name="cancellationToken">cancels the push, also when it took too long</param>
    /// <returns>the answer of the receiver, which the pusher disposes</returns>
    Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, SsfPushContext context, HttpClient client, CancellationToken cancellationToken = default);
}

/// <summary>
/// Authorizers of a push.
/// </summary>
public static class SsfPushAuthorizers
{
    /// <summary>
    /// Sends the <c>Authorization</c> header the receiver named for its stream, and nothing if it
    /// named none.
    /// </summary>
    public static ISsfPushAuthorizer Header { get; } = new WithHeader();

    /// <summary>
    /// A request like another, to send it again: the same method, URL, headers and body.
    /// </summary>
    public static async Task<HttpRequestMessage> CopyOf(HttpRequestMessage request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        HttpRequestMessage copy = new(request.Method, request.RequestUri) { Version = request.Version, VersionPolicy = request.VersionPolicy };
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
        {
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        if (request.Content is { } content)
        {
            ByteArrayContent body = new(await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            foreach (KeyValuePair<string, IEnumerable<string>> header in content.Headers)
            {
                body.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
            copy.Content = body;
        }
        return copy;
    }

    private sealed class WithHeader : ISsfPushAuthorizer
    {
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, SsfPushContext context, HttpClient client, CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrEmpty(context.AuthorizationHeader))
            {
                request.Headers.TryAddWithoutValidation("Authorization", context.AuthorizationHeader);
            }
            return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
    }
}

/// <summary>
/// One RFC 8935 request. Replace it to push in another way.
/// </summary>
public interface ISsfSetPusher
{
    /// <summary>
    /// Pushes a SET to an endpoint.
    /// </summary>
    /// <param name="endpoint">the push endpoint of the receiver; the caller has asked whether it may be pushed to</param>
    /// <param name="authorizationHeader">the <c>Authorization</c> header the receiver asked for, may be <see langword="null"/></param>
    /// <param name="set">the SET as a JWS in compact serialization</param>
    /// <param name="cancellationToken">cancels the push</param>
    Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pushes a SET to the endpoint of a stream, which is what the transmitter calls. By default
    /// the push with the header of the stream and nothing else of it.
    /// </summary>
    /// <param name="context">the stream the push is for, with the header its receiver asked for</param>
    /// <param name="endpoint">the push endpoint of the receiver; the caller has asked whether it may be pushed to</param>
    /// <param name="set">the SET as a JWS in compact serialization</param>
    /// <param name="cancellationToken">cancels the push</param>
    Task<SsfPushResult> PushAsync(SsfPushContext context, Uri endpoint, string set, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return PushAsync(endpoint, context.AuthorizationHeader, set, cancellationToken);
    }
}

/// <summary>
/// Pushes with an <see cref="HttpClient"/>. No more of a response than
/// <see cref="MaxResponseSize"/> is read. How a push is authorized is an
/// <see cref="ISsfPushAuthorizer"/>'s to say, the header of the stream by default.
/// </summary>
public sealed class HttpSsfSetPusher(HttpClient httpClient, TimeSpan? timeout = null, ISsfPushAuthorizer? authorizer = null) : ISsfSetPusher
{
    private readonly ISsfPushAuthorizer _authorizer = authorizer ?? SsfPushAuthorizers.Header;

    /// <summary>
    /// What a push without a stream is for: one that is called with an endpoint and a header.
    /// </summary>
    private static readonly SsfPushContext NoStream = new("", "", "");

    /// <summary>
    /// The most of a response to a push that is read, in bytes: an error is a small JSON object.
    /// </summary>
    public const int MaxResponseSize = 16 * 1024;

    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);

    /// <inheritdoc/>
    public Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
    {
        return PushAsync(NoStream with { AuthorizationHeader = authorizationHeader }, endpoint, set, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<SsfPushResult> PushAsync(SsfPushContext context, Uri endpoint, string set, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(set);
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Content = new StringContent(set, Encoding.ASCII, new MediaTypeHeaderValue(SsfDeliveryProtocol.SetMediaType));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(context.AuthorizationHeader))
        {
            // asked here, whoever authorizes the push: a header that is none is never sent in part,
            // and a push never goes out without the header its receiver asked for. A line break
            // or another control character makes it none (RFC 9110, section 5.5), which the
            // headers of .NET take without a word
            using HttpRequestMessage probe = new();
            if (context.AuthorizationHeader.Any(character => character < ' ' || character == (char)127)
                    || !probe.Headers.TryAddWithoutValidation("Authorization", context.AuthorizationHeader))
            {
                return new SsfPushResult(SsfPushOutcome.Failed, "The Authorization header of the stream is no header value", null);
            }
        }
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using HttpResponseMessage response = await _authorizer.SendAsync(request, context, httpClient, timeout.Token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The authorizer of the push gave no answer");
            int status = (int)response.StatusCode;
            if (status is 202 or 200 or 204)
            {
                return new SsfPushResult(SsfPushOutcome.Delivered, null, null);
            }
            TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta
                ?? ((response.Headers.RetryAfter?.Date is { } date) ? date - DateTimeOffset.UtcNow : null);
            if (status == 400)
            {
                // kept with the entry of the outbox: the error code if it is one that is known,
                // and not the description, which is text of the receiver and may quote the push
                // endpoint with its query or the header of the push
                string error = await ErrorCodeAsync(response, timeout.Token).ConfigureAwait(false) ?? SsfDeliveryProtocol.ErrorInvalidRequest;
                return new SsfPushResult(SsfPushOutcome.Rejected, "The receiver refused the SET with " + error, null);
            }
            return new SsfPushResult(SsfPushOutcome.Failed, "The receiver answered with status " + status, retryAfter);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new SsfPushResult(SsfPushOutcome.Failed, "The push timed out", null);
        }
        catch (HttpRequestException ex)
        {
            return new SsfPushResult(SsfPushOutcome.Failed, "The push failed: " + (ex.HttpRequestError.ToString()), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // an HTTP handler of the application may fail with any exception, and name the
            // endpoint in it: the push has failed, and why is said by its type
            return new SsfPushResult(SsfPushOutcome.Failed, "The push failed: " + (ex.GetType().FullName ?? ex.GetType().Name), null);
        }
    }

    /// <summary>
    /// The <c>err</c> of an error response, if it is a code that is known
    /// (<see cref="SsfDeliveryProtocol.KnownErrorCode"/>): what a receiver puts where a code
    /// belongs may be anything it was sent, the header of the push for instance.
    /// </summary>
    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using System.IO.Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            byte[] buffer = new byte[MaxResponseSize];
            int read = await body.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken).ConfigureAwait(false);
            JsonElement error = SsfJson.Parse(buffer.AsMemory(0, read));
            return (error.ValueKind == JsonValueKind.Object) ? SsfDeliveryProtocol.KnownErrorCode(error.StringMember(SsfDeliveryProtocol.Err)) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
            return null;
        }
    }
}
