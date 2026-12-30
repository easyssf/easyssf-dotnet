using EasySsf.Core.Support;
using EasySsf.Receiver.Poll;
using EasySsf.Receiver.Set;
using EasySsf.Receiver.Transmitter;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EasySsf.Receiver.Hosting;

/// <summary>
/// Starts the background work of the receiver with the host and stops it when the host shuts
/// down: looking up or registering the streams and polling the transmitters.
/// </summary>
public sealed class SsfReceiverHostedService(IServiceProvider services, IOptions<SsfReceiverOptions> options,
        ILogger<SsfReceiverHostedService> logger) : IHostedService
{
    private SsfTransmitters? _transmitters;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("The SSF receiver is disabled ({Section}:Enabled=false)", SsfReceiverDefaults.ConfigurationSection);
            return;
        }
        SsfTransmitters transmitters = services.GetService(typeof(SsfTransmitters)) as SsfTransmitters
            ?? throw new InvalidOperationException("SsfTransmitters is not registered, call AddSsfReceiver()");
        await RequireStorableIssuersAsync(transmitters, cancellationToken).ConfigureAwait(false);
        _transmitters = transmitters;
        _transmitters.Start();
        logger.LogInformation("SSF receiver started with {Count} transmitter(s): {Transmitters}", _transmitters.All.Count,
            string.Join(", ", _transmitters.All));
    }

    /// <summary>
    /// Said now and not with the first SET or poll: a store in a database keeps an issuer of 255
    /// characters, and a poller is known by the issuer of its transmitter. Only a store that is
    /// used is asked: one for acknowledgements is there without a poller as well, and one for
    /// processed SETs with de-duplication switched off.
    /// </summary>
    /// <exception cref="SsfReceiverConfigurationException">names the setting of the issuer a store cannot keep</exception>
    private async Task RequireStorableIssuersAsync(SsfTransmitters transmitters, CancellationToken cancellationToken)
    {
        SsfReceiverOptions receiver = options.Value;
        ISsfJtiDedupStore? dedupStore = receiver.Dedup.Enabled ? services.GetService(typeof(ISsfJtiDedupStore)) as ISsfJtiDedupStore : null;
        ISsfPollAckStore? ackStore = services.GetService(typeof(ISsfPollAckStore)) as ISsfPollAckStore;
        foreach (SsfTransmitter transmitter in transmitters.All)
        {
            try
            {
                if (dedupStore is not null)
                {
                    await dedupStore.RequireStorableIssuerAsync(transmitter.Issuer, cancellationToken).ConfigureAwait(false);
                }
                if (ackStore is not null && transmitter.Poller is not null)
                {
                    await ackStore.RequireStorableIssuerAsync(transmitter.Issuer, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (ArgumentException ex)
            {
                // the default transmitter may be configured under Transmitters:default
                string prefix = (transmitter.Name == SsfTransmitter.DefaultName && !receiver.HasDefaultTransmitter)
                    ? SsfReceiverDefaults.ConfigurationSection + ":Transmitters:" + transmitter.Name + ":" : SsfTransmitterFactory.Prefix(transmitter.Name);
                throw new SsfReceiverConfigurationException(prefix + "TransmitterIssuer", SsfUris.ForMessage(transmitter.Issuer), ex.Message);
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_transmitters is not null)
        {
            await _transmitters.StopAsync(cancellationToken).ConfigureAwait(false);
            _transmitters = null;
        }
    }
}
