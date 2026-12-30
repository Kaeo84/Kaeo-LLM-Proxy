using Kaeo.LlmProxy.Core.Models;
using Kaeo.LlmProxy.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Kaeo.LlmProxy.Web;

internal static partial class DashboardEndpoints
{
    // Named, reusable decision flows. A flow is its own record (name + step graph) so several model
    // mappings can run the same graph; the dashboard's Flows tab edits these, and the mapping
    // dialog picks one by id. Deleting a flow clears the reference on mappings that pointed at it
    // rather than orphaning the pointer.
    private static void MapFlows(WebApplication app, AppSettings settings, ProxyHostController controller)
    {
        app.MapGet("/api/flows", () =>
        {
            lock (AppSettings.ModelMappingsSyncRoot)
                return Results.Json(settings.Flows);
        });

        app.MapPost("/api/flows", (FlowRecord flow) =>
        {
            lock (AppSettings.ModelMappingsSyncRoot)
            {
                List<FlowRecord> list = settings.Flows;
                int max = list.Count == 0 ? 0 : list.Max(f => f.Id);
                flow.Id = max + 1;
                flow.Name = UniqueFlowName(list, flow.Name);
                list.Add(flow);
                controller.Database.SaveFlows(list);
            }
            return Results.Json(flow);
        });

        app.MapPut("/api/flows/{id:int}", (int id, FlowRecord flow) =>
        {
            lock (AppSettings.ModelMappingsSyncRoot)
            {
                List<FlowRecord> list = settings.Flows;
                int idx = list.FindIndex(f => f.Id == id);
                if (idx < 0)
                    return Results.NotFound(new { error = $"Flow {id} not found." });
                flow.Id = id;
                flow.Name = UniqueFlowName(list, flow.Name, id);
                list[idx] = flow;
                controller.Database.SaveFlows(list);
            }
            return Results.Json(flow);
        });

        app.MapDelete("/api/flows/{id:int}", (int id) =>
        {
            lock (AppSettings.ModelMappingsSyncRoot)
            {
                List<FlowRecord> list = settings.Flows;
                if (list.RemoveAll(f => f.Id == id) == 0)
                    return Results.NotFound(new { error = $"Flow {id} not found." });
                foreach (ModelMapping mapping in settings.ModelMappings)
                {
                    if (mapping.FlowId == id)
                        mapping.FlowId = null;
                }
                controller.Database.SaveFlows(list);
                controller.Database.SaveModelMappings(settings.ModelMappings);
            }
            return Results.Ok(new { deleted = id });
        });

        app.MapPost("/api/flows/{id:int}/duplicate", (int id) =>
        {
            lock (AppSettings.ModelMappingsSyncRoot)
            {
                List<FlowRecord> list = settings.Flows;
                FlowRecord? source = list.FirstOrDefault(f => f.Id == id);
                if (source is null)
                    return Results.NotFound(new { error = $"Flow {id} not found." });
                FlowRecord copy = source.Duplicate();
                int max = list.Count == 0 ? 0 : list.Max(f => f.Id);
                copy.Id = max + 1;
                copy.Name = UniqueFlowName(list, copy.Name);
                list.Add(copy);
                controller.Database.SaveFlows(list);
                return Results.Json(copy);
            }
        });
    }

    // Keeps flow names unique so the dashboard list and the Windows tab stay unambiguous; an
    // existing flow keeps its own name when it is the one being edited.
    private static string UniqueFlowName(List<FlowRecord> list, string name, int exceptId = -1)
    {
        string candidate = string.IsNullOrWhiteSpace(name) ? "flow" : name.Trim();
        int suffix = 2;
        while (list.Any(f => f.Id != exceptId && string.Equals(f.Name, candidate, StringComparison.OrdinalIgnoreCase)))
            candidate = $"{name.Trim()} {suffix++}";
        return candidate;
    }
}
