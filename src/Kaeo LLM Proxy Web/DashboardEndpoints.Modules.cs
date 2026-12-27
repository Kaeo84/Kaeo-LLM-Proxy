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
        // shown. Everything settings-related is answered from the loaded set instead: a module that
        // is disabled or failed to load has no live object to describe or configure, and offering a
        // form for it would mean inventing a settings surface the module never shipped.
        app.MapGet("/api/modules", () => Results.Json(controller.ModuleHost.GetRegistryEntries().Select(e =>
        {
            LoadedModule? loaded = controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == e.Id);
            return new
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
                hasSettings = loaded?.Module is IModuleSettingsJson or IModuleSettingsSchema,
            };
        }).ToList()));

        app.MapPost("/api/modules/{id:int}/toggle", async (int id, ModuleToggle body) =>
        {
            ModuleRegistryEntry? entry = controller.ModuleHost.GetRegistryEntries().FirstOrDefault(e => e.Id == id);
            if (entry is null)
                return Results.NotFound(new { error = $"Module {id} not found." });
            await controller.ModuleHost.SetEnabledAsync(entry, body.Enabled);
            return Results.Json(new { id, isEnabled = body.Enabled });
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

        app.MapGet("/api/modules/{id:int}/config", (int id) =>
        {
            LoadedModule? loaded = controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == id);
            if (loaded is null)
                return Results.NotFound(new { error = $"Module {id} is not loaded." });
            if (loaded.Module is not IModuleSettingsJson json)
                return Results.Json(new { error = "This module does not expose JSON settings." }, statusCode: StatusCodes.Status501NotImplemented);
            return Results.Content(json.GetSettingsJson(), "application/json");
        });

        app.MapPut("/api/modules/{id:int}/config", async (int id, HttpContext context) =>
        {
            LoadedModule? loaded = controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == id);
            if (loaded is null)
                return Results.NotFound(new { error = $"Module {id} is not loaded." });
            if (loaded.Module is not IModuleSettingsJson json)
                return Results.Json(new { error = "This module does not expose JSON settings." }, statusCode: StatusCodes.Status501NotImplemented);

            using var reader = new StreamReader(context.Request.Body);
            string body = await reader.ReadToEndAsync();
            try
            {
                json.ApplySettingsJson(body);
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
            return Results.Ok();
        });

        // The declarative description of a module's settings page. The dashboard renders the form
        // from this and writes the same JSON back through PUT /config, so a module never has to
        // ship markup and every module's page behaves identically. Modules without a schema get a
        // clear answer rather than an empty form, and the dashboard falls back to its JSON editor.
        app.MapGet("/api/modules/{id:int}/config/schema", (int id) =>
        {
            LoadedModule? loaded = controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == id);
            if (loaded is null)
                return Results.NotFound(new { error = $"Module {id} is not loaded." });
            if (loaded.Module is not IModuleSettingsSchema schema)
                return Results.Json(new { error = "This module does not describe a settings schema." },
                    statusCode: StatusCodes.Status501NotImplemented);

            return Results.Json(SerializeSchema(schema.GetSettingsSchema()), SchemaJsonOptions);
        });

        // Operations a module exposes on its settings page (test a connection, sync a repository,
        // start an engine). Failures come back as data so the dashboard shows them inline.
        app.MapPost("/api/modules/{id:int}/config/action", async (int id, HttpContext context) =>
        {
            LoadedModule? loaded = controller.ModuleHost.LoadedModules.FirstOrDefault(l => l.Entry.Id == id);
            if (loaded is null)
                return Results.NotFound(new { error = $"Module {id} is not loaded." });
            if (loaded.Module is not IModuleSettingsActions actions)
                return Results.Json(new { error = "This module does not expose settings actions." },
                    statusCode: StatusCodes.Status501NotImplemented);

            string body = await new StreamReader(context.Request.Body).ReadToEndAsync();
            string actionId;
            string? recordKey;
            try
            {
                using var doc = JsonDocument.Parse(body);
                actionId = doc.RootElement.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
                recordKey = doc.RootElement.TryGetProperty("recordKey", out var k) ? k.GetString() : null;
            }
            catch (System.Text.Json.JsonException)
            {
                return Results.BadRequest(new { error = "Request body must be a JSON object." });
            }

            if (string.IsNullOrWhiteSpace(actionId))
                return Results.BadRequest(new { error = "An action id is required." });

            // Actions reach out to the network and the disk, so they run off the request thread
            // with a hard ceiling; a hung upstream must not tie up a dashboard request indefinitely.
            ModuleSettingsResult result;
            try
            {
                result = await Task.Run(() => actions.RunAction(actionId, recordKey))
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
    /// Core stays free of serialization attributes.
    /// </summary>
    private static object SerializeSchema(ModuleSettingsSchema schema) => new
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
            confirm = a.Confirm,
            group = a.Group,
        }),
    };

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