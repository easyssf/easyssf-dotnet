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
    private const string Added = "ADDED";

    private const string Removed = "REMOVED";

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
            inserted = await _db.UpdateAsync(statements.StreamInsert, [.. values, _issuerKey, stream.StreamId, _issuer], cancellationToken)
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

    /// <inheritdoc/>
    public async ValueTask<bool> DeleteAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        await _db.UpdateAsync(statements.SubjectDeleteOfStream, [_issuerKey, streamId], cancellationToken).ConfigureAwait(false);
        return await _db.UpdateAsync(statements.StreamDelete, [_issuerKey, streamId], cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc/>
    public ValueTask AddSubjectAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default)
    {
        return PutSubjectAsync(streamId, subject, Added, cancellationToken);
    }

    /// <inheritdoc/>
    public ValueTask RemoveSubjectAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default)
    {
        return PutSubjectAsync(streamId, subject, Removed, cancellationToken);
    }

    private async ValueTask PutSubjectAsync(string streamId, SsfSubject subject, string kind, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentNullException.ThrowIfNull(subject);
        string json = Canonical(subject.Raw);
        string key = DbSsfKeys.OfText(json);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        // a subject is followed or left out, the last that was said
        object?[] update = [kind, _issuerKey, key, streamId];
        if (await _db.UpdateAsync(statements.SubjectUpdate, update, cancellationToken).ConfigureAwait(false) > 0)
        {
            return;
        }
        bool inserted;
        try
        {
            inserted = await _db.UpdateAsync(statements.SubjectInsert, [_issuerKey, key, streamId, kind, json], cancellationToken).ConfigureAwait(false) > 0;
        }
        catch (SsfDbDuplicateKeyException)
        {
            inserted = false;
        }
        if (!inserted)
        {
            // another node stored it in between, perhaps as the other kind
            await _db.UpdateAsync(statements.SubjectUpdate, update, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a stream is told of events about a subject. The subjects of the stream are read and
    /// held against the subject of the event as <see cref="SsfSubjectMatching.StandsFor"/> says:
    /// one read for a stream and an event, where the Java library asks from the subject.
    /// </summary>
    public async ValueTask<bool> HasSubjectAsync(string streamId, SsfSubject subject, bool allByDefault, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentNullException.ThrowIfNull(subject);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<(string Kind, SsfSubject Subject)> registered = await _db.QueryAsync(statements.SubjectSelectOfStream,
            reader => (reader.GetString(0), SsfSubject.From(SsfJson.Parse(reader.GetString(1)))), [_issuerKey, streamId], cancellationToken).ConfigureAwait(false);
        if (registered.Any(one => one.Kind == Removed && SsfSubjectMatching.StandsFor(one.Subject, subject)))
        {
            return false;
        }
        return allByDefault || registered.Any(one => one.Kind == Added && SsfSubjectMatching.StandsFor(one.Subject, subject));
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
            DateTimeOffset.FromUnixTimeSeconds(reader.IsDBNull(8) ? 0 : reader.GetInt64(8)), clientId);
    }

    /// <summary>
    /// The request as it was stored, with what the specification does not define: what the store
    /// wrote itself is read back in full, where what a peer sent is read without it.
    /// </summary>
    private static SsfStreamRequest Request(JsonElement stored)
    {
        SsfStreamRequest request = SsfStreamRequest.Parse(stored);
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

    /// <summary>
    /// A subject as text that is the same however its members were ordered when it was sent.
    /// </summary>
    internal static string Canonical(JsonElement value)
    {
        return Sorted(value)?.ToJsonString() ?? "null";
    }

    private static JsonNode? Sorted(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                JsonObject sorted = [];
                foreach (JsonProperty member in value.EnumerateObject().OrderBy(member => member.Name, StringComparer.Ordinal))
                {
                    sorted[member.Name] = Sorted(member.Value);
                }
                return sorted;
            case JsonValueKind.Array:
                return new JsonArray([.. value.EnumerateArray().Select(Sorted)]);
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return null;
            default:
                return JsonValue.Create(value);
        }
    }
}
