using EasySsf.Core.Event;

namespace EasySsf.Core;

/// <summary>
/// What an application settles once for all of easyssf in it, for its receiver and its
/// transmitter alike: so far the event types of its own, the families
/// (<see cref="SsfEventFamily.Register"/>) and the aliases
/// (<see cref="SsfEventTypes.RegisterAlias"/>). Immutable.
/// <para>
/// An integration reads these settings from its configuration where it is not the one of a
/// receiver or of a transmitter, the hosting packages at <c>EasySsf</c>, and applies them
/// (<see cref="Apply"/>) before anything resolves an event type. Applying them twice, by the
/// receiver and by the transmitter of one application for instance, is the same as applying them
/// once.
/// </para>
/// </summary>
public sealed class SsfSettings
{
    /// <param name="eventFamilies">the families of event types of the application by their name: what the URIs of their event types begin with; none if <see langword="null"/></param>
    /// <param name="eventAliases">the aliases of event types of the application: their URIs by the alias; none if <see langword="null"/></param>
    /// <param name="eventTypes">
    /// the event types of the families by the name of their family, each as it ends its URI; none
    /// if <see langword="null"/>. Each gets the alias <see cref="SsfEventFamily.AliasOf"/> makes
    /// of it
    /// </param>
    public SsfSettings(IEnumerable<KeyValuePair<string, string>>? eventFamilies = null, IEnumerable<KeyValuePair<string, string>>? eventAliases = null,
            IEnumerable<KeyValuePair<string, IReadOnlyList<string>>>? eventTypes = null)
    {
        EventFamilies = [.. eventFamilies ?? []];
        EventAliases = [.. eventAliases ?? []];
        EventTypes = [.. (eventTypes ?? []).Select(family => new KeyValuePair<string, IReadOnlyList<string>>(family.Key, [.. family.Value ?? []]))];
    }

    /// <summary>
    /// The event types of the families by the name of their family: a family of
    /// <see cref="EventFamilies"/>, or one that is registered already. Each event type is named as
    /// it ends its URI.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, IReadOnlyList<string>>> EventTypes { get; }

    /// <summary>
    /// The families of event types of the application by their name: what the URIs of their event
    /// types begin with. In the order they were given.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> EventFamilies { get; }

    /// <summary>
    /// The aliases of event types of the application: their URIs by the alias. In the order they
    /// were given.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> EventAliases { get; }

    /// <summary>
    /// Makes the settings those of the application: registers the families, then their event
    /// types, then the aliases, in the order they were given. What is registered with the same value already is left as it
    /// is.
    /// </summary>
    /// <exception cref="SsfSettingsException">
    /// for the first setting that is refused, a family with the name or the namespace of another
    /// or an alias that is taken for instance; what came before it stays registered
    /// </exception>
    public void Apply()
    {
        foreach ((string name, string @namespace) in EventFamilies)
        {
            try
            {
                SsfEventFamily.Register(name, @namespace);
            }
            catch (ArgumentException ex)
            {
                throw new SsfSettingsException(SsfSetting.EventFamily, name, @namespace, WithoutParameter(ex));
            }
        }
        foreach ((string name, IReadOnlyList<string> eventTypes) in EventTypes)
        {
            if (SsfEventFamily.Named(name) is not { } family)
            {
                throw new SsfSettingsException(SsfSetting.EventFamily, name, null, $"There is no event family {name} to name event types of");
            }
            foreach (string eventType in eventTypes)
            {
                try
                {
                    family.RegisterEventTypes(eventType);
                }
                catch (ArgumentException ex)
                {
                    // the entry is the family, what was refused is one of its event types
                    throw new SsfSettingsException(SsfSetting.EventFamily, name, eventType, WithoutParameter(ex));
                }
            }
        }
        foreach ((string alias, string uri) in EventAliases)
        {
            try
            {
                SsfEventTypes.RegisterAlias(alias, uri);
            }
            catch (ArgumentException ex)
            {
                throw new SsfSettingsException(SsfSetting.EventAlias, alias, uri, WithoutParameter(ex));
            }
        }
    }

    // an ArgumentException says the name of its parameter after its message
    private static string WithoutParameter(ArgumentException ex)
    {
        int parameter = ex.Message.IndexOf(" (Parameter '", StringComparison.Ordinal);
        return (parameter < 0) ? ex.Message : ex.Message[..parameter];
    }
}

/// <summary>
/// The settings of <see cref="SsfSettings"/> that can be wrong. An integration maps each onto the
/// name the setting has in its configuration.
/// </summary>
public enum SsfSetting
{
    /// <summary>A family of event types, by its name.</summary>
    EventFamily,

    /// <summary>An alias of an event type.</summary>
    EventAlias,
}

/// <summary>
/// A setting of <see cref="SsfSettings"/> that cannot be: names the setting and its entry, so that
/// an integration can say it with the name the setting has in its configuration.
/// </summary>
public sealed class SsfSettingsException : ArgumentException
{
    /// <param name="setting">the setting that is wrong</param>
    /// <param name="name">which entry of the setting is wrong: the name of the family, the alias</param>
    /// <param name="value">the value that was refused: the namespace of the family, the URI of the alias</param>
    /// <param name="message">why</param>
    public SsfSettingsException(SsfSetting setting, string name, string? value, string message)
        : base(message)
    {
        Setting = setting;
        Name = name;
        Value = value;
    }

    /// <summary>
    /// The setting that is wrong.
    /// </summary>
    public SsfSetting Setting { get; }

    /// <summary>
    /// Which entry of the setting is wrong: the name of the family, the alias.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The value that was refused: the namespace of the family or one of its event types, the URI
    /// of the alias.
    /// </summary>
    public string? Value { get; }
}
