using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

internal static class ModelBooleanCutSchema
{
    internal static JsonObject Operation()
    {
        var id = new JsonObject { ["type"] = "string", ["pattern"] = @"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$" };
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["description"] = "Subtract the second editable construction body from the first using a native BooleanFeature. Supply handles in target, tool order and each operand's current last_item_id. Both become operands of the result. Inspect its history and check the cut after editing the tool profile.",
            ["properties"] = new JsonObject
            {
                ["operation"] = new JsonObject { ["const"] = "add_model_boolean_cut" },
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
