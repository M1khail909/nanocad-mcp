using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace NanoCAD.McpServer;

// Compact navigation only: canonical tool inputs remain in ToolCatalog.
internal static class CommandTreeCatalog
{
    internal static readonly string[] SectionNames = ["documents", "2d", "direct3d", "parametric", "documentation", "spds", "point_clouds", "viewing"];
    private static readonly string[] DirectKinds = ["extrusion", "boolean", "transform_copy", "drilled_copy", "fillet_copy", "chamfer_copy", "shell_copy", "loft", "revolve", "sweep", "box", "sphere", "cylinder", "frustum", "torus", "wedge", "pyramid"];
    private static readonly string[] DirectEdits = ["separate_solid", "slice_solid", "transform_solid", "fillet_solid", "chamfer_solid", "shell_solid", "drill_solid", "offset_faces", "presspull_faces", "extrude_faces", "extrude_faces_along_path", "transform_faces", "taper_faces", "remove_faces", "imprint_solid", "project_curves_to_solid", "boolean_solid", "offset_solid", "replace_solid"];
    private static readonly string[] CommonEdits = ["move", "copy", "rotate", "scale", "mirror", "erase", "set_properties", "explode_native"];
    private static readonly string[] AnnotationKinds = ["Text", "MText", "aligned", "rotated", "radial", "diametric", "angular_3point", "angular_2line", "ordinate", "arc_length", "jogged_radial", "projected_aligned", "projected_diametric", "projected_radial", "projected_arc_length", "projected_angular", "Tolerance", "MLeader", "Table"];
    private static bool Model(string name) => name == "rebuild_model" || name.Contains("model_", StringComparison.Ordinal);
    private static bool InternalSketch(string name) => name is "add_sketch_constraints" or "set_sketch_constraint_parameter" or "delete_sketch_constraints" or "set_model_sketch_visibility";
    private static bool RetainedDrawingModel(string name) => name is "extrude_drawing_circle" or "extrude_drawing_profile" or "revolve_drawing_profile";
    private static bool DrawingDriver(string name) => name.Contains("drawing_", StringComparison.Ordinal);
    private static bool Sheet(string name) => name.Contains("layout", StringComparison.Ordinal) || name.Contains("viewport", StringComparison.Ordinal) || name.Contains("drawing_view", StringComparison.Ordinal) || name.Contains("section_view", StringComparison.Ordinal);
    private static bool Annotation(string name) => name.Contains("text", StringComparison.Ordinal) || name.Contains("dimension", StringComparison.Ordinal) || name.Contains("table", StringComparison.Ordinal) || name.Contains("mleader", StringComparison.Ordinal) || name == "set_tolerance";

    internal static string Read(string? section, string? group = null)
    {
        if (group != null) return Focus(group, section).ToJsonString();
        if (section is not null) return Category(section).ToJsonString();
        return new JsonObject
        {
            ["sections"] = new JsonArray(SectionNames.Select(name =>
            {
                var category = Category(name);
                return (JsonNode?)new JsonObject
                {
                    ["section"] = name,
                    ["title"] = category["title"]!.DeepClone(),
                    ["purpose"] = category["purpose"]!.DeepClone(),
                    ["groups"] = category["groups"]!.DeepClone(),
                    ["tools"] = Strings(category["routes"]!.AsArray().Select(route => route!["tool"]!.GetValue<string>()).Distinct())
                };
            }).ToArray()),
            ["next"] = "Choose a group directly with get_guidance(topic=commands, group=...) for related actions and tools. Use section instead for the entire area. For exact fields use topic=operation with operation and variant."
        }.ToJsonString();
    }

    private static IEnumerable<string> Selectors(JsonObject route) =>
        (route["variants"] ?? route["modes"]) is JsonArray names
            ? names.Select(n => n!.GetValue<string>()) : [];

    private static JsonObject Focus(string name, string? section)
    {
        var group = CommandGroups.All.SingleOrDefault(g => g.Name == name)
            ?? throw new McpProtocolException("Unknown group. Read topic=commands for available groups.", McpErrorCode.InvalidParams);
        var routes = new JsonArray();
        var category = section == null ? null : Category(section);
        if (category != null && !category["groups"]!.AsArray().Any(g => g!.GetValue<string>() == name))
            throw new McpProtocolException($"Group '{name}' is outside '{section}'. Omit section for the complete group.", McpErrorCode.InvalidParams);
        var scope = category?["routes"]!.AsArray()
            .ToDictionary(r => r!["tool"]!.GetValue<string>(), r => Selectors(r!.AsObject()).ToHashSet(StringComparer.Ordinal));
        foreach (string tool in group.Tools.Split(' ')) routes.Add(Route(tool));
        bool found = false;
        foreach (string tool in new[] { "create_entities", "modify_entities", "modify_structure", "analyze_geometry" })
        {
            var field = tool == "analyze_geometry" ? "modes" : "variants";
            IEnumerable<string> allowed = scope != null
                ? scope.GetValueOrDefault("nanocad." + tool) ?? []
                : tool == "analyze_geometry" ? Selectors(Route(tool)) : Branches(tool);
            string[] names = group.Selectors.Intersect(allowed, StringComparer.Ordinal).ToArray();
            if (names.Length == 0) continue;
            found = true;
            var route = Route(tool, field == "variants" ? names : null);
            if (field == "modes") route[field] = Strings(names);
            routes.Add(route);
        }
        if (!found)
            throw new McpProtocolException($"Group '{name}' has no route in section '{section}'. Omit section for the complete group.", McpErrorCode.InvalidParams);
        return new JsonObject
        {
            ["group"] = name,
            ["section"] = section,
            ["purpose"] = group.Purpose,
            ["routes"] = routes,
            ["next"] = "Use topic=operation with the unprefixed tool name as operation and the exact selector as variant. Consult next_reads for observations and topic=schema for the complete request."
        };
    }

    private static JsonObject Category(string section)
    {
        var routes = new JsonArray(); string title; string purpose;
        void Add(string tool) => routes.Add(Route(tool));
        void Branch(string tool, Func<string, bool> selected) => routes.Add(Route(tool, Branches(tool).Where(selected)));
        switch (section)
        {
            case "documents":
                title = "Documents and context"; purpose = "Connection, intended document, units, selection and current drawing organization.";
                foreach (var tool in new[] { "get_status", "get_operation_result", "get_documents", "get_document", "get_selection", "get_structure", "manage_document" }) Add(tool);
                break;
            case "2d":
                title = "2D drawing and structure"; purpose = "Curves, source constraints, dimensions and callouts, masks, native groups, blocks and arrays within their published scope.";
                foreach (var tool in new[] { "get_document", "query_objects", "inspect_objects", "analyze_geometry", "inspect_block", "inspect_constraints", "get_structure",
                    "get_drawing_views", "inspect_model_history", "inspect_solid_topology" }) Add(tool);
                Branch("create_entities", name => !Model(name) && !DirectKinds.Contains(name));
                Branch("modify_entities", name => !Model(name) && !InternalSketch(name) && !RetainedDrawingModel(name) && !DirectEdits.Contains(name) && name != "transform_point_cloud");
                Branch("modify_structure", name => !Sheet(name));
                break;
            case "direct3d":
                title = "Direct 3D"; purpose = "Direct bodies, path and region sources, Boolean and finishing edits. For body reflection use transform_solid or transform_copy. The mirror and explode_native helpers apply to supported profiles.";
                foreach (var tool in new[] { "query_objects", "inspect_objects", "analyze_geometry", "inspect_solid_topology" }) Add(tool);
                Branch("create_entities", name => DirectKinds.Contains(name) || name is "Helix" or "Region" or "Spline" or "Circle" or "Polyline" or "Polyline3d" or "Arc" or "Line" or "Ellipse");
                Branch("modify_entities", name => DirectEdits.Contains(name) || CommonEdits.Contains(name));
                break;
            case "parametric":
                title = "Parameters and retained part features"; purpose = "Actual model history, parameters, drawing constraints, supported profiles and dependent features. Catalog routes do not promise every native combination.";
                foreach (var tool in new[] { "query_objects", "inspect_objects", "inspect_model_history", "get_model_variables", "inspect_sketch_constraints", "inspect_constraints", "inspect_solid_topology", "set_model_parameter", "analyze_geometry", "capture_view" }) Add(tool);
                Branch("create_entities", Model);
                Branch("modify_entities", name => Model(name) || InternalSketch(name) || DrawingDriver(name));
                break;
            case "documentation":
                title = "Editable DWG documentation"; purpose = "Drawing views, sections, sheets, viewports and readable native annotations.";
                Add("get_drawing_views"); Add("inspect_objects"); Add("get_structure");
                Add("inspect_block"); Add("inspect_constraints"); Add("manage_document");
                Branch("create_entities", name => AnnotationKinds.Contains(name));
                Branch("modify_entities", Annotation);
                Branch("modify_structure", name => Sheet(name) || Annotation(name));
                break;
            case "spds":
                title = "Native SPDS objects"; purpose = "Create walls and openings, copy or erase supported objects, and edit native axes, walls, stairs, doors, windows, notes and sheet formats.";
                Add("query_objects"); Add("inspect_objects"); Add("manage_document");
                Branch("modify_entities", name => name.Contains("_spds_", StringComparison.Ordinal));
                break;
            case "point_clouds":
                title = "PointCloud"; purpose = "Read cloud metadata, stored features, raw points, sections, statistics and actual indexed measurements. Cloud data remains unchanged.";
                var inspect = Route("inspect_point_cloud"); inspect["modes"] = Modes("inspect_point_cloud"); routes.Add(inspect);
                var analysis = Route("analyze_point_cloud"); analysis["modes"] = Modes("analyze_point_cloud");
                var input = ToolCatalog.InputContract("analyze_point_cloud");
                analysis["measurement_kinds"] = Strings(input.GetProperty("properties").GetProperty("measurement").GetProperty("oneOf").EnumerateArray()
                    .Select(branch => branch.GetProperty("properties").GetProperty("kind").GetProperty("const").GetString()!));
                routes.Add(analysis);
                Branch("modify_entities", name => name is "transform_point_cloud" or "move" or "rotate");
                break;
            case "viewing":
                title = "Viewing and visual checks"; purpose = "Frame the requested result and inspect a meaningful image; display changes do not edit geometry.";
                Add("set_view"); Add("capture_view");
                break;
            default: throw new InvalidOperationException("Unknown command-tree section.");
        }
        return new JsonObject
        {
            ["section"] = section,
            ["title"] = title,
            ["purpose"] = purpose,
            ["groups"] = Strings(section == "point_clouds" ? [] : CommandGroups.For(routes.SelectMany(r => Selectors(r!.AsObject())))),
            ["routes"] = routes,
            ["help"] = section switch
            {
                "point_clouds" => "get_guidance(topic=point_clouds) explains loaded sources, units, WCS/slab frames and cursor completion. Request exact tool inputs with topic=schema.",
                "spds" => "Use inspect_objects with sections:[\"spds\"] for native types, current values, tokens and available parameters. Read focused modify_entities guidance for the exact SPDS operation before writing.",
                _ => "Choose a group with topic=commands for a shorter list. Use get_guidance(topic=operation, operation=the tool name without nanocad. prefix, variant=the needed branch) for operating limits and fields. Tools without branches omit variant."
            }
        };
    }

    private static JsonObject Route(string tool, IEnumerable<string>? variants = null)
    {
        if (!ToolCatalog.OperationNames.Contains(tool, StringComparer.Ordinal)) throw new InvalidOperationException("Command-tree route is not a published tool.");
        var route = new JsonObject { ["tool"] = "nanocad." + tool };
        if (variants is not null)
        {
            var names = variants.ToArray();
            route["variants"] = Strings(names);
            if (tool == "modify_entities" && names.Any(name => NanoCAD.Contracts.NativeOperationLimits.Warning(name) != null))
                route["host_limits"] = ToolUsage.ModifyEntitiesHostLimits;
        }
        if (tool == "analyze_geometry")
        {
            // Published measurements carry the complete discriminator enum.
            // The full contract has one separate schema per measurement.
            var published = ToolCatalog.Tools.Single(t => t.Name == "nanocad.analyze_geometry").InputSchema;
            route["modes"] = Strings(published.GetProperty("properties").GetProperty("mode").GetProperty("enum")
                .EnumerateArray().Select(value => value.GetString()!));
        }
        return route;
    }
    private static IEnumerable<string> Branches(string tool)
    {
        string field = tool == "create_entities" ? "entities" : "operations";
        return ToolCatalog.InputContract(tool).GetProperty("properties").GetProperty(field).GetProperty("items").GetProperty("oneOf").EnumerateArray()
            .Select(branch =>
            {
                var props = branch.GetProperty("properties");
                string key = tool != "create_entities" ? "operation" : props.TryGetProperty("kind", out _) ? "kind" : "type";
                return props.GetProperty(key).GetProperty("const").GetString()!;
            }).Distinct();
    }
    private static JsonArray Modes(string tool) => Strings(ToolCatalog.InputContract(tool).GetProperty("properties").GetProperty("mode").GetProperty("enum").EnumerateArray().Select(item => item.GetString()!));
    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
}
