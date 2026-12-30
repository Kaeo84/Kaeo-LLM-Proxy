using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Infrastructure;
using Kaeo.LlmProxy.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kaeo.LlmProxy.Web;

internal static partial class DashboardEndpoints
{
    /// <summary>
    /// Options used to round-trip a stored mapping while a partial update is applied to it. Matches the
    /// dashboard's own web JSON (camelCase, case-insensitive, legacy <c>OllamaName</c> /
    /// <c>LlamaCppName</c> aliases) but keeps null properties in the document, so every field a client
    /// can see is also a field it can patch.
    /// </summary>
    private static readonly JsonSerializerOptions MappingPatchJson = new(JsonSerializerDefaults.Web);

    private static void MapMappings(WebApplication app, ProxyHostController controller)
    {
        // The list is scoped by role. Callers meant to see or manage the whole catalog — Admin,
        // Model Admin, Models Read Only, the registration service accounts, and User Admin (whose
        // user editor needs every name to grant access) — get it in full. Everyone else sees only
        // the models they can actually call, so a plain account never sees model names, upstream
        // URLs, or credential names it has no access to.
        app.MapGet("/api/mappings", (HttpContext context) =>
        {
            IReadOnlyList<ModelMapping> mappings = controller.Settings.ModelMappings;
            return Results.Json(VisibleMappings(context, controller, mappings));
        });

        // Auto-discovery state for the Models tab: the master switch, the cadence, and what the last
        // scan did. Readable by anyone who can read the mapping list.
        app.MapGet("/api/mappings/discovery", () => Results.Json(new
        {
            enabled = controller.Settings.EnableModelAutoDiscovery,
            intervalSeconds = controller.Settings.ModelAutoDiscoveryIntervalSeconds,
            offlineMinutes = controller.Settings.ModelAutoDiscoveryOfflineMinutes,
            isRunning = controller.ModelDiscovery.IsRunning,
            lastScanUtc = controller.ModelDiscovery.LastScanUtc,
            lastResult = controller.ModelDiscovery.LastResult,
        }));

        // The OpenAPI contract for this surface, so a script author, a tool importer, or the Help
        // tab has one exact description to work from. Gated on ViewRegistration rather than being
        // open like the mapping list: it exists for the people and machines that use these routes.
        // Switching it off answers 404 exactly as if the route were never mapped, so a deployment
        // that does not want the contract published simply does not publish it.
        app.MapGet(RegistrationApiSpec.Path, () => controller.Settings.EnableRegistrationApiSpec
            ? Results.Text(RegistrationApiSpec.Build(), "application/json")
            : Results.NotFound());

        // "Discover now": one synchronous scan, so the operator sees the outcome immediately instead
        // of waiting for the next tick.
        app.MapPost("/api/mappings/discover", async () =>
        {
            try
            {
                return Results.Json(await controller.ModelDiscovery.RunOnceAsync());
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "Manual model discovery scan failed");
                return Results.Json(new { error = $"Discovery failed: {ex.Message}" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        // "Fetch models" for the Edit Model dialog: lists the models an upstream currently serves,
        // mirroring the Windows GUI button. The credential's secret is resolved server-side so the
        // dialog never has to see it. A non-2xx answer is returned as-is (status + body) rather
        // than thrown, so the dialog can show what the upstream actually said.
        app.MapPost("/api/mappings/fetch-models", async (UpstreamFetchWrite write, HttpContext context) =>
        {
            string? urlError = ValidateUpstreamUrl(write.UpstreamUrl);
            if (urlError is not null)
                return Results.BadRequest(new { error = urlError });

            string? apiKey = ResolveCredentialSecret(controller, write.CredentialName);
            UpstreamModelMetadata.FetchResult result = await UpstreamModelMetadata.FetchModelsAsync(
                write.UpstreamUrl!.Trim(),
                apiKey,
                timeoutSeconds: controller.Settings.ModelDiscoveryTimeoutSeconds,
                cancellationToken: context.RequestAborted);

            int? contextWindow = null;
            if (result.ResponseBody is { } body
                && UpstreamModelMetadata.TryExtractContextWindow(body, out int? extracted))
            {
                contextWindow = extracted;
            }

            return Results.Json(new
            {
                models = result.Models,
                statusCode = result.StatusCode,
                errorMessage = result.ErrorMessage,
                contextWindow,
            });
        });

        // "Model info" for the Edit Model dialog: the raw metadata JSON for one upstream model.
        app.MapPost("/api/mappings/model-info", async (UpstreamFetchWrite write, HttpContext context) =>
        {
            string? urlError = ValidateUpstreamUrl(write.UpstreamUrl);
            if (urlError is not null)
                return Results.BadRequest(new { error = urlError });
            if (string.IsNullOrWhiteSpace(write.ModelId))
                return Results.BadRequest(new { error = "Model id is required." });

            string? apiKey = ResolveCredentialSecret(controller, write.CredentialName);
            UpstreamModelMetadata.ModelJsonResult result = await UpstreamModelMetadata.FetchModelJsonAsync(
                write.UpstreamUrl!.Trim(),
                write.ModelId.Trim(),
                apiKey,
                context.RequestAborted);

            int? contextWindow = null;
            if (UpstreamModelMetadata.TryExtractContextWindow(result.Body, out int? extracted))
                contextWindow = extracted;

            return Results.Json(new
            {
                body = result.Body,
                statusCode = result.StatusCode,
                contextWindow,
            });
        });

        // "Auto-Detect" for the Edit Model dialog: best-effort capability detection for one
        // upstream model, mirroring the Windows dialog's button. Data-only probes (model
        // metadata endpoints plus name heuristics); the model is never invoked.
        app.MapPost("/api/mappings/detect-capabilities", async (UpstreamFetchWrite write, HttpContext context) =>
        {
            string? urlError = ValidateUpstreamUrl(write.UpstreamUrl);
            if (urlError is not null)
                return Results.BadRequest(new { error = urlError });
            if (string.IsNullOrWhiteSpace(write.ModelId))
                return Results.BadRequest(new { error = "Model id is required." });

            string? apiKey = ResolveCredentialSecret(controller, write.CredentialName);
            CapabilityDetectionResult result = await CapabilityDetector.DetectAsync(
                write.UpstreamUrl!.Trim(),
                write.ModelId.Trim(),
                apiKey,
                context.RequestAborted);

            return Results.Json(new
            {
                capabilities = result.Capabilities,
                summary = result.Summary,
            });
        });

        app.MapPost("/api/mappings", (ModelMapping mapping) =>
        {
            lock (AppSettings.ModelMappingsSyncRoot)
            {
                List<ModelMapping> list = controller.Settings.ModelMappings;
                int max = list.Count == 0 ? 0 : list.Max(m => m.Id);
                mapping.Id = max + 1;
                ModelMapping.TrackMaxId(mapping.Id);
                ClearAutoState(mapping);
                list.Add(mapping);
                controller.Database.SaveModelMappings(list);
                ResyncHeartbeats(controller);
            }
            return Results.Json(mapping);
        });

        app.MapPut("/api/mappings/{id:int}", (int id, ModelMapping mapping) =>
        {
            lock (AppSettings.ModelMappingsSyncRoot)
            {
                List<ModelMapping> list = controller.Settings.ModelMappings;
                int idx = list.FindIndex(m => m.Id == id);
                if (idx < 0)
                    return Results.NotFound(new { error = $"Mapping {id} not found." });
                mapping.Id = id;

                // An operator's edit outranks discovery's bookkeeping: turning auto-managed off, or
                // switching a disabled model back on by hand, clears the auto-disabled marker so the
                // service neither re-enables it later nor keeps claiming it disabled the model.
                ModelMapping stored = list[idx];
                if (!mapping.AutoManaged || (mapping.IsEnabled && !stored.IsEnabled))
                    ClearAutoState(mapping);

                list[idx] = mapping;
                controller.Database.SaveModelMappings(list);
                ResyncHeartbeats(controller);
            }
            return Results.Json(mapping);
        });

        // Partial update, addressed by numeric id, proxy name, or upstream model name. A startup script
        // that knows only "flint is on 8083 now" can say exactly that: it does not have to read the whole
        // mapping back and risk losing a field it did not send, which a full PUT does.
        //
        // This is also the wake path. Auto-discovery retires a model whose upstream went quiet but never
        // brings one back, because the address on file is the one the model left; the script that
        // relaunched it is the only thing that knows where it landed, so its call here is what re-enables.
        app.MapPatch("/api/mappings/{idOrName}", (string idOrName, JsonNode? body) =>
        {
            if (body is not JsonObject patch)
                return Results.BadRequest(new { error = "The request body must be a JSON object of the fields to change." });
            if (patch.Count == 0)
                return Results.BadRequest(new { error = "The request body must name at least one field to change." });

            lock (AppSettings.ModelMappingsSyncRoot)
            {
                List<ModelMapping> list = controller.Settings.ModelMappings;
                int idx = FindMappingIndex(list, idOrName);
                if (idx < 0)
                    return Results.NotFound(new { error = $"No mapping matches '{idOrName}'." });

                // Overlay onto the stored mapping's own JSON so anything the patch does not mention keeps
                // its value, including fields this endpoint has never heard of.
                JsonObject merged = JsonSerializer.SerializeToNode(list[idx], MappingPatchJson)!.AsObject();
                List<string> unknown = [];
                bool touchesUrl = false;
                bool? enables = null;
                foreach (KeyValuePair<string, JsonNode?> field in patch)
                {
                    string? key = merged
                        .Select(pair => pair.Key)
                        .FirstOrDefault(name => string.Equals(name, field.Key, StringComparison.OrdinalIgnoreCase));

                    // A misspelled or unsupported field must not look like a success: the script would
                    // believe its change landed while the mapping carried on with the old value.
                    if (key is null)
                    {
                        unknown.Add(field.Key);
                        continue;
                    }

                    // The id only identifies the mapping; moving a mapping to another id would break the
                    // caller's own reference and the database key.
                    if (string.Equals(key, "id", StringComparison.OrdinalIgnoreCase))
                        continue;

                    merged[key] = field.Value?.DeepClone();
                    if (string.Equals(key, "upstreamUrl", StringComparison.OrdinalIgnoreCase))
                        touchesUrl = true;
                    if (string.Equals(key, "isEnabled", StringComparison.OrdinalIgnoreCase)
                        && field.Value is JsonValue flag && flag.TryGetValue(out bool enabled))
                        enables = enabled;
                }

                if (unknown.Count > 0)
                {
                    return Results.BadRequest(new
                    {
                        error = $"'{string.Join("', '", unknown)}' is not a field of a model mapping. Nothing was changed.",
                    });
                }

                ModelMapping result = JsonSerializer.Deserialize<ModelMapping>(merged, MappingPatchJson)!;
                result.Id = list[idx].Id;

                if (enables == false)
                {
                    // An explicit off is the operator's decision, whatever discovery recorded before it.
                    ClearAutoState(result);
                }
                else if (touchesUrl || enables == true)
                {
                    result.AutoMissingSinceUtc = null;
                    if (result.AutoDisabledUtc is not null)
                    {
                        result.AutoDisabledUtc = null;
                        result.AutoDisabledReason = null;
                        result.IsEnabled = true;
                    }

                    if (!result.AutoManaged)
                        ClearAutoState(result);
                }

                list[idx] = result;
                controller.Database.SaveModelMappings(list);
                ResyncHeartbeats(controller);
                return Results.Json(result);
            }
        });

        app.MapDelete("/api/mappings/{id:int}", (int id) =>
        {
            lock (AppSettings.ModelMappingsSyncRoot)
            {
                List<ModelMapping> list = controller.Settings.ModelMappings;
                int removed = list.RemoveAll(m => m.Id == id);
                if (removed == 0)
                    return Results.NotFound(new { error = $"Mapping {id} not found." });
                controller.Database.SaveModelMappings(list);
                ResyncHeartbeats(controller);
            }
            return Results.Ok();
        });
    }

    /// <summary>
    /// Locates a mapping by numeric id first, then by proxy name, then by upstream model name. Scripts
    /// reliably know the model they just launched, which is not necessarily the id the dashboard gave it.
    /// </summary>
    private static int FindMappingIndex(List<ModelMapping> list, string idOrName)
    {
        if (int.TryParse(idOrName, out int id))
        {
            int byId = list.FindIndex(m => m.Id == id);
            if (byId >= 0)
                return byId;
        }

        int byProxy = list.FindIndex(m => string.Equals(m.ProxyName, idOrName, StringComparison.OrdinalIgnoreCase));
        return byProxy >= 0
            ? byProxy
            : list.FindIndex(m => string.Equals(m.ModelName, idOrName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Rebuilds the upstream liveness monitors from the current mapping list. Each monitor holds its own
    /// clone of its mapping, so without this a port changed through the API keeps being probed at its old
    /// address until the next discovery scan or settings save.
    /// </summary>
    private static void ResyncHeartbeats(ProxyHostController controller)
    {
        try
        {
            controller.Handler.StartHeartbeatMonitors();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Failed to re-sync heartbeat monitors after a mapping change");
        }
    }

    /// <summary>
    /// The mappings the signed-in caller may see. Callers whose role is meant to see or manage the
    /// whole catalog get it in full — Admin, Models Read Only, Model Admin, the registration service
    /// accounts, and User Admin (who needs every name to build the model-grant picker in the user
    /// editor). Everyone else is limited to the models they can actually call, so a plain account
    /// never sees the model names, upstream URLs, or credential names it has no access to.
    /// </summary>
    private static IReadOnlyList<ModelMapping> VisibleMappings(
        HttpContext context,
        ProxyHostController controller,
        IReadOnlyList<ModelMapping> mappings)
    {
        if (DashboardAuth.Can(context, DashboardCapability.ViewModels)
            || DashboardAuth.Can(context, DashboardCapability.ManageModels)
            || DashboardAuth.Can(context, DashboardCapability.ManageUsers)
            || DashboardAuth.Can(context, DashboardCapability.ViewRegistration)
            || DashboardAuth.Can(context, DashboardCapability.ManageRegistration))
        {
            return mappings;
        }

        ProxyUser? user = CallerUser(context, controller);
        if (user is null)
            return [];

        return [.. mappings.Where(m =>
            user.AllowedModels.Contains(m.ProxyName, StringComparer.OrdinalIgnoreCase)
            || user.AllowedModels.Contains(m.ModelName, StringComparer.OrdinalIgnoreCase))];
    }

    /// <summary>
    /// Drops discovery's bookkeeping from a mapping an operator just saved, so a manual edit is
    /// never mistaken for a discovery decision.
    /// </summary>
    private static void ClearAutoState(ModelMapping mapping)
    {
        mapping.AutoMissingSinceUtc = null;
        mapping.AutoDisabledUtc = null;
        mapping.AutoDisabledReason = null;
    }

    /// <summary>
    /// Validates an upstream URL before probing it, mirroring the Windows dialog's pre-flight check
    /// (Uri.TryCreate with UriKind.Absolute). Returns null when the URL is usable, or a friendly
    /// error message otherwise. Without this, a URL missing its scheme (e.g. "host:8080") reaches
    /// <c>new Uri()</c> inside the probe and surfaces as an unhelpful 500 instead of a clear 400.
    /// </summary>
    private static string? ValidateUpstreamUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "Upstream URL is required.";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return "Upstream URL must be an absolute http(s) URL, e.g. http://192.168.1.10:8080.";
        return null;
    }

    /// <summary>
    /// Resolves the secret of a named credential for upstream calls, mirroring the Windows GUI's
    /// ResolveApiKey. Null/blank names (or unknown credentials) yield null, i.e. an unauthenticated
    /// upstream request.
    /// </summary>
    private static string? ResolveCredentialSecret(ProxyHostController controller, string? credentialName)
    {
        if (string.IsNullOrWhiteSpace(credentialName))
            return null;

        lock (controller.Settings.CredentialsSyncRoot)
        {
            return controller.Settings.Credentials
                .FirstOrDefault(c => string.Equals(c.Name, credentialName.Trim(), StringComparison.OrdinalIgnoreCase))
                ?.Secret;
        }
    }
}