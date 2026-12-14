using System.Text.Json.Nodes;
using NanoCAD.Contracts;

namespace NanoCAD.McpServer;

internal static class ModelScaleSchema
{
    private static JsonObject NativeId() => new() { ["type"] = "string", ["pattern"] = @"^\{(?!00000000-0000-0000-0000-000000000000\})[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$" };
    private static JsonObject Factor() => new() { ["type"] = "number", ["minimum"] = ModelScaleEdit.Minimum };
    private static JsonObject Choice(JsonObject center) => new()
    {
        ["required"] = new JsonArray("center"),
        ["properties"] = new JsonObject { ["center"] = center }
    };

    internal static JsonObject Operation(bool edit)
    {
        var properties = new JsonObject
        {
            ["operation"] = new JsonObject { ["const"] = edit ? "set_model_scale" : "add_model_scale" },
            ["handles"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 1, ["items"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-Fa-f]{1,16}$" } },
            ["expected_last_item_id"] = NativeId(),
            ["factor"] = Factor(),
            ["center"] = new JsonObject
            {
                ["description"] = "bounds_center uses the midpoint of the current part's WCS bounds before adding the scale, switching to this mode or changing its factor. The current bounds already include any previous scale. For a stable pivot use WCS [x,y,z] in millimeters and keep the hidden fixed WorkPoint with the part."
            }
        };
        var required = new JsonArray("operation", "handles", "expected_last_item_id", "factor");
        var options = new JsonArray(
            Choice(new JsonObject { ["const"] = "bounds_center" }),
            Choice(new JsonObject { ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3, ["items"] = new JsonObject { ["type"] = "number" } }));
        if (edit)
        {
            properties["expected_factor"] = Factor();
            properties["expected_anchor_id"] = new JsonObject
            {
                ["anyOf"] = new JsonArray(NativeId(), new JsonObject { ["type"] = "null" }),
                ["description"] = "Copy parameters.anchor_object_id from the terminal scale feature. Use null only for bounds_center."
            };
            required.Add("expected_factor");
            required.Add("expected_anchor_id");
            options.Add(new JsonObject { ["not"] = new JsonObject { ["required"] = new JsonArray("center") } });
        }
        else required.Add("center");
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = properties,
            ["required"] = required,
            ["oneOf"] = options,
            ["description"] = (edit
                ? "Edit the terminal associative_scale in place. Supply its absolute dimensionless factor, expected_factor and expected_anchor_id. Omitting center keeps the current mode and any fixed point. In bounds_center mode, factor changes resolve the current bounds midpoint again. After switching from a fixed point, later changes can shift the pivot and the part. Rebinding leaves the former point untouched. Formula-driven or shared controls are protected. "
                : "Append a uniform associative_scale to native part history. Choose a dimensionless factor and bounds_center or fixed WCS center. ") +
                "Use one sketch-based extrusion/revolution body and one operation in named Model Space. Read inspect_model_history for last_item_id. Source sketches retain their frame. For direct solids use transform_solid. Refresh history, geometry and dependent views. ROLLBACK_NOT_GUARANTEED."
        };
    }
}
