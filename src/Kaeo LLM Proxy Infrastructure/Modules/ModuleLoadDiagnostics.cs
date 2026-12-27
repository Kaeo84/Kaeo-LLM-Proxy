using System.Reflection;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Infrastructure.Modules;

/// <summary>
/// Turns the low-level exceptions a mismatched module assembly throws into a message an operator
/// can act on. A module built for a different runtime, a different host contract, or the wrong
/// architecture all surface as <see cref="FileNotFoundException"/>, <see cref="TypeLoadException"/>
/// or <see cref="BadImageFormatException"/> naming an assembly the operator has never heard of.
/// This class names the module, says which side is out of date, and says what to reinstall.
/// </summary>
internal static class ModuleLoadDiagnostics
{
    /// <summary>The assembly a module must agree with the host on to be loadable at all.</summary>
    internal const string ContractAssemblyName = "Kaeo LLM Proxy Core";

    /// <summary>
    /// Root namespace of the contract types. <see cref="TypeLoadException.TypeName"/> reports the
    /// type's namespace and never its assembly name, so this — not <see cref="ContractAssemblyName"/>
    /// — is what recognises a contract type in a load failure.
    /// </summary>
    internal const string ContractRootNamespace = "Kaeo.LlmProxy.Core";

    /// <summary>
    /// Produces a headline for <paramref name="ex"/> when it is a recognisable incompatibility, or
    /// null when there is nothing specific to say. The caller keeps the original message as detail.
    /// </summary>
    public static string? ExplainHeadline(string label, Exception ex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(ex);

        Exception root = Unwrap(ex);

        switch (root)
        {
            case BadImageFormatException:
                return $"{label} is not a module assembly this host can load. It is either not a "
                    + "managed .NET assembly or was built for the wrong architecture (the host and the "
                    + "module must both be the same bitness).";

            case FileNotFoundException notFound:
                return FrameworkMismatchHeadline(label, notFound.FileName)
                    ?? $"{label} could not be loaded because a dependency it needs is missing: "
                    + DescribeMissingAssembly(notFound.FileName)
                    + ". This is usually an outdated or partially installed module package — reinstall "
                    + "the current .kaeomod for this proxy.";

            case FileLoadException fileLoad:
                return FrameworkMismatchHeadline(label, fileLoad.FileName)
                    ?? $"{label} could not be loaded: the assembly '{SimpleAssemblyName(fileLoad.FileName)}' "
                    + "is present but could not be loaded, which usually means it was built for a "
                    + "different runtime or is corrupt. Reinstall the current module package.";

            case TypeLoadException typeLoad when IsContractName(typeLoad.TypeName):
                return $"{label} is outdated: it expects the type '{ShortTypeName(typeLoad.TypeName)}' "
                    + $"from {ContractAssemblyName}, which this proxy no longer provides. Install the "
                    + "module package built for this version of the proxy.";

            case MissingMethodException or MissingMemberException:
                return $"{label} was built against a different version of the proxy than this one, so a "
                    + "type or member it needs is missing. Install the module package built for this "
                    + "version of the proxy.";

            case TimeoutException:
                return $"{label} did not respond while starting and was abandoned. The module is left "
                    + "disabled for this session; the proxy continues to run without it.";

            default:
                return null;
        }
    }

    /// <summary>
    /// Checks the <see cref="ContractAssemblyName"/> version the module was compiled against against
    /// the one this host is running. Returns null when the module is compatible or the reference
    /// cannot be read, otherwise a message explaining the mismatch.
    /// </summary>
    /// <remarks>
    /// Only a module built against a <em>newer</em> contract is reported as fatal: it needs host APIs
    /// that do not exist here and cannot work. A module built against an older contract may still be
    /// binary compatible, so it is reported as a warning the caller can log without failing the load.
    /// </remarks>
    public static string? CheckContract(Assembly moduleAssembly, string label, out bool fatal)
    {
        ArgumentNullException.ThrowIfNull(moduleAssembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        return CompareContract(
            label,
            typeof(IKaeoModule).Assembly.GetName().Version,
            ReferencedContractVersion(moduleAssembly),
            out fatal);
    }

    /// <summary>
    /// The contract version <paramref name="moduleAssembly"/> was compiled against, or null when it
    /// does not reference the contract assembly under that name.
    /// </summary>
    internal static Version? ReferencedContractVersion(Assembly moduleAssembly)
    {
        ArgumentNullException.ThrowIfNull(moduleAssembly);

        return moduleAssembly.GetReferencedAssemblies()
            .FirstOrDefault(a => string.Equals(a.Name, ContractAssemblyName, StringComparison.OrdinalIgnoreCase))
            ?.Version;
    }

    /// <summary>
    /// The rule behind <see cref="CheckContract"/>, split out so the version comparison can be
    /// exercised without fabricating an assembly with a chosen reference.
    /// </summary>
    internal static string? CompareContract(string label, Version? host, Version? referenced, out bool fatal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);

        fatal = false;
        if (host is null || referenced is null || referenced == host)
            return null;

        if (referenced > host)
        {
            fatal = true;
            return $"{label} was built against {ContractAssemblyName} v{referenced} but this proxy "
                + $"ships v{host}. The module needs proxy features this build does not have — update the "
                + "proxy, or install the module package built for this version.";
        }

        return $"{label} was built against {ContractAssemblyName} v{referenced}; this proxy ships "
            + $"v{host}. It loaded anyway, but if it misbehaves reinstall the module package built for "
            + "this version of the proxy.";
    }

    /// <summary>
    /// True when the missing assembly is part of the runtime rather than a module dependency, which
    /// is the signature of a module built for a different .NET version than the host is running.
    /// </summary>
    private static string? FrameworkMismatchHeadline(string label, string? missingPartialName)
    {
        if (string.IsNullOrWhiteSpace(missingPartialName))
            return null;

        string simple = SimpleAssemblyName(missingPartialName);
        if (!IsFrameworkAssembly(simple))
            return null;

        Version? requested = ParseVersion(missingPartialName);
        Version running = Environment.Version;

        if (requested is not null && requested.Major > running.Major)
        {
            return $"{label} was built for .NET {requested.Major} but this proxy is running .NET "
                + $"{running.Major}.{running.Minor}. The module is newer than the host: update the proxy, "
                + $"or install the module package built for .NET {running.Major}.";
        }

        if (string.Equals(simple, "netstandard", StringComparison.OrdinalIgnoreCase))
        {
            return $"{label} targets .NET Standard directly and is missing its compatibility shim. It was "
                + "not packaged correctly for this proxy — reinstall the current module package.";
        }

        return $"{label} could not load the runtime assembly '{simple}'"
            + (requested is null ? string.Empty : $" v{requested}")
            + $", while this proxy runs on .NET {running.Major}.{running.Minor}. The module was built for "
            + "a different runtime than this host — reinstall the module package built for this proxy.";
    }

    private static bool IsFrameworkAssembly(string simpleName)
        => simpleName.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
            || simpleName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
            || simpleName.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase)
            || simpleName.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || simpleName.Equals("WindowsBase", StringComparison.OrdinalIgnoreCase)
            || simpleName.Equals("Microsoft.Win32.Primitives", StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the type/member belongs to the host contract assembly.</summary>
    private static bool IsContractName(string? typeName)
        => !string.IsNullOrWhiteSpace(typeName)
            && (typeName.StartsWith(ContractRootNamespace, StringComparison.OrdinalIgnoreCase)
                || typeName.Contains(ContractAssemblyName, StringComparison.OrdinalIgnoreCase));

    private static Exception Unwrap(Exception ex)
    {
        Exception current = ex;
        while (current.InnerException is not null
            && (current is TargetInvocationException or AggregateException or InvalidOperationException))
        {
            if (current is InvalidOperationException && current.InnerException is null)
                break;
            current = current.InnerException;
        }

        return current;
    }

    private static string DescribeMissingAssembly(string? partialName)
        => string.IsNullOrWhiteSpace(partialName)
            ? "an unknown assembly"
            : $"'{SimpleAssemblyName(partialName)}'";

    private static string SimpleAssemblyName(string? partialName)
        => string.IsNullOrWhiteSpace(partialName) ? string.Empty : partialName.Split(',')[0].Trim();

    private static string ShortTypeName(string? typeName)
        => string.IsNullOrWhiteSpace(typeName) ? string.Empty : typeName.Split('+')[0].Trim();

    /// <summary>Reads the <c>Version=1.2.3.4</c> clause out of an assembly partial name.</summary>
    private static Version? ParseVersion(string? partialName)
    {
        if (string.IsNullOrWhiteSpace(partialName))
            return null;

        foreach (string part in partialName.Split(','))
        {
            string pair = part.Trim();
            if (!pair.StartsWith("Version=", StringComparison.OrdinalIgnoreCase))
                continue;

            return Version.TryParse(pair.Substring("Version=".Length).Trim(), out Version? parsed) ? parsed : null;
        }

        return null;
    }
}
