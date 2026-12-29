namespace EasySsf.Core.Event;

/// <summary>
/// Who invoked an event, the <c>initiating_entity</c> of CAEP 1.0, section 2.
/// </summary>
public enum SsfInitiatingEntity
{
    /// <summary>
    /// An administrative action, <c>admin</c>.
    /// </summary>
    Admin,

    /// <summary>
    /// An action of the end user, <c>user</c>.
    /// </summary>
    User,

    /// <summary>
    /// A policy evaluation, <c>policy</c>.
    /// </summary>
    Policy,

    /// <summary>
    /// A system or platform assertion, <c>system</c>.
    /// </summary>
    System,
}

/// <summary>
/// The values of <see cref="SsfInitiatingEntity"/> as an event carries them.
/// </summary>
public static class SsfInitiatingEntities
{
    /// <summary>
    /// The member of an event that says who invoked it.
    /// </summary>
    public const string Claim = "initiating_entity";

    /// <summary>
    /// The value of the <c>initiating_entity</c> member.
    /// </summary>
    public static string Value(this SsfInitiatingEntity entity)
    {
        return entity switch
        {
            SsfInitiatingEntity.Admin => "admin",
            SsfInitiatingEntity.User => "user",
            SsfInitiatingEntity.Policy => "policy",
            SsfInitiatingEntity.System => "system",
            _ => throw new ArgumentOutOfRangeException(nameof(entity), entity, "Unknown initiating entity"),
        };
    }

    /// <summary>
    /// The entity of a value of the <c>initiating_entity</c> member.
    /// </summary>
    /// <returns>
    /// the entity, <see langword="null"/> if the value is none of them: a transmitter may send
    /// what CAEP does not define
    /// </returns>
    public static SsfInitiatingEntity? From(string? value)
    {
        return value switch
        {
            "admin" => SsfInitiatingEntity.Admin,
            "user" => SsfInitiatingEntity.User,
            "policy" => SsfInitiatingEntity.Policy,
            "system" => SsfInitiatingEntity.System,
            _ => null,
        };
    }
}
