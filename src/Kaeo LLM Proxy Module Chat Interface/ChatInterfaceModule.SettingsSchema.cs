using static Kaeo.LlmProxy.Core.Modules.ModuleField;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.ChatInterface;

/// <summary>
/// Describes the chat interface settings page for the web dashboard: the tool toggles and limits,
/// plus the channels the WinForms page manages.
/// </summary>
/// <remarks>
/// Each provider needs a different set of values, so the provider dropdown drives which boxes are
/// shown — the same conditional layout the desktop dialog builds in code.
/// </remarks>
public sealed partial class ChatInterfaceModule : IModuleSettingsSchema
{
    ModuleSettingsSchema IModuleSettingsSchema.GetSettingsSchema() => new()
    {
        Notice = "A channel's webhook URL and bot token stay in the proxy's credential store or are "
            + "never sent back to the browser; leaving a secret blank keeps the stored value.",
        Groups =
        [
            Group("Tools",
                Bool("sendToolEnabled", "chat_send tool"),
                Bool("askToolEnabled", "chat_ask tool",
                    "Sends a message and waits for a reply."),
                Bool("readToolEnabled", "chat_read tool"),
                Bool("channelsToolEnabled", "chat_channels tool")),

            Group("Limits",
                Int("defaultAskTimeoutSeconds", "Ask timeout (seconds)", 10, 3_600,
                    "How long chat_ask waits for a reply by default."),
                Int("maxMessageChars", "Maximum message characters", 500, 50_000,
                    "Truncates a long incoming message before the model sees it."),
                Int("defaultPollIntervalSeconds", "Default poll interval (seconds)", 5, 300,
                    "Applied to channels that have not set their own."),
                Text("defaultChannelName", "Default channel",
                    "Used when a tool call names no channel. Leave blank to require one every time.",
                    "oncall"),
                Enum("mcpLogLevel", "Activity logging",
                    "Full records every tool call with its arguments and the message text.",
                    ("errors", "Errors only"),
                    ("connectivity", "Connectivity and errors"),
                    ("full", "Full (includes message text)"))),

            Group("Channels",
                Records("channels", "Channels", "name",
                    "Each channel is one bot endpoint an MCP client can address by name. A row shows "
                    + "only the inputs its own provider and send mode use.",
                    addLabel: "Add channel",
                    fields: [
                        Text("name", "Name", null, "oncall"),
                        Enum("providerType", "Provider", null,
                            ("discord", "Discord"),
                            ("teams", "Microsoft Teams"),
                            ("slack", "Slack"),
                            ("googlechat", "Google Chat"),
                            ("zoom", "Zoom Team Chat")),

                        // Discord reaches a channel two unrelated ways, so the choice is made explicit
                        // rather than inferred from whichever fields happen to be filled in.
                        Enum("sendMode", "Send via",
                            "How this channel posts to Discord.",
                            ("auto", "Webhook if one is set, otherwise the bot API"),
                            ("webhook", "Incoming webhook only (send-only, no credential)"),
                            ("bot", "Bot API (credential and channel id)"))
                            .When("providerType", "discord"),

                        Text("target", "Channel id",
                            "The channel the bot posts to and reads replies from.")
                            .WhenAll(Condition("providerType", "discord"),
                                ConditionAny("sendMode", "auto", "bot")),
                        Text("target", "Space path",
                            "Looks like spaces/AAAA. The Chat API must be enabled for the space.")
                            .When("providerType", "googlechat"),
                        Text("target", "Target",
                            "Not used when sending through a webhook.")
                            .When("providerType", "teams"),
                        Text("target", "Channel id", null).WhenAny("providerType", "slack", "zoom"),

                        Credential("credentialName", "Credential",
                            "The bot token or app secret, held in the proxy's credential store.")
                            .WhenAny("providerType", "teams", "slack", "zoom"),
                        Credential("credentialName", "Bot token credential",
                            "A credential whose secret is a Discord bot token with Send Messages and "
                            + "Read Message History in that channel.")
                            .WhenAll(Condition("providerType", "discord"),
                                ConditionAny("sendMode", "auto", "bot")),
                        Credential("credentialName", "Service-account credential",
                            "For receiving, the credential's secret must hold the full service-account " +
                            "JSON key (client_email, private_key, token_uri) - not just an API key.")
                            .When("providerType", "googlechat"),

                        Secret("webhookUrl", "Webhook URL",
                            "Incoming webhook for sending. Blank keeps the stored URL.")
                            .WhenAll(Condition("providerType", "discord"),
                                ConditionAny("sendMode", "auto", "webhook")),
                        Secret("webhookUrl", "Webhook URL",
                            "Required to send on Teams. Blank keeps the stored URL.")
                            .When("providerType", "teams"),
                        Secret("webhookUrl", "Webhook URL",
                            "Required to send on Google Chat. Blank keeps the stored URL.")
                            .When("providerType", "googlechat"),

                        Text("tenantId", "Tenant id", "Directory (tenant) id of the Entra app.")
                            .When("providerType", "teams"),
                        Text("clientId", "Client id", "Application (client) id of the Entra app.")
                            .When("providerType", "teams"),
                        Text("chatId", "Chat id", "Teams chat this channel posts to.")
                            .When("providerType", "teams"),
                        Text("accountId", "Account id",
                            "Zoom account id for the Server-to-Server OAuth app.")
                            .When("providerType", "zoom"),

                        Bool("enabled", "Enabled"),
                        Int("pollIntervalSeconds", "Poll interval (seconds)", 5, 300,
                            "How often to check this channel for new messages."),
                        Text("allowedRepliers", "Allowed repliers",
                            "Comma-separated names allowed to answer chat_ask. " +
                            "Blank lets anyone on the channel answer.",
                            "Chad, chad.doe"),
                                         ])),
                             ],
                            Actions =
                            [
                                // The dashboard ticks as many channels as it likes and offers the text to send;
                                // leaving the text blank falls back to the standard probe message.
                                ActionFor(TestChannelAction, "Send test message to selected channels", "channels",
                                    "Sends a message to every ticked channel through the same path chat_send uses. " +
                                    "A failing channel does not stop the rest.",
                                    "Channels",
                                    confirm: "This posts a real message to the ticked channels. Continue?")
                                    .MultipleRecords()
                                    .AskFor("Message text", BuildTestMessage()),
                                Action(TestAllAction, "Test every enabled channel",
                                    "Sends one message to each enabled channel in turn; a failing channel does not stop the rest.",
                                    "Channels",
                                    confirm: "This posts a real message to every enabled channel. Continue?")
                                    .AskFor("Message text", BuildTestMessage()),
                            ],
                        };
                    }
