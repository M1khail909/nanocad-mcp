using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace NanoCAD.McpServer;

internal static class GuidanceCatalog
{
    public static Tool Tool() => new()
    {
        Name = "nanocad.get_guidance",
        Description = "Use commands with group or section. Get item fields with operation, full inputs with schema, outputs with result_schema and tool notes with manual.",
        InputSchema = JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("topic"),
            ["properties"] = new JsonObject
            {
                ["topic"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("commands", "schema", "result_schema", "operation", "manual", "parametric", "documentation", "point_clouds", "recovery") },
                ["group"] = new JsonObject { ["type"] = "string", ["description"] = "Targeted commands across tools.", ["enum"] = new JsonArray(CommandGroups.Names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()) },
                ["section"] = new JsonObject { ["type"] = "string", ["description"] = "Whole area or optional group filter.", ["enum"] = new JsonArray(CommandTreeCatalog.SectionNames.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()) },
                ["operation"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Tool without the nanocad. prefix.",
                    ["enum"] = new JsonArray(ToolCatalog.OperationNames.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray())
                },
                ["variant"] = new JsonObject { ["type"] = "string", ["description"] = "Write item or analysis mode. Named topology queries such as brep.edge_query are result_schema variants only." },
                ["include_envelope"] = new JsonObject { ["type"] = "boolean", ["description"] = "Include request fields. Defaults on for schema, off for operation." }
            },
            ["allOf"] = new JsonArray(
                new JsonObject
                {
                    ["if"] = new JsonObject { ["properties"] = new JsonObject { ["topic"] = new JsonObject { ["enum"] = new JsonArray("schema", "operation", "result_schema", "manual") } } },
                    ["then"] = new JsonObject { ["required"] = new JsonArray("operation") },
                    ["else"] = Forbidden("operation", "variant", "include_envelope")
                },
                new JsonObject { ["if"] = new JsonObject { ["properties"] = new JsonObject { ["topic"] = new JsonObject { ["const"] = "manual" } } }, ["then"] = Forbidden("variant", "include_envelope") },
                new JsonObject { ["if"] = new JsonObject { ["required"] = new JsonArray("include_envelope") }, ["then"] = new JsonObject { ["required"] = new JsonArray("variant"), ["properties"] = new JsonObject { ["topic"] = new JsonObject { ["enum"] = new JsonArray("schema", "operation") } } } },
                new JsonObject
                {
                    ["if"] = new JsonObject { ["properties"] = new JsonObject { ["topic"] = new JsonObject { ["const"] = "commands" } } },
                    ["else"] = Forbidden("section", "group")
                })
        }),
        Annotations = new() { ReadOnlyHint = true, DestructiveHint = false, IdempotentHint = true, OpenWorldHint = false }
    };

    public static CallToolResult Read(IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || arguments.Keys.Any(k => k is not ("topic" or "operation" or "variant" or "section" or "group" or "include_envelope")) ||
            !arguments.TryGetValue("topic", out var topicValue) || topicValue.ValueKind != JsonValueKind.String)
            throw new McpProtocolException("Supply a guidance topic.", McpErrorCode.InvalidParams);
        string topic = topicValue.GetString()!;
        bool hasOperation = arguments.TryGetValue("operation", out var value);
        bool hasVariant = arguments.TryGetValue("variant", out var variant);
        bool hasSection = arguments.TryGetValue("section", out var section);
        bool hasGroup = arguments.TryGetValue("group", out var group);
        if (hasGroup && (topic != "commands" || group.ValueKind != JsonValueKind.String))
            throw new McpProtocolException("group selects a command group for topic=commands only.", McpErrorCode.InvalidParams);
        bool includeEnvelope = topic == "schema" || !hasVariant;
        if (arguments.TryGetValue("include_envelope", out var envelope))
        {
            if (topic is not ("schema" or "operation") || !hasVariant || envelope.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new McpProtocolException("include_envelope must be a boolean and requires an exact variant for topic=schema or operation.", McpErrorCode.InvalidParams);
            includeEnvelope = envelope.GetBoolean();
        }
        if (hasSection && (topic != "commands" || section.ValueKind != JsonValueKind.String || !CommandTreeCatalog.SectionNames.Contains(section.GetString(), StringComparer.Ordinal)))
            throw new McpProtocolException("section selects an existing category for topic=commands only.", McpErrorCode.InvalidParams);
        if (topic == "commands")
        {
            if (hasOperation || hasVariant) throw new McpProtocolException("Command-tree help accepts topic and optional section and group.", McpErrorCode.InvalidParams);
            return new() { Content = [new TextContentBlock { Text = CommandTreeCatalog.Read(hasSection ? section.GetString() : null, hasGroup ? group.GetString() : null) }] };
        }
        if (hasVariant && (topic is not ("schema" or "operation" or "result_schema") || variant.ValueKind != JsonValueKind.String))
            throw new McpProtocolException("variant requires an operation and a string selector.", McpErrorCode.InvalidParams);
        string text;
        if (topic is "schema" or "result_schema")
        {
            if (!hasOperation || value.ValueKind != JsonValueKind.String || !ToolCatalog.OperationNames.Contains(value.GetString()))
                throw new McpProtocolException("Choose an existing operation for schema help.", McpErrorCode.InvalidParams);
            string operation = value.GetString()!;
            string? selector = hasVariant ? variant.GetString() : null;
            text = topic == "result_schema" ? ReadResult(operation, selector) : ReadInput(operation, selector, includeEnvelope);
            return new() { Content = [new TextContentBlock { Text = text }] };
        }
        if (topic is "operation" or "manual")
        {
            if (!hasOperation || value.ValueKind != JsonValueKind.String || !ToolCatalog.OperationNames.Contains(value.GetString()))
                throw new McpProtocolException("Choose an existing operation for operation help.", McpErrorCode.InvalidParams);
            string operation = value.GetString()!;
            if (topic == "manual")
                return new() { Content = [new TextContentBlock { Text = Manual(operation) }] };
            string inputContract = ReadInput(operation, hasVariant ? variant.GetString() : null, includeEnvelope);
            text = hasVariant ? "" : Introduction(operation) + "\n\n";
            text += (includeEnvelope ? "Actual input contract (JSON):\n" : "Variant input contract (JSON):\n") + inputContract;
        }
        else
        {
            if (hasOperation || topic is not ("parametric" or "documentation" or "point_clouds" or "recovery"))
                throw new McpProtocolException("Choose parametric, documentation, point_clouds or recovery without an operation.", McpErrorCode.InvalidParams);
            using var stream = typeof(ServerGuidance).Assembly.GetManifestResourceStream("NanoCAD.McpServer.Guidance." + topic)
                ?? throw new InvalidOperationException("Embedded operating help is missing.");
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        return new() { Content = [new TextContentBlock { Text = text }] };
    }
    private static string Introduction(string operation)
    {
        if (operation is not ("modify_entities" or "create_entities" or "modify_structure")) return Manual(operation);
        string text = ToolUsage.Purpose(operation);
        if (operation == "modify_entities")
            text += " Legacy transforms use XY and the Z axis. Check the manual for Ellipse/clamped Spline limits. Use transform_solid for a direct 3D transform.";
        return text + $" Use topic=commands and group for a short list. Read topic=manual with operation={operation} for full operating notes.";
    }

    private static string Manual(string operation) =>
        OperationGuidance357.Read(operation) + "\n\n" + ToolCatalog.DetailedDescription(operation);

    private static JsonObject Forbidden(params string[] names) => new()
    {
        ["not"] = new JsonObject { ["anyOf"] = new JsonArray(names.Select(n => (JsonNode?)new JsonObject { ["required"] = new JsonArray(n) }).ToArray()) }
    };
    internal static string ReadSchema(string operation, string? variant) => ReadInput(operation, variant, true);

    private static string ReadResult(string operation, string? variant)
    {
        if (variant == null)
            return ToolCatalog.Tools.Single(t => t.Name == "nanocad." + operation).OutputSchema!.Value.GetRawText();
        return OutputSchemas.FocusedResult(operation, variant)?.GetRawText()
            ?? throw new McpProtocolException("Unknown result variant. Choose an analyze_geometry mode or an inspect_solid_topology query (brep.face_query, brep.edge_query, brep.bore_query, brep.bore_group_query, brep.recognition_query, model.face_query or model.edge_query). Omit variant for the complete result schema.", McpErrorCode.InvalidParams);
    }

    private static string ReadInput(string operation, string? variant, bool includeEnvelope)
    {
        // Read the full canonical input, independent of publication prose projection.
        var schema = JsonNode.Parse(ToolCatalog.InputContract(operation).GetRawText())!.AsObject();
        string? field = operation == "create_entities" ? "entities" : operation is "modify_entities" or "modify_structure" ? "operations" : null;
        if (field is null)
        {
            if (operation == "analyze_geometry" && variant is not null)
                return GeometryModeSchema.Select(schema, variant)?.ToJsonString()
                    ?? throw new McpProtocolException("Unknown analyze_geometry mode. Read its full input schema for the available modes.", McpErrorCode.InvalidParams);
            if (variant is not null && operation == "inspect_solid_topology")
                throw new McpProtocolException("For topology inputs use topic=schema with operation=inspect_solid_topology and omit variant. Set identity_space in edge_query or face_query as applicable. Use topic=result_schema for a named result variant.", McpErrorCode.InvalidParams);
            if (variant is not null) throw new McpProtocolException("This tool has no selectable schema branches.", McpErrorCode.InvalidParams);
            return schema.ToJsonString();
        }
        var properties = schema["properties"]!.AsObject();
        var branches = properties[field]!["items"]!["oneOf"]!.AsArray();
        string Key(JsonNode node) => (operation == "create_entities"
            ? node["properties"]!["kind"]?["const"] ?? node["properties"]!["type"]!["const"]
            : node["properties"]!["operation"]!["const"])!.GetValue<string>();
        if (variant is null)
        {
            var envelope = (JsonObject)properties.DeepClone();
            envelope.Remove(field);
            string[] names = branches.Select(b => Key(b!)).Distinct().ToArray();
            var index = new JsonObject
            {
                ["tool"] = "nanocad." + operation,
                ["array_field"] = field,
                ["request_fields"] = envelope,
                ["required"] = schema["required"]!.DeepClone(),
                ["groups"] = new JsonArray(CommandGroups.For(names).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
                ["variants"] = new JsonArray(names.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
                ["next"] = "Use topic=commands with group to narrow the list, topic=operation with a variant for its fields and next reads, or topic=schema with a variant for the complete input."
            };
            if (operation == "modify_entities") index["host_limits"] = ToolUsage.ModifyEntitiesHostLimits;
            return index.ToJsonString();
        }
        var selected = branches.Where(b => Key(b!) == variant).ToArray();
        if (selected.Length == 0)
        {
            var group = CommandGroups.For(variant);
            throw new McpProtocolException(group != null
                ? $"This selector belongs to a different tool. Read get_guidance(topic=commands, group={group}) for the owning tool."
                : $"Unknown variant. Read get_guidance(topic=schema, operation={operation}) for its groups and selectors.", McpErrorCode.InvalidParams);
        }
        var item = selected.Length == 1 ? selected[0]!.DeepClone()
            : new JsonObject { ["oneOf"] = new JsonArray(selected.Select(b => b!.DeepClone()).ToArray()) };
        // Shared prose belongs to the whole choice. Keep every branch-specific
        // constraint, title and distinct description on its original alternative.
        if (selected.Length > 1 && selected[0]!["description"]?.GetValue<string>() is { Length: > 0 } shared &&
            selected.All(branch => branch!["description"]?.GetValue<string>() == shared))
        {
            item["description"] = shared;
            foreach (var branch in item["oneOf"]!.AsArray()) branch!.AsObject().Remove("description");
        }
        if (!includeEnvelope)
        {
            var focused = new JsonObject
            {
                ["tool"] = "nanocad." + operation,
                ["array_field"] = field,
                ["variant"] = variant,
                ["item_schema"] = item,
                ["envelope"] = $"Read get_guidance(topic=schema, operation={operation}) for common request fields, or include_envelope=true for the complete variant input."
            };
            var reads = OperationReadHints.For(operation, variant, JsonSerializer.SerializeToElement(item));
            if (reads.Count != 0) focused["next_reads"] = reads;
            return focused.ToJsonString();
        }
        properties[field]!["items"] = item;
        return schema.ToJsonString();
    }

}
