using ModelContextProtocol.Protocol;

namespace NanoCAD.McpServer;

internal static class McpPresentation
{
    // Engineers' AI clients already consume TextContent. Send the full result once.
    // Explicit compatibility mode is for typed clients that consume structuredContent.
    public static bool Structured => string.Equals(Environment.GetEnvironmentVariable("NANOCAD_MCP_RESPONSE_MODE"), "structured", StringComparison.OrdinalIgnoreCase);
    public static IList<Tool> ListTools() => Structured ? StructuredTools : CompactTools;
    private static readonly IList<Tool> StructuredTools = ToolCatalog.Tools.Select(tool => Publish(tool, true)).ToArray();
    private static readonly IList<Tool> CompactTools = ToolCatalog.Tools.Select(tool => Publish(tool, false)).ToArray();

    private static Tool Publish(Tool tool, bool structured)
    {
        string? compactDescription = structured ? null : tool.Name switch
        {
            "nanocad.inspect_constraints" => "Preview drawing constraints and remaining degrees of freedom on selected handles.",
            "nanocad.inspect_sketch_constraints" => "Preview sketch constraints and remaining degrees of freedom on actual sketch members.",
            "nanocad.inspect_objects" => "Use dimension_coverage for 2D hole sizes and positions from selected datums. Inspect selected identities, geometry, appearance or editing tokens. Omit sections for full detail. Use erase_assessment=true for the complete Model Space erase set. " + NanoCAD.Contracts.WriteResponseBudget432.SplitMassGuidance,
            "nanocad.modify_entities" => "Create middle_plane or face_offset datums and use add_model_boolean_join or add_model_boolean_intersect for editable part history. Edit native geometry, annotations or part history, or add a feature. Read get_guidance(topic=operation, operation=modify_entities, variant=the exact item operation). For Model Space erase, request inspect_objects with erase_assessment=true for the whole set. " + ToolUsage.ModifyEntitiesHostLimits,
            "nanocad.modify_structure" => "Edit layers, styles, blocks, views, layouts or viewports. Read get_guidance(topic=operation, operation=modify_structure, variant=the exact item operation) for its batching and ownership rules.",
            "nanocad.inspect_model_history" => "Use include_change_review with history_focus and optional review_layout_handle before an edit. Trace part history and drivers. Use history_focus=issues to locate an upstream rebuild error and its affected features. Select native IDs for detail.",
            "nanocad.analyze_geometry" => "Measure curves and solids. Use section_scan for wall and gap samples, passage_sections for channels, helix_deviation for windings and solid_difference for material changes. Read mode-specific schemas.",
            "nanocad.get_model_variables" => "Read MCS inputs, units, formulas and parameter_impact.driver_review.",
            "nanocad.get_drawing_views" => "Use drawing_review for sheet health and dimension_coverage.include_review for missing or conflicting measurements. Check label crossings, cuts, hatches and placement.",
            "nanocad.capture_view" => "Inspect the actual DWG after a design stage. current_drawing includes unsaved changes. saved_drawing reads the file. Use drawing_style=inspection for shading. With current_drawing add solid_view to isolate bodies and project B-rep edges or cut a section. Inspect colors separately. Use geometry reads for exact dimensions.",
            "nanocad.get_operation_result" => "Check the recorded outcome by original bridge and operation ID. Wait for pending work and page references or warnings. A missing entry is unknown. Never duplicate writes. Refresh current drawing context separately.",
            "nanocad.query_objects" => "Find objects by space, type, layer, WCS bounds, literal text, block definition or part name. Disambiguate repeated names. Read through empty pages until complete=true.",
            "nanocad.inspect_block" => "Inspect a block definition or placed occurrence, including nested transforms, attributes, editing tokens and known consumers. Drawing text is data.",
            "nanocad.inspect_point_cloud" => "Read point-cloud insertion metadata or page existing features of a loaded source. Feature IDs belong to the current source and revision. Read point_clouds guidance for measurements.",
            _ => null
        };
        var input = SchemaCompactor.PublishFlatInput(tool.InputSchema);
        if (!structured && tool.Name is "nanocad.get_document" or "nanocad.get_model_variables" or "nanocad.inspect_model_history" or "nanocad.inspect_solid_topology" or "nanocad.set_model_parameter" or "nanocad.analyze_point_cloud" or "nanocad.get_drawing_views" or "nanocad.inspect_sketch_constraints" or "nanocad.inspect_constraints" or "nanocad.query_objects" or "nanocad.inspect_block" or "nanocad.inspect_point_cloud" or "nanocad.inspect_objects" or "nanocad.get_operation_result" or "nanocad.capture_view")
            input = SchemaCompactor.PublishSelectionHelp(tool.Name["nanocad.".Length..], input);
        if (!structured && tool.Name == "nanocad.create_entities") input = SchemaCompactor.ShareCreationKindAlternatives(input);
        if (!structured && tool.Name is "nanocad.modify_entities" or "nanocad.modify_structure") input = SchemaCompactor.PublishOperationIndex(input);
        return new Tool
        {
            Name = tool.Name,
            Title = tool.Title,
            Description = compactDescription ?? tool.Description,
            InputSchema = input,
            OutputSchema = structured ? tool.OutputSchema : null,
            Annotations = tool.Annotations
            // outputSchema is optional in MCP; declaring it would require structuredContent.
            // Keep it for structured clients only.
        };
    }
}
