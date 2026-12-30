using EasySsf.Core.Data;
using EasySsf.Core.Event;
using EasySsf.Transmitter.Stream;

namespace EasySsf.Transmitter.Data;

/// <summary>
/// <see cref="ISsfStreamSubjectStore"/> on a database: which stream follows or leaves out which
/// subject, a row for each in <c>EASYSSF_STREAM_SUBJECT</c>. A subject is found by the hash of its
/// JSON with the members in order, so that an event costs one query however many streams and
/// registrations there are, and a subject is the same in whatever order its members come.
/// </summary>
public sealed class DbSsfStreamSubjectStore : ISsfStreamSubjectStore
{
    /// <summary>how many subjects one query asks for; an event asks with 128 and what a matcher names</summary>
    private const int Chunk = 100;

    private readonly ISsfDbOperations _db;

    private readonly string _issuerKey;

    private readonly string _tablePrefix;

    private SsfTransmitterDbStatements? _statements;

    /// <param name="db">runs the statements</param>
    /// <param name="issuer">the issuer of the transmitter the streams are of</param>
    /// <param name="tablePrefix">the prefix of the table names</param>
    public DbSsfStreamSubjectStore(ISsfDbOperations db, string issuer, string tablePrefix = DbSsfTransmitterSchema.DefaultTablePrefix)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        _db = db;
        _issuerKey = DbSsfKeys.OfText(issuer);
        // refused here if it is no part of a name
        _ = DbSsfTransmitterSchema.Table(tablePrefix, "STREAM_SUBJECT");
        _tablePrefix = tablePrefix;
    }

    /// <param name="db">runs the statements</param>
    /// <param name="issuer">the issuer of the transmitter the streams are of</param>
    /// <param name="statements">the SQL the store runs, in the place of the statements of the library for the database</param>
    public DbSsfStreamSubjectStore(ISsfDbOperations db, string issuer, SsfTransmitterDbStatements statements)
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
    public async ValueTask RegisterAsync(string streamId, SsfSubject subject, SsfSubjectRegistration kind, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamId);
        ArgumentNullException.ThrowIfNull(subject);
        string json = SsfSubjects.Canonical(subject.Raw);
        string key = DbSsfKeys.OfText(json);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        // a subject is followed or left out, the last that was said
        object?[] update = [Kind(kind), _issuerKey, key, streamId];
        if (await _db.UpdateAsync(statements.SubjectUpdate, update, cancellationToken).ConfigureAwait(false) > 0)
        {
            return;
        }
        bool inserted;
        try
        {
            inserted = await _db.UpdateAsync(statements.SubjectInsert, [_issuerKey, key, streamId, Kind(kind), json], cancellationToken).ConfigureAwait(false) > 0;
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

    /// <inheritdoc/>
    public async ValueTask<bool> UnregisterAsync(string streamId, SsfSubject subject, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        ArgumentNullException.ThrowIfNull(subject);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        return await _db.UpdateAsync(statements.SubjectDelete, [_issuerKey, DbSsfKeys.OfText(SsfSubjects.Canonical(subject.Raw)), streamId], cancellationToken)
            .ConfigureAwait(false) > 0;
    }

    /// <inheritdoc/>
    public async ValueTask<IReadOnlySet<string>> FindStreamsAsync(IReadOnlyCollection<SsfSubject> subjects, SsfSubjectRegistration kind,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subjects);
        HashSet<string> streams = new(StringComparer.Ordinal);
        string[] keys = [.. subjects.Select(subject => DbSsfKeys.OfText(SsfSubjects.Canonical(subject.Raw))).Distinct(StringComparer.Ordinal)];
        if (keys.Length == 0)
        {
            return streams;
        }
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        foreach (string[] chunk in keys.Chunk(Chunk))
        {
            streams.UnionWith(await _db.QueryAsync(statements.SubjectSelectStreams(chunk.Length), reader => reader.GetString(0),
                [_issuerKey, Kind(kind), .. chunk], cancellationToken).ConfigureAwait(false));
        }
        return streams;
    }

    /// <inheritdoc/>
    public async ValueTask ClearAsync(string streamId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(streamId);
        SsfTransmitterDbStatements statements = await StatementsAsync(cancellationToken).ConfigureAwait(false);
        await _db.UpdateAsync(statements.SubjectDeleteOfStream, [_issuerKey, streamId], cancellationToken).ConfigureAwait(false);
    }

    // the names of the Java library
    private static string Kind(SsfSubjectRegistration kind)
    {
        return (kind == SsfSubjectRegistration.Followed) ? "FOLLOWED" : "EXCLUDED";
    }
}
