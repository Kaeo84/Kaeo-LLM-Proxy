using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Verifies that <see cref="OllamaProxyHandler.RedactSensitiveJsonFields"/> keeps the logged
/// request body identical to what the client actually sent (formatting, key order, and any
/// client-supplied fields such as <c>reasoning_effort</c>), while still redacting only the
/// values of sensitive fields.
/// </summary>
public class RequestBodyRedactionTests
{
    [Fact]
    public void CleanBodyIsReturnedVerbatim()
    {
        // Pretty-printed, with a client-supplied reasoning_effort — the exact shape a client
        // app produces. None of these are sensitive, so the string must be returned unchanged.
        string body = """
            {
              "model": "test-model",
              "messages": [
                { "role": "system", "content": "You are a helpful assistant." },
                { "role": "user", "content": "Hello" }
              ],
              "stream": false,
              "reasoning_effort": "high"
            }
            """;

        string result = OllamaProxyHandler.RedactSensitiveJsonFields(body);

        Assert.Equal(body, result);
    }

    [Fact]
    public void SensitiveFieldsAreRedactedWithSurroundingTextPreserved()
    {
        string body = """
            {
              "model": "test-model",
              "authorization": "Bearer secret-value",
              "nested": {
                "token": "abc123",
                "content": "keep me"
              },
              "stream": false
            }
            """;

        string result = OllamaProxyHandler.RedactSensitiveJsonFields(body);

        // Sensitive values replaced...
        Assert.Contains("\"authorization\": \"[REDACTED]\"", result);
        Assert.Contains("\"token\": \"[REDACTED]\"", result);
        // ...while everything else (including nested non-sensitive fields) stays verbatim.
        Assert.Contains("\"content\": \"keep me\"", result);
        Assert.Contains("\"stream\": false", result);
        Assert.DoesNotContain("secret-value", result);
        Assert.DoesNotContain("abc123", result);
    }

    [Fact]
    public void NestedSensitiveObjectValuesAreRedacted()
    {
        string body = """
            { "headers": { "authorization": "Bearer xyz" } }
            """;

        string result = OllamaProxyHandler.RedactSensitiveJsonFields(body);

        Assert.Contains("\"headers\": { \"authorization\": \"[REDACTED]\" }", result);
        Assert.DoesNotContain("xyz", result);
    }

    [Fact]
    public void InvalidJsonIsReturnedUnchanged()
    {
        const string body = "{ not valid json }";

        string result = OllamaProxyHandler.RedactSensitiveJsonFields(body);

        Assert.Equal(body, result);
    }

    [Fact]
    public void BlankBodyIsReturnedUnchanged()
    {
        Assert.Equal(string.Empty, OllamaProxyHandler.RedactSensitiveJsonFields(string.Empty));
        Assert.Equal("   ", OllamaProxyHandler.RedactSensitiveJsonFields("   "));
    }

    [Fact]
    public void MappedModelWithoutRedactionLogsTheReadableBody()
    {
        // The regression that made capture look broken: whole-body masking used to default to on, so
        // an operator who turned CollectRequestDetails on stored only a marker. Capture must yield
        // the actual prompt for a default mapping.
        AppSettings settings = new();
        settings.ModelMappings.Add(new ModelMapping { ProxyName = "gpt-mini", ModelName = "gpt-mini" });
        string body = """{ "model": "gpt-mini", "prompt": "what is the capital of France?" }""";

        string result = OllamaProxyHandler.RedactRequestBodyForLog(settings, body, "gpt-mini");

        Assert.DoesNotContain(OllamaProxyHandler.RedactedBodyText, result);
        Assert.Contains("capital of France", result);
    }

    [Fact]
    public void UnmappedModelFallsBackToFieldRedactionInsteadOfMaskingTheBody()
    {
        // A model with no mapping has no opt-in to consult, so it must not inherit one.
        AppSettings settings = new();
        string body = """{ "model": "unknown", "messages": [{ "role": "user", "content": "hello there" }] }""";

        string result = OllamaProxyHandler.RedactRequestBodyForLog(settings, body, "unknown");

        Assert.DoesNotContain(OllamaProxyHandler.RedactedBodyText, result);
        Assert.Contains("hello there", result);
    }

    [Fact]
    public void CredentialsStayMaskedEvenWhenBodyRedactionIsOff()
    {
        AppSettings settings = new();
        settings.ModelMappings.Add(new ModelMapping { ProxyName = "gpt-mini", ModelName = "gpt-mini" });
        string body = """{ "model": "gpt-mini", "authorization": "sk-should-not-be-logged", "prompt": "hi" }""";

        string result = OllamaProxyHandler.RedactRequestBodyForLog(settings, body, "gpt-mini");

        Assert.DoesNotContain("sk-should-not-be-logged", result);
        Assert.Contains("\"authorization\": \"[REDACTED]\"", result);
        Assert.Contains("\"prompt\": \"hi\"", result);
    }

    [Fact]
    public void OptInRedactionStillReplacesTheWholeBody()
    {
        AppSettings settings = new();
        settings.ModelMappings.Add(new ModelMapping
        {
            ProxyName = "private-model",
            ModelName = "private-model",
            RedactRequestBodies = true,
        });

        string result = OllamaProxyHandler.RedactRequestBodyForLog(
            settings, """{ "model": "private-model", "prompt": "secret" }""", "private-model");

        Assert.Equal(OllamaProxyHandler.RedactedBodyText, result);
    }

    [Fact]
    public void UnmappedRequestBodiesMaskCredentialsButStayReadable()
    {
        string result = OllamaProxyHandler.RedactUnmappedRequestBodyForLog(
            """{ "path": "/api/x", "api_key": "sk-secret", "note": "diagnosable" }""");

        Assert.DoesNotContain("sk-secret", result);
        Assert.Contains("diagnosable", result);
    }
}
