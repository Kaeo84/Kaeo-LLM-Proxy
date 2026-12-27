using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kaeo.LlmProxy.Module.TeamCity.Core;

/// <summary>A command-line build step to add to a build configuration.</summary>
public sealed class TeamCityStepSpec
{
    public string Name { get; init; } = "Build";

    /// <summary>Shell command run through TeamCity's command-line runner.</summary>
    public string? Command { get; init; }

    /// <summary>Runner type. Defaults to the command-line runner when <see cref="Command"/> is given.</summary>
    public string? Type { get; init; }

    /// <summary>Raw runner properties, for runners the module has no dedicated shape for.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Properties { get; init; } = Array.Empty<KeyValuePair<string, string>>();
}

/// <summary>A trigger to add to a build configuration.</summary>
public sealed class TeamCityTriggerSpec
{
    public string Type { get; init; } = "vcsTrigger";

    public string? Name { get; init; }

    /// <summary>Branch spec the trigger watches, e.g. <c>+:refs/heads/main</c>.</summary>
    public string? BranchFilter { get; init; }

    /// <summary>Seconds of quiet before a commit is considered ready to build.</summary>
    public string? QuietPeriodSeconds { get; init; }

    public IReadOnlyList<KeyValuePair<string, string>> Properties { get; init; } = Array.Empty<KeyValuePair<string, string>>();
}

/// <summary>
/// Creates and adjusts TeamCity configuration: projects, VCS roots, build configurations, steps,
/// triggers, parameters, artifact rules and agent requirements.
/// </summary>
/// <remarks>
/// Payloads are assembled with <see cref="JsonNode"/> rather than string concatenation so that a
/// script body or branch name containing quotes cannot corrupt the document. The endpoint shapes
/// here were verified against the server: sub-resources are addressed as
/// <c>buildTypes/id:X/&lt;collection&gt;</c>, a VCS root is attached through <c>vcs-root-entries</c>
/// (not <c>vcsRoots</c>), and a single build setting is written with
/// <c>PUT buildTypes/id:X/settings/&lt;name&gt;</c> carrying a name/value object.
/// </remarks>
public sealed class TeamCityProvisioner
{
    /// <summary>
    /// Checkout rules, artifact rules and build number patterns are full of characters the default
    /// JSON encoder would escape into \u002A sequences. Writing them plainly keeps what TeamCity
    /// records for each change readable.
    /// </summary>
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const int ConfigMaxBytes = 400_000;

    private readonly TeamCityClient _client;

    public TeamCityProvisioner(TeamCityClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    // ── Reads ────────────────────────────────────────────────────────────────

    /// <summary>Lists projects so a caller can see where a new configuration would live.</summary>
    public async Task<string> ListProjectsAsync(string? parent, CancellationToken cancellationToken)
    {
        string locator = string.IsNullOrWhiteSpace(parent) ? string.Empty : $",parentProject:{TeamCityClient.Encode(parent)}";
        string query = $"locator={locator}&fields=project(id,name,parentProjectId,archived)";
        return await _client.ReadAsync("projects", query, ConfigMaxBytes, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns the full configuration of one build configuration as JSON text.</summary>
    public async Task<string> DescribeBuildTypeAsync(string buildTypeId, CancellationToken cancellationToken)
    {
        string query = "fields=" + TeamCityClient.Encode(
            "buildType(id,name,description,projectId,paused,"
            + "settings(property(name,value)),"
            + "parameters(property(name,value)),"
            + "vcs-root-entries(vcs-root-entry(id,checkout-rules,vcs-root(id,name,vcsName,properties(property(name,value))))),"
            + "steps(step(id,name,type,enabled,properties(property(name,value)))),"
            + "triggers(trigger(id,type,name,disabled,properties(property(name,value)))),"
            + "features(feature(id,type,properties(property(name,value)))),"
            + "agent-requirements(agent-requirement(id,type,properties(property(name,value)))))");

        return await _client.ReadAsync(
            $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}", query, ConfigMaxBytes, cancellationToken)
            .ConfigureAwait(false);
    }

    // ── Projects ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a project. TeamCity derives an id from the name unless one is supplied, and the
    /// created id is what every later call in the same flow must use.
    /// </summary>
    public async Task<string> CreateProjectAsync(
        string name, string? parentProject, string? externalId, CancellationToken cancellationToken)
    {
        JsonObject body = new() { ["name"] = name };
        if (!string.IsNullOrWhiteSpace(externalId)) body["id"] = externalId;
        if (!string.IsNullOrWhiteSpace(parentProject))
            body["parentProject"] = new JsonObject { ["id"] = parentProject };

        string json = await _client.PostAsync(
            "projects", body.ToJsonString(WriteOptions), $"creating the project '{name}'", cancellationToken)
            .ConfigureAwait(false);

        return ReadCreatedId(json, "project");
    }

    // ── VCS roots ────────────────────────────────────────────────────────────

    /// <summary>Creates a Git VCS root under <paramref name="project"/>.</summary>
    public async Task<string> CreateVcsRootAsync(
        string project, string name, string gitUrl, string? branch, string? checkoutRules,
        IReadOnlyList<KeyValuePair<string, string>>? extraProperties, CancellationToken cancellationToken)
    {
        List<KeyValuePair<string, string>> properties = new()
        {
            new("url", gitUrl),
            new("branchSpec", string.IsNullOrWhiteSpace(branch) ? "refs/heads/main" : branch),
        };

        if (!string.IsNullOrWhiteSpace(checkoutRules))
            properties.Add(new("checkoutRules", checkoutRules));

        if (extraProperties is not null) properties.AddRange(extraProperties);

        JsonObject body = new()
        {
            ["name"] = name,
            ["vcsName"] = "jetbrains.git",
            ["project"] = new JsonObject { ["id"] = project },
            ["properties"] = PropertyArray(properties),
        };

        string json = await _client.PostAsync(
            "vcs-roots", body.ToJsonString(WriteOptions), $"creating the VCS root '{name}'", cancellationToken)
            .ConfigureAwait(false);

        return ReadCreatedId(json, "VCS root");
    }

    /// <summary>Attaches an existing VCS root to a build configuration.</summary>
    public async Task AttachVcsRootAsync(
        string buildTypeId, string vcsRootId, string? checkoutRules, CancellationToken cancellationToken)
    {
        JsonObject body = new()
        {
            ["vcs-root"] = new JsonObject { ["id"] = vcsRootId },
        };

        if (!string.IsNullOrWhiteSpace(checkoutRules)) body["checkout-rules"] = checkoutRules;

        await _client.PostAsync(
            $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}/vcs-root-entries",
            body.ToJsonString(WriteOptions),
            $"attaching the VCS root '{vcsRootId}' to '{buildTypeId}'",
            cancellationToken).ConfigureAwait(false);
    }

    // ── Build configurations ─────────────────────────────────────────────────

    /// <summary>Creates an empty build configuration under <paramref name="project"/>.</summary>
    public async Task<string> CreateBuildTypeAsync(
        string project, string name, string? externalId, string? description, CancellationToken cancellationToken)
    {
        JsonObject body = new()
        {
            ["name"] = name,
            ["project"] = new JsonObject { ["id"] = project },
        };

        if (!string.IsNullOrWhiteSpace(externalId)) body["id"] = externalId;
        if (!string.IsNullOrWhiteSpace(description)) body["description"] = description;

        string json = await _client.PostAsync(
            "buildTypes", body.ToJsonString(WriteOptions), $"creating the build configuration '{name}'", cancellationToken)
            .ConfigureAwait(false);

        return ReadCreatedId(json, "build configuration");
    }

    /// <summary>Sets a single build setting such as <c>buildNumberPattern</c>.</summary>
    public async Task SetSettingAsync(
        string buildTypeId, string name, string value, CancellationToken cancellationToken)
    {
        JsonObject body = new() { ["name"] = name, ["value"] = value };

        await _client.PutAsync(
            $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}/settings/{TeamCityClient.Encode(name)}",
            body.ToJsonString(WriteOptions),
            $"setting '{name}' on '{buildTypeId}'",
            cancellationToken).ConfigureAwait(false);
    }

    // ── Parameters ───────────────────────────────────────────────────────────

    /// <summary>Creates or updates a parameter. Existing values are replaced, not duplicated.</summary>
    public async Task SetParameterAsync(
        string buildTypeId, string name, string value, CancellationToken cancellationToken)
    {
        string path = $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}";
        JsonObject body = new() { ["name"] = name, ["value"] = value };
        string encoded = TeamCityClient.Encode(name);

        if (await ExistsAsync($"{path}/parameters/name:{encoded}", cancellationToken).ConfigureAwait(false))
        {
            await _client.PutAsync($"{path}/parameters/{encoded}", body.ToJsonString(WriteOptions),
                $"updating the parameter '{name}'", cancellationToken).ConfigureAwait(false);
            return;
        }

        await _client.PostAsync($"{path}/parameters", body.ToJsonString(WriteOptions),
            $"adding the parameter '{name}'", cancellationToken).ConfigureAwait(false);
    }

    public Task RemoveParameterAsync(string buildTypeId, string name, CancellationToken cancellationToken)
        => _client.DeleteAsync(
            $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}/parameters/{TeamCityClient.Encode(name)}",
            $"the parameter '{name}'", cancellationToken);

    // ── Steps ────────────────────────────────────────────────────────────────

    /// <summary>Adds a build step and returns the id TeamCity assigned it.</summary>
    public async Task<string> AddStepAsync(
        string buildTypeId, TeamCityStepSpec spec, CancellationToken cancellationToken)
    {
        List<KeyValuePair<string, string>> properties = new(spec.Properties);

        string type = spec.Type ?? "simpleRunner";
        if (spec.Type is null && !string.IsNullOrWhiteSpace(spec.Command))
        {
            // The command-line runner runs an inline script when these two are set, which is how
            // the existing module builds are defined.
            properties.Add(new("use.custom.script", "true"));
            properties.Add(new("script.content", spec.Command!));
        }

        JsonObject body = new()
        {
            ["name"] = spec.Name,
            ["type"] = type,
            ["enabled"] = true,
            ["properties"] = PropertyArray(properties),
        };

        string json = await _client.PostAsync(
            $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}/steps",
            body.ToJsonString(WriteOptions), $"adding the step '{spec.Name}'", cancellationToken)
            .ConfigureAwait(false);

        return ReadCreatedId(json, "step");
    }

    public Task RemoveStepAsync(string buildTypeId, string stepId, CancellationToken cancellationToken)
        => _client.DeleteAsync(
            $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}/steps/{TeamCityClient.Encode(stepId)}",
            $"the step '{stepId}'", cancellationToken);

    // ── Triggers ─────────────────────────────────────────────────────────────

    /// <summary>Adds a trigger and returns the id TeamCity assigned it.</summary>
    public async Task<string> AddTriggerAsync(
        string buildTypeId, TeamCityTriggerSpec spec, CancellationToken cancellationToken)
    {
        List<KeyValuePair<string, string>> properties = new();

        if (string.Equals(spec.Type, "vcsTrigger", StringComparison.OrdinalIgnoreCase))
        {
            properties.Add(new("branchFilter", string.IsNullOrWhiteSpace(spec.BranchFilter)
                ? "refs/heads/**"
                : spec.BranchFilter!));
            properties.Add(new("quietPeriodMode", "DO_NOT_CHANGE"));
            properties.Add(new("quietPeriod", spec.QuietPeriodSeconds ?? "0"));
        }

        properties.AddRange(spec.Properties);

        JsonObject body = new()
        {
            ["type"] = spec.Type,
            ["disabled"] = false,
            ["properties"] = PropertyArray(properties),
        };

        if (!string.IsNullOrWhiteSpace(spec.Name)) body["name"] = spec.Name;

        string json = await _client.PostAsync(
            $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}/triggers",
            body.ToJsonString(WriteOptions), $"adding a {spec.Type} trigger", cancellationToken)
            .ConfigureAwait(false);

        return ReadCreatedId(json, "trigger");
    }

    public Task RemoveTriggerAsync(string buildTypeId, string triggerId, CancellationToken cancellationToken)
        => _client.DeleteAsync(
            $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}/triggers/{TeamCityClient.Encode(triggerId)}",
            $"the trigger '{triggerId}'", cancellationToken);

    // ── Artifacts ────────────────────────────────────────────────────────────

    /// <summary>
    /// Replaces the build's artifact publishing paths. The build type carries at most one artifact
    /// feature, so an existing one is updated rather than a second one added.
    /// </summary>
    public async Task SetArtifactPathsAsync(
        string buildTypeId, string paths, CancellationToken cancellationToken)
    {
        string path = $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}";
        List<KeyValuePair<string, string>> properties = new() { new("build.artifact.paths", paths) };

        string? existing = await FindFeatureAsync(
            buildTypeId, "BuildArtifacts", cancellationToken).ConfigureAwait(false);

        JsonObject body = new()
        {
            ["type"] = "BuildArtifacts",
            ["properties"] = PropertyArray(properties),
        };

        if (existing is not null)
        {
            await _client.PutAsync($"{path}/features/{TeamCityClient.Encode(existing)}",
                body.ToJsonString(WriteOptions), "updating artifact publishing", cancellationToken).ConfigureAwait(false);
            return;
        }

        await _client.PostAsync($"{path}/features", body.ToJsonString(WriteOptions),
            "enabling artifact publishing", cancellationToken).ConfigureAwait(false);
    }

    // ── Agent requirements ───────────────────────────────────────────────────

    /// <summary>Adds an agent requirement such as "the agent's OS name starts with Linux".</summary>
    public async Task AddAgentRequirementAsync(
        string buildTypeId, string condition, string propertyName, string value,
        CancellationToken cancellationToken)
    {
        // Requirements are properties named property-name / property-value, not flat fields; the
        // server rejects the flat form outright.
        JsonObject body = new()
        {
            ["type"] = condition,
            ["properties"] = PropertyArray(new[]
            {
                new KeyValuePair<string, string>("property-name", propertyName),
                new KeyValuePair<string, string>("property-value", value),
            }),
        };

        await _client.PostAsync(
            $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}/agent-requirements",
            body.ToJsonString(WriteOptions), $"adding the agent requirement '{propertyName}'", cancellationToken)
            .ConfigureAwait(false);
    }

    // ── Deletion ─────────────────────────────────────────────────────────────

    public Task DeleteBuildTypeAsync(string buildTypeId, CancellationToken cancellationToken)
        => _client.DeleteAsync($"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}",
            $"the build configuration '{buildTypeId}'", cancellationToken);

    public Task DeleteProjectAsync(string projectId, CancellationToken cancellationToken)
        => _client.DeleteAsync($"projects/id:{TeamCityClient.Encode(projectId)}",
            $"the project '{projectId}'", cancellationToken);

    public Task DeleteVcsRootAsync(string vcsRootId, CancellationToken cancellationToken)
        => _client.DeleteAsync($"vcs-roots/id:{TeamCityClient.Encode(vcsRootId)}",
            $"the VCS root '{vcsRootId}'", cancellationToken);

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static JsonObject PropertyArray(IReadOnlyCollection<KeyValuePair<string, string>> entries)
    {
        JsonArray array = new();
        foreach (KeyValuePair<string, string> entry in entries)
            array.Add(new JsonObject { ["name"] = entry.Key, ["value"] = entry.Value });

        return new JsonObject { ["property"] = array };
    }

    private static string ReadCreatedId(string json, string what)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("id", out JsonElement id)
                && id.ValueKind == JsonValueKind.String)
            {
                return id.GetString()!;
            }
        }
        catch (JsonException)
        {
            // Fall through: the server accepted the request, so report what it said rather than fail.
        }

        throw new TeamCityException($"TeamCity created the {what} but did not return an id. Response: {json}");
    }

    private async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await _client.ReadAsync(path, null, 100_000, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TeamCityException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private async Task<string?> FindFeatureAsync(
        string buildTypeId, string featureType, CancellationToken cancellationToken)
    {
        string query = "fields=" + TeamCityClient.Encode("feature(id,type)");
        string json;
        try
        {
            json = await _client.ReadAsync(
                $"buildTypes/id:{TeamCityClient.Encode(buildTypeId)}/features",
                query, ConfigMaxBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (TeamCityException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("feature", out JsonElement features)
                && features.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement feature in features.EnumerateArray())
                {
                    if (feature.TryGetProperty("type", out JsonElement type)
                        && type.ValueKind == JsonValueKind.String
                        && type.GetString()?.Equals(featureType, StringComparison.OrdinalIgnoreCase) == true
                        && feature.TryGetProperty("id", out JsonElement id)
                        && id.ValueKind == JsonValueKind.String)
                    {
                        return id.GetString();
                    }
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    // ── Spec parsing ─────────────────────────────────────────────────────────

    /// <summary>
    /// Parses the JSON the caller supplies for <c>steps</c>. Accepts
    /// <c>[{"name":"Build","command":"make"}]</c> and the advanced
    /// <c>[{"name":"…","type":"…","property":["k=v"]}]</c> form.
    /// </summary>
    public static IReadOnlyList<TeamCityStepSpec> ParseSteps(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<TeamCityStepSpec>();

        List<TeamCityStepSpec> specs = new();
        using JsonDocument doc = ParseOrThrow(json, "steps");

        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new TeamCityException("steps must be a JSON array of step objects.");

        foreach (JsonElement element in doc.RootElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
                throw new TeamCityException("Each step must be a JSON object with a name and a command.");

            specs.Add(new TeamCityStepSpec
            {
                Name = ReadString(element, "name") ?? "Build",
                Command = ReadString(element, "command"),
                Type = ReadString(element, "type"),
                Properties = ReadProperties(element),
            });
        }

        return specs;
    }

    /// <summary>Parses the JSON the caller supplies for a single trigger.</summary>
    public static TeamCityTriggerSpec? ParseTrigger(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        if (json.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return null;

        using JsonDocument doc = ParseOrThrow(json, "trigger");
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new TeamCityException("trigger must be a JSON object, e.g. {\"type\":\"vcsTrigger\"}.");

        JsonElement element = doc.RootElement;
        return new TeamCityTriggerSpec
        {
            Type = ReadString(element, "type") ?? "vcsTrigger",
            Name = ReadString(element, "name"),
            BranchFilter = ReadString(element, "branchFilter"),
            QuietPeriodSeconds = ReadString(element, "quietPeriod"),
            Properties = ReadProperties(element),
        };
    }

    /// <summary>Parses <c>name=value</c> entries into parameters.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> ParseParameters(IEnumerable<string>? entries)
    {
        List<KeyValuePair<string, string>> parameters = new();
        foreach (string entry in entries ?? Array.Empty<string>())
        {
            int separator = entry.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
                throw new TeamCityException($"Parameter '{entry}' is not in name=value form.");

            parameters.Add(new(entry[..separator].Trim(), entry[(separator + 1)..]));
        }

        return parameters;
    }

    private static JsonDocument ParseOrThrow(string json, string what)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new TeamCityException($"{what} is not valid JSON: {ex.Message}");
        }
    }

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<KeyValuePair<string, string>> ReadProperties(JsonElement element)
    {
        List<KeyValuePair<string, string>> properties = new();
        if (!element.TryGetProperty("property", out JsonElement array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return properties;
        }

        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;

            string entry = item.GetString()!;
            int separator = entry.IndexOf('=', StringComparison.Ordinal);
            if (separator > 0)
                properties.Add(new(entry[..separator].Trim(), entry[(separator + 1)..]));
        }

        return properties;
    }
}
