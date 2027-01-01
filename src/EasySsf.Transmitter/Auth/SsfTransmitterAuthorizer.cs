namespace EasySsf.Transmitter.Auth;

/// <summary>
/// What whoever operates a transmitter does with it, as opposed to what a receiver does with its
/// own stream: an operation is an action on a kind of thing, and is asked of an
/// <see cref="ISsfTransmitterAuthorizer"/> before it is done.
/// </summary>
public enum SsfTransmitterOperation
{
    /// <summary>
    /// Looking at streams: all of a transmitter, or one.
    /// </summary>
    StreamRead,

    /// <summary>
    /// Pausing, disabling or enabling a stream (SSF 1.0, section 8.1.2).
    /// </summary>
    StreamStatus,

    /// <summary>
    /// Deleting a stream.
    /// </summary>
    StreamDelete,

    /// <summary>
    /// Sending a verification event its receiver did not ask for (SSF 1.0, section 8.1.4.1).
    /// </summary>
    StreamVerify,

    /// <summary>
    /// Pausing, disabling or deleting the streams whose receiver was not seen for the inactivity
    /// timeout, ahead of the transmitter doing so by itself.
    /// </summary>
    StreamExpire,

    /// <summary>
    /// Looking at the outbox: counts, and entries without their SETs.
    /// </summary>
    OutboxRead,

    /// <summary>
    /// Queueing entries anew that were given up or delivered.
    /// </summary>
    OutboxRetry,

    /// <summary>
    /// Removing entries of the outbox for good.
    /// </summary>
    OutboxDelete,
}

/// <summary>
/// The names of the operations.
/// </summary>
public static class SsfTransmitterOperations
{
    /// <summary>
    /// The kind of thing the operation is about: <c>stream</c> or <c>outbox</c>.
    /// </summary>
    public static string Resource(this SsfTransmitterOperation operation)
    {
        return operation is SsfTransmitterOperation.OutboxRead or SsfTransmitterOperation.OutboxRetry or SsfTransmitterOperation.OutboxDelete ? "outbox" : "stream";
    }

    /// <summary>
    /// What is done with it: <c>read</c>, <c>delete</c>, ...
    /// </summary>
    public static string Action(this SsfTransmitterOperation operation)
    {
        return operation switch
        {
            SsfTransmitterOperation.StreamRead or SsfTransmitterOperation.OutboxRead => "read",
            SsfTransmitterOperation.StreamStatus => "status",
            SsfTransmitterOperation.StreamDelete or SsfTransmitterOperation.OutboxDelete => "delete",
            SsfTransmitterOperation.StreamVerify => "verify",
            SsfTransmitterOperation.StreamExpire => "expire",
            SsfTransmitterOperation.OutboxRetry => "retry",
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
    }

    /// <summary>
    /// The two as one name, <c>stream:delete</c>: what a policy or a permission of a framework is
    /// made of.
    /// </summary>
    public static string Value(this SsfTransmitterOperation operation)
    {
        return operation.Resource() + ":" + operation.Action();
    }

    /// <summary>
    /// Whether the operation changes nothing.
    /// </summary>
    public static bool IsRead(this SsfTransmitterOperation operation)
    {
        return operation is SsfTransmitterOperation.StreamRead or SsfTransmitterOperation.OutboxRead;
    }
}

/// <summary>
/// What an operation is done to. A member is <see langword="null"/> where the operation is about
/// more than one of its kind: looking at all streams of a transmitter names no receiver and no
/// stream.
/// </summary>
/// <param name="Issuer">the issuer of the transmitter, which is the tenant where an application has several</param>
/// <param name="Receiver">the name of the receiver the stream belongs to, if the stream is known</param>
/// <param name="StreamId">the identifier of the stream, or the owner of an entry of the outbox</param>
public sealed record SsfAuthorizationContext(string Issuer, string? Receiver = null, string? StreamId = null);

/// <summary>
/// Says whether whoever calls may do an operation on a transmitter: asked by what the application
/// operates a transmitter with, <c>SsfStreamAdministration</c> and <c>SsfOutboxAdministration</c>,
/// before anything is done or returned. Not asked for what a receiver does with its own stream,
/// which its <see cref="ISsfReceiverAuthenticator"/> decides, nor for what a transmitter does by
/// itself.
/// <para>
/// The caller is not handed over, as a framework knows who calls: an implementation reads it
/// from where its framework keeps it, the <c>HttpContext</c> of ASP.NET Core for instance, and
/// maps the operation to what the framework checks, a policy or a permission
/// (<see cref="SsfTransmitterOperations.Value"/>, <c>stream:delete</c>).
/// </para>
/// <para>
/// By default everything is allowed: an application that calls the administration from its own
/// code only needs no check.
/// </para>
/// </summary>
public interface ISsfTransmitterAuthorizer
{
    /// <summary>
    /// Returns if the caller may do the operation.
    /// </summary>
    /// <param name="operation">what is to be done</param>
    /// <param name="context">what it is done to</param>
    /// <param name="cancellationToken">cancels the call</param>
    /// <exception cref="SsfAccessDeniedException">
    /// if the caller may not. An implementation for a framework may throw what its framework
    /// throws instead
    /// </exception>
    ValueTask AuthorizeAsync(SsfTransmitterOperation operation, SsfAuthorizationContext context, CancellationToken cancellationToken = default);
}

/// <summary>
/// Authorizers, and running as the application itself.
/// </summary>
public static class SsfTransmitterAuthorizers
{
    private static readonly AsyncLocal<int> System = new();

    /// <summary>
    /// Allows everything.
    /// </summary>
    public static ISsfTransmitterAuthorizer AllowAll { get; } = new Everything();

    /// <summary>
    /// What the library calls: <see cref="ISsfTransmitterAuthorizer.AuthorizeAsync"/> unless the
    /// caller runs as the application itself (<see cref="AsSystemAsync{T}"/>).
    /// </summary>
    public static ValueTask CheckAsync(this ISsfTransmitterAuthorizer authorizer, SsfTransmitterOperation operation, SsfAuthorizationContext context,
            CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(authorizer);
        ArgumentNullException.ThrowIfNull(context);
        return (System.Value > 0) ? ValueTask.CompletedTask : authorizer.AuthorizeAsync(operation, context, cancellationToken);
    }

    /// <summary>
    /// Runs something as the application itself and not for a caller: a job that tidies up, a
    /// listener of the application. No authorizer is asked for what the action does, and for
    /// what it awaits or starts: that it runs as the application flows with the call as an
    /// <see cref="AsyncLocal{T}"/> does, and ends when the action has returned.
    /// </summary>
    /// <param name="action">what to run</param>
    /// <returns>what the action returned</returns>
    public static async Task<T> AsSystemAsync<T>(Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        System.Value++;
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            System.Value--;
        }
    }

    /// <summary>
    /// Runs something as the application itself, see <see cref="AsSystemAsync{T}"/>.
    /// </summary>
    public static async Task AsSystemAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        await AsSystemAsync(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    private sealed class Everything : ISsfTransmitterAuthorizer
    {
        public ValueTask AuthorizeAsync(SsfTransmitterOperation operation, SsfAuthorizationContext context, CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }
    }
}
