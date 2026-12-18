using System.Text.Json;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services;
using Kaeo.LlmProxy.Services.Translation;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Verifies that the <c>EnableIncludeUsage</c> setting injects
/// <c>stream_options.include_usage: true</c> into the upstream-bound request so the upstream
/// reports real token counts (e.g. LM Studio).
/// </summary>
public class EnableIncludeUsageTests
{
    private static AppSettings CreateSettings(bool enableIncludeUsage = false)
    {
        AppSettings settings = new()
        {
            EnableIncludeUsage = enableIncludeUsage,
        };
        settings.ModelMappings.Add(new ModelMapping
        {
            ProxyName = "test-model",
            ModelName = "upstream-model",
            UpstreamUrl = "http://localhost:8080",
            EnableCopilotCompatibility = true,
        });
        return settings;
    }

    private static string Normalize(string json, AppSettings settings)
    {
        RequestLog log = new();
        return OllamaProxyHandler.NormalizeRequestBody(
            json,
            settings,
            log,
            shouldApplyThinkingCompatibility: null,
            out _);
    }

    [Fact]
    public void EnableIncludeUsageOff_LeavesBodyUnchanged()
    {
        string result = Normalize(
            """{"model":"test-model","messages":[{"role":"user","content":"hi"}]}""",
            CreateSettings(enableIncludeUsage: false));

        JsonElement root = JsonDocument.Parse(result).RootElement;
        Assert.False(root.TryGetProperty("stream_options", out _));
    }

    [Fact]
    public void EnableIncludeUsageOn_InjectsStreamOptionsIncludeUsage()
    {
        string result = Normalize(
            """{"model":"test-model","messages":[{"role":"user","content":"hi"}]}""",
            CreateSettings(enableIncludeUsage: true));

        JsonElement root = JsonDocument.Parse(result).RootElement;
        Assert.Equal("upstream-model", root.GetProperty("model").GetString());
        Assert.True(root.TryGetProperty("stream_options", out JsonElement streamOptions));
        Assert.True(streamOptions.GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public void EnableIncludeUsageOn_ReplacesClientStreamOptionsBlock()
    {
        string result = Normalize(
            """{"model":"test-model","messages":[{"role":"user","content":"hi"}],"stream_options":{"include_usage":false}}""",
            CreateSettings(enableIncludeUsage: true));

        JsonElement root = JsonDocument.Parse(result).RootElement;
        Assert.True(root.TryGetProperty("stream_options", out JsonElement streamOptions));
        Assert.True(streamOptions.GetProperty("include_usage").GetBoolean());
    }
}
