using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

internal static class SolidTopologySchema
{
    internal static JsonElement Input()
    {
        var schema = JsonNode.Parse(ModelVariablesSchema.Input().GetRawText())!.AsObject();
        schema["properties"]!["include_native_model_faces"] = new JsonObject
        {
            ["type"] = "boolean",
            ["default"] = false,
            ["description"] = "Also read current MultiCAD face IDs and planar/cylindrical support data for a native Mc3dSolid. These identities differ from B-rep native_id and must be reacquired after rebuild."
        };
        schema["properties"]!["include_native_model_edges"] = new JsonObject { ["type"] = "boolean", ["default"] = false, ["description"] = "Also read current MultiCAD model edge IDs, geometry and edge_token for feature bindings. Distinct from B-rep IDs; reacquire after rebuild." };
        schema["properties"]!["edge_query"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("boundary_of_face_id"),
            ["description"] = "Find actual boundary edges of one face. Default model takes model_face_id and returns model_edge_id/edge_token for parametric features. For direct edits use brep with the native face ID and its snapshot_token. Read WCS endpoints, bounds and circular supports to distinguish candidates. circle is a full ring; circular_arc is one trimmed edge. Omit curve for all types. Page with next_index at the same revision.",
            ["properties"] = new JsonObject
            {
                ["identity_space"] = new JsonObject { ["enum"] = new JsonArray("model", "brep"), ["default"] = "model" },
                ["snapshot_token"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-F]{64}$", ["description"] = "Required for brep only. Use the inspected face's body snapshot." },
                ["boundary_of_face_id"] = new JsonObject { ["type"] = "string", ["minLength"] = 1 },
                ["curve"] = new JsonObject { ["enum"] = new JsonArray("line", "circle", "circular_arc") },
                ["start_index"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                ["page_size"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 }
            }
        };
        JsonObject Triple() => new() { ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3, ["items"] = new JsonObject { ["type"] = "number" } };
        schema["properties"]!["bore_query"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("face_id", "snapshot_token"),
            ["description"] = "Recognize a finite bore from a cylindrical B-rep wall. Select the wall with face_query (identity_space=brep, surface=cylinder); omit cylinder_role for interrupted walls. Read connected stages, end faces, cross-passages and unresolved boundaries. Depths use the common WCS axis, in drawing units.",
            ["properties"] = new JsonObject
            {
                ["face_id"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[1-9][0-9]*$" },
                ["snapshot_token"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-F]{64}$" }
            }
        };
        JsonObject Minimum(double value) => new() { ["type"] = "number", ["minimum"] = value };
        schema["properties"]!["face_query"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("surface"),
            ["description"] = "Find planar or cylindrical supports. Default model IDs address parametric features. brep returns direct face and boundary edge IDs and snapshot_token for direct edits and measurements. Adjacency requires a current face ID in the same identity space. Direction is unsigned; datum distance is to the infinite axis or plane. Page with next_index at the same revision. brep pages by surface type and adjacency before geometric or material filters; inspect all pages and unresolved entries before claiming a unique match.",
            ["properties"] = new JsonObject
            {
                ["surface"] = new JsonObject { ["enum"] = new JsonArray("plane", "cylinder") },
                ["identity_space"] = new JsonObject { ["enum"] = new JsonArray("model", "brep"), ["default"] = "model" },
                ["cylinder_role"] = new JsonObject { ["enum"] = new JsonArray("bore", "external"), ["description"] = "For brep cylinders only. Verify the side containing material on a transverse section through a complete cylindrical band." },
                ["direction"] = Triple(),
                ["angle_tolerance_degrees"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 90 },
                ["datum_point"] = Triple(),
                ["max_distance"] = Minimum(0),
                ["min_radius"] = Minimum(0),
                ["max_radius"] = Minimum(0),
                ["adjacent_to_face_id"] = new JsonObject { ["type"] = "string", ["minLength"] = 1 },
                ["start_index"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                ["page_size"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 }
            }
        };
        return JsonSerializer.SerializeToElement(schema);
    }
}
