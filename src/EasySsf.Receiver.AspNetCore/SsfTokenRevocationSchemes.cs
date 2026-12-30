using EasySsf.Receiver.Hosting;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EasySsf.Receiver.AspNetCore;

/// <summary>
/// Looks at the JwtBearer schemes of an application when it starts and warns about one that
/// was not given the revocation check. <c>AddSsfTokenRevocation()</c> is for one scheme; a second
/// scheme without it accepts the access tokens of a revoked session or user until they expire,
/// and nothing else tells an application that had it wrong. It goes by whether
/// <see cref="SsfJwtBearerOptionsExtensions.UseSsfTokenRevocation"/> was called for the options
/// of the scheme, so a scheme that rejects revoked tokens in another way is warned about as well,
/// and one whose events were replaced after the call is not.
/// </summary>
internal sealed class SsfTokenRevocationSchemes(IAuthenticationSchemeProvider schemes, IOptionsMonitor<JwtBearerOptions> jwtBearer,
        IOptions<SsfReceiverOptions> receiver, ILogger<SsfTokenRevocationSchemes> logger) : IHostedService
{
    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!receiver.Value.Enabled || !receiver.Value.Revocation.Enabled)
        {
            // no revocations are kept: there is nothing a scheme could check
            return;
        }
        foreach (AuthenticationScheme scheme in await schemes.GetAllSchemesAsync().ConfigureAwait(false))
        {
            if (!typeof(JwtBearerHandler).IsAssignableFrom(scheme.HandlerType))
            {
                continue;
            }
            JwtBearerOptions options;
            try
            {
                options = jwtBearer.Get(scheme.Name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // options that cannot be made fail the scheme when it is used, which says more
                logger.LogDebug("Could not look at the JwtBearer scheme {Scheme} for the revocation check: {Reason}", scheme.Name, ex.GetType().Name);
                continue;
            }
            if (!SsfJwtBearerOptionsExtensions.ChecksRevocation(options))
            {
                logger.LogWarning("The JwtBearer scheme {Scheme} was not given the revocation check: access tokens of a revoked session or user are accepted"
                    + " there until they expire. Call services.AddSsfTokenRevocation(\"{SchemeArgument}\") for it as well, unless its tokens are of an issuer no"
                    + " transmitter of this receiver speaks for", scheme.Name, scheme.Name);
            }
        }
    }

    /// <inheritdoc/>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
