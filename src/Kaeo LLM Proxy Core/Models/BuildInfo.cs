using System.Reflection;

namespace Kaeo.LlmProxy.Core.Models;

/// <summary>
/// Describes the build that is actually running, so the dashboard can answer "am I looking at the
/// version I think I am?" without the user having to open file properties or guess.
/// </summary>
/// <remarks>
/// <para>
/// The version number itself comes from MSBuild (see <c>Directory.Build.props</c> and
/// <c>src\Version.props</c>): <c>Major.Minor.Patch.Build</c>, where the build field increments on
/// its own — a CI counter when one is supplied, otherwise days since 2024-01-01. Every project is
/// stamped with the same value, so the number is comparable across the host, the engine and the
/// modules.
/// </para>
/// <para>
/// The build <em>instant</em> is resolved in two steps. A CI server stamps an
/// <c>AssemblyMetadata("BuildTimestamp")</c> entry, which is authoritative. Locally that attribute is
/// deliberately absent — a property that changes on every evaluation would invalidate the generated
/// assembly info and defeat incremental compilation for the whole solution — so the assembly file's
/// own last-write time is used instead, which for a build output is when it was compiled.
/// </para>
/// </remarks>
internal static class BuildInfo
{
    private static readonly Lazy<BuildInfoValues> _values = new(Load);

    /// <summary>The four-part version, e.g. <c>1.0.0.1076</c>. Null only if the assembly carries none.</summary>
    public static Version? Version => _values.Value.Version;

    /// <summary>
    /// The version as displayed everywhere: <see cref="InformationalVersion"/> when the assembly
    /// carries one, otherwise the four-part <see cref="Version"/>. Any source-revision suffix the
    /// SDK appends after <c>+</c> is trimmed, since it is not part of the product version.
    /// </summary>
    public static string VersionText => _values.Value.VersionText;

    /// <summary>
    /// The full <see cref="AssemblyInformationalVersionAttribute"/>, including any
    /// source-revision suffix, for diagnostics that need the exact commit.
    /// </summary>
    public static string InformationalVersion => _values.Value.InformationalVersion;

    /// <summary>
    /// When this binary was built, in UTC. Null when neither a stamped metadata entry nor a readable
    /// file time is available (a single-file bundle, or a locked/unreadable path).
    /// </summary>
    public static DateTime? BuiltUtc => _values.Value.BuiltUtc;

    /// <summary>
    /// <see cref="BuiltUtc"/> rendered for the dashboard, or null when the build instant is unknown.
    /// </summary>
    public static string? BuiltUtcText => _values.Value.BuiltUtcText;

    /// <summary>
    /// The auto-incrementing field alone (<c>1076</c> for <c>1.0.0.1076</c>). It is the fourth
    /// component of the version, which <see cref="System.Version"/> names <c>Revision</c> rather
    /// than <c>Build</c>. Null when the assembly carries no version.
    /// </summary>
    public static int? BuildNumber => _values.Value.BuildNumber;

    /// <summary>
    /// Reads the version and build instant for <paramref name="assembly"/>. Exposed for tests, which
    /// assert against a synthetic assembly rather than the real one.
    /// </summary>
    internal static BuildInfoValues Load(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        Version? version = assembly.GetName().Version;
        string informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? version?.ToString()
            ?? "0.0.0";

        // The SDK appends the source revision after '+'. It is useful in a crash dump and useless
        // in a version label, and callers that want it can read InformationalVersion.
        int plus = informational.IndexOf('+', StringComparison.Ordinal);
        string display = plus > 0 ? informational[..plus] : informational;

        DateTime? built = ReadStampedBuildUtc(assembly) ?? ReadAssemblyFileBuildUtc(assembly);

        // Major.Minor.Patch.Build puts the incrementing field in the fourth position, and System.Version
        // names that Revision. Version.Build is the third position, i.e. the patch level.
        int? buildNumber = version is null || version.Revision < 0 ? null : version.Revision;

        return new BuildInfoValues(version, display, informational, built, buildNumber);
    }

    private static BuildInfoValues Load() => Load(typeof(BuildInfo).Assembly);

    /// <summary>
    /// The CI-stamped instant, if present. Accepted in any round-trip ("o") or
    /// "yyyy-MM-dd HH:mm:ss" form, with or without an explicit UTC marker; a value that does not
    /// parse is ignored rather than reported as a bogus build time.
    /// </summary>
    private static DateTime? ReadStampedBuildUtc(Assembly assembly)
    {
        string? stamped = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(m => string.Equals(m.Key, "BuildTimestamp", StringComparison.OrdinalIgnoreCase))
            ?.Value;

        if (string.IsNullOrWhiteSpace(stamped))
            return null;

        if (DateTime.TryParse(stamped, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out DateTime parsed))
        {
            return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
        }

        return null;
    }

    /// <summary>
    /// Falls back to the assembly file's last-write time. <see cref="Assembly.Location"/> is empty
    /// for a single-file bundle, and reading the time can fail while another instance of the app
    /// (the proxy allows several) has the file open or is replacing it, so any failure degrades to
    /// "unknown" rather than throwing during status reporting.
    /// </summary>
    private static DateTime? ReadAssemblyFileBuildUtc(Assembly assembly)
    {
        try
        {
            string location = assembly.Location;
            if (string.IsNullOrEmpty(location) || !File.Exists(location))
                return null;

            DateTime written = File.GetLastWriteTimeUtc(location);
            return written.Ticks <= 0 ? null : written;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Resolved build identity. Immutable so the cached <see cref="Lazy{T}"/> is thread-safe.</summary>
    internal sealed record BuildInfoValues(
        Version? Version,
        string VersionText,
        string InformationalVersion,
        DateTime? BuiltUtc,
        int? BuildNumber)
    {
        /// <summary>
        /// Sortable, unambiguous rendering of the build instant. Kept as ISO-8601 with the UTC
        /// marker so the dashboard can format it in the viewer's local time rather than having to
        /// guess at the zone.
        /// </summary>
        public string? BuiltUtcText => BuiltUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ");
    }
}
