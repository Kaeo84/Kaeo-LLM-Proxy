namespace Kaeo.LlmProxy.Core.Models;

/// <summary>
/// Single source of truth for where the application keeps the files it writes: the settings file,
/// the SQLite database, the rolling logs, and everything a module import extracts alongside them.
/// </summary>
/// <remarks>
/// <para>
/// The default is <c>{AppDirectory}/Data</c>, which is what makes a copy of the whole folder
/// portable — settings, database and logs travel with the binaries. That default is unchanged by
/// anything in this class.
/// </para>
/// <para>
/// Setting <c>KAEO_DATA_DIRECTORY</c> relocates the whole tree, which is what a container needs:
/// the application directory stays read-only for the app user and a single named volume mounted at
/// <c>/data</c> carries all state. The value is read from the environment rather than from
/// <c>settings.jsonc</c> because of a chicken-and-egg constraint — the settings file is what would
/// normally carry configuration, so it cannot also be the thing that says where to find it.
/// </para>
/// <para>
/// The root is resolved once, at first use, and never re-read. Moving the tree underneath a running
/// process would leave the open database, its WAL sidecars and the open log handles pointing at a
/// directory nothing else uses, so a mid-process change is worse than an ignored one. Restart to
/// relocate.
/// </para>
/// </remarks>
internal static class DataLayout
{
    /// <summary>Environment variable that overrides the data root. Never read from settings.</summary>
    public const string DataDirectoryVariable = "KAEO_DATA_DIRECTORY";

    /// <summary>
    /// Root of the persisted tree. Always absolute; a relative override is resolved against the
    /// process working directory, so supply an absolute path.
    /// </summary>
    public static string Root { get; }

    /// <summary>True when <see cref="DataDirectoryVariable"/> moved the tree off the app directory.</summary>
    public static bool IsOverridden { get; }

    /// <summary>Human-readable origin of <see cref="Root"/>, for the startup diagnostics dump.</summary>
    public static string Source { get; }

    /// <summary>The JSONC settings file. Written on first run if absent, so the root must be writable.</summary>
    public static string SettingsPath => Path.Combine(Root, "settings.jsonc");

    /// <summary>Rolling application and request logs, and the pre-settings crash log.</summary>
    public static string LogDirectory => Path.Combine(Root, "logs");

    /// <summary>
    /// Default application database. Module packages extract beside it, so one writable root
    /// persists the database and every imported module together.
    /// </summary>
    public static string DatabasePath => Path.Combine(Root, "Database", "kaeo_llm_proxy.db");

    static DataLayout()
    {
        string portable = Path.Combine(AppContext.BaseDirectory, "Data");
        string? configured = Environment.GetEnvironmentVariable(DataDirectoryVariable);

        if (string.IsNullOrWhiteSpace(configured))
        {
            Root = portable;
            IsOverridden = false;
            Source = "application directory";
            return;
        }

        try
        {
            Root = Path.GetFullPath(configured.Trim());
            IsOverridden = true;
            Source = $"{DataDirectoryVariable}={Root}";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A malformed path must not take the host down; the portable default always works.
            Root = portable;
            IsOverridden = false;
            Source = $"application directory ({DataDirectoryVariable}='{configured}' was rejected: {ex.Message})";
        }
    }
}
