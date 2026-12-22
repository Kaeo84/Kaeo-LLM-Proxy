using Kaeo.LlmProxy.Core.Models;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Web;

/// <summary>
/// The dashboard hands its address to a browser, so a wildcard bind must never leak into the URL.
/// "0.0.0.0" and "::" mean "listen everywhere", not "go here"; resolving them to localhost is what
/// keeps the tray menu's Open Web Dashboard link and the Windows dashboard URL clickable.
/// </summary>
public sealed class DashboardUrlHostTests
{
    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("[::]")]
    [InlineData("*")]
    [InlineData("+")]
    [InlineData("any")]
    [InlineData("ANY")]
    [InlineData("")]
    [InlineData("   ")]
    public void ResolveBrowsableHost_MapsWildcardBindsToLocalhost(string? address)
        => Assert.Equal("localhost", NetworkingHelpers.ResolveBrowsableHost(address));

    [Fact]
    public void ResolveBrowsableHost_TreatsNullAsLocalhost()
        => Assert.Equal("localhost", NetworkingHelpers.ResolveBrowsableHost(null));

    [Theory]
    [InlineData("localhost")]
    [InlineData("LocalHost")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.5")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    public void ResolveBrowsableHost_MapsLoopbackToLocalhost(string address)
        => Assert.Equal("localhost", NetworkingHelpers.ResolveBrowsableHost(address));

    [Theory]
    [InlineData("192.168.1.50", "192.168.1.50")]
    [InlineData("  10.0.0.7  ", "10.0.0.7")]
    [InlineData("proxy.internal", "proxy.internal")]
    [InlineData("fe80::1", "[fe80::1]")]
    [InlineData("[fe80::1]", "[fe80::1]")]
    public void ResolveBrowsableHost_KeepsAConcreteAddressBrowsable(string address, string expected)
        => Assert.Equal(expected, NetworkingHelpers.ResolveBrowsableHost(address));

    [Theory]
    [InlineData("0.0.0.0", 8081)]
    [InlineData("::", 8081)]
    [InlineData("192.168.1.50", 8081)]
    public void ResolvedHost_AlwaysProducesAWellFormedUrl(string address, int port)
    {
        string url = $"http://{NetworkingHelpers.ResolveBrowsableHost(address)}:{port}";

        Assert.True(Uri.TryCreate(url, UriKind.Absolute, out Uri? uri));
        Assert.NotEqual("0.0.0.0", uri!.Host);
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("[::]")]
    [InlineData("*")]
    [InlineData("+")]
    [InlineData("any")]
    [InlineData("")]
    [InlineData(null)]
    public void IsWildcardBind_RecognisesEveryInterfaceBinds(string? address)
        => Assert.True(NetworkingHelpers.IsWildcardBind(address));

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("192.168.1.50")]
    [InlineData("proxy.internal")]
    public void IsWildcardBind_RejectsAddressesThatNameOneInterface(string address)
        => Assert.False(NetworkingHelpers.IsWildcardBind(address));

    [Fact]
    public void DescribeOpenableUrl_KeepsAConcreteBindAsTheUrlItNames()
        => Assert.Equal("http://192.168.1.50:11435",
            NetworkingHelpers.DescribeOpenableUrl("http", "192.168.1.50", 11435));

    [Fact]
    public void DescribeOpenableUrl_KeepsLoopbackBindsUnadorned()
    {
        // Nothing to substitute: a loopback bind really is only this machine, so appending
        // "from another use <this machine>" would point at an address that cannot work.
        string url = NetworkingHelpers.DescribeOpenableUrl("http", "localhost", 11435);
        Assert.Equal("http://localhost:11435", url);
        Assert.DoesNotContain("<", url);
    }

    [Fact]
    public void DescribeOpenableUrl_NamesThePortForRemoteCallers_OnAWildcardBind()
    {
        // The container case. Reporting only "http://localhost:11435" sends a remote operator to an
        // address that cannot reach the listener, which is what made first-run setup look broken.
        string url = NetworkingHelpers.DescribeOpenableUrl("http", "0.0.0.0", 11435);

        Assert.StartsWith("http://localhost:11435", url);
        Assert.Contains("http://<this machine's address>:11435", url);
    }

    [Fact]
    public void DescribeOpenableUrl_StillParsesAsALinkWhenTheBindIsConcrete()
    {
        // The tray menu navigates on Url, not DisplayUrl; assert the two stay distinguishable so a
        // wildcard hint can never be handed to Process.Start.
        Assert.Contains("<", NetworkingHelpers.DescribeOpenableUrl("http", "0.0.0.0", 11435));
        Assert.DoesNotContain("<", $"http://{NetworkingHelpers.ResolveBrowsableHost("0.0.0.0")}:11435");
    }
}