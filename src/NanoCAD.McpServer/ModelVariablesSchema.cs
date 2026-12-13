using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

internal static class ModelVariablesSchema
{
    internal static JsonObject DriverReview() => ModelReviewSchema.Driver();
    public static JsonElement FeatureInput()
    {
        var input = JsonNode.Parse(Input().GetRawText())!.AsObject();
        input["properties"]!["feature_id"] = ModelDatumPlaneSchema353.Id();
        input["properties"]!["feature_id"]!["description"] = "Limit the variable network to variables owned by this current feature and their native upstream formula inputs. Returned expressions retain their units and current direct consumers.";
        input["properties"]!["variable_id"] = ModelDatumPlaneSchema353.Id();
        input["properties"]!["variable_id"]!["description"] = "Trace a driver through native dependent variables and the selected part's history. Read parameter_impact.fixed_hole_supports for stored Fixed-hole target faces, verified same-part creators, evaluated positions and coverage. An unknown or absent path leaves physical motion unresolved.";
        input["properties"]!["variable_id"]!["description"] = input["properties"]!["variable_id"]!["description"]!.GetValue<string>() +
            " parameter_impact.driver_review separates the driver's reported variables and objects from indirect consumers, counts observed uses, identifies constraint dependencies and flags unavailable inventories.";
        input["not"] = new JsonObject { ["required"] = new JsonArray("feature_id", "variable_id") };
        return JsonSerializer.SerializeToElement(input);
    }
    public static JsonElement Input() => JsonSerializer.SerializeToElement(JsonNode.Parse("""
    {"type":"object","additionalProperties":false,
     "required":["bridge_instance_id","document_id","expected_revision","handle"],
     "properties":{
       "bridge_instance_id":{"type":"string","format":"uuid"},
       "document_id":{"type":"string","format":"uuid"},
       "expected_revision":{"type":"string","pattern":"^[0-9]{1,20}$"},
       "handle":{"type":"string","pattern":"^[0-9A-Fa-f]{1,16}$"}
     }}
    """)!);
}
