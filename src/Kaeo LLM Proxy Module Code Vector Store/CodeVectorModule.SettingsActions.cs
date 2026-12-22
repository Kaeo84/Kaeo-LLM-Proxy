using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kaeo.LlmProxy.Core.Modules;

namespace Kaeo.LlmProxy.Module.CodeVector;

/// <summary>
/// Operations offered on the code vector settings page. These are the probes the WinForms page runs
/// from its buttons, so a headless host can point at an embedding endpoint and register a repository
/// without a desktop.
/// </summary>
/// <remarks>
/// Each one reports failure through <see cref="ModuleSettingsResult.Message"/> rather than throwing,
/// because a refused connection is the expected case an operator is diagnosing, not a bug.
/// </remarks>
public sealed partial class CodeVectorModule : IModuleSettingsActions
{
    ModuleSettingsResult IModuleSettingsActions.RunAction(string actionId, string? recordKey)
    {
        switch (actionId)
        {
            case "fetchModels":
                return ProbeAsync(modelsOnly: true).GetAwaiter().GetResult();
            case "testConnection":
                return ProbeAsync(modelsOnly: false).GetAwaiter().GetResult();
            case "sync":
                return SyncAsync(recordKey).GetAwaiter().GetResult();
            default:
                return ModuleSettingsResult.Failure($"Unknown action '{actionId}'.");
        }
    }

    /// <summary>
    /// Calls the configured remote embedding endpoint. Listing models doubles as a connectivity and
    /// credential check, and the ids it returns are offered straight in the model dropdown.
    /// </summary>
    private async Task<ModuleSettingsResult> ProbeAsync(bool modelsOnly)
    {
        CodeVectorSettings settings = Settings;
        if (settings.BackendType != BackendType.Remote)
            return ModuleSettingsResult.Failure("The embedding backend is set to ONNX; there is no remote endpoint to contact.");

        string baseUrl = DeriveBaseUrl(settings.RemoteUrl);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.RemoteTimeoutSeconds, 1, 600)) };
        if (!string.IsNullOrWhiteSpace(settings.RemoteCredentialName))
        {
            string? secret = Secrets.ResolveSecret(settings.RemoteCredentialName);
            if (!string.IsNullOrWhiteSpace(secret))
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        }

        try
        {
            using var modelsResponse = await client.GetAsync(baseUrl + "/v1/models");
            string body = await modelsResponse.Content.ReadAsStringAsync();
            if (!modelsResponse.IsSuccessStatusCode)
                return ModuleSettingsResult.Failure($"{(int)modelsResponse.StatusCode} from {baseUrl}/v1/models: {Truncate(body)}");

            List<string> ids = ReadModelIds(body);
            if (modelsOnly)
            {
                return ids.Count == 0
                    ? ModuleSettingsResult.Success($"{baseUrl} answered but listed no models.")
                    : ModuleSettingsResult.WithSuggestions($"Found {ids.Count} model(s).", "remoteModel", ids);
            }

            var payload = new StringContent(
                JsonSerializer.Serialize(new { model = settings.RemoteModel, input = new[] { "connection test" } }),
                Encoding.UTF8, "application/json");
            using var embedResponse = await client.PostAsync(baseUrl + "/v1/embeddings", payload);
            string embedBody = await embedResponse.Content.ReadAsStringAsync();
            if (!embedResponse.IsSuccessStatusCode)
                return ModuleSettingsResult.Failure($"Embeddings: {(int)embedResponse.StatusCode} — {Truncate(embedBody)}");

            int dimensions = CountDimensions(embedBody);
            return ModuleSettingsResult.Success(dimensions > 0
                ? $"Connected. Model '{settings.RemoteModel}' returned {dimensions}-dimensional vectors."
                : $"Connected. Model '{settings.RemoteModel}' answered /v1/embeddings.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or UriFormatException)
        {
            return ModuleSettingsResult.Failure($"{baseUrl}: {ex.Message}");
        }
    }

    private async Task<ModuleSettingsResult> SyncAsync(string? recordKey)
    {
        if (string.IsNullOrWhiteSpace(recordKey))
            return ModuleSettingsResult.Failure("Choose which collection to sync.");

        MirrorRegistration? mirror = Repository.LoadMirrors()
            .FirstOrDefault(m => string.Equals(m.CollectionName, recordKey, StringComparison.OrdinalIgnoreCase));
        if (mirror is null)
            return ModuleSettingsResult.Failure($"No registered source named '{recordKey}'. Save the settings first.");

        try
        {
            await MirrorManager.SyncMirrorAsync(mirror, CancellationToken.None).ConfigureAwait(false);
            return ModuleSettingsResult.Success($"Synced '{mirror.CollectionName}'.", settingsChanged: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
                                   or NotSupportedException or TaskCanceledException or LibGit2Sharp.LibGit2SharpException)
        {
            return ModuleSettingsResult.Failure($"Sync of '{mirror.CollectionName}' failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Strips a trailing /v1/embeddings (or /v1) so the OpenAI-style routes can be appended. A base
    /// URL already ending in /v1 must not gain a second one.
    /// </summary>
    private string DeriveBaseUrl(string remoteUrl)
    {
        string baseUrl = string.IsNullOrWhiteSpace(remoteUrl)
            ? $"http://{Host.DisplayHost}:{Host.ListenPort}/v1/embeddings"
            : remoteUrl.Trim();

        string trimmed = baseUrl.TrimEnd('/');
        if (trimmed.EndsWith("/v1/embeddings", StringComparison.OrdinalIgnoreCase))
            return trimmed[..^"/v1/embeddings".Length];
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return trimmed[..^"/v1".Length];
        return trimmed;
    }

    private static List<string> ReadModelIds(string body)
    {
        List<string> ids = [];
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in data.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } value)
                    ids.Add(value);
            }
        }
        return ids;
    }

    private static int CountDimensions(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0
                && data[0].TryGetProperty("embedding", out var embedding) && embedding.ValueKind == JsonValueKind.Array)
            {
                return embedding.GetArrayLength();
            }
        }
        catch (JsonException)
        {
            // A body that is not the expected shape still proved the endpoint answered.
        }
        return 0;
    }

    private static string Truncate(string text)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length <= 240 ? text : text[..240] + "…";
    }
}
