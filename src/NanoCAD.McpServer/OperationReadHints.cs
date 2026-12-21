using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

// Field sources shared by focused operation help and optional preparation.
// These hints describe lookups. They cannot issue reads or choose design inputs.
internal static class OperationReadHints
{
    internal static JsonObject For(string operation, string? variant, JsonElement branch)
    {
        var hints = new JsonObject();
        var fields = new HashSet<string>(StringComparer.Ordinal);
        void Collect(JsonElement shape)
        {
            if (shape.TryGetProperty("properties", out var properties))
                foreach (var field in properties.EnumerateObject())
                {
                    fields.Add(field.Name);
                    if (field.Name == "definition") Collect(field.Value);
                }
            if (shape.TryGetProperty("oneOf", out var choices))
                foreach (var choice in choices.EnumerateArray()) Collect(choice);
        }
        Collect(branch);
        bool Has(string name) => fields.Contains(name);
        void Hint(string reader, string text)
        {
            hints[reader] = hints[reader] is JsonValue previous ? previous.GetValue<string>() + " " + text : text;
        }

        if (operation == "manage_document")
        {
            Hint("get_documents", "For an existing document use document_id and pass revision as expected_revision from the intended entry. New and open do not take a document target.");
            Hint("get_structure", "For activate_layout use section=layouts in the target document to select layout_handle.");
            return hints;
        }
        if (operation == "set_model_parameter" || variant is "name_model_parameter" or "create_model_variable")
            Hint("get_model_variables", "Read the selected body's variables, actual variable_id, units and expression before choosing a new value or expression.");
        if (variant == null) return hints;

        if (Has("expected_last_item_id"))
            Hint("inspect_model_history", "Use the selected body's ref.handle and last_item_id for handles and expected_last_item_id. Select a node by mc_id and kind if a feature_id is required.");
        if (Has("profiles") || Has("expected_profile_token"))
            Hint("inspect_model_history", "Match reusable profile nodes of this body. Request profile_ids for document_profiles. Read profile_id, parent_sketch_id and profile_editing.profile_token together. Choose profiles and section order explicitly.");
        if (variant == "set_model_extrusion_profile")
            Hint("inspect_model_history", "For profile_id use the replacement profile's parent and token. For replacement_regions use the current profile's parent and token.");
        if (variant is "add_model_scale" or "set_model_scale")
            Hint("inspect_model_history", "bounds_center uses the current pre-edit WCS bounds midpoint at creation, on switching to this mode and on each factor change. After a prior fixed pivot, later edits can shift the center and part. Read back parameters.center. Choose a fixed WCS point for a stable pivot.");
        if (variant == "set_model_scale")
        {
            Hint("inspect_model_history", "Match the terminal associative_scale by mc_id. Read factor, center_mode and anchor_object_id. Pass null for expected_anchor_id only with bounds_center. Omitting center retains the mode and any fixed point.");
            Hint("get_model_variables", "Check the scale variable_id's expression and dependents before a literal factor edit.");
        }
        if (variant == "add_model_mirror")
            Hint("inspect_model_history", "For a retained plane request datum_plane_ids and match datum_planes[].plane_id with its datum_token. Choose the source features separately.");
        if (variant == "set_model_datum_plane")
            Hint("inspect_model_history", "Request datum_plane_revision_ids. Check datum_plane_revisions for datum.datum_token, revision_token, direct_consumer_ids and direct_sketches before choosing the consumer form.");
        if (variant is "set_model_mirror" or "set_model_circular_pattern")
            Hint("inspect_model_history", "Use the retained node mc_id for feature_id. Inspect original dependencies separately. A native source_item_id may identify a generated feature outside the ordered part history.");
        if (variant == "set_model_sketch_visibility")
            Hint("inspect_sketch_constraints", "Use presentation.visibility_token as expected_visibility_token on the selected sketch. Match any constraint_ids there.");
        if (variant == "name_model_body")
            Hint("inspect_model_history", "Verify the top-level part identity and its current part_name before setting a history caption.");
        if (Has("expected_extent_token"))
            Hint("inspect_model_history", "For the native extent form request extrusion_extent_ids for the selected feature. Use extrusion_extents with its matching profile, parent sketch and extent_token.");
        if (Has("expected_element_token") || Has("expected_region_token"))
            Hint("inspect_model_history", Has("expected_element_token") ? "Request profile_element_ids for the selected profile." : "Request profile_region_ids for the selected profile.");
        if (Has("expected_deletion_token")) Hint("inspect_model_history", "Request feature_deletion_ids for the selected feature and check consumers.");
        if (Has("expected_tool_last_item_id")) Hint("inspect_model_history", "Read the tool body's separate last_item_id as expected_tool_last_item_id.");
        if (variant is "set_model_sketch_geometry" or "set_model_sketch_frame" or "set_model_sketch_support")
            Hint("inspect_model_history", "Use the selected PlanarSketch node. Request sketch_geometry_ids when its geometry is needed.");
        if (variant is "set_sketch_constraint_parameter" or "add_sketch_constraints" or "delete_sketch_constraints")
            Hint("inspect_sketch_constraints", "Use the selected body handle and sketch_id for the native constraint identities and dependencies.");
        if (variant == "set_sketch_constraint_parameter") Hint("inspect_model_history", "Request sketch_constraint_parameter_ids for the selected dimensional control.");
        if (variant is "add_drawing_radius" or "set_drawing_radius")
            Hint("inspect_model_history", "Check the retained feature and its source objects before changing the drawing driver.");
        if (operation == "modify_entities" && variant.Contains("drawing_", StringComparison.Ordinal))
            Hint("inspect_constraints", "For retained drawing drivers inspect the connected source handles. Include variables when IDs or expressions are needed.");

        if (Has("face_token") || Has("edge_token"))
        {
            if (Has("face_token")) Hint("inspect_solid_topology", "For face-based input set include_native_model_faces=true. Use the current native model face ID and face_token from the chosen body.");
            if (Has("edge_token")) Hint("inspect_solid_topology", "For native edge input set include_native_model_edges=true. Use model_edge_id and edge_token from that body.");
        }
        if (Has("topology_token"))
            Hint("inspect_solid_topology", "For a direct body read the B-rep snapshot_token for topology_token and current native_id values. For an edge_query on a direct solid set identity_space=brep. Keep model feature IDs separate.");

        if (variant == "set_model_hole")
            Hint("inspect_model_history", "For a through hole, depth_applicable is false. The stored depth is inactive. Measure the actual through interval on the solid.");
        if (Has("source_curves"))
            Hint("inspect_objects", "Read sections=[editing] on each intended source curve. Pair its own ref.handle with geometry.native_curve.curve_token in one source_curves entry. Keep the solid in handles.");
        if (Has("array_token"))
        {
            Hint("inspect_objects", "Request sections=[editing] on the array root. Use geometry.associative_array.array_token only for the matching kind and revision.");
            if (variant == "set_associative_path_array")
            {
                Hint("inspect_objects", "Check geometry.associative_array.insertion_observation after reopening a DWG. Compare insertion_count with distinct_origin_count across all rows and levels. Unavailable gives no count. Coincident origins alone do not justify deletion.");
                Hint("inspect_block", "For individual placements under the array root, use returned occurrence_path values for accumulated placement.");
            }
        }
        else if (Has("boundary_curve_token") || Has("path_token") || Has("expected_curve_token"))
            Hint("inspect_objects", "Read the selected curve's geometry.native_curve.curve_token with editing detail.");
        else if (variant is "reload_xref" or "detach_xref" or "reload_reference")
            Hint("inspect_objects", "On an insertion inspect geometry.definition and its definition reference_token and handle. The change affects linked occurrences. An insertion token has a different scope.");
        else if (Has("reference_token"))
            Hint("inspect_objects", "Request geometry and editing on the reference insertion. Match geometry.reference_kind, geometry.placement and geometry.reference_token on this handle.");
        else if (Has("fill_token"))
            Hint("inspect_objects", "Request editing on the Hatch and use geometry.fill_editing.fill_token for its current fill.");
        else if (Has("hatch_token"))
            Hint("inspect_objects", "Request editing on the Hatch and match geometry.editing.hatch_token and source_handles.");
        else if (Has("table_token"))
            Hint("inspect_objects", "Request editing on the selected table for geometry.editing.table_token and inspect the affected cell range.");
        else if (variant == "set_wipeout_frame")
            Hint("get_document", "Use wipeout_frame as expected_value. Changing it affects all masks in the drawing.");
        else if (variant == "erase_spds_object")
            Hint("inspect_objects", "Request sections=[spds] and erase_assessment=true on one handle. Require a complete eligible erase_spds_object assessment and the current expected_spds_token.");
        else if (Has("expected_spds_token"))
            Hint("inspect_objects", "Read sections=[spds] on each selected handle for native parameters and expected_spds_token. For a copy read the destination wall token separately.");
        else if (variant == "set_wipeout_boundary")
            Hint("inspect_objects", "Use geometry.geometry_token with the ordered geometry.boundary_world on the existing wipeout plane.");
        else if (Has("expected_geometry_token"))
            Hint("inspect_objects", "Use geometry.leader_editing.geometry_token for the selected MLeader and inspect its line identities.");
        else if (Has("association_token"))
            Hint("inspect_objects", "Request editing on the dimension for geometry.association.association_token and inspect its defining sources.");
        else if (Has("expected_properties_token"))
            Hint("inspect_objects", "Use geometry.dynamic_properties.properties_token and the exact property name and index from that same observation.");
        else if (Has("polyline_token"))
            Hint("inspect_objects", "Request editing on the Polyline2d for geometry.editing.polyline_token and the current vertex handles.");
        else if (Has("instance_token"))
            Hint("inspect_objects", "Use geometry.instance_editing.instance_token on the selected MLeader.");
        else if (Has("expected_definition"))
            Hint("inspect_objects", "Read geometry.dimension_kind and geometry.definition on the same dimension. Keep the observed definition separate from the new one.");
        else if (Has("expected_geometry") || Has("expected_sources"))
            Hint("inspect_objects", "Read geometry and editing for every selected source. Match handles and map the current values into the coordinate frame required by the input schema.");
        else if (Has("expected_text") || Has("expected_paragraphs"))
            Hint("inspect_objects", "Read the target's literal text or paragraphs with editing details. Preserve paragraph boundaries and distinguish dimension overrides from measured values.");
        else if (variant == "erase")
            Hint("inspect_objects", "For Model Space request erase_assessment=true for the entire intended handle group. Inspect dependencies before removal.");
        else if (Has("profile_handle") || Has("section_handles") || Has("path_handle") || Has("path_handles") ||
                 Has("boundary_handle") || Has("boundary_handles") || Has("source_handle") || Has("tool_handles"))
            Hint("inspect_objects", "Inspect geometry and ownership on the selected input handles. Retain the intended profile, path and tool roles and their order.");

        if (operation == "create_entities" && variant.StartsWith("projected_", StringComparison.Ordinal))
            Hint("get_drawing_views", "Select geometry_view_handle on this layout. Continue geometry_start_index from selected_geometry.next_index. Use current original-view indices. Set include_geometry_sources for source identities when available.");
        if (Has("view_token") || Has("section_token") || variant is "set_section_view_cut" or "set_drawing_view_properties" or
            "set_drawing_view_sources" or "refresh_drawing_views" or "delete_drawing_views" or "create_section_view")
            Hint("get_drawing_views", "Select the layout and match the view, section and their current tokens.");
        if (variant is "set_attribute_text" or "set_block_definition_text" or "set_block_definition_members" or "set_block_definition_geometry")
            Hint("inspect_block", "Use the target definition or insertion and its current editing metadata. Check shared use before changing the definition.");
        if (variant == "set_viewport_clipping")
            Hint("get_structure", "Use section=viewport_clipping for the current viewport clipping_token.");
        else if (variant.Contains("viewport", StringComparison.Ordinal))
            Hint("get_structure", "Use section=viewports for current viewport handles and section=layouts for the target sheet.");
        else if (Has("layout_handle") || variant is "create_layout" or "rename_layout" or "delete_layout" or "set_layout_properties")
            Hint("get_structure", "Use section=layouts to match the intended layout handle and current name.");
        if (variant is "insert_block" or "insert_block_array" or "rename_block_definition" or "redefine_block_from_dwg" or "detach_xref" or "reload_xref")
            Hint("get_structure", "Use section=blocks to select the definition by its current handle and check shared use.");
        if (operation == "modify_structure" || variant is "Table" or "set_table_style" or "set_table_cell_layout" or "set_table_cell_format" or "edit_table_contents")
        {
            string? section = variant switch
            {
                _ when variant.Contains("dimension_style", StringComparison.Ordinal) => "dimension_styles",
                _ when variant.Contains("text_style", StringComparison.Ordinal) => "text_styles",
                _ when variant.Contains("mleader_style", StringComparison.Ordinal) => "mleader_styles",
                _ when variant.Contains("table", StringComparison.OrdinalIgnoreCase) => "table_styles",
                _ when variant.Contains("layer", StringComparison.Ordinal) || Has("layer_handle") => "layers",
                _ when variant.Contains("group", StringComparison.Ordinal) => "groups",
                _ => null
            };
            if (section != null) Hint("get_structure", $"Use section={section} for the selected native records and available tokens.");
        }
        return hints;
    }
}
