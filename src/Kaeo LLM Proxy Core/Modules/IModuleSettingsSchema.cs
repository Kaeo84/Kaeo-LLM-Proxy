namespace Kaeo.LlmProxy.Core.Modules;

/// <summary>
/// Optional contract for modules that want their configuration rendered as a real form on the web
/// dashboard. Paired with <see cref="IModuleSettingsJson"/>, which stays the data path: this
/// interface only describes how those settings should be edited.
/// </summary>
/// <remarks>
/// <para>
/// The split is deliberate. <see cref="IModuleSettingsJson"/> already round-trips every module's
/// settings, so a schema adds no new write path and no new validation — the module keeps full
/// control of what it accepts, and the dashboard simply stops showing a JSON textarea. A module
/// that implements this but not <see cref="IModuleSettingsJson"/> has a form with nothing to read
/// or write, so the dashboard ignores the schema in that case.
/// </para>
/// <para>
/// Implementations must be cheap and side-effect free: the dashboard fetches the schema every time
/// the module's Configure dialog opens. Paths in the returned schema must exist in the JSON that
/// <see cref="IModuleSettingsJson.GetSettingsJson"/> produces — the module-settings conformance
/// test enforces that across every shipped module, so a renamed settings property cannot silently
/// leave a control bound to nothing.
/// </para>
/// <para>
/// Modules that implement only <see cref="IModuleUi"/> keep their WinForms pages and are unaffected;
/// modules that implement only <see cref="IModuleSettingsJson"/> keep the raw JSON editor.
/// </para>
/// </remarks>
public interface IModuleSettingsSchema
{
    /// <summary>Describes this module's settings page.</summary>
    ModuleSettingsSchema GetSettingsSchema();
}
