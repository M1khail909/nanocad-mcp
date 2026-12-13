using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCAD.Contracts;

namespace NanoCAD.McpServer;

internal static class ModelHistorySchema
{
    internal static JsonObject ChangeReview() => ModelReviewSchema.History();
    public static JsonElement Input()
    {
        var schema = JsonNode.Parse("""
    {"type":"object","additionalProperties":false,
     "required":["bridge_instance_id","document_id","expected_revision","handles"],
     "properties":{
       "bridge_instance_id":{"type":"string","format":"uuid"},
       "document_id":{"type":"string","format":"uuid"},
       "expected_revision":{"type":"string","pattern":"^[0-9]{1,20}$"},
       "handles":{"type":"array","minItems":1,"uniqueItems":true,"items":{"type":"string","pattern":"^[0-9A-Fa-f]{1,16}$"}},
       "sketch_geometry_ids":{"type":"array","minItems":1,"uniqueItems":true,"description":"Optional specific PlanarSketch IDs from current history; return element geometry in WCS with element IDs. Omit for ordinary history metadata. Unsupported geometry is explicitly incomplete. Response size is controlled by the transport byte budget. No constraint solving or edit mode.","items":{"type":"string","pattern":"^\\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\\}$"}}
     }}
    """)!;
        foreach (var field in ModelProfileLifecycleSchema340.HistoryInputProperties())
            schema["properties"]![field.Key] = field.Value?.DeepClone();
        foreach (var field in ModelSketchLifecycleSchema362.HistoryInputProperties()) schema["properties"]![field.Key] = field.Value?.DeepClone();
        schema["properties"]!["profile_region_ids"] = ModelProfileRegionsSchema350.HistoryInput();
        schema["properties"]!["history_focus"] = new JsonObject
        {
            ["type"] = "string",
            ["pattern"] = @"^(issues|\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\})$",
            ["description"] = "For one part, select a current native feature ID or issues. Return the selected nodes, upstream part dependencies, direct consumers and observed parameter identities. For issues, dependency_trace.issue_diagnosis reports first observed errors, links to downstream errors, native messages, sketch support IDs and unresolved dependency edges. Warnings and pending updates have separate roles."
        };
        schema["properties"]!["include_downstream_history"] = new JsonObject
        {
            ["type"] = "boolean",
            ["description"] = "With history_focus set to a current sketch or feature ID, trace downstream features through GetAllDependent and recorded local dependencies. For a concentric Hole, downstream_concentric_edge_sources identifies the stored placement edge and its verified native creator. direct_consumer_ids uses GetDependsOn only. For TwoEdges holes read the ordered geometric reference slots (managed object ID, GS marker, parameter and data) and the evaluated center and support-plane normal in WCS. The slot read omits complex paths and viewport references. A focused Boolean feature reports operand_histories in input order with the current native host feature, terminal and part item IDs where available. The trace does not establish recompute order."
        };
        schema["properties"]!["include_change_review"] = new JsonObject
        {
            ["type"] = "boolean",
            ["default"] = false,
            ["description"] = "With one part and an exact history_focus ID, include downstream history and dependency_trace.change_review. Separate direct, transitive and uncertain paths from other inputs. Check shared profiles, face supports, suppression, sketch complexity, dimension bindings, equation-based mobility, implied or conflicting constraints and evidence gaps before editing. No solve or rebuild."
        };
        schema["properties"]!["review_layout_handle"] = new JsonObject
        {
            ["type"] = "string",
            ["pattern"] = "^[0-9A-Fa-f]{1,16}$",
            ["description"] = "Optional paper layout for include_change_review=true. Include direct body-to-view source matches and stored view anchors of dimensions on that layout only."
        };
        schema["properties"]!["profile_element_ids"] = ModelProfileElementsSchema358.HistoryInput();
        schema["properties"]!["extrusion_extent_ids"] = ModelExtrusionExtentsSchema351.HistoryInput();
        schema["properties"]!["support_recovery_preview"] = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["description"] = "Check an explicitly chosen WorkPlane for the failed history_focus sketch and return the current guarded support edit.",
            ["required"] = new JsonArray("plane_id"),
            ["properties"] = new JsonObject
            {
                ["plane_id"] = ModelDatumPlaneSchema353.Id(),
                ["frame_reference_policy"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("preserve", "use_target_datum") }
            }
        };
        schema["properties"]!["feature_deletion_ids"] = ModelFeatureDeletionSchema378.HistoryInput();
        schema["properties"]!["sketch_constraint_parameter_ids"] = ModelSketchConstraintParameterSchema379.ReadInput();
        schema["allOf"] = new JsonArray(new JsonObject { ["if"] = new JsonObject { ["required"] = new JsonArray("sketch_constraint_parameter_ids") }, ["then"] = new JsonObject { ["required"] = new JsonArray("sketch_ids"), ["properties"] = new JsonObject { ["handles"] = new JsonObject { ["maxItems"] = 1 }, ["sketch_ids"] = new JsonObject { ["maxItems"] = 1 } } } });
        schema["properties"]!["datum_plane_ids"] = ModelDatumPlaneSchema353.HistoryIds();
        schema["properties"]!["datum_plane_revision_ids"] = ModelDatumPlaneRevisionSchema354.HistoryInput();
        schema["properties"]!["include_document_datum_planes"] = new JsonObject { ["type"] = "boolean", ["default"] = false, ["description"] = "Optional readonly WorkPlane identity pages in the selected bodies' one shared actual native owner document, which can differ from the active DWG lookup container. Omitted by default; no document construction scan for ordinary history. Actual byte paging, no plane/body-count ceiling." };
        schema["properties"]!["document_datum_cursor"] = ModelDatumPlaneSchema353.Id();
        var conditions = schema["allOf"]!.AsArray();
        conditions.Add(JsonNode.Parse("""
            {"if":{"required":["include_change_review"],"properties":{"include_change_review":{"const":true}}},
             "then":{"required":["history_focus"],"properties":{"history_focus":{"not":{"const":"issues"}},"handles":{"maxItems":1},"include_downstream_history":{"const":true}}}}
            """));
        conditions.Add(JsonNode.Parse("""
            {"if":{"required":["review_layout_handle"]},"then":{"required":["include_change_review"],"properties":{"include_change_review":{"const":true}}}}
            """));
        schema["properties"]!["document_datum_cursor"]!["description"] = "The preceding datum identity page's next_cursor in this same document/revision, with include_document_datum_planes=true.";
        return JsonSerializer.SerializeToElement(schema);
    }
}
