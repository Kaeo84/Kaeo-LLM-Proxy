using System.Text.Json.Nodes;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Module.TeamCity.Core;

namespace Kaeo.LlmProxy.Module.TeamCity;

/// <summary>
/// JSON settings surface for the web dashboard, over the same persisted settings the WinForms page
/// edits: the <c>mcp_teamcity_settings</c> scalars plus the known build types, which live in their
/// own table.
/// </summary>
/// <remarks>
/// The build type list is added to the same document so the dashboard sees one settings page rather
/// than two. On the way back in, an absent property means "this save does not touch that table" —
/// only a present array rewrites it — so a partial save can never empty the list.
/// </remarks>
public sealed partial class TeamCityModule : IModuleSettingsJson
{
    internal const string BuildTypesProperty = "buildTypes";

    string IModuleSettingsJson.GetSettingsJson()
    {
        JsonObject doc = ModuleSettingsJson.SerializeObject(Repository.LoadSettings());

        doc[BuildTypesProperty] = new JsonArray(Repository.LoadBuildTypes()
            .Select(b => (JsonNode)new JsonObject
            {
                ["id"] = b.Id,
                ["name"] = b.Name,
                ["project"] = b.Project,
            })
            .ToArray());

        return ModuleSettingsJson.ToJson(doc);
    }

    void IModuleSettingsJson.ApplySettingsJson(string json)
    {
        TeamCitySettings settings = ModuleSettingsJson.Deserialize<TeamCitySettings>(json);

        ModuleSettingsJson.RequireRange(settings.TimeoutSeconds, 5, 300, nameof(settings.TimeoutSeconds));
        ModuleSettingsJson.RequireRange(settings.MaxWaitSeconds, 30, 3600, nameof(settings.MaxWaitSeconds));
        ModuleSettingsJson.RequireRange(settings.LogTailLines, 50, 5_000, nameof(settings.LogTailLines));
        ModuleSettingsJson.RequireRange(settings.MaxLogBytes, 10_000, 2_000_000, nameof(settings.MaxLogBytes));
        ModuleSettingsJson.RequireRange(
            settings.MaxArtifactBytes, 1_000, 2_000_000, nameof(settings.MaxArtifactBytes));

        // Validate the URL here rather than at first use: a typo on the page should say so when it
        // is saved, not on the next ci_status call.
        if (!string.IsNullOrWhiteSpace(settings.ServerUrl))
        {
            try
            {
                TeamCityClient.ValidateBase(settings.ServerUrl);
            }
            catch (TeamCityException ex)
            {
                throw new ArgumentException(ex.Message, nameof(settings.ServerUrl));
            }
        }

        settings.BuildTypes = [];
        Repository.SaveSettings(settings);

        List<BuildTypeDto>? buildTypes = ModuleSettingsJson.ReadCollection<BuildTypeDto>(json, BuildTypesProperty);
        if (buildTypes is not null)
        {
            List<TeamCityBuildTypeConfig> parsed = [];
            foreach (BuildTypeDto entry in buildTypes)
            {
                string id = (entry.Id ?? string.Empty).Trim();
                if (id.Length == 0)
                    throw new ArgumentException("Every known build type needs TeamCity's build type id.");

                if (parsed.Any(b => b.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException($"Build type '{id}' is listed twice.");

                parsed.Add(new TeamCityBuildTypeConfig
                {
                    Id = id,
                    Name = string.IsNullOrWhiteSpace(entry.Name) ? id : entry.Name.Trim(),
                    Project = (entry.Project ?? string.Empty).Trim(),
                });
            }

            Repository.ReplaceBuildTypes(parsed);
        }
    }

    private sealed class BuildTypeDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Project { get; set; }
    }
}
