using System.Data.Common;
using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Serilog;

namespace Kaeo.LlmProxy.Web;

internal static partial class DashboardEndpoints
{
    /// <summary>
    /// CRUD for the named stored prompts the Windows GUI manages on its Stored Prompts tab. The
    /// full prompt text is served here — the model editor's picker keeps using the names-only
    /// view on /api/settings. Every mutation republishes the handler's private settings clone, so
    /// the running proxy injects the new text (and the compaction service picks up a changed
    /// compaction set) without a restart.
    /// </summary>
    private static void MapStoredPrompts(WebApplication app, ProxyHostController controller)
    {
        app.MapGet("/api/stored-prompts", () => Results.Json(controller.Settings.StoredPrompts
            .Select(i => new { name = i.Name, description = i.Description, prompt = i.Prompt })
            .ToList()));

        app.MapPost("/api/stored-prompts", (StoredPromptWrite write) =>
        {
            string? error = ValidateStoredPromptWrite(write, out string name, out string prompt);
            if (error is not null)
                return Results.BadRequest(new { error });

            lock (Sync)
            {
                List<StoredPrompt> list = controller.Settings.StoredPrompts;
                if (list.Any(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return Results.BadRequest(new { error = $"A stored prompt named '{name}' already exists." });

                list.Add(new StoredPrompt { Name = name, Description = NormalizeDescription(write.Description), Prompt = prompt });
                PersistStoredPrompts(controller, mappingsChanged: false);

                // Republish so the running proxy injects the new set immediately.
                controller.Handler.UpdateSettings(controller.Settings);
            }

            return Results.Json(new { name, description = NormalizeDescription(write.Description), prompt });
        });

        app.MapPut("/api/stored-prompts/{name}", (string name, StoredPromptWrite write) =>
        {
            string? error = ValidateStoredPromptWrite(write, out string newName, out string prompt);
            if (error is not null)
                return Results.BadRequest(new { error });

            lock (Sync)
            {
                List<StoredPrompt> list = controller.Settings.StoredPrompts;
                StoredPrompt? existing = list.FirstOrDefault(
                    i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                    return Results.NotFound(new { error = $"Stored prompt '{name}' not found." });

                if (list.Any(i => i != existing && string.Equals(i.Name, newName, StringComparison.OrdinalIgnoreCase)))
                    return Results.BadRequest(new { error = $"A stored prompt named '{newName}' already exists." });

                string oldName = existing.Name;
                existing.Name = newName;
                existing.Description = NormalizeDescription(write.Description);
                existing.Prompt = prompt;

                // A rename follows every mapping that referenced the old name, exactly like the
                // Windows GUI's edit path, so no model silently loses its instruction set.
                bool renamed = !string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase);
                if (renamed)
                {
                    foreach (ModelMapping mapping in controller.Settings.ModelMappings)
                    {
                        if (string.Equals(mapping.StoredPromptName, oldName, StringComparison.OrdinalIgnoreCase))
                            mapping.StoredPromptName = newName;
                    }
                }

                PersistStoredPrompts(controller, mappingsChanged: renamed);
                controller.Handler.UpdateSettings(controller.Settings);
            }

            return Results.Json(new { name = newName, description = NormalizeDescription(write.Description), prompt });
        });

        app.MapDelete("/api/stored-prompts/{name}", (string name) =>
        {
            lock (Sync)
            {
                List<StoredPrompt> list = controller.Settings.StoredPrompts;
                StoredPrompt? existing = list.FirstOrDefault(
                    i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                    return Results.NotFound(new { error = $"Stored prompt '{name}' not found." });

                list.Remove(existing);

                // Mappings keep working without injection: the reference is cleared rather than
                // left dangling, mirroring the Windows GUI's removal path.
                int cleared = 0;
                foreach (ModelMapping mapping in controller.Settings.ModelMappings)
                {
                    if (string.Equals(mapping.StoredPromptName, existing.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        mapping.StoredPromptName = null;
                        cleared++;
                    }
                }

                PersistStoredPrompts(controller, mappingsChanged: cleared > 0);
                controller.Handler.UpdateSettings(controller.Settings);

                return Results.Json(new { clearedMappings = cleared });
            }
        });
    }

    /// <summary>
    /// Shared validation for create and edit: a name and prompt text are both required,
    /// matching the Windows dialog's pre-close checks. Returns an error message or null.
    /// </summary>
    private static string? ValidateStoredPromptWrite(StoredPromptWrite write, out string name, out string prompt)
    {
        name = (write.Name ?? string.Empty).Trim();
        prompt = (write.Prompt ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
            return "Stored prompt name is required.";
        if (string.IsNullOrWhiteSpace(prompt))
            return "Stored prompt text is required.";
        return null;
    }

    private static string? NormalizeDescription(string? description)
        => string.IsNullOrWhiteSpace(description) ? null : description.Trim();

    /// <summary>
    /// Persists the stored prompts (and the mapping table when a rename or removal touched it)
    /// to the database and settings file. A concurrent instance may briefly hold the database:
    /// degrade gracefully — the change is already applied in memory and republished to the
    /// handler — instead of failing the whole request.
    /// </summary>
    private static void PersistStoredPrompts(ProxyHostController controller, bool mappingsChanged)
    {
        try
        {
            controller.Database.SaveStoredPrompts(controller.Settings.StoredPrompts);
            if (mappingsChanged)
                controller.Database.SaveModelMappings(controller.Settings.ModelMappings);
            controller.Settings.Save();
        }
        catch (Exception ex) when (ex is IOException or DbException)
        {
            Log.Warning(ex, "Could not persist stored prompts to the database; changes apply for this session only");
        }
    }
}