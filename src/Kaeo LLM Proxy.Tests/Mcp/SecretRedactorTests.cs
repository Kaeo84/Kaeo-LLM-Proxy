using Kaeo.LlmProxy.Services.Mcp;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Mcp;

/// <summary>
/// The request log stores module activity verbatim unless this redactor catches it. Chat
/// webhook URLs are credentials carried in the URL itself, so a bare URL echoed back in an
/// exception message must not survive into the persisted log.
/// </summary>
public sealed class SecretRedactorTests
{
    [Theory]
    [InlineData("HTTP 400 from https://hooks.slack.com/services/T1/B1/abcDEFghiJKLmnoPQRstu: bad")]
    [InlineData("failed: https://myorg.webhook.office.com/webhookb2/g@t/IncomingWebhook/c1/ten")]
    [InlineData("failed: https://discord.com/api/webhooks/1234567890/AbCdEfGhIjKlMnOpQrStUvWx")]
    [InlineData("failed: https://chat.googleapis.com/v1/spaces/AAA/messages?key=AIzaSyDEADBEEF1234&token=9")]
    public void Redact_MasksWebhookUrls(string text)
    {
        string redacted = SecretRedactor.Redact(text)!;

        Assert.DoesNotContain("https://", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("***REDACTED***", redacted);
    }

    [Fact]
    public void Redact_KeepsSurroundingDiagnosticText()
    {
        string redacted = SecretRedactor.Redact(
            "HTTP 404 from https://discord.com/api/webhooks/12/AbCdEfGhIjKlMnOpQr failed")!;

        Assert.StartsWith("HTTP 404 from ", redacted);
        Assert.EndsWith(" failed", redacted);
    }

    [Theory]
    [InlineData(@"{""api_key"":""super-secret-value""}", "super-secret-value")]
    [InlineData(@"{""Authorization"":""Bearer abc123xyz""}", "Bearer abc123xyz")]
    [InlineData(@"{""connection_string"":""Server=x;Pwd=y""}", "Server=x;Pwd=y")]
    [InlineData(@"{""nested"":{""access_token"":""tok-9f2c1a4b""}}", "tok-9f2c1a4b")]
    public void Redact_StillMasksSensitiveJsonFields(string body, string secret)
    {
        string redacted = SecretRedactor.Redact(body)!;

        Assert.DoesNotContain(secret, redacted);
        Assert.Contains("***REDACTED***", redacted);
    }

    [Fact]
    public void Redact_LeavesInnocuousTextUnchanged()
    {
        const string text = "Tool chat_send completed for channel ops in 412ms";

        Assert.Equal(text, SecretRedactor.Redact(text));
    }

    [Fact]
    public void Redact_PassesThroughNullAndEmpty()
    {
        Assert.Null(SecretRedactor.Redact(null));
        Assert.Equal(string.Empty, SecretRedactor.Redact(string.Empty));
    }
}
