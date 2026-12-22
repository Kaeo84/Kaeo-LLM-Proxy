using Serilog;

namespace Kaeo.LlmProxy.Core.Models;

/// <summary>
/// The complete inventory of <c>KAEO_*</c> environment variables the application reads, in one
/// place so the surface is auditable rather than scattered across hosts.
/// </summary>
/// <remarks>
/// <para>
/// These exist because the application has no <c>IConfiguration</c> binding and no
/// <c>appsettings.json</c>: configuration is a hand-rolled JSONC file, and Kestrel is bound in
/// code, so the usual ASP.NET environment variables do nothing. Headless and containerised
/// deployments need some way to be pointed at an interface other than loopback, and this is it.
/// </para>
/// <para>
/// Overrides are applied to the settings object <em>after</em> it is read from disk and are never
/// written back. <c>settings.jsonc</c> therefore stays an honest record of what the operator chose
/// in the dashboard, while the environment still wins on every start. That has one consequence
/// worth stating plainly: an operator who changes an overridden value in the dashboard sees it
/// persist and then be replaced by the environment value at the next launch.
/// </para>
/// <para>
/// Every variable is optional. With none set, behaviour is exactly what it was before this class
/// existed — which is what keeps the Windows tray app and portable deployments untouched.
/// </para>
/// </remarks>
internal static class EnvironmentSettings
{
    public const string ListenAddressVariable = "KAEO_LISTEN_ADDRESS";
    public const string ListenPortVariable = "KAEO_LISTEN_PORT";
    public const string DashboardListenAddressVariable = "KAEO_DASHBOARD_LISTEN_ADDRESS";
    public const string DashboardPortVariable = "KAEO_DASHBOARD_PORT";
    public const string RequireLoginVariable = "KAEO_REQUIRE_LOGIN";
    public const string AllowRemoteFirstRunSetupVariable = "KAEO_ALLOW_REMOTE_FIRST_RUN_SETUP";
    public const string ModuleSeedDirectoryVariable = "KAEO_MODULE_SEED_DIRECTORY";

    /// <summary>
    /// Tri-state override for the first-run setup loopback guard: null (unset) means decide by
    /// container detection, which is what makes the browser setup flow work in a container without
    /// changing anything on a normal desktop install.
    /// </summary>
    public static bool? AllowRemoteFirstRunSetup { get; } = ReadBool(AllowRemoteFirstRunSetupVariable);

    /// <summary>
    /// Directory the headless host seeds modules from on startup, or null to seed nothing. The
    /// container image points this at the modules baked into it; nothing scans a directory unless
    /// this is set.
    /// </summary>
    public static string? ModuleSeedDirectory { get; } = ReadString(ModuleSeedDirectoryVariable);

    /// <summary>
    /// Layers any supplied overrides onto a freshly loaded settings object. An unparseable value is
    /// logged and ignored rather than rejected — a typo in a container environment should degrade to
    /// the configured value, not prevent the proxy from starting.
    /// </summary>
    public static void Apply(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (ReadString(ListenAddressVariable) is string address)
            settings.ListenAddress = address;

        if (ReadInt(ListenPortVariable, minimum: 1, maximum: 65535) is int port)
            settings.ListenPort = port;

        // The dashboard deliberately follows the proxy unless told otherwise, so that pointing the
        // whole application at 0.0.0.0 does not leave the management UI bound to loopback and
        // unreachable — the single most common way a containerised instance looks healthy but cannot
        // be configured.
        string? dashboardAddress = ReadString(DashboardListenAddressVariable)
            ?? ReadString(ListenAddressVariable);
        if (dashboardAddress is not null)
            settings.WebDashboard.ListenAddress = dashboardAddress;

        if (ReadInt(DashboardPortVariable, minimum: 0, maximum: 65535) is int dashboardPort)
            settings.WebDashboard.Port = dashboardPort;

        if (ReadBool(RequireLoginVariable) is bool requireLogin)
            settings.WebDashboard.RequireLogin = requireLogin;
    }

    private static string? ReadString(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static int? ReadInt(string name, int minimum, int maximum)
    {
        string? raw = ReadString(name);
        if (raw is null)
            return null;

        // NumberStyles not needed: every one of these is a plain integer, and accepting hex or
        // separators here would only make a typo harder to notice.
        if (!int.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out int value)
            || value < minimum || value > maximum)
        {
            Log.Warning("Ignoring {Variable}='{Value}'; expected an integer between {Minimum} and {Maximum}.",
                name, raw, minimum, maximum);
            return null;
        }

        return value;
    }

    private static bool? ReadBool(string name)
    {
        string? raw = ReadString(name);
        if (raw is null)
            return null;

        if (bool.TryParse(raw, out bool value))
            return value;

        Log.Warning("Ignoring {Variable}='{Value}'; expected true or false.", name, raw);
        return null;
    }
}
