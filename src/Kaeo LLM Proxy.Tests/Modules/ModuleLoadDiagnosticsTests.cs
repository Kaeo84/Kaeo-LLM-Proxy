using System.Reflection;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Module.ChatInterface;
using Kaeo.LlmProxy.Module.CodeVector;
using Kaeo.LlmProxy.Module.Ssh;
using Kaeo.LlmProxy.Module.TeamCity;
using Kaeo.LlmProxy.Module.WebBrowsing;
using Kaeo.LlmProxy.Module.WebSearch;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Modules;

/// <summary>
/// When a module was built for a different runtime, a different host contract, or the wrong
/// architecture, the CLR throws an exception naming an assembly the operator has never heard of.
/// The proxy now survives that failure, so the message is the only thing telling them what to do —
/// it has to name the module and say which side is out of date.
/// </summary>
public class ModuleLoadDiagnosticsTests
{
    private const string Label = "Kaeo LLM Proxy Module TeamCity";

    /// <summary>
    /// The exact shape the runtime produces when a module targets a newer .NET than the host is
    /// running (a .NET 11 module on a .NET 10 proxy). This is the case that used to crash startup
    /// with an unexplained <c>System.Runtime</c> load failure.
    /// </summary>
    [Fact]
    public void FrameworkMismatch_NewerThanTheHost_SaysWhichNetVersionToInstall()
    {
        int requested = Environment.Version.Major + 1;
        var ex = new FileNotFoundException(
            $"Could not load file or assembly 'System.Runtime, Version={requested}.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a'. The system cannot find the file specified.",
            $"System.Runtime, Version={requested}.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a");

        string? headline = ModuleLoadDiagnostics.ExplainHeadline(Label, ex);

        Assert.NotNull(headline);
        Assert.Contains(Label, headline!);
        Assert.Contains($".NET {requested}", headline);
        Assert.Contains($"running .NET {Environment.Version.Major}", headline);
    }

    /// <summary>
    /// A missing runtime assembly of a version the host could satisfy is still a runtime problem,
    /// not a missing module dependency, and must not be reported as one.
    /// </summary>
    [Fact]
    public void FrameworkMismatch_OlderThanTheHost_StillBlamesTheRuntime()
    {
        var ex = new FileNotFoundException("could not load", "System.Runtime, Version=8.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a");

        string? headline = ModuleLoadDiagnostics.ExplainHeadline(Label, ex);

        Assert.NotNull(headline);
        Assert.Contains("System.Runtime", headline!);
        Assert.DoesNotContain("partially installed", headline);
    }

    /// <summary>
    /// A module package that shipped without one of its own dependencies is the other common
    /// <see cref="FileNotFoundException"/>. Here the advice is to reinstall, not to update the proxy.
    /// </summary>
    [Fact]
    public void MissingModuleDependency_PointsAtThePackageNotTheRuntime()
    {
        var ex = new FileNotFoundException("could not load", "Discord.Net.Webhook, Version=3.8.0.0, Culture=neutral, PublicKeyToken=null");

        string? headline = ModuleLoadDiagnostics.ExplainHeadline(Label, ex);

        Assert.NotNull(headline);
        Assert.Contains("Discord.Net.Webhook", headline!);
        Assert.Contains("outdated or partially installed module package", headline);
    }

    [Fact]
    public void BadImage_BlamesBitnessOrManagedCode()
    {
        string? headline = ModuleLoadDiagnostics.ExplainHeadline(Label, new BadImageFormatException("not a valid Win32 application"));

        Assert.NotNull(headline);
        Assert.Contains("architecture", headline!);
    }

    /// <summary>
    /// A module compiled against a host contract that has since renamed or removed a type. Naming the
    /// type and the contract assembly is what makes this actionable rather than cryptic.
    /// </summary>
    [Fact]
    public void MissingContractType_CallsTheModuleOutdated()
    {
        TypeLoadException ex = TypeLoadExceptionFor(
            "Kaeo.LlmProxy.Core.Modules.IModuleSettingsJson",
            "Kaeo LLM Proxy Core, Version=11.0.0.0, Culture=neutral, PublicKeyToken=null");

        string? headline = ModuleLoadDiagnostics.ExplainHeadline(Label, ex);

        Assert.NotNull(headline);
        Assert.Contains("outdated", headline!);
        Assert.Contains("IModuleSettingsJson", headline);
        Assert.Contains(ModuleLoadDiagnostics.ContractAssemblyName, headline);
    }

    /// <summary>
    /// The contract check keys off a namespace string, so it has to keep tracking where the contract
    /// types actually live. If the contract moves namespace, this fails instead of the diagnostics
    /// silently going blind on real mismatches.
    /// </summary>
    [Fact]
    public void ContractRootNamespace_StillCoversTheContractTypes()
    {
        string[] contractNamespaces =
        [
            typeof(IKaeoModule).Namespace ?? string.Empty,
            typeof(IModuleSettingsJson).Namespace ?? string.Empty,
        ];

        foreach (string ns in contractNamespaces)
            Assert.StartsWith(ModuleLoadDiagnostics.ContractRootNamespace, ns);
    }

    /// <summary>
    /// A missing type from some unrelated assembly is not a contract mismatch, so it must not be
    /// reported as an outdated module.
    /// </summary>
    [Fact]
    public void MissingTypeFromAnotherAssembly_IsNotBlamedOnTheContract()
    {
        TypeLoadException ex = TypeLoadExceptionFor(
            "Newtonsoft.Json.Linq.JObject",
            "Newtonsoft.Json, Version=13.0.0.0, Culture=neutral, PublicKeyToken=null");

        Assert.Null(ModuleLoadDiagnostics.ExplainHeadline(Label, ex));
    }

    /// <summary>
    /// The runtime only fills in <see cref="TypeLoadException.TypeName"/> on the exceptions it
    /// throws itself, so a test has to set the backing field to look like one.
    /// </summary>
    private static TypeLoadException TypeLoadExceptionFor(string typeName, string assemblyName)
    {
        var ex = new TypeLoadException($"Could not load type '{typeName}' from assembly '{assemblyName}'.");
        typeof(TypeLoadException)
            .GetField("_className", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(ex, typeName);
        return ex;
    }

    [Fact]
    public void MissingContractMember_SaysItWasBuiltAgainstADifferentProxy()
    {
        string? headline = ModuleLoadDiagnostics.ExplainHeadline(
            Label,
            new MissingMethodException("Kaeo LLM Proxy Core", "Kaeo.LlmProxy.Core.Modules.IKaeoModule.NewMethod"));

        Assert.NotNull(headline);
        Assert.Contains("different version of the proxy", headline!);
    }

    /// <summary>
    /// A module that hangs during initialization is abandoned rather than allowed to wedge startup;
    /// the log has to say the proxy is still fine without it.
    /// </summary>
    [Fact]
    public void Timeout_SaysTheProxyContinuesWithoutTheModule()
    {
        string? headline = ModuleLoadDiagnostics.ExplainHeadline(Label, new TimeoutException("initialization timed out"));

        Assert.NotNull(headline);
        Assert.Contains("proxy continues to run without it", headline!);
    }

    /// <summary>
    /// Anything that is not a recognisable incompatibility keeps its own message; inventing an
    /// explanation would send the operator chasing a version mismatch that is not there.
    /// </summary>
    [Fact]
    public void UnrelatedFailure_GetsNoInventedExplanation()
    {
        Assert.Null(ModuleLoadDiagnostics.ExplainHeadline(Label, new InvalidOperationException("the module threw from Initialize")));
    }

    /// <summary>
    /// The loader wraps failures, so the explanation has to come from the root cause rather than
    /// from the wrapper that carries no useful type information.
    /// </summary>
    [Fact]
    public void WrappedFailure_IsExplainedFromTheInnerException()
    {
        var ex = new InvalidOperationException("Module load failed.",
            new FileNotFoundException("could not load", "System.Runtime, Version=99.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a"));

        string? headline = ModuleLoadDiagnostics.ExplainHeadline(Label, ex);

        Assert.NotNull(headline);
        Assert.Contains(".NET 99", headline!);
    }

    [Fact]
    public void Contract_AgreeingWithTheHostIsSilent()
    {
        Version host = new(11, 0, 0, 0);

        Assert.Null(ModuleLoadDiagnostics.CompareContract(Label, host, host, out bool fatal));
        Assert.False(fatal);
    }

    /// <summary>
    /// A module that does not reference the contract assembly at all is not a version problem; the
    /// type scan reports that more precisely, so the contract check stays quiet.
    /// </summary>
    [Fact]
    public void Contract_MissingReferenceIsSilent()
    {
        Assert.Null(ModuleLoadDiagnostics.CompareContract(Label, new Version(11, 0, 0, 0), null, out bool fatal));
        Assert.False(fatal);
    }

    /// <summary>
    /// A module built against a newer contract needs host APIs this build does not have. It cannot
    /// work, so the caller fails the load rather than starting a half-broken module.
    /// </summary>
    [Fact]
    public void Contract_NewerThanTheHostIsFatal()
    {
        string? note = ModuleLoadDiagnostics.CompareContract(Label, new Version(11, 0, 0, 0), new Version(12, 0, 0, 0), out bool fatal);

        Assert.True(fatal);
        Assert.NotNull(note);
        Assert.Contains("v12.0.0.0", note!);
        Assert.Contains("v11.0.0.0", note);
    }

    /// <summary>
    /// The reverse case may still be binary compatible, so it is a warning only. Blocking it would
    /// disable modules that work fine and push operators into rebuilding packages they do not need
    /// to rebuild.
    /// </summary>
    [Fact]
    public void Contract_OlderThanTheHostWarnsButDoesNotBlock()
    {
        string? note = ModuleLoadDiagnostics.CompareContract(Label, new Version(11, 0, 0, 0), new Version(10, 0, 0, 0), out bool fatal);

        Assert.False(fatal);
        Assert.NotNull(note);
        Assert.Contains("loaded anyway", note!);
    }

    /// <summary>
    /// Every shipped module is compiled against this build's contract, so none of them may be
    /// reported as incompatible. A failure here means the packer and the host disagree on versions.
    /// </summary>
    [Fact]
    public void ShippedModules_ReferenceTheContractThisHostShips()
    {
        Version host = typeof(IKaeoModule).Assembly.GetName().Version!;
        Assembly[] shipped =
        [
            typeof(WebSearchModule).Assembly,
            typeof(SshModule).Assembly,
            typeof(ChatInterfaceModule).Assembly,
            typeof(CodeVectorModule).Assembly,
            typeof(TeamCityModule).Assembly,
            typeof(WebBrowsingModule).Assembly,
        ];

        foreach (Assembly assembly in shipped)
        {
            Version? referenced = ModuleLoadDiagnostics.ReferencedContractVersion(assembly);
            Assert.NotNull(referenced);
            Assert.Equal(host, referenced!);
            Assert.Null(ModuleLoadDiagnostics.CheckContract(assembly, assembly.GetName().Name!, out bool fatal));
            Assert.False(fatal);
        }
    }
}
