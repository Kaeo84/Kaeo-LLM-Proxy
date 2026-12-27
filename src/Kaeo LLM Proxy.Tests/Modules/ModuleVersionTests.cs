using System.Reflection;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Module.ChatInterface;
using Kaeo.LlmProxy.Module.CodeVector;
using Kaeo.LlmProxy.Module.Ssh;
using Kaeo.LlmProxy.Module.TeamCity;
using Kaeo.LlmProxy.Module.WebBrowsing;
using Kaeo.LlmProxy.Module.WebSearch;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Modules;

/// <summary>
/// The version the Modules list shows is the only way an operator can tell which build of a module
/// they are actually running. It has to be the number the build stamped — which is also the number
/// written into the <c>.kaeomod</c> manifest — and not a constant frozen in source.
/// </summary>
public class ModuleVersionTests
{
    public static TheoryData<string, Func<IKaeoModule>> AllModules => new()
    {
        { "web search", () => new WebSearchModule() },
        { "ssh", () => new SshModule() },
        { "chat interface", () => new ChatInterfaceModule() },
        { "code vector store", () => new CodeVectorModule() },
        { "teamcity", () => new TeamCityModule() },
        { "web browsing", () => new WebBrowsingModule() },
    };

    [Theory]
    [MemberData(nameof(AllModules))]
    public void EveryModule_ReportsItsOwnAssemblyVersion(string name, Func<IKaeoModule> factory)
    {
        IKaeoModule module = factory();

        Assert.Equal(StampedVersion(module.GetType().Assembly), module.Version);
    }

    /// <summary>
    /// A four-part version is what carries the incrementing build field. A bare "1.0.0" means the
    /// module fell back to its declared constant, so every release would look identical.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllModules))]
    public void EveryModule_VersionCarriesTheBuildField(string name, Func<IKaeoModule> factory)
    {
        IKaeoModule module = factory();

        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", module.Version);
    }

    /// <summary>
    /// The packer derives the manifest version from <see cref="AssemblyName"/> while the host shows
    /// <see cref="ModuleVersion"/>. They must agree, or the dashboard would list a module under one
    /// number and the package it came from under another.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllModules))]
    public void ReportedVersion_MatchesWhatThePackerWritesIntoTheManifest(string name, Func<IKaeoModule> factory)
    {
        IKaeoModule module = factory();
        string? packed = AssemblyName.GetAssemblyName(module.GetType().Assembly.Location).Version?.ToString();

        Assert.NotNull(packed);
        Assert.Equal(packed!, module.Version);
    }

    [Fact]
    public void Of_PrefersTheStampedInformationalVersion()
    {
        Assert.Equal("1.0.0.65", ModuleVersion.Of("1.0.0.65+abcdef0123456789", "1.0.0.65", "1.0.0"));
    }

    [Fact]
    public void Of_FallsBackToTheAssemblyVersionWhenThereIsNoInformationalVersion()
    {
        Assert.Equal("1.0.0.65", ModuleVersion.Of(null, "1.0.0.65", "1.0.0"));
    }

    /// <summary>
    /// An unstamped assembly reports 1.0.0.0, which would make every build of every module look
    /// identical. The version the module declares in source is the better answer.
    /// </summary>
    [Theory]
    [InlineData(null, "1.0.0.0")]
    [InlineData("1.0.0", "1.0.0.0")]
    [InlineData(null, "0.0.0.0")]
    [InlineData("", "")]
    public void Of_IgnoresPlaceholderVersions(string? informational, string? assemblyVersion)
    {
        Assert.Equal("2.3.4", ModuleVersion.Of(informational, assemblyVersion, "2.3.4"));
    }

    /// <summary>
    /// Nothing usable at all still has to produce a label — an empty cell in the Modules list is
    /// worse than a version the module declared.
    /// </summary>
    [Fact]
    public void Of_KeepsThePlaceholderRatherThanReturningNothing()
    {
        Assert.Equal("1.0.0.0", ModuleVersion.Of(null, "1.0.0.0", ""));
    }

    /// <summary>
    /// The informational version the build stamped, with the source revision the SDK appends after
    /// '+' removed — the same normalisation <see cref="ModuleVersion"/> performs.
    /// </summary>
    private static string StampedVersion(Assembly assembly)
    {
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        int plus = informational?.IndexOf('+', StringComparison.Ordinal) ?? -1;
        if (plus > 0)
            informational = informational![..plus];

        return string.IsNullOrWhiteSpace(informational)
            ? assembly.GetName().Version?.ToString() ?? "unknown"
            : informational!;
    }
}
