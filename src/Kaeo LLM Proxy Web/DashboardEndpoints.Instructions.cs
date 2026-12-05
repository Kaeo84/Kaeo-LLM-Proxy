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
    /// CRUD for the named instruction sets the Windows GUI manages on its Instructions tab. The
    /// full instruction text is served here — the model editor's picker keeps using the names-only
    /// view on /api/settings. Every mutation republishes the handler's private settings clone, so
    /// the running proxy injects the new text (and the compaction service picks up a changed
    /// compaction set) without a restart.
    /// </summary>
    private static void MapInstructions(WebApplication app, ProxyHostController controller)
    {
        app.MapGet("/api/instructions", () => Results.Json(controller.Settings.InstructionSets
            .Select(i => new { name = i.Name, description = i.Description, instructions = i.Instructions })
            .ToList()));

        app.MapPost("/api/instructions", (InstructionSetWrite write) =>
        {
            string? error = ValidateInstructionWrite(write, out string name, out string instructions);
            if (error is not null)
                return Results.BadRequest(new { error });

            lock (Sync)
            {
                List<InstructionSet> list = controller.Settings.InstructionSets;
                if (list.Any(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return Results.BadRequest(new { error = $"An instruction set named '{name}' already exists." });

                list.Add(new InstructionSet { Name = name, Description = NormalizeDescription(write.Description), Instructions = instructions });
                PersistInstructionSets(controller, mappingsChanged: false);

                // Republish so the running proxy injects the new set immediately.
                controller.Handler.UpdateSettings(controller.Settings);
            }

            return Results.Json(new { name, description = NormalizeDescription(write.Description), instructions });
        });

        app.MapPut("/api/instructions/{name}", (string name, InstructionSetWrite write) =>
        {
            string? error = ValidateInstructionWrite(write, out string newName, out string instructions);
            if (error is not null)
                return Results.BadRequest(new { error });

            lock (Sync)
            {
                List<InstructionSet> list = controller.Settings.InstructionSets;
                InstructionSet? existing = list.FirstOrDefault(
                    i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                    return Results.NotFound(new { error = $"Instruction set '{name}' not found." });

                if (list.Any(i => i != existing && string.Equals(i.Name, newName, StringComparison.OrdinalIgnoreCase)))
                    return Results.BadRequest(new { error = $"An instruction set named '{newName}' already exists." });

                string oldName = existing.Name;
                existing.Name = newName;
                existing.Description = NormalizeDescription(write.Description);
                existing.Instructions = instructions;

                // A rename follows every mapping that referenced the old name, exactly like the
                // Windows GUI's edit path, so no model silently loses its instruction set.
                bool renamed = !string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase);
                if (renamed)
                {
                    foreach (ModelMapping mapping in controller.Settings.ModelMappings)
                    {
                        if (string.Equals(mapping.InstructionSetName, oldName, StringComparison.OrdinalIgnoreCase))
                            mapping.InstructionSetName = newName;
                    }
                }

                PersistInstructionSets(controller, mappingsChanged: renamed);
                controller.Handler.UpdateSettings(controller.Settings);
            }

            return Results.Json(new { name = newName, description = NormalizeDescription(write.Description), instructions });
        });

        app.MapDelete("/api/instructions/{name}", (string name) =>
        {
            lock (Sync)
            {
                List<InstructionSet> list = controller.Settings.InstructionSets;
                InstructionSet? existing = list.FirstOrDefault(
                    i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                    return Results.NotFound(new { error = $"Instruction set '{name}' not found." });

                list.Remove(existing);

                // Mappings keep working without injection: the reference is cleared rather than
                // left dangling, mirroring the Windows GUI's removal path.
                int cleared = 0;
                foreach (ModelMapping mapping in controller.Settings.ModelMappings)
                {
                    if (string.Equals(mapping.InstructionSetName, existing.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        mapping.InstructionSetName = null;
                        cleared++;
                    }
                }

                PersistInstructionSets(controller, mappingsChanged: cleared > 0);
                controller.Handler.UpdateSettings(controller.Settings);

                return Results.Json(new { clearedMappings = cleared });
            }
        });
    }

    /// <summary>
    /// Shared validation for create and edit: a name and instruction text are both required,
    /// matching the Windows dialog's pre-close checks. Returns an error message or null.
    /// </summary>
    private static string? ValidateInstructionWrite(InstructionSetWrite write, out string name, out string instructions)
    {
        name = (write.Name ?? string.Empty).Trim();
        instructions = (write.Instructions ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
            return "Instruction set name is required.";
        if (string.IsNullOrWhiteSpace(instructions))
            return "Instructions text is required.";
        return null;
    }

    private static string? NormalizeDescription(string? description)
        => string.IsNullOrWhiteSpace(description) ? null : description.Trim();

    /// <summary>
    /// Persists the instruction sets (and the mapping table when a rename or removal touched it)
    /// to the database and settings file. A concurrent instance may briefly hold the database:
    /// degrade gracefully — the change is already applied in memory and republished to the
    /// handler — instead of failing the whole request.
    /// </summary>
    private static void PersistInstructionSets(ProxyHostController controller, bool mappingsChanged)
    {
        try
        {
            controller.Database.SaveInstructionSets(controller.Settings.InstructionSets);
            if (mappingsChanged)
                controller.Database.SaveModelMappings(controller.Settings.ModelMappings);
            controller.Settings.Save();
        }
        catch (Exception ex) when (ex is IOException or DbException)
        {
            Log.Warning(ex, "Could not persist instruction sets to the database; changes apply for this session only");
        }
    }
}