using Kaeo.LlmProxy.Services.Mcp;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Origin validation for the built-in MCP server. A loopback bind keeps the strict MCP-spec rule
/// (loopback origins only). A deliberately exposed bind must still accept a browser on another
/// machine — otherwise the Scalar GUI and any web MCP client get a 403 on every request while the
/// dashboard reports the server as running — but only for same-origin requests, so DNS rebinding
/// remains blocked.
/// </summary>
public sealed class McpOriginValidationTests
{
    private const bool Loopback = true;
    private const bool Exposed = false;

    [Theory]
    // Loopback binds: only loopback origins, whatever the Host header says.
    [InlineData("http://localhost:8388", "localhost:8388", Loopback, true)]
    [InlineData("http://127.0.0.1:8388", "localhost:8388", Loopback, true)]
    [InlineData("http://[::1]:8388", "[::1]:8388", Loopback, true)]
    [InlineData("http://localhost:8388", "evil.example", Loopback, true)]
    [InlineData("http://evil.example", "localhost:8388", Loopback, false)]
    [InlineData("http://serve3r:8388", "serve3r:8388", Loopback, false)]
    [InlineData("http://192.168.101.216:8388", "192.168.101.216:8388", Loopback, false)]
    // Exposed binds: same-origin browser traffic is legitimate.
    [InlineData("http://serve3r:8388", "serve3r:8388", Exposed, true)]
    [InlineData("http://SERVE3R:8388", "serve3r:8388", Exposed, true)]
    [InlineData("http://192.168.101.216:8388", "192.168.101.216:8388", Exposed, true)]
    [InlineData("http://[fd00::5]:8388", "[fd00::5]:8388", Exposed, true)]
    [InlineData("http://serve3r", "serve3r", Exposed, true)]
    [InlineData("http://serve3r:80", "serve3r", Exposed, true)]
    [InlineData("http://localhost:8388", "serve3r:8388", Exposed, true)]
    // Exposed binds: anything that is not the authority the client addressed is still refused.
    [InlineData("http://evil.example", "serve3r:8388", Exposed, false)]
    [InlineData("http://serve3r:8388", "serve3r:9000", Exposed, false)]
    [InlineData("http://serve3r:8388", "localhost:8388", Exposed, false)]
    [InlineData("http://serve3r:8388", null, Exposed, false)]
    [InlineData("http://serve3r:8388", "", Exposed, false)]
    [InlineData("http://[fd00::5]:8388", "fd00::5", Exposed, false)]
    // Malformed origins are refused on every bind.
    [InlineData("null", "serve3r:8388", Exposed, false)]
    [InlineData("null", "localhost:8388", Loopback, false)]
    [InlineData("ftp://localhost:8388", "localhost:8388", Loopback, false)]
    [InlineData("not-a-uri", "localhost:8388", Loopback, false)]
    public void IsAllowedOrigin_accepts_only_expected_origins(string origin, string? hostHeader, bool loopbackBind, bool expected)
        => Assert.Equal(expected, McpServerHost.IsAllowedOrigin(origin, hostHeader, loopbackBind));
}
