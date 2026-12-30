using System.Text.Json;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Infrastructure.Modules;
using Kaeo.LlmProxy.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Kaeo.LlmProxy.Web;

internal static partial class DashboardEndpoints
{
    private static void MapModules(WebApplication app, AppSettings settings, ProxyHostController controller)
    {
        // The registry is the list of *installed* modules, which is what the operator asked to be
        // shown. Installing a module makes it viewable and configurable; Enable is what turns it on
        // for use. A disabled module has no live instance, so its settings surface is answered from
        // a throwaway probe of its assembly (cached until the file changes) — the form describes
        // what the module actually shipped, never something invented here.
        app.MapGet("/api/modules", async () =>
        {
            List<object> cards = [];
            foreach (ModuleRegistryEntry e in controller.ModuleHost.GetRegistryEntries())
            {
                LoadedModule? loaded = controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == e.Id);
                bool hasSettings;
                if (loaded is not null)
                {
                    hasSettings = loaded.Module is IModuleSettingsJson or IModuleSettingsSchema;
                }
                else
                {
                    (bool json, bool schema) = await controller.ModuleHost.GetSettingsCapabilitiesAsync(e);
                    hasSettings = json || schema;
                }

                cards.Add(new
                {
                    id = e.Id,
                    name = e.Name,
                    moduleId = e.ModuleId,
                    version = e.Version,
                    assemblyPath = e.AssemblyPath,
                    isEnabled = e.IsEnabled,
                    registeredUtc = e.RegisteredUtc,
                    lastError = e.LastError,
                    signatureState = e.SignatureState,
                    signerKeyId = e.SignerKeyId,
                    isRunning = RunningState(controller, e.Id),
                    isLoaded = loaded is not null,
                    hasSettings,
                });
            }
            return Results.Json(cards);
        });

        app.MapPost("/api/modules/{id:int}/toggle", async (int id, ModuleToggle body) =>
        {
            ModuleRegistryEntry? entry = controller.ModuleHost.GetRegistryEntries().FirstOrDefault(e => e.Id == id);
            if (entry is null)
                return Results.NotFound(new { error = $"Module {id} not found." });
            await controller.ModuleHost.SetEnabledAsync(entry, body.Enabled);
            return Results.Json(new { id, isEnabled = body.Enabled });
        });

        // Uninstall a module: stop it, unload it, deregister it, and delete its extracted copy.
        // The one thing removal cannot undo is a seed folder that still holds the module — the
        // seeder re-imports whatever the configured Modules folder contains, so the response names
        // the leftover path when that applies and the dashboard says so. The source outside the
        // data store is the operator's file; deleting it is theirs to do, not ours to do silently.
        app.MapDelete("/api/modules/{id:int}", async (int id) =>
        {
            ModuleRegistryEntry? entry = controller.ModuleHost.GetRegistryEntries().FirstOrDefault(e => e.Id == id);
            if (entry is null)
                return Results.NotFound(new { error = $"Module {id} not found." });

            string name = entry.Name ?? entry.ModuleId ?? $"module {id}";
            string assemblyPath = entry.AssemblyPath;
            try
            {
                await controller.ModuleHost.RemoveAsync(entry);
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException
                or InvalidOperationException or UnauthorizedAccessException)
            {
                return Results.Json(new { error = $"Could not remove the module: {ex.Message}" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            string? reseedWarning = null;
            string? seedDirectory = ModuleSeeder.ResolveScanDirectory(settings.ModuleDirectory);
            if (!string.IsNullOrWhiteSpace(seedDirectory))
            {
                try
                {
                    string source = Path.GetFullPath(assemblyPath);
                    string root = Path.GetFullPath(seedDirectory) + Path.DirectorySeparatorChar;
                    if (source.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        string sourceRoot = Path.GetDirectoryName(source) ?? source;
                        reseedWarning = $"The module's source still sits in the Modules folder ({sourceRoot}). "
                            + "It will be re-imported on the next scan or restart unless you delete it there too.";
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // A malformed stored path cannot produce a warning; the removal already succeeded.
                    Serilog.Log.Debug(ex, "Could not evaluate reseed warning for module path {Path}", assemblyPath);
                }
            }

            Serilog.Log.Information("Removed module {Name} from the registry", name);
            return Results.Json(new { removed = true, id, reseedWarning });
        });

        // Upload a .kaeomod package: verified (hashes + signature + policy) and extracted by the
        // same ImportAsync seam as browse-to-import, then loaded. The temp copy is always removed.
        app.MapPost("/api/modules/upload", async (HttpContext context) =>
        {
            // Lift Kestrel's default 30 MB body cap for this endpoint; the package size cap is
            // enforced below (and by FormOptions.MultipartBodyLengthLimit during form reading).
            IHttpMaxRequestBodySizeFeature? sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is not null && !sizeFeature.IsReadOnly)
                sizeFeature.MaxRequestBodySize = null;

            if (!context.Request.HasFormContentType)
                return Results.BadRequest(new { error = "Upload must be multipart/form-data with a 'package' file." });

            IFormFile? file;
            try
            {
                IFormCollection form = await context.Request.ReadFormAsync(
                    new FormOptions { MultipartBodyLengthLimit = ModulePackageReader.MaxPackageBytes });
                file = form.Files.GetFile("package") ?? (form.Files.Count == 1 ? form.Files[0] : null);
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { error = $"The upload could not be read: {ex.Message}" });
            }

            if (file is null || file.Length == 0)
                return Results.BadRequest(new { error = "No package file was uploaded." });
            if (file.Length > ModulePackageReader.MaxPackageBytes)
                return Results.Json(new { error = $"The package exceeds the {ModulePackageReader.MaxPackageBytes / (1024 * 1024)} MB upload cap." },
                    statusCode: StatusCodes.Status413PayloadTooLarge);

            string tempPath = Path.Combine(Path.GetTempPath(), $"kaeo-module-upload-{Guid.NewGuid():N}.kaeomod");
            try
            {
                await using (FileStream stream = File.Create(tempPath))
                {
                    await file.CopyToAsync(stream);
                }

                ModuleRegistryEntry entry = await controller.ModuleHost.ImportAsync(tempPath);
                return Results.Json(new
                {
                    id = entry.Id,
                    name = entry.Name,
                    moduleId = entry.ModuleId,
                    version = entry.Version,
                    signatureState = entry.SignatureState,
                    signerKeyId = entry.SignerKeyId,
                });
            }
            catch (Exception ex) when (ex is ModulePackageException or InvalidOperationException or TimeoutException or FileNotFoundException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
            {
                // Another instance may hold the database; report retryable instead of crashing.
                return Results.Json(new { error = $"Could not register the uploaded module: {ex.Message}" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // Temp cleanup is best-effort; the module loads from the extracted copy.
                }
            }
        });

        // Scan the Modules folder set in Settings and import whatever it holds. Same seam as an
        // upload, so signature policy and the duplicate-module guard apply unchanged; candidates
        // that are already registered are skipped rather than re-imported.
        app.MapPost("/api/modules/scan", async (ModuleScanRequest? body) =>
        {
            string? directory = string.IsNullOrWhiteSpace(body?.Directory)
                ? ModuleSeeder.ResolveScanDirectory(settings.ModuleDirectory)
                : body!.Directory!.Trim();

            if (string.IsNullOrWhiteSpace(directory))
                return Results.BadRequest(new { error = "No Modules folder is configured. Set one in Settings first." });

            if (!Directory.Exists(directory))
                return Results.BadRequest(new { error = $"The Modules folder '{directory}' does not exist." });

            ModuleScanResult result;
            try
            {
                result = await ModuleSeeder.SeedAsync(controller.ModuleHost, directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or System.Data.Common.DbException or InvalidOperationException)
            {
                return Results.Json(new { error = $"The Modules folder could not be scanned: {ex.Message}" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }

            return Results.Json(new
            {
                directory,
                found = result.Found,
                imported = result.Imported,
                failed = result.Failed,
                errors = result.Errors,
            });
        });

        // Settings are read and written for disabled modules too: the write goes through a
        // throwaway instance that persists to the module's own store, and takes effect the next
        // time the module is enabled. Configure is about what the module is set to; Enable is
        // about whether it runs.
        app.MapGet("/api/modules/{id:int}/config", async (int id) =>
        {
            LoadedModule? loaded = controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == id);
            if (loaded?.Module is IModuleSettingsJson live)
                return Results.Content(live.GetSettingsJson(), "application/json");
            if (loaded is not null)
                return Results.Json(new { error = "This module does not expose JSON settings." }, statusCode: StatusCodes.Status501NotImplemented);

            ModuleRegistryEntry? entry = controller.ModuleHost.GetRegistryEntries().FirstOrDefault(e => e.Id == id);
            if (entry is null)
                return Results.NotFound(new { error = $"Module {id} not found." });

            try
            {
                string? settings = await controller.ModuleHost.ProbeAsync(
                    entry, m => (m as IModuleSettingsJson)?.GetSettingsJson());
                if (settings is null)
                    return Results.Json(new { error = "This module does not expose JSON settings." }, statusCode: StatusCodes.Status501NotImplemented);
                return Results.Content(settings, "application/json");
            }
            catch (Exception ex) when (IsProbeFailure(ex))
            {
                return ProbeFailureResult(id, ex);
            }
        });

        app.MapPut("/api/modules/{id:int}/config", async (int id, HttpContext context) =>
        {
            LoadedModule? loaded = controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == id);
            ModuleRegistryEntry? entry = loaded?.Entry
                ?? controller.ModuleHost.GetRegistryEntries().FirstOrDefault(e => e.Id == id);
            if (entry is null)
                return Results.NotFound(new { error = $"Module {id} not found." });
            if (loaded is not null && loaded.Module is not IModuleSettingsJson)
                return Results.Json(new { error = "This module does not expose JSON settings." }, statusCode: StatusCodes.Status501NotImplemented);

            using var reader = new StreamReader(context.Request.Body);
            string body = await reader.ReadToEndAsync();
            try
            {
                bool applied = loaded is not null
                    ? ApplyToLoaded(loaded.Module, body)
                    : await controller.ModuleHost.ProbeAsync(entry, m => ApplyToLoaded(m, body));
                if (!applied)
                    return Results.Json(new { error = "This module does not expose JSON settings." }, statusCode: StatusCodes.Status501NotImplemented);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
            {
                // Another instance may hold the database; report retryable instead of crashing.
                return Results.Json(new { error = $"Could not persist module settings: {ex.Message}" },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (Exception ex) when (IsProbeFailure(ex))
            {
                return ProbeFailureResult(id, ex);
            }
            return Results.Ok();
        });

        // The declarative description of a module's settings page. The dashboard renders the form
        // from this and writes the same JSON back through PUT /config, so a module never has to
        // ship markup and every module's page behaves identically. Modules without a schema get a
        // clear answer rather than an empty form, and the dashboard falls back to its JSON editor.
        app.MapGet("/api/modules/{id:int}/config/schema", async (int id) =>
        {
            LoadedModule? loaded = controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == id);
            if (loaded?.Module is IModuleSettingsSchema live)
                return Results.Json(SerializeSchema(live.GetSettingsSchema()), SchemaJsonOptions);
            if (loaded is not null)
                return Results.Json(new { error = "This module does not describe a settings schema." },
                    statusCode: StatusCodes.Status501NotImplemented);

            ModuleRegistryEntry? entry = controller.ModuleHost.GetRegistryEntries().FirstOrDefault(e => e.Id == id);
            if (entry is null)
                return Results.NotFound(new { error = $"Module {id} not found." });

            try
            {
                ModuleSettingsSchema? schema = await controller.ModuleHost.ProbeAsync(
                    entry, m => (m as IModuleSettingsSchema)?.GetSettingsSchema());
                if (schema is null)
                    return Results.Json(new { error = "This module does not describe a settings schema." },
                        statusCode: StatusCodes.Status501NotImplemented);
                return Results.Json(SerializeSchema(schema), SchemaJsonOptions);
            }
            catch (Exception ex) when (IsProbeFailure(ex))
            {
                return ProbeFailureResult(id, ex);
            }
        });

        // Operations a module exposes on its settings page (test a connection, sync a repository,
        // start an engine). Failures come back as data so the dashboard shows them inline.
        app.MapPost("/api/modules/{id:int}/config/action", async (int id, HttpContext context) =>
        {
            LoadedModule? loaded = controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == id);
            if (loaded is null)
                return Results.NotFound(new { error = $"Module {id} is not enabled. Enable it to run actions." });
            if (loaded.Module is not IModuleSettingsActions actions)
                return Results.Json(new { error = "This module does not expose settings actions." },
                    statusCode: StatusCodes.Status501NotImplemented);

            ModuleActionRequest? request = ParseActionRequest(
                await new StreamReader(context.Request.Body).ReadToEndAsync());
            if (request is null)
                return Results.BadRequest(new { error = "Request body must be a JSON object." });

            string actionId = request.Value.ActionId;
            string? parameter = request.Value.Parameter;
            IReadOnlyList<string> recordKeys = request.Value.RecordKeys;

            if (string.IsNullOrWhiteSpace(actionId))
                return Results.BadRequest(new { error = "An action id is required." });

            // Actions reach out to the network and the disk, so they run off the request thread
            // with a hard ceiling; a hung upstream must not tie up a dashboard request indefinitely.
            ModuleSettingsResult result;
            try
            {
                result = await Task.Run(() => actions.RunAction(actionId, parameter, recordKeys))
                    .WaitAsync(TimeSpan.FromMinutes(5), context.RequestAborted);
            }
            catch (TimeoutException)
            {
                result = ModuleSettingsResult.Failure("The operation timed out.");
            }
            catch (OperationCanceledException)
            {
                result = ModuleSettingsResult.Failure("The operation was cancelled.");
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException
                                       or HttpRequestException or TaskCanceledException
                                       or UnauthorizedAccessException or InvalidOperationException
                                       or ArgumentException or NotSupportedException)
            {
                Serilog.Log.Warning(ex, "Module {ModuleId} action {Action} failed", id, actionId);
                result = ModuleSettingsResult.Failure(ex.Message);
            }

            Serilog.Log.Debug("Module {ModuleId} action {Action}: ok={Ok} {Message}", id, actionId, result.Ok, result.Message);
            return Results.Json(result, SchemaJsonOptions);
        });
    }

    /// <summary>
    /// Applies a settings document when the module exposes the JSON surface. Returns false when it
    /// does not, so the caller can answer 501 without the probe lambda needing to.
    /// </summary>
    private static bool ApplyToLoaded(object module, string body)
    {
        if (module is not IModuleSettingsJson json)
            return false;
        json.ApplySettingsJson(body);
        return true;
    }

    /// <summary>
    /// Failures that mean "the module assembly could not be probed" rather than "the request was
    /// bad": a missing or tampered file, a contract mismatch, or a module that threw while being
    /// constructed or initialized. Their messages are already operator-facing headlines.
    /// </summary>
    private static bool IsProbeFailure(Exception ex) =>
        ex is FileNotFoundException or InvalidOperationException or TimeoutException
            or BadImageFormatException or TypeLoadException or MissingMethodException
            or System.IO.InvalidDataException;

    private static IResult ProbeFailureResult(int id, Exception ex) =>
        Results.Json(new { error = $"Module {id} could not be inspected: {ex.Message}" },
            statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// Serializes schema and action payloads: camelCase, nulls omitted, enums as lowerCamel words.
    /// The dashboard switches on the enum names, so they must stay stable on the wire.
    /// </summary>
    internal static JsonSerializerOptions SchemaJsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>
    /// Flattens a schema into the plain object the dashboard renders. Done explicitly rather than
    /// by serializing the Core types so the wire shape stays a deliberate, documented contract and
    /// Core stays free of serialization attributes. Internal so the tests can pin that contract.
    /// </summary>
    internal static object SerializeSchema(ModuleSettingsSchema schema) => new
    {
        notice = schema.Notice,
        groups = schema.Groups.Select(g => new
        {
            title = g.Title,
            hint = g.Hint,
            visibleWhen = Describe(g.VisibleWhen),
            fields = g.Fields.Select(DescribeField),
        }),
        actions = schema.Actions.Select(a => new
        {
            id = a.Id,
            label = a.Label,
            hint = a.Hint,
            recordListPath = a.RecordListPath,
            allowMultipleRecords = a.AllowMultipleRecords,
            inlineRecords = a.InlineRecords,
            prompt = a.Prompt,
            defaultInput = a.DefaultInput,
            confirm = a.Confirm,
            group = a.Group,
        }),
    };

    /// <summary>
    /// Ceiling on how many records one action request may name, so a hand-crafted body cannot ask a
    /// module to fan out over an unbounded list.
    /// </summary>
    private const int MaxActionRecordKeys = 200;

    /// <summary>Collects one selected record key, dropping blanks and anything past the ceiling.</summary>
    private static void AddRecordKey(List<string> keys, JsonElement element)
    {
        if (keys.Count >= MaxActionRecordKeys || element.ValueKind != JsonValueKind.String)
            return;

        string? key = element.GetString();
        if (!string.IsNullOrWhiteSpace(key))
            keys.Add(key);
    }

    /// <summary>
    /// What the dashboard sent for a settings action: which operation, the free text the operator
    /// typed when the action asked for any, and the records to run it on in the order chosen.
    /// </summary>
    internal readonly record struct ModuleActionRequest(string ActionId, string? Parameter, IReadOnlyList<string> RecordKeys);

    /// <summary>
    /// Reads an action request body. A multi-record action sends the whole <c>recordKeys</c> array
    /// and a single-record one sends <c>recordKey</c>; both are read either way, so an older
    /// dashboard keeps working against a module that has since learned to take several records.
    /// Anything that is not a JSON object — malformed JSON included — yields null so the caller can
    /// answer 400 rather than fault inside the module.
    /// </summary>
    internal static ModuleActionRequest? ParseActionRequest(string body)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            // GetString throws on a number or an object, so every property is type-checked first:
            // a hand-crafted body must not be able to fault the endpoint.
            string actionId = ReadString(root, "action") ?? "";
            string? parameter = ReadString(root, "parameter");

            List<string> keys = [];
            if (root.TryGetProperty("recordKeys", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement element in list.EnumerateArray())
                    AddRecordKey(keys, element);
            }

            if (keys.Count == 0 && root.TryGetProperty("recordKey", out var single))
                AddRecordKey(keys, single);

            return new ModuleActionRequest(actionId, parameter, keys);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static object DescribeField(ModuleSettingsField field) => new
    {
        path = field.Path,
        label = field.Label,
        kind = field.Kind.ToString().ToLowerInvariant(),
        hint = field.Hint,
        readOnly = field.ReadOnly,
        options = field.Options?.Select(o => new { value = o.Value, label = o.Label }).ToArray(),
        min = field.Min,
        max = field.Max,
        step = field.Step,
        placeholder = field.Placeholder,
        itemLabelPath = field.ItemLabelPath,
        addLabel = field.AddLabel,
        itemKeyImmutable = field.ItemKeyImmutable,
        fixedList = field.FixedList,
        visibleWhen = Describe(field.VisibleWhen),
        itemFields = field.ItemFields?.Select(DescribeField).ToArray(),
    };

    private static object? Describe(ModuleSettingsCondition? condition) => condition is null
        ? null
        : new
        {
            path = condition.Path,
            value = condition.Value,
            values = condition.Values is null || condition.Values.Count == 0 ? null : condition.Values.ToArray(),
            all = condition.All is null || condition.All.Count == 0 ? null : condition.All.Select(Describe).ToArray(),
        };
}