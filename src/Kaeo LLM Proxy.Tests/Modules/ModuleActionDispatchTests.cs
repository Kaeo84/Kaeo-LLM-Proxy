using System.Text.Json;
using Kaeo.LlmProxy.Core.Modules;
using Kaeo.LlmProxy.Web;
using static Kaeo.LlmProxy.Core.Modules.ModuleField;
using Xunit;

namespace Kaeo.LlmProxy.Tests.Modules;

/// <summary>
/// The wire between the dashboard's action buttons and the module that runs them. The dashboard grew
/// a tick-list and a text box, which means a request body can now carry several record keys plus free
/// text — and modules written before that existed still only understand one key. Both halves of that
/// have to hold: an old module must keep working, and a hand-crafted body must not be able to fault
/// the endpoint.
/// </summary>
public class ModuleActionDispatchTests
{
    // ------------------------------------------------------------------ the default interface method

    [Fact]
    public void DefaultThreeArgumentForm_HandsAnOldModuleTheFirstTickedKey()
    {
        IModuleSettingsActions actions = new LegacyOnlyActions();

        ModuleSettingsResult result = actions.RunAction("sync", "typed text", ["first", "second"]);

        // A module that never learned about multi-select still gets a single record, so a new
        // dashboard sending a tick-list does not silently do nothing on it.
        Assert.Equal("first", result.Message);
    }

    [Fact]
    public void DefaultThreeArgumentForm_WithNoRecordSelected_HandsAnOldModuleTheTypedText()
    {
        IModuleSettingsActions actions = new LegacyOnlyActions();

        ModuleSettingsResult result = actions.RunAction("sync", "typed text", []);

        // Module-wide actions use the parameter slot, which is where the operator's text lands.
        Assert.Equal("typed text", result.Message);
    }

    [Fact]
    public void DefaultThreeArgumentForm_WithNothingAtAll_PassesNull()
    {
        IModuleSettingsActions actions = new LegacyOnlyActions();

        ModuleSettingsResult result = actions.RunAction("sync", null, []);

        Assert.True(result.Ok);
        Assert.Null(result.SuggestionPath);
    }

    // ------------------------------------------------------------------ request body parsing

    [Fact]
    public void ParseActionRequest_ReadsTheMultiRecordArrayAndTheTypedText()
    {
        DashboardEndpoints.ModuleActionRequest request =
            Parse("""{"action":"test-channel","parameter":"ship it","recordKeys":["b","a"]}""");

        Assert.Equal("test-channel", request.ActionId);
        Assert.Equal("ship it", request.Parameter);
        // Tick order is what the operator chose, so it has to survive the round trip.
        Assert.Equal(new[] { "b", "a" }, request.RecordKeys);
    }

    [Fact]
    public void ParseActionRequest_StillReadsTheOlderSingleRecordBody()
    {
        DashboardEndpoints.ModuleActionRequest request =
            Parse("""{"action":"test-channel","recordKey":"work"}""");

        Assert.Equal("test-channel", request.ActionId);
        Assert.Null(request.Parameter);
        Assert.Equal(new[] { "work" }, request.RecordKeys);
    }

    [Fact]
    public void ParseActionRequest_PrefersTheArrayWhenBothFormsAreSent()
    {
        DashboardEndpoints.ModuleActionRequest request =
            Parse("""{"action":"a","recordKeys":["x","y"],"recordKey":"legacy"}""");

        Assert.Equal(new[] { "x", "y" }, request.RecordKeys);
    }

    [Fact]
    public void ParseActionRequest_DropsBlankAndNonStringKeys()
    {
        DashboardEndpoints.ModuleActionRequest request = Parse(
            """{"action":123,"parameter":{"a":1},"recordKeys":[1,null,"ok","","  "]}""");

        // A number where a string belongs used to throw InvalidOperationException out of GetString
        // and surface as a 500; the endpoint has to shrug it off instead.
        Assert.Equal("", request.ActionId);
        Assert.Null(request.Parameter);
        Assert.Equal(new[] { "ok" }, request.RecordKeys);
    }

    [Fact]
    public void ParseActionRequest_CapsHowManyRecordsOneRequestCanName()
    {
        string keys = string.Join(",", Enumerable.Range(0, 250).Select(i => "\"k" + i + "\""));

        DashboardEndpoints.ModuleActionRequest request =
            Parse("{\"action\":\"a\",\"recordKeys\":[" + keys + "]}");

        // A fan-out action posts a real message per key, so an unbounded list is an unbounded
        // amount of work on somebody else's channels.
        Assert.Equal(200, request.RecordKeys.Count);
        Assert.Equal("k0", request.RecordKeys[0]);
        Assert.Equal("k199", request.RecordKeys[^1]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("\"a string\"")]
    [InlineData("null")]
    public void ParseActionRequest_AnythingThatIsNotAnObject_YieldsNull(string body)
    {
        // Null is what tells the endpoint to answer 400 rather than run anything.
        Assert.Null(DashboardEndpoints.ParseActionRequest(body));
    }

    // ------------------------------------------------------------------ the schema's wire shape

    [Fact]
    public void SerializeSchema_ExposesTheTickListAndPromptFlagsTheDashboardSwitchesOn()
    {
        ModuleSettingsSchema schema = new()
        {
            Groups = [],
            Actions =
            [
                ActionFor("test", "Test", "channels").MultipleRecords().AskFor("Message text", "probe"),
                Action("sync", "Sync"),
            ],
        };

        JsonElement action = JsonDocument.Parse(
            JsonSerializer.Serialize(DashboardEndpoints.SerializeSchema(schema), DashboardEndpoints.SchemaJsonOptions))
            .RootElement.GetProperty("actions")[0];

        Assert.Equal("test", action.GetProperty("id").GetString());
        Assert.True(action.GetProperty("allowMultipleRecords").GetBoolean());
        Assert.Equal("Message text", action.GetProperty("prompt").GetString());
        Assert.Equal("probe", action.GetProperty("defaultInput").GetString());
    }

    [Fact]
    public void SerializeSchema_OmitsPromptAndDefaultInputForAnActionThatAsksForNothing()
    {
        ModuleSettingsSchema schema = new()
        {
            Groups = [],
            Actions = [ActionFor("test", "Test", "channels").MultipleRecords(), Action("sync", "Sync")],
        };

        JsonElement actions = JsonDocument.Parse(
            JsonSerializer.Serialize(DashboardEndpoints.SerializeSchema(schema), DashboardEndpoints.SchemaJsonOptions))
            .RootElement.GetProperty("actions");

        // The dashboard only draws a text box when the prompt is there, so a plain action must not
        // ship one; nulls are dropped rather than sent as null.
        Assert.True(actions[0].GetProperty("allowMultipleRecords").GetBoolean());
        Assert.False(actions[0].TryGetProperty("prompt", out _));
        Assert.False(actions[0].TryGetProperty("defaultInput", out _));

        // A plain action still says it is single-record rather than leaving the dashboard to guess.
        Assert.False(actions[1].GetProperty("allowMultipleRecords").GetBoolean());
        Assert.False(actions[1].TryGetProperty("prompt", out _));
    }

    // ------------------------------------------------------------------ helpers

    private static DashboardEndpoints.ModuleActionRequest Parse(string body)
    {
        DashboardEndpoints.ModuleActionRequest? request = DashboardEndpoints.ParseActionRequest(body);
        Assert.NotNull(request);
        return request.Value;
    }

    /// <summary>A module that implemented actions before multi-record actions existed.</summary>
    private sealed class LegacyOnlyActions : IModuleSettingsActions
    {
        public ModuleSettingsResult RunAction(string actionId, string? recordKey) =>
            recordKey is null
                ? ModuleSettingsResult.Success("nothing given")
                : ModuleSettingsResult.Success(recordKey);
    }
}
