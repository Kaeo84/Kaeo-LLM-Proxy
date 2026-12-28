using Kaeo.LlmProxy.Core.Modules;
using Microsoft.Data.Sqlite;
using Serilog;

namespace Kaeo.LlmProxy.Module.ChatInterface;

/// <summary>
/// The test-send operations offered on the chat settings page. These are the same probes the desktop
/// page runs from its "Send Test Message" panel, so a headless host can find out which channels are
/// broken without a desktop.
/// </summary>
/// <remarks>
/// A refused connection or a bad token is exactly what the operator is diagnosing, not a bug, so
/// every failure comes back through <see cref="ModuleSettingsResult.Message"/> instead of throwing.
/// The send goes through <see cref="ChatBridge"/>, the identical path the AI's chat_send tool uses,
/// and writes the same MCP activity entry.
/// </remarks>
public sealed partial class ChatInterfaceModule : IModuleSettingsActions
{
    internal const string TestChannelAction = "test-channel";
    internal const string TestAllAction = "test-all-enabled";

    ModuleSettingsResult IModuleSettingsActions.RunAction(string actionId, string? recordKey)
        => Run(actionId, null, recordKey is null ? [] : [recordKey]);

    /// <remarks>
    /// The dashboard's tick-list lands here: every channel the operator ticked plus the text they
    /// typed. The two-argument form above cannot carry both, so it defers here with no text.
    /// </remarks>
    ModuleSettingsResult IModuleSettingsActions.RunAction(string actionId, string? parameter, IReadOnlyList<string> recordKeys)
        => Run(actionId, parameter, recordKeys);

    private ModuleSettingsResult Run(string actionId, string? text, IReadOnlyList<string> recordKeys)
    {
        switch (actionId)
        {
            case TestChannelAction:
                if (recordKeys.Count == 0)
                    return ModuleSettingsResult.Failure("Choose which channel to test.");
                return TestAsync(recordKeys, text);

            case TestAllAction:
                return TestAllEnabledAsync(text);

            default:
                return ModuleSettingsResult.Failure($"Unknown action '{actionId}'.");
        }
    }

    private ModuleSettingsResult TestAllEnabledAsync(string? text)
    {
        List<string> enabled;
        try
        {
            enabled = [.. Bridge.ChannelsStatus().Where(status => status.Enabled).Select(status => status.Name)];
        }
        catch (Exception ex) when (ex is IOException or SqliteException)
        {
            Log.Warning(ex, "Chat Interface could not list channels for the test-all action");
            return ModuleSettingsResult.Failure("The database is unavailable; no channels could be read.");
        }

        if (enabled.Count == 0)
            return ModuleSettingsResult.Failure("No channels are enabled to test.");

        return TestAsync(enabled, text);
    }

    /// <remarks>
    /// Blocks on the send deliberately: <see cref="IModuleSettingsActions.RunAction"/> is synchronous
    /// and the dashboard already runs it off the request thread inside its own five-minute ceiling.
    /// Each provider caps an HTTP call at 30 seconds, so a batch cannot hang the request.
    /// <para>
    /// A blank <paramref name="text"/> means the operator typed nothing, so the standard probe is
    /// sent instead — the action has to keep working for a dashboard that offers no text box.
    /// </para>
    /// </remarks>
    private ModuleSettingsResult TestAsync(IReadOnlyList<string> channelNames, string? text)
    {
        string message = ResolveTestMessage(text);
        try
        {
            IReadOnlyList<ChatSendResult> results =
                Bridge.TestSendAsync(channelNames, message, null, CancellationToken.None)
                    .GetAwaiter().GetResult();

            List<ChatSendResult> failed = [.. results.Where(result => !result.Success)];
            if (failed.Count == 0)
                return ModuleSettingsResult.Success(DescribeSuccess(results));

            string detail = string.Join("; ", failed.Select(result => $"{result.Name}: {result.Detail}"));
            return failed.Count == results.Count
                ? ModuleSettingsResult.Failure($"All {results.Count} channel(s) failed. {detail}")
                : ModuleSettingsResult.Failure($"{failed.Count} of {results.Count} channel(s) failed. {detail}");
        }
        catch (Exception ex) when (ex is IOException or SqliteException)
        {
            Log.Warning(ex, "Chat Interface test send could not read its configuration");
            return ModuleSettingsResult.Failure("The database is unavailable; the test send did not run.");
        }
        catch (Exception ex)
        {
            // Includes an unknown or disabled channel name, which ResolveChannel reports clearly.
            Log.Warning(ex, "Chat Interface test send failed");
            return ModuleSettingsResult.Failure(ex.Message);
        }
    }

    /// <summary>
    /// Names every channel that took the message, with its timing and message id, the way the desktop
    /// panel's results box does. Reporting only the first leg would name the wrong message on a
    /// multi-channel send, since the id is per channel.
    /// </summary>
    /// <remarks>
    /// The legs are joined onto one line rather than one per line as the desktop prints them: the
    /// dashboard surfaces this in a transient toast, not a scrolling results box.
    /// </remarks>
    internal static string DescribeSuccess(IReadOnlyList<ChatSendResult> results)
    {
        if (results.Count == 0)
            return "Nothing to send.";

        if (results.Count == 1)
            return $"Sent to {results[0].Name} in {results[0].DurationMs:F0} ms: {results[0].Detail}";

        string legs = string.Join("; ", results.Select(result =>
            $"{result.Name} ({result.DurationMs:F0} ms): {result.Detail}"));
        return $"Sent to all {results.Count} channel(s): {legs}";
    }
}
