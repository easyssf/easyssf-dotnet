using System.Security.Cryptography;

using EasySsf.Core.Data;
using EasySsf.Transmitter;
using EasySsf.Transmitter.AspNetCore;
using EasySsf.Transmitter.Data;
using EasySsf.Transmitter.Hosting;
using EasySsf.Transmitter.Outbox;
using EasySsf.Transmitter.Registration;
using EasySsf.Transmitter.Stream;

using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace EasySsf.Examples.Transmitter;

/// <summary>
/// An application that is an SSF transmitter and nothing else: the issuer, the events and the
/// receivers come from <c>EasySsf:Transmitter</c> in <c>appsettings.json</c>, and
/// <see cref="UserEndpoints"/> stands for whatever in an application knows that something
/// happened to a user. What has to survive a restart is kept under <c>Example:DataDirectory</c>:
/// the streams and the SETs that were not delivered in a SQLite file, the key the SETs are signed
/// with, and the key ring the headers of pushes are encrypted with.
/// </summary>
public static class TransmitterApplication
{
    public static async Task<WebApplication> BuildAsync(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);
        string data = Path.GetFullPath(builder.Configuration["Example:DataDirectory"] ?? "data", builder.Environment.ContentRootPath);
        Directory.CreateDirectory(data);

        // the streams, their subjects and the outbox in a database, changed by one node at a time
        string connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "transmitter.db") }.ToString();
        DataSourceSsfDbOperations db = new(() => new SqliteConnection(connectionString));
        builder.Services.AddSingleton<ISsfStreamStore>(provider => new DbSsfStreamStore(db, Issuer(provider)));
        builder.Services.AddSingleton<ISsfStreamSubjectStore>(provider => new DbSsfStreamSubjectStore(db, Issuer(provider)));
        builder.Services.AddSingleton<ISsfReceiverRegistrationStore>(provider => new DbSsfReceiverRegistrationStore(db, Issuer(provider)));
        builder.Services.AddSingleton<ISsfOutboxStore>(provider => new DbSsfOutboxStore(db, Issuer(provider)));
        builder.Services.AddSingleton<ISsfTransmitterLock>(new DbSsfTransmitterLock(db));

        // the Authorization header a receiver wants on its pushes is a secret: encrypted in the
        // database, with a key ring that is kept, or a restart would lose the headers
        builder.Services.AddSsfTransmitterSecretProtection()
            .SetApplicationName("easyssf-example-transmitter")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(data, "keys")));

        // a SET that waits for its receiver was signed before the restart: the key is kept as well
        if (string.IsNullOrWhiteSpace(builder.Configuration["EasySsf:Transmitter:Signing:Key"]))
        {
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EasySsf:Transmitter:Signing:Key"] = SigningKeyFile(data),
            });
        }

        builder.Services.AddSsfTransmitter(builder.Configuration.GetSection(SsfTransmitterOptions.ConfigurationSection));
        // whether the outbox can be read, at /health
        builder.Services.AddHealthChecks().AddSsfTransmitter();
        WebApplication app = builder.Build();
        // before the application starts: the transmitter looks at its outbox as soon as it does
        await DbSsfTransmitterSchema.MigrateAsync(db);
        app.MapSsfTransmitter();
        app.MapHealthChecks("/health");
        app.MapUsers();
        return app;
    }

    private static string Issuer(IServiceProvider provider)
    {
        return provider.GetRequiredService<IOptions<SsfTransmitterOptions>>().Value.ToSettings().Issuer;
    }

    /// <summary>
    /// The file of the signing key, made on the first start. A real application is given its key,
    /// from a secret of its platform or a key vault.
    /// </summary>
    private static string SigningKeyFile(string directory)
    {
        string file = Path.Combine(directory, "signing-key.pem");
        if (!File.Exists(file))
        {
            // ES384: a receiver does not take ES256 unless it is told to
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP384);
            File.WriteAllText(file, key.ExportPkcs8PrivateKeyPem());
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        return file;
    }
}
