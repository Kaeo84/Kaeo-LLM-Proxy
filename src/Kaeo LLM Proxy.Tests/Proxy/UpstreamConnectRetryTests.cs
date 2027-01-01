using System.Net.Sockets;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Proxy;

/// <summary>
/// Pins which upstream failures the connect-retry loop in SendUpstreamAsync may replay. A retry is
/// only safe when the request never reached the server; replaying a request that was already written
/// could run a generation twice.
/// </summary>
public sealed class UpstreamConnectRetryTests
{
    [Fact]
    public void ConnectionRefused_IsRetryable()
    {
        HttpRequestException ex = new(
            "Connection refused (192.168.101.253:8000)", new SocketException((int)SocketError.ConnectionRefused));

        Assert.True(OllamaProxyHandler.IsConnectFailure(ex));
    }

    [Theory]
    [InlineData(SocketError.HostUnreachable)]
    [InlineData(SocketError.NetworkUnreachable)]
    [InlineData(SocketError.NetworkDown)]
    public void PreConnectSocketErrors_AreRetryable(SocketError code)
    {
        HttpRequestException ex = new("unreachable", new SocketException((int)code));

        Assert.True(OllamaProxyHandler.IsConnectFailure(ex));
    }

    [Fact]
    public void ConnectionResetAfterSend_IsNotRetryable()
    {
        // The request bytes may already have reached the upstream; replaying could double-generate.
        HttpRequestException ex = new(
            "The response ended prematurely.", new SocketException((int)SocketError.ConnectionReset));

        Assert.False(OllamaProxyHandler.IsConnectFailure(ex));
    }

    [Fact]
    public void Timeout_IsNotRetryable()
    {
        HttpRequestException ex = new("timed out", new SocketException((int)SocketError.TimedOut));

        Assert.False(OllamaProxyHandler.IsConnectFailure(ex));
    }

    [Fact]
    public void NonSocketInnerException_IsNotRetryable()
    {
        HttpRequestException ex = new("wrapped", new InvalidOperationException("something else"));

        Assert.False(OllamaProxyHandler.IsConnectFailure(ex));
    }

    [Fact]
    public void ModelMapping_DefaultsGiveTwoRetriesWithOneSecondBackoff()
    {
        ModelMapping mapping = new();

        Assert.Equal(2, mapping.UpstreamConnectRetries);
        Assert.Equal(1000, mapping.UpstreamConnectRetryBackoffMs);
    }

    [Fact]
    public void Normalize_ClampsRetriesAndRestoresBackoffDefault()
    {
        AppSettings settings = new();
        settings.ModelMappings.Add(new ModelMapping
        {
            ProxyName = "m",
            UpstreamConnectRetries = 99,
            UpstreamConnectRetryBackoffMs = -5,
        });

        settings.Normalize();

        ModelMapping mapping = Assert.Single(settings.ModelMappings);
        Assert.Equal(5, mapping.UpstreamConnectRetries);
        Assert.Equal(1000, mapping.UpstreamConnectRetryBackoffMs);
    }

    [Fact]
    public void Normalize_KeepsRetryDisabled()
    {
        AppSettings settings = new();
        settings.ModelMappings.Add(new ModelMapping { ProxyName = "m", UpstreamConnectRetries = 0 });

        settings.Normalize();

        ModelMapping mapping = Assert.Single(settings.ModelMappings);
        Assert.Equal(0, mapping.UpstreamConnectRetries);
    }
}
