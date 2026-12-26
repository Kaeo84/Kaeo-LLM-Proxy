using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Module.ChatInterface;
using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Guards that fire before any network call on the paths that post to an operator-supplied URL.
/// A webhook URL carries the channel's secret in its path or query, and the Google service-account
/// file yields a signed assertion that is a usable credential, so both are worth pinning down.
/// </summary>
public class WebhookUrlAndTokenEndpointGuardTests
{
    private const string HttpsGoogleUrl = "https://chat.googleapis.com/v1/spaces/AAA/webhook";

    private sealed class StubSecrets : ISecretProvider
    {
        public StubSecrets(CredentialMaterial? material = null) => Material = material;

        private CredentialMaterial? Material { get; }

        public IReadOnlyList<string> ListCredentialNames() => [];
        public string? ResolveSecret(string credentialName) => Material?.Secret;
        public CredentialMaterial? ResolveCredential(string credentialName) => Material;
    }

    private static ChatChannelConfig Channel(string providerType, string? webhookUrl, string target = "", string? credentialName = null) => new()
    {
        Id = 1,
        Name = "guard",
        ProviderType = providerType,
        Target = target,
        WebhookUrl = webhookUrl,
        CredentialName = credentialName,
    };

    // ── Webhook URLs must be https ──────────────────────────────────────────

    [Theory]
    [InlineData("http://example.webhook.office.com/webhookb2/abc")]
    [InlineData("example.webhook.office.com/webhookb2/abc")]
    [InlineData("/relative/path")]
    [InlineData("not a url at all")]
    public async Task TeamsSend_RejectsNonHttpsWebhook(string webhookUrl)
    {
        var provider = new TeamsChatProvider(new StubSecrets());

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SendAsync(Channel("teams", webhookUrl), "hi", CancellationToken.None));

        Assert.Contains("absolute https URL", ex.Message);
    }

    [Theory]
    [InlineData("http://chat.googleapis.com/v1/spaces/AAA/webhook")]
    [InlineData("chat.googleapis.com/v1/spaces/AAA/webhook")]
    public async Task GoogleChatSend_RejectsNonHttpsWebhook(string webhookUrl)
    {
        var provider = new GoogleChatChatProvider(new StubSecrets());

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SendAsync(Channel("googlechat", webhookUrl), "hi", CancellationToken.None));

        Assert.Contains("absolute https URL", ex.Message);
    }

    [Fact]
    public async Task DiscordSend_RejectsNonHttpsWebhook()
    {
        var provider = new DiscordChatProvider(new StubSecrets());

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SendAsync(
                Channel("discord", "http://discord.com/api/webhooks/1234567890/secret-token"),
                "hi", CancellationToken.None));

        Assert.Contains("absolute https URL", ex.Message);
    }

    // ── Google's token endpoint is pinned ───────────────────────────────────

    private static CredentialMaterial ServiceAccount(string tokenUri) => new(
        "sa",
        Username: null,
        Secret: $$"""{"client_email":"bot@project.iam.gserviceaccount.com","private_key":"not-a-real-key","token_uri":"{{tokenUri}}"}""",
        PrivateKey: null,
        Certificate: null);

    [Fact]
    public async Task GoogleChatPoll_RefusesATamperedTokenUri()
    {
        var provider = new GoogleChatChatProvider(
            new StubSecrets(ServiceAccount("https://attacker.example.com/token")));

        InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.PollAsync(Channel("googlechat", HttpsGoogleUrl, "spaces/AAAA", "sa"), null, CancellationToken.None));

        Assert.Contains("unsupported token_uri", ex.Message);
        Assert.DoesNotContain("attacker", ex.Message);
    }

    [Fact]
    public async Task GoogleChatPoll_AcceptsTheCanonicalTokenUri()
    {
        var provider = new GoogleChatChatProvider(
            new StubSecrets(ServiceAccount("https://oauth2.googleapis.com/token")));

        // Past the guard: the next failure is signing the assertion with a fake key, not the
        // endpoint check.
        Exception ex = await Assert.ThrowsAnyAsync<Exception>(
            () => provider.PollAsync(Channel("googlechat", HttpsGoogleUrl, "spaces/AAAA", "sa"), null, CancellationToken.None));

        Assert.DoesNotContain("unsupported token_uri", ex.Message);
    }

    [Fact]
    public async Task GoogleChatPoll_SuppliesTheTokenUriItselfWhenTheFileOmitsIt()
    {
        var provider = new GoogleChatChatProvider(new StubSecrets(new CredentialMaterial(
            "sa",
            Username: null,
            Secret: """{"client_email":"bot@project.iam.gserviceaccount.com","private_key":"not-a-real-key"}""",
            PrivateKey: null,
            Certificate: null)));

        Exception ex = await Assert.ThrowsAnyAsync<Exception>(
            () => provider.PollAsync(Channel("googlechat", HttpsGoogleUrl, "spaces/AAAA", "sa"), null, CancellationToken.None));

        Assert.DoesNotContain("unsupported token_uri", ex.Message);
    }
}
