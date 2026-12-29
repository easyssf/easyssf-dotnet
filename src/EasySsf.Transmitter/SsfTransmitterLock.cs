using System.Collections.Concurrent;

namespace EasySsf.Transmitter;

/// <summary>
/// A lock that the instances of an application share, for what only one of them may do at a
/// time: changing the streams of a transmitter, so that the rules that hold across the streams of
/// a receiver, how many it has, are checked against streams nobody else is changing, and a change
/// of a stream and of what waits for it in the outbox is one step for every node.
/// <para>
/// Where several nodes work on one database the lock has to be the database's or the cluster's: a
/// row with a lease, an advisory lock, or the scheduler lock an application has already.
/// <see cref="SsfTransmitterLocks.Local"/> is for one process.
/// </para>
/// </summary>
public interface ISsfTransmitterLock
{
    /// <summary>
    /// Takes the lock if nobody has it.
    /// </summary>
    /// <param name="name">what is locked</param>
    /// <param name="holder">who asks; the same holder may take a lock again that it has</param>
    /// <param name="lease">after how long the lock is free again whatever became of its holder</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <returns>whether the caller has the lock now</returns>
    ValueTask<bool> TryAcquireAsync(string name, string holder, TimeSpan lease, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the lock back, if the holder still has it.
    /// </summary>
    ValueTask ReleaseAsync(string name, string holder, CancellationToken cancellationToken = default);
}

/// <summary>
/// The names of the locks of a transmitter, and the lock of one process.
/// </summary>
public static class SsfTransmitterLocks
{
    /// <summary>
    /// A lock within one process, which is all a transmitter that keeps its state in memory needs:
    /// one for all that ask, as they may share a store.
    /// </summary>
    public static ISsfTransmitterLock Local { get; } = new LocalLock();

    /// <summary>
    /// The name of the lock the streams of a transmitter are changed under.
    /// </summary>
    /// <param name="issuer">the issuer of the transmitter</param>
    public static string StreamsOf(string issuer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        return "easyssf-streams:" + issuer;
    }

    private sealed class LocalLock : ISsfTransmitterLock
    {
        private readonly ConcurrentDictionary<string, string> _holders = new(StringComparer.Ordinal);

        public ValueTask<bool> TryAcquireAsync(string name, string holder, TimeSpan lease, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(_holders.GetOrAdd(name, holder) == holder);
        }

        public ValueTask ReleaseAsync(string name, string holder, CancellationToken cancellationToken = default)
        {
            // the entry of this holder, not whatever is there by then
            _holders.TryRemove(KeyValuePair.Create(name, holder));
            return ValueTask.CompletedTask;
        }
    }
}
