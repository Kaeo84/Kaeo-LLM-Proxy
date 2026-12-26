using Kaeo.LlmProxy.Module.ChatInterface;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Every provider's incoming-webhook URL is itself the credential, and the URL is echoed into
/// the exception text that MCP tools return to the model and that the request log persists.
/// Verifies each supported shape is masked, that non-secret ids survive for diagnosis, and
/// that mention syntax in outbound text cannot be used to ping a whole workspace.
/// </summary>
public class WebhookCredentialRedactionTests
{
    [Theory]
    [InlineData("https://myorg.webhook.office.com/webhookb2/8a1f2c@1111-2222/IncomingWebhook/aa11bb22/3344cc",
        "https://myorg.webhook.office.com/webhookb2/***")]
    [InlineData("https://outlook.office.com/webhook/1111-2222/IncomingWebhook/aa11bb22/3344cc",
        "https://outlook.office.com/webhook/***")]
    [InlineData("https://prod-05.westus.logic.azure.com/workflows/9f2c1a4b7e6d4c8a9b0c/httpServiceTrigger/1a2b3c4d",
        "https://prod-05.westus.logic.azure.com/workflows/***")]
    [InlineData("https://hooks.slack.com/services/T012AB345/B012CD678/xYzT0kEnSeCreT",
        "https://hooks.slack.com/services/T012AB345/B012CD678/***")]
    public void RedactUrl_KnownWebhookShapes_MaskTheCredential(string url, string expected)
    {
        string redacted = ChatHttp.RedactUrl(url);

        Assert.Equal(expected, redacted);
    }

    [Theory]
    [InlineData("https://myorg.webhook.office.com/webhookb2/8a1f2c@1111/IncomingWebhook/aa11bb22/3344cc")]
    [InlineData("https://hooks.slack.com/services/T012AB345/B012CD678/xYzT0kEnSeCreT")]
    [InlineData("https://chat.googleapis.com/v1/spaces/AAAABBBBccc/messages?key=AIzaSyDabc123&token=xyz")]
    public void RedactUrl_LeavesNoTokenMaterial(string url)
    {
        string redacted = ChatHttp.RedactUrl(url);

        Assert.DoesNotContain("aa11bb22", redacted);
        Assert.DoesNotContain("xYzT0kEnSeCreT", redacted);
        Assert.DoesNotContain("AIzaSyDabc123", redacted);
        Assert.DoesNotContain("?", redacted);
    }

    [Fact]
    public void RedactUrl_OpaqueUnknownPathSegment_IsMasked()
    {
        string redacted = ChatHttp.RedactUrl("https://example.test/hooks/9f2c1a4b7e6d4c8a9b0c1d2e");

        Assert.DoesNotContain("9f2c1a4b7e6d4c8a9b0c1d2e", redacted);
        Assert.Contains("https://example.test/hooks/", redacted);
    }

    [Fact]
    public void RedactUrl_ResourceWordsRemainVisible()
    {
        Assert.Equal("https://slack.com/api/conversations.history",
            ChatHttp.RedactUrl("https://slack.com/api/conversations.history?limit=50"));
    }

    [Fact]
    public void RedactText_MasksTokenRunsEchoedByProvider()
    {
        string body = @"{""error"":""invalid webhook: https://hooks.slack.com/services/T1/B1/xYzT0kEnSeCreTVal9e""}";

        string redacted = ChatHttp.RedactText(body);

        Assert.DoesNotContain("xYzT0kEnSeCreTVal9e", redacted);
    }

    [Fact]
    public void RedactText_LeavesOrdinaryProseAlone()
    {
        const string body = "The request was rejected because the channel was archived.";

        Assert.Equal(body, ChatHttp.RedactText(body));
    }
}

/// <summary>
/// Outbound text is model-authored, so provider mention syntax that would alert an entire
/// workspace or every user in it must be neutralised before sending.
/// </summary>
public class MentionSuppressionTests
{
    [Theory]
    [InlineData("ping <!channel> and <!everyone>", "ping &lt;!channel&gt; and &lt;!everyone&gt;")]
    [InlineData("notify <@U12345>", "notify &lt;@U12345&gt;")]
    [InlineData("AT&T stays intact", "AT&amp;T stays intact")]
    public void EscapeSlackText_NeutralisesMentions(string text, string expected) =>
        Assert.Equal(expected, ChatProviderSupport.EscapeSlackText(text));

    [Theory]
    [InlineData("ping @all please", "ping \\@all please")]
    [InlineData("@here look", "\\@here look")]
    [InlineData("email me@example.com stays", "email me@example.com stays")]
    public void EscapeGoogleChatText_NeutralisesBroadcasts(string text, string expected) =>
        Assert.Equal(expected, ChatProviderSupport.EscapeGoogleChatText(text));
}
