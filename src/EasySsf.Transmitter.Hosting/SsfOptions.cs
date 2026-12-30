using EasySsf.Core;
using EasySsf.Core.Event;

using Microsoft.Extensions.Options;

namespace EasySsf.Transmitter.Hosting;

/// <summary>
/// Options at <c>EasySsf</c>: the settings of the library that are the same for the receiver and
/// the transmitter of an application (<see cref="SsfSettings"/>). So far that is the event types
/// of the application, as <see cref="SsfEventFamily"/> and <see cref="SsfEventTypes"/> keep what
/// is registered once for both. The hosting package of the receiver binds the same settings with
/// a class of its own, so that neither needs the other; what they mean is in
/// <see cref="SsfSettings"/> for both.
/// </summary>
public sealed class SsfOptions
{
    /// <summary>
    /// The configuration section the options are bound from.
    /// </summary>
    public const string ConfigurationSection = "EasySsf";

    /// <summary>
    /// Families of event types of the application, or of a profile that is still a draft, by the
    /// name they are referred to with: what the URIs of their event types start with, ending in
    /// <c>/</c> or <c>:</c>. A family that is named here can be named where <c>Caep</c> or
    /// <c>Risc</c> can, in <c>EasySsf:Receiver:SetValidation:EventMaxAge</c> for instance.
    /// </summary>
    public Dictionary<string, string> EventFamilies { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Aliases for event type URIs, for example <c>AcmeLogin</c> for
    /// <c>https://events.acme.example/login</c>, usable wherever an event type is named, by the
    /// receiver and by the transmitter. They add to the built-in aliases of the SSF, CAEP, RISC and
    /// SCIM event types and cannot redefine one.
    /// </summary>
    public Dictionary<string, string> EventAliases { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// These options as the settings of the library.
    /// </summary>
    public SsfSettings ToSettings()
    {
        return new SsfSettings(EventFamilies, EventAliases);
    }

    /// <summary>
    /// Applies the settings (<see cref="SsfSettings.Apply"/>), which has to happen before anything
    /// resolves an event type or reads a setting that names a family. What is applied already with
    /// the same value, by the other hosting package for instance, is left as it is.
    /// </summary>
    /// <exception cref="OptionsValidationException">for what the library refuses, said with the name of its setting</exception>
    public void Apply()
    {
        try
        {
            ToSettings().Apply();
        }
        catch (SsfSettingsException ex)
        {
            string key = ConfigurationSection + ex.Setting switch
            {
                SsfSetting.EventFamily => ":EventFamilies:",
                _ => ":EventAliases:",
            } + ex.Name;
            throw new OptionsValidationException(nameof(SsfOptions), typeof(SsfOptions), [key + ": " + ex.Message]);
        }
    }
}
