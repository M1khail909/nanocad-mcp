using System.Text.Json.Nodes;
using static NanoCAD.McpServer.BasicModelingSchema;

namespace NanoCAD.McpServer;

internal static class SolidViewSchema
{
    internal static JsonObject Input()
    {
        JsonObject Solids() => new()
        {
            ["type"] = "array",
            ["minItems"] = 1,
            ["uniqueItems"] = true,
            ["items"] = Handle()
        };
        var properties = new JsonObject
        {
            ["handles"] = Solids(),
            ["mode"] = new JsonObject { ["enum"] = new JsonArray("edges", "section") }
        };
        var result = Obj(properties);
        properties["context_handles"] = Solids();
        properties["workplane"] = WorkplaneSchema.Input();
        properties["origin"] = properties["workplane"]!["properties"]!["origin"]!.DeepClone();
        properties["normal"] = properties["origin"]!.DeepClone();
        properties["window"] = InspectionSchema.Window();
        result["oneOf"] = JsonNode.Parse("""
            [{"required":["origin","normal"],"not":{"required":["workplane"]}},
             {"required":["workplane"],"not":{"anyOf":[{"required":["normal"]},{"required":["origin"]}]}}]
            """);
        result["description"] = "Optional isolated projection of current top-level Model Space solids with drawing_style=inspection. Use mode=edges for all B-rep edges including hidden edges, or section for native material cuts. Choose an explicit workplane or a WCS origin and viewing normal from a planar face. Context handles are translucent. Auto-fit the primary selection or crop to a local XY window. Only selected solids are drawn, irrespective of display visibility. Leaves the editor camera and DWG unchanged.";
        return result;
    }
}
