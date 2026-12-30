using EasySsf.Transmitter.Outbox;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EasySsf.Transmitter.AspNetCore;

/// <summary>
/// Health of the SSF transmitter: whether its outbox can be read. Without it nothing can be queued
/// or delivered, and the transmitter is unhealthy.
/// <para>
/// How many SETs wait or were given up is not health: an instance that is restarted for it
/// delivers them no better. That is what the metrics are for, see
/// <c>easyssf.transmitter.outbox.entries</c> and <c>easyssf.transmitter.dead.letters</c>.
/// </para>
/// <para>
/// The answer names the issuer and the kind of failure, and nothing a database said: that goes to
/// the log.
/// </para>
/// </summary>
public sealed class SsfTransmitterHealthCheck(SsfOutboxHealth outbox, IOptions<SsfTransmitterOptions> options, ILogger<SsfTransmitterHealthCheck> logger)
    : IHealthCheck
{
    /// <summary>
    /// The name the check is registered under by default.
    /// </summary>
    public const string Name = "easyssf-transmitter";

    /// <inheritdoc/>
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!options.Value.Enabled)
        {
            return HealthCheckResult.Healthy("The SSF transmitter is disabled");
        }
        Dictionary<string, object> data = new(StringComparer.Ordinal) { ["issuer"] = options.Value.Issuer ?? "" };
        if (await outbox.FailureAsync(cancellationToken).ConfigureAwait(false) is not { } failure)
        {
            return new HealthCheckResult(HealthStatus.Healthy, "The outbox of the SSF transmitter can be read", null, data);
        }
        logger.LogWarning(failure, "The outbox of the SSF transmitter cannot be read");
        data["error"] = failure.GetType().Name;
        return new HealthCheckResult(context?.Registration.FailureStatus ?? HealthStatus.Unhealthy,
            "The outbox of the SSF transmitter cannot be read: nothing is queued or delivered", null, data);
    }
}

/// <summary>
/// Registers the health check of the transmitter.
/// </summary>
public static class SsfTransmitterHealthChecksBuilderExtensions
{
    /// <summary>
    /// Adds the <see cref="SsfTransmitterHealthCheck"/> under the name
    /// <see cref="SsfTransmitterHealthCheck.Name"/>. Needs <c>AddSsfTransmitter()</c>.
    /// </summary>
    /// <param name="builder">the health checks of the application</param>
    /// <param name="name">the name of the check, <see cref="SsfTransmitterHealthCheck.Name"/> if <see langword="null"/></param>
    /// <param name="failureStatus">the status reported when the outbox cannot be read, <see cref="HealthStatus.Unhealthy"/> if <see langword="null"/></param>
    /// <param name="tags">tags to filter the check by</param>
    public static IHealthChecksBuilder AddSsfTransmitter(this IHealthChecksBuilder builder, string? name = null, HealthStatus? failureStatus = null,
            IEnumerable<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddCheck<SsfTransmitterHealthCheck>(name ?? SsfTransmitterHealthCheck.Name, failureStatus, tags ?? []);
    }
}
