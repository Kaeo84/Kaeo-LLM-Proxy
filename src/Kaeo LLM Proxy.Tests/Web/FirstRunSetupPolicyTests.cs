using System.Net;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Web;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Web;

/// <summary>
/// Pins the first-run setup guard. On a desktop it must stay loopback-only, because a fresh
/// instance exposed on a network would otherwise be claimable by whoever reaches it first. In a
/// container that same rule is fatal: nothing arriving at a published port is loopback, so the
/// setup screen the image ships could never create its first administrator and the whole web UI
/// was unreachable in practice. The two requirements are reconciled by detection plus an override,
/// and the window is closed by the endpoint's 409 once any login exists.
/// </summary>
[Collection("ProcessEnvironment")]
public sealed class FirstRunSetupPolicyTests
{
    private const string ContainerVariable = "DOTNET_RUNNING_IN_CONTAINER";

    private static bool AllowedFrom(string? remoteIp, bool loopback, bool? configured, bool inContainer)
        => DashboardAuth.FirstRunSetupAllowed(loopback, configured, inContainer);

    [Fact]
    public void FirstRunSetupAllowed_LoopbackQualifiesRegardlessOfDetection()
    {
        Assert.True(AllowedFrom(null, loopback: true, configured: null, inContainer: false));
        Assert.True(AllowedFrom(null, loopback: true, configured: false, inContainer: false));
    }

    [Fact]
    public void FirstRunSetupAllowed_ExplicitOverrideBeatsContainerDetection()
    {
        // Off, on a machine that looks like a container: the operator said no, so no.
        Assert.False(AllowedFrom(null, loopback: false, configured: false, inContainer: true));
        // On, on a bare-metal host: the operator said yes, so yes.
        Assert.True(AllowedFrom(null, loopback: false, configured: true, inContainer: false));
    }

    [Fact]
    public void FirstRunSetupAllowed_DetectionDecidesOnlyWhenNothingIsConfigured()
    {
        Assert.True(AllowedFrom(null, loopback: false, configured: null, inContainer: true));
        Assert.False(AllowedFrom(null, loopback: false, configured: null, inContainer: false));
    }

    [Fact]
    public void IsFirstRunSetupAllowed_RejectsRemoteCallers_OnAPlainHost()
    {
        // The bridge gateway address a container's published port presents is not loopback.
        Assert.False(DashboardAuth.IsRequestLoopback(ContextFrom("172.17.0.1")));
        Assert.True(DashboardAuth.IsRequestLoopback(ContextFrom("127.0.0.1")));
        // An address the server could not determine is treated as local, as it always has been.
        Assert.True(DashboardAuth.IsRequestLoopback(new DefaultHttpContext()));
    }

    [Fact]
    public void AllowRemoteFirstRunSetup_TracksContainerDetectionAtReadTime()
    {
        // Regression: this used to be a static initializer reading a property declared below it,
        // so it captured RunningInContainer before that field had been initialised and was always
        // false. Every container therefore kept the loopback-only rule and its own setup screen
        // returned 403. Reading the flag after the type is initialised is what makes detection
        // observable here at all.
        string? original = Environment.GetEnvironmentVariable(ContainerVariable);
        try
        {
            Environment.SetEnvironmentVariable(ContainerVariable, "true");
            Assert.True(DashboardAuth.RunningInContainer);
            if (EnvironmentSettings.AllowRemoteFirstRunSetup is null)
                Assert.True(DashboardAuth.AllowRemoteFirstRunSetup);

            Environment.SetEnvironmentVariable(ContainerVariable, "false");
            Assert.False(DashboardAuth.RunningInContainer);
            if (EnvironmentSettings.AllowRemoteFirstRunSetup is null)
                Assert.False(DashboardAuth.AllowRemoteFirstRunSetup);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ContainerVariable, original);
        }
    }

    [Fact]
    public void IsFirstRunSetupAllowed_ServesRemoteCallers_WhenContainerIsDetected()
    {
        string? original = Environment.GetEnvironmentVariable(ContainerVariable);
        try
        {
            Environment.SetEnvironmentVariable(ContainerVariable, "true");
            if (EnvironmentSettings.AllowRemoteFirstRunSetup is not null)
                return; // An explicit override in the test environment outranks detection by design.

            DefaultHttpContext remote = ContextFrom("172.17.0.1");
            Assert.True(DashboardAuth.IsFirstRunSetupAllowed(remote));

            Environment.SetEnvironmentVariable(ContainerVariable, "false");
            Assert.False(DashboardAuth.IsFirstRunSetupAllowed(remote));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ContainerVariable, original);
        }
    }

    private static DefaultHttpContext ContextFrom(string ip) => new()
    {
        Connection = { RemoteIpAddress = IPAddress.Parse(ip) },
    };
}
