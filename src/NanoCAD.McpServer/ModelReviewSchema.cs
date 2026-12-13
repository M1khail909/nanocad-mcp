using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

internal static class ModelReviewSchema
{
    static JsonObject Type(string type) => new() { ["type"] = type };
    static JsonObject Maybe(JsonObject value) => new() { ["anyOf"] = new JsonArray(value, Type("null")) };
    static JsonObject List(JsonObject item) => new() { ["type"] = "array", ["items"] = item };
    static JsonObject Text() => Type("string");
    static JsonObject Ids() => List(Text());
    static JsonObject Count() => Type("integer");
    static JsonObject Field() => Maybe(Text());
    static JsonObject Flag() => Type("boolean");
    static JsonObject Row(params (string Key, JsonObject Definition)[] fields)
    {
        var values = new JsonObject();
        var keys = new JsonArray();
        foreach (var (key, definition) in fields) { values[key] = definition; keys.Add(key); }
        return new() { ["type"] = "object", ["additionalProperties"] = false, ["required"] = keys, ["properties"] = values };
    }

    internal static JsonObject Driver() => Row(
        ("root_reported_variable_ids", Ids()), ("indirect_variable_ids", Ids()), ("root_reported_object_ids", Ids()),
        ("indirect_object_ids", Ids()), ("observed_variable_count", Count()), ("observed_object_count", Count()),
        ("downstream_history_count", Maybe(Count())), ("observed_constraint_count", Count()),
        ("multiple_consumer_variable_ids", Ids()), ("self_reference_ids", Ids()), ("returns_to_driver", Flag()),
        ("available_inventories", Flag()), ("unavailable_constraint_inventories", Ids()),
        ("constraint_bindings", List(Row(("variable_id", Text()), ("constraint_id", Text())))), ("scope", Text()));

    static JsonObject Impact() => Row(
        ("start_id", Text()), ("direct_ids", Ids()), ("transitive_ids", Ids()), ("distance_unknown_ids", Ids()),
        ("input_only_ids", Ids()), ("external_input_ids", Ids()), ("external_consumer_ids", Ids()),
        ("shortest_observed_paths", List(Row(("id", Text()), ("previous_id", Text()), ("links", Count())))),
        ("links", List(Row(("source_id", Text()), ("consumer_id", Text()), ("evidence", Text())))),
        ("direct_native_only_ids", Ids()), ("direct_forward_only_ids", Ids()),
        ("recursive_inventory_only_ids", Ids()), ("absent_from_recursive_inventory_ids", Ids()), ("returns_to_selection", Flag()));

    static JsonObject Sketch() => Row(
        ("sketch_id", Text()), ("role", Text()), ("support_id", Field()), ("support_kind", Field()),
        ("support_state", Text()), ("support_creator_id", Field()), ("element_count", Maybe(Count())),
        ("projection_count", Maybe(Count())), ("curve_or_segment_count", Maybe(Count())),
        ("construction_point_count", Maybe(Count())), ("constraint_inventory", Field()), ("constraints_complete", Flag()),
        ("observed_constraint_count", Maybe(Count())), ("observed_constraint_types", new JsonObject
        { ["type"] = "object", ["additionalProperties"] = Count() }),
        ("dimension_bindings", List(Row(("constraint_id", Text()), ("variable_id", Field()), ("dimension_id", Field())))),
        ("mobility_state", Text()), ("remaining_dof", Maybe(Count())), ("component_count", Maybe(Count())),
        ("unresolved_equations", Maybe(Ids())), ("relation_findings", Maybe(List(Row(("constraint_id", Text()),
            ("classification", Text()), ("witnesses", Ids()), ("reason", Text()))))));

    static JsonObject Drawing() => Row(
        ("source_body_ref", Type("object")), ("views", List(Row(("view_handle", Text()), ("source_scope", Text())))),
        ("dimensions", List(Row(("dimension_handle", Text()), ("view_handle", Text()), ("source_scope", Text()), ("anchor_slots", List(Count()))))),
        ("unclassified_views", List(Type("object"))), ("unclassified_dimensions", List(Type("object"))), ("complete", Flag()));

    internal static JsonObject History() => Row(
        ("impact", Impact()), ("profiles", List(Row(("profile_id", Text()), ("sketch_id", Field()),
            ("stored_consumer_id", Field()), ("consumer_ids", Ids()), ("observed_shared", Flag()), ("backlink_state", Text())))),
        ("shared_profile_ids", Ids()), ("profile_inventory_complete", Flag()), ("sketches", List(Sketch())),
        ("suppressed_ids", Ids()), ("beyond_end_ids", Ids()), ("status_attention", List(Row(("id", Text()), ("status", Text())))),
        ("fixed_hole_supports", List(Row(("hole_feature_id", Text()), ("support_face_id", Field()), ("support_ref_key", Field()),
            ("support_creator_feature_id", Field()), ("creator_unavailable_reason", Field()), ("center", Maybe(List(Type("number")))),
            ("support_normal_wcs", Maybe(List(Type("number")))), ("position_unavailable_reason", Field())))),
        ("review_layout_handle", Field()), ("drawing_state", Text()), ("drawing", Maybe(Drawing())),
        ("gaps", List(Row(("object_id", Field()), ("inventory", Text()), ("reason", Text())))), ("scope", Text()));
}
