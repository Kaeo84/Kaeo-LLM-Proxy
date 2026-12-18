using System.Text.Json;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services;
using Kaeo.LlmProxy.Services.Translation;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Verifies that the <c>EnableIncludeUsage</c> setting injects
/// <c>stream_options.include_usage: true</c> into the upstream-bound request so the upstream
/// reports real token counts (e.g. LM Studio). The global setting is the master switch; a
/// mapping's per-model flag opts a single model in when the global setting is off.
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

    [Fact]
    public void PerModelFlagOn_InjectsWhenGlobalOff()
    {
        AppSettings settings = CreateSettings(enableIncludeUsage: false);
        settings.ModelMappings[0].EnableIncludeUsage = true;

        string result = Normalize(
            """{"model":"test-model","messages":[{"role":"user","content":"hi"}]}""",
            settings);

        JsonElement root = JsonDocument.Parse(result).RootElement;
        Assert.Equal("upstream-model", root.GetProperty("model").GetString());
        Assert.True(root.TryGetProperty("stream_options", out JsonElement streamOptions));
        Assert.True(streamOptions.GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public void PerModelFlagOn_ReplacesClientStreamOptionsBlock()
    {
        AppSettings settings = CreateSettings(enableIncludeUsage: false);
        settings.ModelMappings[0].EnableIncludeUsage = true;

        string result = Normalize(
            """{"model":"test-model","messages":[{"role":"user","content":"hi"}],"stream_options":{"include_usage":false}}""",
            settings);

        JsonElement root = JsonDocument.Parse(result).RootElement;
        Assert.True(root.TryGetProperty("stream_options", out JsonElement streamOptions));
        Assert.True(streamOptions.GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public void GlobalOn_StillInjectsWhenMappingFlagOff()
    {
        // The global setting stays the master switch: a mapping that never opted in still gets
        // the injection, so turning the global setting on cannot silently regress existing models.
        AppSettings settings = CreateSettings(enableIncludeUsage: true);
        Assert.False(settings.ModelMappings[0].EnableIncludeUsage);

        string result = Normalize(
            """{"model":"test-model","messages":[{"role":"user","content":"hi"}]}""",
            settings);

        JsonElement root = JsonDocument.Parse(result).RootElement;
        Assert.True(root.TryGetProperty("stream_options", out JsonElement streamOptions));
        Assert.True(streamOptions.GetProperty("include_usage").GetBoolean());
    }

    [Fact]
    public void PerModelFlagOn_DoesNotAffectOtherMappings()
    {
        AppSettings settings = CreateSettings(enableIncludeUsage: false);
        settings.ModelMappings[0].EnableIncludeUsage = true;
        settings.ModelMappings.Add(new ModelMapping
        {
            ProxyName = "other-model",
            ModelName = "other-upstream",
            UpstreamUrl = "http://localhost:8080",
            EnableCopilotCompatibility = true,
        });

        string result = Normalize(
            """{"model":"other-model","messages":[{"role":"user","content":"hi"}]}""",
            settings);

        JsonElement root = JsonDocument.Parse(result).RootElement;
        Assert.Equal("other-upstream", root.GetProperty("model").GetString());
        Assert.False(root.TryGetProperty("stream_options", out _));
    }
}
