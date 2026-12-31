using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using EasySsf.Core;
using EasySsf.Core.Support;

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
}

/// <summary>
/// Pushes with an <see cref="HttpClient"/>. No more of a response than
/// <see cref="MaxResponseSize"/> is read.
/// </summary>
public sealed class HttpSsfSetPusher(HttpClient httpClient, TimeSpan? timeout = null) : ISsfSetPusher
{
    /// <summary>
    /// The most of a response to a push that is read, in bytes: an error is a small JSON object.
    /// </summary>
    public const int MaxResponseSize = 16 * 1024;

    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(10);

    /// <inheritdoc/>
    public async Task<SsfPushResult> PushAsync(Uri endpoint, string? authorizationHeader, string set, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(set);
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Content = new StringContent(set, Encoding.ASCII, new MediaTypeHeaderValue(SsfDeliveryProtocol.SetMediaType));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(authorizationHeader) && !request.Headers.TryAddWithoutValidation("Authorization", authorizationHeader))
        {
            return new SsfPushResult(SsfPushOutcome.Failed, "The Authorization header of the stream is no header value", null);
        }
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using HttpResponseMessage response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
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
