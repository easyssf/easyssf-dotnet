using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Data;
using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Data;

/// <summary>
/// <see cref="ISsfStreamStore"/> on a database: the streams of one transmitter in the table
/// <c>EASYSSF_STREAM</c> and their subjects in <c>EASYSSF_STREAM_SUBJECT</c>, so that a
/// transmitter survives a restart and several nodes share its streams. Several transmitters may
/// share the tables: every row has the issuer, and a stream identifier is unique for its issuer.
/// <para>
/// Everything that is looked up is looked up by a column ending in <c>_KEY</c>, the SHA-256 of what
/// it stands for, which compares the same under every collation. The request of a receiver is kept
/// as it was sent, with the <c>Authorization</c> header of a push: who can read the table can read
/// that secret.
/// </para>
/// </summary>
public sealed class DbSsfStreamStore : ISsfStreamStore
{
    private readonly ISsfDbOperations _db;

    private readonly string _issuer;

    private readonly string _issuerKey;

    private readonly string _tablePrefix;

    private SsfTransmitterDbStatements? _statements;

    /// <param name="db">runs the statements; one that is bound to a transaction of the application makes the store part of it</param>
    /// <param name="issuer">the issuer of the transmitter the streams are of</param>
    /// <param name="tablePrefix">the prefix of the table names</param>
    public DbSsfStreamStore(ISsfDbOperations db, string issuer, string tablePrefix = DbSsfTransmitterSchema.DefaultTablePrefix)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        _db = db;
        _issuer = issuer;
        _issuerKey = DbSsfKeys.OfText(issuer);
        // refused here if it is no part of a name
        _ = DbSsfTransmitterSchema.Table(tablePrefix, "STREAM");
        _tablePrefix = tablePrefix;
    }

    /// <param name="db">runs the statements; one that is bound to a transaction of the application makes the store part of it</param>
    /// <param name="issuer">the issuer of the transmitter the streams are of</param>
    /// <param name="statements">the SQL the store runs, in the place of the statements of the library for the database</param>
    public DbSsfStreamStore(ISsfDbOperations db, string issuer, SsfTransmitterDbStatements statements)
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
    public async ValueTask<SsfEventStream?> FindAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<SsfEventStream> found = await _db.QueryAsync(statements.StreamSelect, Read, [_issuerKey, streamId], cancellationToken)
            .ConfigureAwait(false);
        // compared here as well: a collation may take two identifiers for one
        return found.FirstOrDefault(stream => stream.StreamId == streamId);
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlyList<SsfEventStream>> ListAsync(string? receiver = null, CancellationToken cancellationToken = default)
    {
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return (receiver is null)
            ? await _db.QueryAsync(statements.StreamSelectAll, Read, [_issuerKey], cancellationToken).ConfigureAwait(false)
            : await _db.QueryAsync(statements.StreamSelectOfReceiver, Read, [_issuerKey, DbSsfKeys.OfText(receiver)], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask SaveAsync(SsfEventStream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        JsonObject configuration = new()
        {
            ["stream_id"] = stream.StreamId,
            ["iss"] = _issuer,
            ["delivery"] = stream.Delivery.WithoutAuthorizationHeader().ToJsonObject(),
            ["events_delivered"] = new JsonArray([.. stream.EventsDelivered.Select(eventType => (JsonNode)eventType)]),
        };
        string? attributes = (stream.ClientId is null) ? null : new JsonObject { ["client_id"] = stream.ClientId }.ToJsonString();
        object?[] values =
        [
            stream.Receiver, DbSsfKeys.OfText(stream.Receiver), stream.Status.Value(), SsfUnicode.Storable(stream.Reason), configuration.ToJsonString(),
            stream.Request.ToJsonObject().ToJsonString(), attributes, stream.CreatedAt.ToUnixTimeSeconds(), stream.UpdatedAt.ToUnixTimeSeconds(), stream.Generation,
        ];
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        object?[] updateArgs = [.. values, _issuerKey, stream.StreamId];
        if (await _db.UpdateAsync(statements.StreamUpdate, updateArgs, cancellationToken).ConfigureAwait(false) > 0)
        {
            return;
        }
        bool inserted;
        try
        {
            inserted = await _db.UpdateAsync(statements.StreamInsert,
                [.. values, _issuerKey, stream.StreamId, _issuer, stream.LastActivityAt.ToUnixTimeSeconds()], cancellationToken)
                .ConfigureAwait(false) > 0;
        }
        catch (SsfDbDuplicateKeyException)
        {
            inserted = false;
        }
        if (!inserted)
        {
            // another node stored it in between
            await _db.UpdateAsync(statements.StreamUpdate, updateArgs, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One value of the row and nothing else: <see cref="SaveAsync"/> of a stream that exists
    /// leaves it alone, so that a change of a stream and its receiver being seen at the same
    /// moment do not undo each other.
    /// </summary>
    public async ValueTask TouchAsync(string streamId, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        await _db.UpdateAsync(statements.StreamTouch, [at.ToUnixTimeSeconds(), _issuerKey, streamId], cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> DeleteAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return await _db.UpdateAsync(statements.StreamDelete, [_issuerKey, streamId], cancellationToken).ConfigureAwait(false) > 0;
    }

    private static SsfEventStream Read(DbDataReader reader)
    {
        JsonElement configuration = SsfJson.Parse(reader.GetString(4));
        JsonElement request = SsfJson.Parse(reader.GetString(5));
        string? clientId = reader.IsDBNull(6) ? null : SsfJson.Parse(reader.GetString(6)).StringMember("client_id");
        return new SsfEventStream(reader.GetString(0), reader.GetString(1), Request(request), configuration.StringArrayMember("events_delivered"),
            SsfStreamStates.From(reader.IsDBNull(2) ? null : reader.GetString(2)) ?? SsfStreamState.Enabled, reader.IsDBNull(3) ? null : reader.GetString(3),
            // a stream without a value is of the first generation
            reader.IsDBNull(9) ? 0 : reader.GetInt64(9),
            DateTimeOffset.FromUnixTimeSeconds(reader.IsDBNull(7) ? 0 : reader.GetInt64(7)),
            DateTimeOffset.FromUnixTimeSeconds(reader.IsDBNull(8) ? 0 : reader.GetInt64(8)), clientId)
        {
            // a stream without a value was not seen since it was created
            LastActivityAt = DateTimeOffset.FromUnixTimeSeconds(reader.IsDBNull(10) ? (reader.IsDBNull(7) ? 0 : reader.GetInt64(7)) : reader.GetInt64(10)),
        };
    }

    /// <summary>
    /// The request as it was stored, with what the specification does not define: what the store
    /// wrote itself is read back in full, where what a peer sent is read without it.
    /// </summary>
    private static SsfStreamRequest Request(JsonElement stored)
    {
        SsfStreamRequest request;
        try
        {
            request = SsfStreamRequest.Parse(stored);
        }
        catch (SsfStreamRequestException)
        {
            // what a release before this one took and this one refuses, a push endpoint with user
            // information for instance: read leniently, where such a member counts as not named,
            // so that one stream does not keep the store from reading the others
            request = SsfStreamRequest.From(stored);
        }
        if (request.Delivery is { } delivery && stored.Member("delivery") is { ValueKind: JsonValueKind.Object } storedDelivery)
        {
            foreach (JsonProperty member in storedDelivery.EnumerateObject())
            {
                if (member.Name is not ("method" or "endpoint_url" or "authorization_header"))
                {
                    delivery = delivery.WithProperty(member.Name, member.Value);
                }
            }
            request = SsfStreamRequest.CreateBuilder().Delivery(delivery).EventsRequested(request.EventsRequested).Description(request.Description).Build();
        }
        foreach (JsonProperty member in stored.EnumerateObject())
        {
            if (member.Name is not ("delivery" or "events_requested" or "description"))
            {
                request = request.WithProperty(member.Name, member.Value);
            }
        }
        return request;
    }
}
