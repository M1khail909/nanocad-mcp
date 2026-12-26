using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NanoCAD.McpServer;

internal static class SchemaCompactor
{
    // Some MCP clients render local references as unknown instead of resolving them.
    // Publish self-contained input branches; never trade callable fields for byte savings.
    public static JsonElement InlineInput(JsonElement schema)
    {
        var root = JsonNode.Parse(schema.GetRawText())!.AsObject();
        JsonNode? Expand(JsonNode? node, HashSet<string> stack)
        {
            if (node is JsonArray array)
                return new JsonArray(array.Select(x => Expand(x, stack)).ToArray());
            if (node is not JsonObject obj) return node?.DeepClone();
            var result = new JsonObject();
            if (obj["$ref"] is JsonValue reference)
            {
                string path = reference.GetValue<string>();
                if (!path.StartsWith("#/", StringComparison.Ordinal) || !stack.Add(path))
                    throw new InvalidOperationException("Input schema requires finite local references.");
                JsonNode? target = root;
                foreach (string part in path[2..].Split('/'))
                    target = target?[part.Replace("~1", "/").Replace("~0", "~")];
                result = Expand(target ?? throw new InvalidOperationException("Missing input schema reference."), stack)!.AsObject();
                stack.Remove(path);
            }
            foreach (var pair in obj)
                if (pair.Key is not ("$ref" or "$defs" or "definitions"))
                    result[pair.Key] = Expand(pair.Value, stack);
            return result;
        }
        return JsonSerializer.SerializeToElement(Expand(root, new HashSet<string>(StringComparer.Ordinal)));
    }

    // Keep every callable field and validation keyword inline. Variant and field
    // operating prose lives in focused guidance backed by the full input.
    public static JsonElement PublishInput(string operation, JsonElement input)
    {
        if (operation == "analyze_geometry") return PublishMeasurements(input);
        string? field = operation == "create_entities" ? "entities"
            : operation is "modify_entities" or "modify_structure" ? "operations" : null;
        if (field is null) return input;
        var root = JsonNode.Parse(input.GetRawText())!.AsObject();
        var items = root["properties"]?[field]?["items"]?.AsObject()
            ?? throw new InvalidOperationException("Missing published variant array.");
        var branches = items["oneOf"]?.AsArray()
            ?? throw new InvalidOperationException("Missing published variant branches.");
        if (items.ContainsKey("description"))
            throw new InvalidOperationException("Variant discovery would overwrite existing guidance.");
        foreach (var branch in branches)
            RemoveDescriptions(branch?.AsObject() ?? throw new InvalidOperationException("Invalid published branch."));
        if (operation == "create_entities")
        {
            HoistRepeatedEntityProperties(items, branches);
            ShareNativeSnapValidation(items, branches);
        }
        string discriminator = operation == "create_entities" ? "kind or type" : "operation";
        items["description"] = "Shared item properties and patterns retain all inline validation. Before writing, read " +
            $"get_guidance(topic=operation, operation={operation}, variant=exact {discriminator} value) for field meanings and operating limits.";
        return JsonSerializer.SerializeToElement(root);
    }

    // Each mode still has a closed list of permitted fields. Move an identical
    // constraint to the parent only when it applies in every branch using that
    // field. The detailed input contract keeps each standalone mode in full.
    private static JsonElement PublishMeasurements(JsonElement input)
    {
        var original = JsonNode.Parse(input.GetRawText())!.AsObject();
        RemoveDescriptions(original);
        if (original["oneOf"] is not JsonArray modes || original.Any(p => p.Key is not ("type" or "oneOf")))
            return input;
        var leaves = new List<JsonObject>();
        foreach (var mode in modes.OfType<JsonObject>())
        {
            if (mode["properties"] is JsonObject) leaves.Add(mode);
            else if (mode["oneOf"] is JsonArray nested && mode.All(p => p.Key is "oneOf" or "type") &&
                nested.All(n => n is JsonObject)) leaves.AddRange(nested.OfType<JsonObject>());
            else return input;
        }
        if (leaves.Count == 0 || modes.Any(m => m is not JsonObject) ||
            leaves.Any(l => !HasClosedProperties(l) || l["type"]?.GetValue<string>() != "object" ||
                l["properties"] is not JsonObject || l["required"] is not JsonArray)) return input;
        var shared = new JsonObject();
        var required = leaves.Select(l => l["required"]!.AsArray().Select(n => n!.GetValue<string>()))
            .Aggregate((a, b) => a.Intersect(b, StringComparer.Ordinal)).ToArray();
        foreach (var group in leaves.SelectMany(l => l["properties"]!.AsObject()).GroupBy(p => p.Key).ToArray())
        {
            if (group.Any(p => p.Value is not JsonObject)) return input;
            var fields = group.Select(p => p.Value!.AsObject()).ToArray();
            var first = fields[0];
            if (group.Key == "mode")
            {
                shared[group.Key] = Merge(fields);
                continue;
            }
            if (fields.All(f => JsonNode.DeepEquals(first, f)))
            {
                shared[group.Key] = first.DeepClone();
                foreach (var field in fields) field.Clear();
                continue;
            }
            var common = new JsonObject();
            foreach (var key in new[] { "type", "minItems", "maxItems", "items", "uniqueItems" })
            {
                if (first[key] is not { } value || !fields.All(f => JsonNode.DeepEquals(f[key], value))) continue;
                common[key] = value.DeepClone();
                foreach (var field in fields) field.Remove(key);
            }
            shared[group.Key] = common;
        }
        var choices = new JsonArray();
        foreach (var leaf in leaves)
        {
            leaf.Remove("type");
            var rest = leaf["required"]!.AsArray().Select(n => n!.GetValue<string>()).Except(required).ToArray();
            if (rest.Length == 0) leaf.Remove("required");
            else leaf["required"] = JsonSerializer.SerializeToNode(rest);
            choices.Add(leaf.DeepClone());
        }
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = shared,
            ["required"] = JsonSerializer.SerializeToNode(required),
            ["allOf"] = new JsonArray(new JsonObject { ["oneOf"] = choices })
        });
    }

    private static void HoistRepeatedEntityProperties(JsonObject items, JsonArray branches)
    {
        // Closed alternatives still declare their allowed fields. A sibling
        // properties schema can therefore validate identical occurrences once
        // without admitting a field to any other alternative.
        if (items.ContainsKey("properties") || branches.Count < 2 ||
            branches.Any(branch => branch is not JsonObject value || !HasClosedProperties(value) ||
                value["properties"] is not JsonObject)) return;
        var shared = new JsonObject();
        var groups = branches.OfType<JsonObject>().SelectMany(branch => branch["properties"]!.AsObject())
            .GroupBy(pair => pair.Key, StringComparer.Ordinal)
            .OrderByDescending(group => group.Key.EndsWith("_snap", StringComparison.Ordinal));
        foreach (var group in groups)
        {
            var occurrences = group.ToArray();
            if (occurrences.Length < 2 || occurrences[0].Value is not JsonObject schema ||
                occurrences.Any(pair => !JsonNode.DeepEquals(pair.Value, schema))) continue;
            var declaration = new JsonObject();
            if (schema["type"] is { } type) declaration["type"] = type.DeepClone();
            int saving = (occurrences.Length - 1) * schema.ToJsonString().Length -
                occurrences.Length * declaration.ToJsonString().Length - JsonValue.Create(group.Key)!.ToJsonString().Length - 2;
            if (saving <= "\"properties\":{},".Length) continue;
            shared[group.Key] = schema.DeepClone();
            foreach (var branch in branches.OfType<JsonObject>())
                if (branch["properties"]!.AsObject().ContainsKey(group.Key))
                    branch["properties"]![group.Key] = declaration.DeepClone();
        }
        if (shared.Count > 0) items["properties"] = shared;
    }

    private static void ShareNativeSnapValidation(JsonObject items, JsonArray branches)
    {
        if (items.ContainsKey("patternProperties") || branches.Any(branch => branch is not JsonObject value ||
            !HasClosedProperties(value) || value["properties"] is not JsonObject)) return;
        var sharedProperties = items["properties"] as JsonObject ?? [];
        foreach (var field in branches.OfType<JsonObject>().SelectMany(branch => branch["properties"]!.AsObject())
            .Where(field => field.Key.EndsWith("_snap", StringComparison.Ordinal) && sharedProperties.ContainsKey(field.Key)))
        {
            var declaration = new JsonObject();
            if (sharedProperties[field.Key]?["type"] is { } type) declaration["type"] = type.DeepClone();
            if (!JsonNode.DeepEquals(field.Value, declaration)) return;
        }
        var fields = sharedProperties.Concat(branches.OfType<JsonObject>()
                .SelectMany(branch => branch["properties"]!.AsObject()).Where(field => !sharedProperties.ContainsKey(field.Key)))
            .Where(field => field.Key.EndsWith("_snap", StringComparison.Ordinal)).ToArray();
        if (fields.Length < 2 || fields[0].Value is not JsonObject first ||
            first["properties"] is not JsonObject || first["allOf"] is not JsonArray ||
            fields.Any(field => !JsonNode.DeepEquals(field.Value, first))) return;
        var sample = fields[0].Value!.AsObject();
        var patterns = new JsonObject();
        foreach (var field in sample["properties"]!.AsObject())
            if (field.Value is JsonObject leaf && leaf["pattern"] is { } pattern)
                patterns[field.Key] = new JsonObject { ["pattern"] = pattern.DeepClone() };
        // Keep member names, types and selectable enum values by every call site.
        // Validate identical geometry bounds once at the existing anchored pattern.
        foreach (var name in new[] { "reference_point_wcs", "tolerance" })
            if (sample["properties"]![name] is JsonObject shape && shape["type"] is JsonValue)
            {
                var bounds = shape.DeepClone().AsObject();
                bounds.Remove("type");
                patterns[name] = bounds;
            }
        var validation = new JsonObject
        {
            ["allOf"] = sample["allOf"]!.DeepClone(),
            ["properties"] = patterns
        };
        foreach (var field in fields)
        {
            var schema = field.Value!.AsObject();
            schema.Remove("allOf");
            foreach (var pattern in patterns)
                foreach (var rule in pattern.Value!.AsObject())
                    schema["properties"]![pattern.Key]!.AsObject().Remove(rule.Key);
        }
        string names = string.Join("|", fields.Select(field => field.Key).Distinct(StringComparer.Ordinal).Select(Regex.Escape));
        // Field names/types, required base fields and closure remain at each
        // occurrence. Only identical mode conditions and leaf constraints move.
        items["patternProperties"] = new JsonObject { ["^(?:" + names + ")$"] = validation };
    }

    // Only the default catalog merges otherwise identical creation variants.
    // A required, distinct constant discriminator makes their alternatives
    // disjoint; an enum therefore preserves their exact oneOf validation.
    // Focused and structured contracts retain the individual constant branches.
    public static JsonElement ShareCreationKindAlternatives(JsonElement input)
    {
        var root = JsonNode.Parse(input.GetRawText())!.AsObject();
        if (root["properties"]?["entities"]?["items"]?["oneOf"] is not JsonArray branches) return input;
        var candidates = new List<(int Index, string Kind, JsonObject Shape)>();
        for (int index = 0; index < branches.Count; index++)
        {
            if (branches[index] is not JsonObject branch || !HasClosedProperties(branch) ||
                branch["properties"] is not JsonObject fields || fields["kind"] is not JsonObject discriminator ||
                discriminator["const"] is not JsonValue value || !value.TryGetValue<string>(out var kind) ||
                discriminator.ContainsKey("enum") || branch["required"] is not JsonArray required ||
                !required.Any(field => field is JsonValue name && name.TryGetValue<string>(out var text) && text == "kind")) continue;
            var shape = (JsonObject)branch.DeepClone();
            shape["properties"]!["kind"]!.AsObject().Remove("const");
            candidates.Add((index, kind, shape));
        }
        var groups = new Dictionary<int, string[]>();
        var consumed = new HashSet<int>();
        foreach (var candidate in candidates)
        {
            if (consumed.Contains(candidate.Index)) continue;
            var same = candidates.Where(other => !consumed.Contains(other.Index) && JsonNode.DeepEquals(candidate.Shape, other.Shape)).ToArray();
            // Duplicate constants previously matched two oneOf alternatives;
            // merging them would incorrectly admit that discriminator value.
            if (same.Length < 2 || same.Select(other => other.Kind).Distinct(StringComparer.Ordinal).Count() != same.Length) continue;
            groups.Add(candidate.Index, same.Select(other => other.Kind).ToArray());
            foreach (var item in same) consumed.Add(item.Index);
        }
        if (groups.Count == 0) return input;
        var merged = new JsonArray();
        for (int index = 0; index < branches.Count; index++)
        {
            if (groups.TryGetValue(index, out var group))
            {
                var branch = branches[index]!.DeepClone().AsObject();
                var discriminator = branch["properties"]!["kind"]!.AsObject();
                discriminator.Remove("const");
                discriminator["enum"] = new JsonArray(group.Select(kind => (JsonNode?)JsonValue.Create(kind)).ToArray());
                merged.Add(branch);
            }
            else if (!consumed.Contains(index)) merged.Add(branches[index]?.DeepClone());
        }
        root["properties"]!["entities"]!["items"]!["oneOf"] = merged;
        return JsonSerializer.SerializeToElement(root);
    }

    // Factor only identical numeric item bounds. Keep array arity and element types
    // visible at each call site. Closed alternatives reject any undeclared name.
    public static JsonElement ShareCoordinateLimits(JsonElement input)
    {
        var root = JsonNode.Parse(input.GetRawText())!.AsObject();
        if (root["properties"]?["entities"]?["items"] is not JsonObject items ||
            items["oneOf"] is not JsonArray branches ||
            branches.Any(b => b is not JsonObject obj || !HasClosedProperties(obj) || obj["properties"] is not JsonObject))
            return input;

        var fields = branches.SelectMany(b => b!["properties"]!.AsObject())
            .GroupBy(p => p.Key, StringComparer.Ordinal);
        var groups = new Dictionary<string, List<(string Name, JsonObject[] Rules)>>();
        foreach (var field in fields)
        {
            if (!Regex.IsMatch(field.Key, @"^[a-z][a-z0-9_]*\z") || items["properties"]?[field.Key] != null ||
                field.Any(p => p.Value is not JsonObject a || a.ContainsKey("prefixItems") ||
                    a["items"] is not JsonObject r || r.Count != 3 || r["type"]?.ToString() != "number" ||
                    r["minimum"] == null || r["maximum"] == null)) continue;
            var rules = field.Select(p => p.Value!["items"]!.AsObject()).ToArray();
            if (rules.Any(r => !JsonNode.DeepEquals(r, rules[0]))) continue;
            var key = rules[0].ToJsonString();
            if (!groups.TryGetValue(key, out var group)) groups[key] = group = [];
            group.Add((field.Key, rules));
        }
        foreach (var group in groups.Values)
        {
            var key = "^(?:" + string.Join("|", group.Select(g => g.Name)) + ")$";
            var patterns = items["patternProperties"] as JsonObject ?? new JsonObject();
            if (patterns.ContainsKey(key)) continue;
            var rules = group.SelectMany(g => g.Rules).ToArray();
            var bounds = rules[0].DeepClone().AsObject();
            bounds.Remove("type");
            int size = bounds.ToJsonString().Length;
            // Include the property name and the wrappers for patternProperties and items.
            if (rules.Length * (size - 1) <= key.Length + size + 40) continue;
            items["patternProperties"] ??= patterns;
            patterns[key] = new JsonObject { ["items"] = bounds };
            foreach (var rule in rules)
            {
                rule.Remove("minimum");
                rule.Remove("maximum");
            }
        }
        return JsonSerializer.SerializeToElement(root);
    }

    // The default catalog indexes edit operations. Focused help keeps the
    // complete branches, and request validation still uses the typed contracts.
    public static JsonElement PublishOperationIndex(JsonElement input)
    {
        var root = JsonNode.Parse(input.GetRawText())!.AsObject();
        var operations = root["properties"]!["operations"]!.AsObject();
        var names = operations["items"]!["oneOf"]!.AsArray()
            .Select(branch => branch!["properties"]!["operation"]!["const"]!.GetValue<string>())
            .Distinct(StringComparer.Ordinal);
        operations["items"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["operation"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = new JsonArray(names.Select(name => (JsonNode?)JsonValue.Create(name)).ToArray())
                }
            },
            ["required"] = new JsonArray("operation"),
            ["additionalProperties"] = true
        };
        operations["description"] = "Index only. Get item fields with get_guidance(topic=operation, operation=tool, variant=selector).";
        return JsonSerializer.SerializeToElement(root);
    }

    // Some MCP clients discover arguments from top-level properties only.
    // Expose the union of the fields for discovery. Keep the exact alternatives
    // as a separate constraint, including their required and forbidden fields.
    public static JsonElement PublishFlatInput(JsonElement input)
    {
        var root = JsonNode.Parse(input.GetRawText())!.AsObject();
        if (root["properties"] is JsonObject || (root["oneOf"] is not JsonArray && root["anyOf"] is not JsonArray)) return input;
        var flat = Merge(Alternatives(root).ToArray());
        flat["type"] = "object";
        if (root["description"] is { } description) flat["description"] = description.DeepClone();
        else flat.Remove("description");
        RemoveDescriptions(root);
        flat["allOf"] = new JsonArray(root);
        return JsonSerializer.SerializeToElement(flat);
    }

    private static void RemoveDescriptions(JsonObject schema)
    {
        schema.Remove("description");
        foreach (var child in Children(schema)) RemoveDescriptions(child);
    }

    // These tools publish their complete parameter semantics through topic=schema.
    // Keep the coordinate frames, units and editing preconditions at the call site.
    public static JsonElement PublishSelectionHelp(string operation, JsonElement input)
    {
        var schema = JsonNode.Parse(input.GetRawText())!.AsObject();
        RemoveDescriptions(schema);
        var properties = schema["properties"]!.AsObject();
        void Hint(string name, string text) => properties[name]!["description"] = text;
        schema["description"] = $"get_guidance(topic=schema, operation={operation})";
        switch (operation)
        {
            case "get_document":
                Hint("include_view", "Include camera and token.");
                break;
            case "get_model_variables":
                Hint("feature_id", "Current feature ID for inputs.");
                Hint("variable_id", "Trace consumers and driver_review for this variable.");
                break;
            case "query_objects":
                Hint("space", "Model by default. Paper requires the active sheet outside a viewport.");
                Hint("bounds", "WCS XY/XYZ extent filter in drawing units. Unavailable bounds counted separately.");
                Hint("text", "Notes or dimension overrides. Default case-insensitive substring.");
                Hint("block_definition", "Exact handle or name. If both supplied, match both.");
                Hint("body_name", "Exact case-insensitive native part name or legacy label. Check body_name_match_source.");
                Hint("cursor", "Keep filters and revision. Two-minute idle expiry.");
                Hint("summary_only", "Sum page counts by type/layer and union their bounds until complete=true.");
                break;
            case "inspect_block":
                Hint("handle", "get_structure definition or query_objects insertion. Geometry in parent frame.");
                Hint("occurrence_path", "Reuse node path for accumulated placement.");
                Hint("max_depth", "Extra levels. Default 4 at root, 0 at occurrence.");
                break;
            case "inspect_point_cloud":
                Hint("handle", "One top-level Model cloud insertion.");
                Hint("mode", "metadata includes loaded state, units and bounds. The native counter is unverified as a raw point count. features reads existing features of a loaded source.");
                Hint("cursor", "Follow next_cursor through empty incomplete pages, keeping bridge, document, revision, handle and filters unchanged.");
                break;
            case "inspect_sketch_constraints":
            case "inspect_constraints":
                // Share the compact call-site vocabulary. Focused guidance and the
                // structured client retain the per-kind operand and unit validation.
                var proposed = properties["proposed_constraints"]!;
                bool drawing = operation == "inspect_constraints";
                var relation = new JsonObject();
                foreach (string name in new[] { "kind", "first", "second", "third", "first_point", "second_point" })
                    relation[name] = new JsonObject { ["type"] = "string" };
                relation["value"] = new JsonObject { ["type"] = "number" };
                if (drawing)
                    foreach (string role in new[] { "first", "second", "third" })
                        relation[role + "_segment_index"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 };
                proposed["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = relation,
                    ["required"] = new JsonArray("kind", "first"),
                    ["additionalProperties"] = false
                };
                Hint("proposed_constraints", drawing ? "Drawing handles, angles in degrees." : "Native sketch member IDs, angles in radians.");
                Hint("preserve_motion", "Members moving together along the given sketch-plane direction.");
                break;
            case "get_operation_result":
                Hint("mode", "Choose references or warnings for the complete recorded pages. Join warning fragments by warning_index and text_offset in UTF-16.");
                Hint("cursor", "Reuse the same bridge, operation ID and mode.");
                break;
            case "capture_view":
                Hint("source", "Default window. current_drawing includes edits, saved_drawing uses disk.");
                Hint("fallback_to_viewport", "Allow viewport capture on unsafe current_drawing clone.");
                Hint("drawing_style", "Model drawing only. Contrast shading.");
                Hint("solid_view", "Isolated edges or section. Use current_drawing with inspection and supply a workplane or origin and normal.");
                Hint("raster_pixels", "Trace linked true-color PNG inputs in a drawing-backed view.");
                Hint("bounds", "Fully visible XY rectangle at WCS z in an orthographic Model window. Requires millimeters.");
                break;
            case "inspect_objects":
                Hint("sections", "[] for identity and owner, editing for geometry, tokens and path array insertion_observation, spds for native SPDS.");
                Hint("erase_assessment", "Check technical admission for the full selected Model erase set. Keep permissions and external review separate.");
                Hint("dimension_coverage", "Check selected centers, diameters and explicit depth evidence against the given datums.");
                Hint("prepare_for", "Hints only. Verify eligibility and choose new values.");
                break;
            case "get_drawing_views":
                Hint("dimension_crossings", "One sheet. Check text bounds against text, lines and arcs.");
                Hint("dimension_coverage", "Check projected hole sizes, positions and chains against explicit datums.");
                Hint("drawing_review", "Review view health and dimension evidence across the sheet. Follow the page index.");
                Hint("section_material_check", "Compare a straight or stepped cut with projected and selected paper hatch loops.");
                Hint("source_body_handle", "Trace one Model solid to views and dimension anchors on the selected paper layout.");
                Hint("sheet_placement", "Paper XY. Use root and include_aligned_group. Check conflicts before suggested_operations.");
                Hint("geometry_source_marker", "Current marker at same revision.");
                Hint("marker_dimensions", "Page dimensions anchored to this marker.");
                break;
            case "inspect_solid_topology":
                Hint("face_query", "Planar/cylindrical faces. Model IDs for parts, brep for solids. cylinder_role uses a section.");
                Hint("edge_query", "Edges of a current face. Reacquire IDs after a rebuild.");
                Hint("bore_query", "Bore profile from a cylindrical B-rep face ID and snapshot.");
                Hint("recognition_query", "Inspect candidate geometry. Check scope and page evidence.");
                Hint("bore_group_query", "Compare profiles. Use material_check for webs and floors.");
                break;
            case "inspect_model_history":
                Hint("include_change_review", "Review risks at the selected history_focus.");
                Hint("include_downstream_history", "Include direct and indirect part consumers.");
                Hint("history_focus", "One part. Use issues or a current feature ID.");
                Hint("sketch_geometry_ids", "Read selected PlanarSketch elements in WCS.");
                Hint("profile_ids", "Native profile definitions.");
                Hint("sketch_ids", "Sketch identities and lifecycle.");
                Hint("profile_region_ids", "Read editable circular regions of a consumed profile on one part.");
                Hint("profile_element_ids", "Read selected profile elements and their current edit metadata.");
                Hint("extrusion_extent_ids", "Read native terminations, drivers, body bounds and extent tokens.");
                Hint("feature_deletion_ids", "Assess the selected features, their dependents and deletion tokens.");
                Hint("sketch_constraint_parameter_ids", "Inspect exact internal dimensional constraint controls.");
                Hint("datum_plane_ids", "Native datum planes.");
                Hint("datum_plane_revision_ids", "Fixed datum links and tokens.");
                break;
            case "set_model_parameter":
                Hint("expected_expression", "Exact current stored expression from get_model_variables.");
                Hint("value", "Updates a literal in the owning control's verified units. Counts must be positive integers.");
                Hint("expression", "Use known variable names, numbers, parentheses and + - * /. This can replace a formula.");
                Hint("observe_dimension_handles", "Compare anchors and measurements of selected paper dimensions.");
                Hint("scope_handles", "Include body and all affected/referenced parts in the same MCS network.");
                Hint("propagate", "Allow downstream edits within scope.");
                break;
            case "analyze_point_cloud":
                Hint("handle", "Select the Model cloud insertion handle.");
                Hint("units", "All lengths use drawing units.");
                Hint("region", "Inclusive WCS box, intersected with the slab when both are supplied.");
                Hint("section", "Oriented WCS slab with a center, nonzero normal, perpendicular X axis and thickness.");
                Hint("cursor", "Reuse the preceding cursor with the same filters, page size and drawing revision.");
                Hint("measurement", "Select current native points or a WCS plane for the requested measurement.");
                Hint("comparison", "Compare slab points in the WCS region with the selected solid's section.");
                Hint("include_attributes", "Request available native point attributes in points or section mode.");
                break;
            default: throw new InvalidOperationException("No compact selection help for " + operation);
        }
        return JsonSerializer.SerializeToElement(schema);
    }

    private static IEnumerable<JsonObject> Alternatives(JsonObject node)
    {
        var alternatives = node["oneOf"] as JsonArray ?? node["anyOf"] as JsonArray;
        if (alternatives is null) { yield return node; yield break; }
        foreach (var alternative in alternatives.OfType<JsonObject>())
        {
            var branch = (JsonObject)alternative.DeepClone();
            // Fields declared beside the alternatives apply to each of them.
            if (node["properties"] is JsonObject shared)
            {
                var properties = branch["properties"] as JsonObject ?? new JsonObject();
                foreach (var pair in shared) if (!properties.ContainsKey(pair.Key)) properties[pair.Key] = pair.Value?.DeepClone();
                branch["properties"] = properties;
            }
            if (node["required"] is JsonArray sharedRequired)
            {
                var required = branch["required"] as JsonArray ?? new JsonArray();
                foreach (var name in sharedRequired.Select(value => value!.GetValue<string>()))
                    if (!required.Any(value => value!.GetValue<string>() == name)) required.Add(name);
                branch["required"] = required;
            }
            foreach (var leaf in Alternatives(branch)) yield return leaf;
        }
    }

    private static JsonObject Merge(IReadOnlyList<JsonObject> schemas)
    {
        if (schemas.All(schema => JsonNode.DeepEquals(schema, schemas[0]))) return (JsonObject)schemas[0].DeepClone();
        var merged = new JsonObject();
        foreach (var pair in schemas[0])
            if (!MergedKeywords.Contains(pair.Key) &&
                schemas.All(schema => schema.TryGetPropertyValue(pair.Key, out var value) && JsonNode.DeepEquals(value, pair.Value)))
                merged[pair.Key] = pair.Value?.DeepClone();
        if (schemas.Select(schema => schema["description"]).FirstOrDefault(value => value is not null) is { } description)
            merged["description"] = description.DeepClone();
        if (schemas.All(schema => schema["enum"] is JsonArray || schema.ContainsKey("const")))
        {
            var values = new JsonArray();
            foreach (var value in schemas.SelectMany(schema => schema["enum"] is JsonArray list ? list.ToArray() : [schema["const"]]))
                if (!values.Any(existing => JsonNode.DeepEquals(existing, value))) values.Add(value?.DeepClone());
            merged["enum"] = values;
        }
        if (schemas.All(schema => schema["items"] is JsonObject))
            merged["items"] = Merge(schemas.Select(schema => (JsonObject)schema["items"]!).ToArray());
        if (schemas.Any(schema => schema["properties"] is JsonObject))
        {
            var properties = new JsonObject();
            foreach (string name in schemas.SelectMany(schema => (schema["properties"] as JsonObject ?? []).Select(pair => pair.Key)).Distinct(StringComparer.Ordinal))
            {
                var known = schemas.Select(schema => schema["properties"]?[name]).OfType<JsonObject>().ToArray();
                bool unrestricted = schemas.Any(schema => schema["properties"]?[name] is not JsonObject && !HasClosedProperties(schema));
                properties[name] = unrestricted || known.Length == 0 ? new JsonObject() : Merge(known);
            }
            merged["properties"] = properties;
            var required = schemas
                .Select(schema => (schema["required"] as JsonArray ?? []).Select(value => value!.GetValue<string>()))
                .Aggregate((left, right) => left.Intersect(right, StringComparer.Ordinal).ToArray());
            if (required.Any()) merged["required"] = new JsonArray(required.Select(name => (JsonNode?)name).ToArray());
            if (schemas.All(HasClosedProperties))
                merged["additionalProperties"] = false;
        }
        return merged;
    }

    private static bool HasClosedProperties(JsonObject schema) =>
        schema["additionalProperties"] is JsonValue value && value.GetValueKind() == JsonValueKind.False &&
        !schema.ContainsKey("patternProperties");

    // Merged separately above. The exact schema retains every original condition.
    private static readonly HashSet<string> MergedKeywords =
        ["description", "enum", "const", "items", "properties", "required", "additionalProperties",
         "oneOf", "anyOf", "allOf", "if", "then", "else", "not", "prefixItems"];

    // Factor identical schema objects through local JSON Schema references.
    // Values, descriptions, required fields and validation keywords are unchanged.
    public static JsonElement Compact(JsonElement schema)
    {
        var root = JsonNode.Parse(schema.GetRawText())!.AsObject();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        void Count(JsonObject node)
        {
            string key = node.ToJsonString();
            if (key.Length >= 150) counts[key] = counts.GetValueOrDefault(key) + 1;
            foreach (var child in Children(node)) Count(child);
        }
        Count(root);
        var definitions = root["$defs"] as JsonObject ?? new JsonObject();
        var added = new Dictionary<string, string>(StringComparer.Ordinal);
        int sequence = 0;
        JsonObject Rewrite(JsonObject node, bool canShare)
        {
            string key = node.ToJsonString();
            if (canShare && counts.GetValueOrDefault(key) > 1)
            {
                if (!added.TryGetValue(key, out var name))
                {
                    do { name = "mcp_shared_" + sequence++; } while (definitions.ContainsKey(name));
                    added.Add(key, name);
                    definitions[name] = Rewrite(node, false);
                }
                return new JsonObject { ["$ref"] = "#/$defs/" + name };
            }
            var copy = (JsonObject)node.DeepClone();
            foreach (var pair in copy.ToArray())
            {
                if (pair.Value is JsonObject map && MapKeywords.Contains(pair.Key))
                {
                    // Existing definitions are left intact; their references keep their meaning.
                    if (pair.Key is "$defs" or "definitions") continue;
                    foreach (var property in map.ToArray()) if (property.Value is JsonObject item) map[property.Key] = Rewrite(item, true);
                }
                else if (pair.Value is JsonObject item && SingleKeywords.Contains(pair.Key)) copy[pair.Key] = Rewrite(item, true);
                else if (pair.Value is JsonArray array && ArrayKeywords.Contains(pair.Key))
                    for (int i = 0; i < array.Count; i++) if (array[i] is JsonObject alternative) array[i] = Rewrite(alternative, true);
            }
            return copy;
        }
        var result = Rewrite(root, false);
        if (added.Count > 0)
        {
            // Detach only after traversal; definitions may belong to the input root.
            result["$defs"] = definitions.DeepClone();
        }
        var compact = JsonSerializer.SerializeToElement(result);
        return compact.GetRawText().Length < schema.GetRawText().Length ? compact : schema;
    }

    private static readonly HashSet<string> MapKeywords = ["properties", "patternProperties", "$defs", "definitions", "dependentSchemas"];
    private static readonly HashSet<string> SingleKeywords = ["items", "additionalProperties", "not", "if", "then", "else", "contains", "propertyNames", "unevaluatedProperties"];
    private static readonly HashSet<string> ArrayKeywords = ["oneOf", "anyOf", "allOf", "prefixItems"];

    private static IEnumerable<JsonObject> Children(JsonObject node)
    {
        foreach (var pair in node)
        {
            if (pair.Value is JsonObject map && MapKeywords.Contains(pair.Key))
            {
                if (pair.Key is "$defs" or "definitions") continue;
                foreach (var item in map.Select(p => p.Value).OfType<JsonObject>()) yield return item;
            }
            else if (pair.Value is JsonObject item && SingleKeywords.Contains(pair.Key)) yield return item;
            else if (pair.Value is JsonArray array && ArrayKeywords.Contains(pair.Key))
                foreach (var alternative in array.OfType<JsonObject>()) yield return alternative;
        }
    }
}
