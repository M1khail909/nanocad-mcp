using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCAD.Contracts;

namespace NanoCAD.McpServer;

internal static class SolidTopologySchema
{
    private static JsonObject Categories() => new()
    {
        ["type"] = "string",
        ["enum"] = new JsonArray(SolidRecognitionQuery.Categories.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray())
    };

    internal static JsonObject RecognitionOutput()
    {
        JsonObject Type(string kind) => new() { ["type"] = kind };
        JsonObject List(JsonObject item) => new() { ["type"] = "array", ["items"] = item };
        JsonObject Triple() => new() { ["type"] = "array", ["minItems"] = 3, ["maxItems"] = 3, ["items"] = Type("number") };
        JsonObject Fields(params (string Name, JsonObject Schema)[] fields)
        {
            var required = new JsonArray(); var properties = new JsonObject();
            foreach (var field in fields) { properties[field.Name] = field.Schema; required.Add(field.Name); }
            return new() { ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false };
        }
        var item = Fields(("category", Categories()), ("kind", Type("string")), ("confidence", Type("string")), ("evidence", Type("string")),
            ("face_ids", List(Type("string"))), ("edge_ids", List(Type("string"))),
            ("points_wcs", List(Triple())), ("directions_wcs", List(Triple())),
            ("measurements", new JsonObject { ["type"] = "object", ["additionalProperties"] = Type("number") }));
        var coverage = Fields(new[] { "faces","edges","planes","cylinders","other_surfaces","unmeasured_edge_lengths",
            "unmeasured_face_areas","unsupported_plane_boundaries","non_pair_edges" }.Select(key => (key, Type("integer"))).ToArray());
        return Fields(("source_ref", Fields(("bridge_instance_id", Type("string")), ("document_id", Type("string")), ("handle", Type("string")))),
            ("identity_space", new JsonObject { ["const"] = "brep" }), ("snapshot_token", Type("string")), ("coordinate_system", Type("string")),
            ("units", Type("string")), ("recognition_category", Categories()), ("point_tolerance", Type("number")), ("vector_tolerance", Type("number")),
            ("coverage", coverage), ("total_matches", Type("integer")), ("start_index", Type("integer")),
            ("next_index", new JsonObject { ["type"] = new JsonArray("integer", "null") }), ("complete", Type("boolean")),
            ("items", List(item)), ("result_scope", Type("string")));
    }

    internal static JsonElement Input()
    {
        var schema = JsonNode.Parse(ModelVariablesSchema.Input().GetRawText())!.AsObject();
        JsonObject Threshold(string meaning) => new() { ["type"] = "number", ["exclusiveMinimum"] = 0, ["description"] = meaning };
        schema["properties"]!["recognition_query"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["description"] = "Inspect geometric evidence on one Solid3d with or without feature history. Start with {} or one category. Use the same category, thresholds and snapshot_token for later pages. Optional face_id selects related results by B-rep identity. Complete refers to pagination, not engineering intent.",
            ["properties"] = new JsonObject
            {
                ["category"] = Categories(),
                ["face_id"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[1-9][0-9]*$", ["description"] = "Current B-rep native_id. Requires snapshot_token." },
                ["snapshot_token"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-F]{64}$" },
                ["start_index"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
                ["page_size"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 30 },
                ["minimum_edge_length"] = Threshold("For quality or all. Report measured edges shorter than this length in drawing units."),
                ["minimum_face_area"] = Threshold("For quality or all. Report supported areas below this value in squared drawing units and identify unmeasured faces."),
                ["minimum_wall"] = Threshold("For walls or all. Compare only section-verified local material chords, never bare plane gaps.")
            }
        };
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
            ["description"] = "Trace a finite bore from one cylindrical B-rep wall. Use face_query with identity_space=brep and surface=cylinder. Omit cylinder_role for interrupted walls. Read cylinder and cone spans, included angles, full depth, ends, side passages and unresolved boundaries.",
            ["properties"] = new JsonObject
            {
                ["face_id"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[1-9][0-9]*$" },
                ["snapshot_token"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-F]{64}$" }
            }
        };
        JsonObject Minimum(double value) => new() { ["type"] = "number", ["minimum"] = value };
        schema["properties"]!["bore_group_query"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("face_ids", "snapshot_token"),
            ["description"] = "Compare full bore profiles on this solid. Use distinct cylindrical native_id values from the same B-rep snapshot. Repeated stages count once. Optional material_check measures web, bottom and side-opening segments on native sections. No global minimum is inferred.",
            ["properties"] = new JsonObject
            {
                ["face_ids"] = new JsonObject
                {
                    ["type"] = "array",
                    ["minItems"] = 1,
                    ["uniqueItems"] = true,
                    ["items"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[1-9][0-9]*$" }
                },
                ["snapshot_token"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[0-9A-F]{64}$" },
                ["material_check"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new JsonArray("minimum_material"),
                    ["properties"] = new JsonObject
                    {
                        ["minimum_material"] = new JsonObject
                        {
                            ["type"] = "number",
                            ["minimum"] = 0,
                            ["description"] = "Required local thickness in drawing units, specified for this part."
                        },
                        ["section_points"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["minItems"] = 1,
                            ["items"] = Triple(),
                            ["description"] = "Additional WCS points defining transverse depths for each parallel pair. The section normal follows the bore axis."
                        }
                    }
                }
            }
        };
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
