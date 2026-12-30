using EasySsf.Core.Data;

namespace EasySsf.Receiver.Data;

/// <summary>
/// How the stores write the identifiers they keep (issuer, <c>jti</c>, the id of a session or a
/// subject) into a column: as they are, on every database but Microsoft SQL Server.
/// <para>
/// SQL Server compares text without its trailing spaces in every collation, a binary one as well,
/// so <c>"a"</c> and <c>"a "</c> would be one key: the second of two SETs whose <c>jti</c> differ
/// in that way would be taken for the first. There an identifier is written with <see cref="End"/>
/// behind it. Two identifiers that differ in trailing spaces then differ in front of the last
/// character, which is compared. What is read back has it taken off again. Together with the
/// binary collation of the columns, see <see cref="DbSsfSchema"/>, identifiers are compared
/// exactly there too.
/// </para>
/// </summary>
internal sealed class DbSsfIdentifiers
{
    /// <summary>
    /// What ends an identifier in a column of Microsoft SQL Server.
    /// </summary>
    internal const string End = "|";

    private static readonly DbSsfIdentifiers AsTheyAre = new(false);

    private static readonly DbSsfIdentifiers Ended = new(true);

    private readonly bool _ended;

    private DbSsfIdentifiers(bool ended)
    {
        _ended = ended;
    }

    /// <param name="databaseProductName">the name of the database, see <see cref="ISsfDbOperations.DatabaseProductNameAsync"/>; may be <see langword="null"/></param>
    internal static DbSsfIdentifiers Of(string? databaseProductName)
    {
        return (SsfDbDatabases.Of(databaseProductName) == SsfDbDatabase.SqlServer) ? Ended : AsTheyAre;
    }

    /// <summary>
    /// Those of the database the operations are of.
    /// </summary>
    internal static async ValueTask<DbSsfIdentifiers> OfAsync(ISsfDbOperations db, CancellationToken cancellationToken)
    {
        return Of(await db.DatabaseProductNameAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <param name="identifier">an identifier as the receiver has it</param>
    /// <returns>what a column keeps for it and what it is looked up by</returns>
    internal string Stored(string identifier)
    {
        return _ended ? identifier + End : identifier;
    }

    /// <param name="stored">what a column keeps</param>
    /// <returns>the identifier it is kept for</returns>
    internal string Read(string stored)
    {
        return (_ended && stored.EndsWith(End, StringComparison.Ordinal)) ? stored[..^End.Length] : stored;
    }
}
