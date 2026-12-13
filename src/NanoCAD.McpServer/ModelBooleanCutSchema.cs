using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

internal static class ModelBooleanCutSchema
{
    internal static JsonObject Operation(string operation = "add_model_boolean_cut")
    {
        string effect = operation switch
        {
            "add_model_boolean_cut" => "Subtract the second editable construction body from the first.",
            "add_model_boolean_join" => "Join two editable construction bodies. Check whether the result is connected when the bodies only touch or are separated.",
            "add_model_boolean_intersect" => "Keep the common volume of two editable construction bodies. A contact without common volume cannot form a solid.",
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        var id = new JsonObject { ["type"] = "string", ["pattern"] = @"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$" };
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["description"] = effect + " Uses a native BooleanFeature. Supply handles in target, tool order and each operand's current last_item_id. Both become operands of the result. Inspect its history and check section material after editing either profile.",
            ["properties"] = new JsonObject
            {
                ["operation"] = new JsonObject { ["const"] = operation },
                ["handles"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 2,
                    ["maxItems"] = 2,
                    ["uniqueItems"] = true,
                    ["items"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" }
                },
                ["expected_last_item_id"] = id.DeepClone(),
                ["expected_tool_last_item_id"] = id
            },
            ["required"] = new JsonArray("operation", "handles", "expected_last_item_id", "expected_tool_last_item_id")
        };
    }
}
