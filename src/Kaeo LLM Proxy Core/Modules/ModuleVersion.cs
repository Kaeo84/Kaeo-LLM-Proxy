using System.Reflection;

namespace Kaeo.LlmProxy.Core.Modules;

/// <summary>
/// Resolves the version string a module reports about itself.
/// </summary>
/// <remarks>
/// <para>
/// Every project in the repository is stamped with the same <c>Major.Minor.Patch.Build</c> value
/// (see <c>src\Version.props</c>), where the build field is the TeamCity counter on a build agent.
/// A module that reports its own hardcoded constant shows <c>1.0.0</c> in the Modules list while the
/// <c>.kaeomod</c> wrapped around it — whose manifest version the packer reads from the same
/// assembly — says <c>1.0.0.65</c>. Reporting the assembly version keeps the Modules list, the
/// package manifest and the host's own Build card telling the same story, which is the only way a
/// user can tell which build of a module they actually installed.
/// </para>
/// <para>
/// The declared version is still the fallback, so a module loaded from an assembly that carries no
/// version at all — a hand-built DLL, a dynamic test assembly — reports something sensible instead
/// of nothing.
/// </para>
/// </remarks>
public static class ModuleVersion
{
    /// <summary>
    /// The version of the assembly declaring <typeparamref name="TModule"/>, falling back to
    /// <paramref name="declaredVersion"/> when the assembly carries none.
    /// </summary>
    /// <typeparam name="TModule">The module type, which lives in the module's own assembly.</typeparam>
    /// <param name="declaredVersion">The version the module declares in source.</param>
    public static string Of<TModule>(string declaredVersion) => Of(typeof(TModule), declaredVersion);

    /// <summary>
    /// Non-generic form of <see cref="Of{TModule}"/> for callers that only have a <see cref="Type"/>.
    /// </summary>
    public static string Of(Type moduleType, string declaredVersion)
    {
        ArgumentNullException.ThrowIfNull(moduleType);
        Assembly assembly = moduleType.Assembly;

        return Of(
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            assembly.GetName().Version?.ToString(),
            declaredVersion);
    }

    /// <summary>
    /// The resolution rule on its own, so it can be reasoned about without a real assembly: prefer
    /// the informational version, then the assembly version, then what the module declared.
    /// </summary>
    public static string Of(string? informationalVersion, string? assemblyVersion, string declaredVersion)
    {
        // The SDK appends the source revision after '+', which is not part of a version label.
        string? informational = TrimRevision(informationalVersion);
        string? assembly = string.IsNullOrWhiteSpace(assemblyVersion) ? null : assemblyVersion!.Trim();

        // A placeholder such as 1.0.0 is what an unstamped assembly reports. Using it when a real
        // number is available would hide the build field the Modules list exists to show.
        string? meaningful = new[] { informational, assembly }
            .FirstOrDefault(v => v is not null && !IsPlaceholder(v));
        if (meaningful is not null)
            return meaningful;

        // Nothing but placeholders. The version the module declares in source is a better answer
        // than 1.0.0.0, and something is still better than the empty cell the alternative gives.
        if (!string.IsNullOrWhiteSpace(declaredVersion))
            return declaredVersion;

        return informational ?? assembly ?? declaredVersion;
    }

    private static string? TrimRevision(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion))
            return null;

        informationalVersion = informationalVersion.Trim();
        int plus = informationalVersion.IndexOf('+', StringComparison.Ordinal);
        return plus > 0 ? informationalVersion[..plus] : informationalVersion;
    }

    /// <summary>
    /// The versions an unversioned build and the runtime itself report by default.
    /// </summary>
    private static bool IsPlaceholder(string value) =>
        value is "0.0.0.0" or "1.0.0" or "1.0.0.0";
}
