using EasySsf.Core.Data;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Registration;

namespace EasySsf.Transmitter.Data;

/// <summary>
/// <see cref="ISsfReceiverRegistrationStore"/> on a database: what a transmitter knows of its
/// receivers in the table <c>EASYSSF_RECEIVER</c>, so that receivers that are registered while the
/// application runs are known to all its nodes and after a restart. A registration is kept as
/// JSON and found by the name of the receiver or by its client.
/// </summary>
public sealed class DbSsfReceiverRegistrationStore : ISsfReceiverRegistrationStore
{
    private readonly ISsfDbOperations _db;

    private readonly string _issuer;

    private readonly string _issuerKey;

    private readonly string _tablePrefix;

    private SsfTransmitterDbStatements? _statements;

    /// <param name="db">runs the statements</param>
    /// <param name="issuer">the issuer of the transmitter the receivers are of</param>
    /// <param name="tablePrefix">the prefix of the table names</param>
    public DbSsfReceiverRegistrationStore(ISsfDbOperations db, string issuer, string tablePrefix = DbSsfTransmitterSchema.DefaultTablePrefix)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        _db = db;
        _issuer = issuer;
        _issuerKey = DbSsfKeys.OfText(issuer);
        // refused here if it is no part of a name
        _ = DbSsfTransmitterSchema.Table(tablePrefix, "RECEIVER");
        _tablePrefix = tablePrefix;
    }

    /// <param name="db">runs the statements</param>
    /// <param name="issuer">the issuer of the transmitter the receivers are of</param>
    /// <param name="statements">the SQL the store runs, in the place of the statements of the library for the database</param>
    public DbSsfReceiverRegistrationStore(ISsfDbOperations db, string issuer, SsfTransmitterDbStatements statements)
        : this(db, issuer, (statements ?? throw new ArgumentNullException(nameof(statements))).TablePrefix)
    {
        _statements = statements;
    }

    private async ValueTask<SsfTransmitterDbStatements> StatementsAsync(CancellationToken cancellationToken)
    {
        // those of the database the store is on, asked once
        return _statements ??= await SsfTransmitterDbStatements.OfAsync(_db, _tablePrefix, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<SsfReceiverRegistration?> FindByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        // compared here as well: the key is of the name, and a registration says its name itself
        return (await _db.QueryAsync(statements.ReceiverSelectByName, Read, [_issuerKey, DbSsfKeys.OfText(name)], cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(registration => registration.Name == name);
    }

    /// <inheritdoc/>
    public async ValueTask<SsfReceiverRegistration?> FindByClientIdAsync(string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clientId);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return (await _db.QueryAsync(statements.ReceiverSelectByClient, Read, [_issuerKey, DbSsfKeys.OfText(clientId)], cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(registration => registration.ClientId == clientId);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SsfReceiverRegistration>> ListAsync(CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return await _db.QueryAsync(statements.ReceiverSelectAll, Read, [_issuerKey], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask SaveAsync(SsfReceiverRegistration registration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (registration.ClientId is { } clientId
                && await FindByClientIdAsync(clientId, cancellationToken).ConfigureAwait(false) is { } other && other.Name != registration.Name)
        {
            throw TakenClient(clientId);
        }
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        string nameKey = DbSsfKeys.OfText(registration.Name);
        string? clientKey = (registration.ClientId is null) ? null : DbSsfKeys.OfText(registration.ClientId);
        string json = registration.ToJsonObject().ToJsonString();
        try
        {
            if (await _db.UpdateAsync(statements.ReceiverUpdate, [clientKey, json, _issuerKey, nameKey], cancellationToken).ConfigureAwait(false) > 0)
            {
                return;
            }
        }
        catch (SsfDbDuplicateKeyException) when (registration.ClientId is not null)
        {
            // another node gave the client to another receiver in between
            throw TakenClient(registration.ClientId);
        }
        bool inserted;
        try
        {
            inserted = await _db.UpdateAsync(statements.ReceiverInsert, [_issuerKey, nameKey, _issuer, registration.Name, clientKey, json], cancellationToken)
                .ConfigureAwait(false) > 0;
        }
        catch (SsfDbDuplicateKeyException)
        {
            inserted = false;
        }
        if (!inserted)
        {
            // another node registered the receiver in between, or the client is another receiver's
            try
            {
                if (await _db.UpdateAsync(statements.ReceiverUpdate, [clientKey, json, _issuerKey, nameKey], cancellationToken).ConfigureAwait(false) > 0)
                {
                    return;
                }
            }
            catch (SsfDbDuplicateKeyException) when (registration.ClientId is not null)
            {
                throw TakenClient(registration.ClientId);
            }
            if (registration.ClientId is not null)
            {
                throw TakenClient(registration.ClientId);
            }
        }
    }

    /// <inheritdoc/>
    public async ValueTask<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return await _db.UpdateAsync(statements.ReceiverDelete, [_issuerKey, DbSsfKeys.OfText(name)], cancellationToken).ConfigureAwait(false) > 0;
    }

    private static SsfReceiverRegistration Read(System.Data.Common.DbDataReader reader)
    {
        return SsfReceiverRegistration.Parse(SsfJson.Parse(reader.GetString(0)));
    }

    private static ArgumentException TakenClient(string clientId)
    {
        return new ArgumentException("The client " + clientId + " is another receiver of the transmitter already", "registration");
    }
}
