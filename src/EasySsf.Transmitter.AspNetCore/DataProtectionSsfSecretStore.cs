using EasySsf.Transmitter.Stream;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace EasySsf.Transmitter.AspNetCore;

/// <summary>
/// <see cref="ISsfSecretStore"/> on ASP.NET Core Data Protection: the <c>Authorization</c> header a
/// receiver wants on its pushes is kept with its stream encrypted, and decrypted right before a
/// push. What is kept can only be read with the key ring of the application, and only for the
/// stream it was written for: the issuer, the receiver and the stream are the purpose of the
/// protector, so a value that is copied to another stream is not that stream's header.
/// <para>
/// The key ring has to outlive the streams. With streams in a database, persist it and share it
/// among the nodes (<c>PersistKeysTo...</c>, <c>ProtectKeysWith...</c>): a header that was
/// encrypted with a key that is gone cannot be had again, its pushes fail until the receiver
/// names the header anew.
/// </para>
/// </summary>
public sealed class DataProtectionSsfSecretStore : ISsfSecretStore
{
    private const string Purpose = "EasySsf.Transmitter.PushAuthorizationHeader.v1";

    private readonly IDataProtectionProvider _provider;

    /// <param name="provider">the data protection of the application</param>
    public DataProtectionSsfSecretStore(IDataProtectionProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
    }

    /// <inheritdoc/>
    public ValueTask<string> StoreAsync(SsfSecretContext context, string secret, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(secret);
        return ValueTask.FromResult(Protector(context).Protect(secret));
    }

    /// <inheritdoc/>
    public ValueTask<string> ResolveAsync(SsfSecretContext context, string reference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reference);
        return ValueTask.FromResult(Protector(context).Unprotect(reference));
    }

    /// <inheritdoc/>
    public ValueTask DeleteAsync(SsfSecretContext context, string reference, CancellationToken cancellationToken = default)
    {
        // nothing is kept anywhere else
        return ValueTask.CompletedTask;
    }

    private IDataProtector Protector(SsfSecretContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return _provider.CreateProtector(Purpose, context.Issuer, context.Receiver, context.StreamId);
    }
}

/// <summary>
/// Keeps the headers of pushes encrypted.
/// </summary>
public static class SsfTransmitterDataProtectionExtensions
{
    /// <summary>
    /// Keeps the <c>Authorization</c> header a receiver wants on its pushes encrypted with the
    /// Data Protection of the application, see <see cref="DataProtectionSsfSecretStore"/>. Call it
    /// before <c>AddSsfTransmitter()</c>.
    /// </summary>
    /// <returns>the data protection builder, to say where the keys are kept</returns>
    public static IDataProtectionBuilder AddSsfTransmitterSecretProtection(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        IDataProtectionBuilder builder = services.AddDataProtection();
        services.AddSingleton<ISsfSecretStore>(provider => new DataProtectionSsfSecretStore(provider.GetRequiredService<IDataProtectionProvider>()));
        return builder;
    }
}
