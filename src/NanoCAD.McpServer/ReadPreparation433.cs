using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using NanoCAD.Contracts;

namespace NanoCAD.McpServer;

public sealed record ReadPreparationSelection433(string Operation, string? Variant, JsonElement Schema, JsonElement Branch);

// Stateless projection of an explicitly requested read. Never submits a write,
// performs extra reads, creates identifiers or changes the original Result.
public static class ReadPreparation433
{
    public static readonly string[] Readers = ["get_document", "inspect_objects", "inspect_model_history", "get_model_variables", "inspect_solid_topology", "inspect_sketch_constraints", "inspect_constraints", "get_drawing_views"];
    public static (JsonElement Arguments, ReadPreparationSelection433? Selection) Extract(string reader, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object || !arguments.TryGetProperty("prepare_for", out var option)) return (arguments, null);
        if (!Readers.Contains(reader, StringComparer.Ordinal)) throw Invalid("prepare_for is available only on the published preparation-enabled read tools.");
        if (option.ValueKind != JsonValueKind.Object) throw Invalid("prepare_for must be an object.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in option.EnumerateObject())
            if (field.Name is not ("operation" or "variant") || !names.Add(field.Name)) throw Invalid("Unknown or duplicate prepare_for field: " + field.Name);
        string? Text(string name, bool required)
        {
            if (!option.TryGetProperty(name, out var value)) return required ? throw Invalid("prepare_for." + name + " is required.") : null;
            if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text || text.Length > 128 || text.Any(char.IsControl))
                throw Invalid("prepare_for." + name + " must be a nonempty operation/variant name.");
            return text;
        }
        string operation = Text("operation", true)!; string? variant = Text("variant", false);
        if (!Wire.WriteOperations.Contains(operation, StringComparer.Ordinal)) throw Invalid("prepare_for.operation must name an existing write tool without its nanocad. prefix.");
        bool batched = operation is "create_entities" or "modify_entities" or "modify_structure";
        if (batched && variant == null) throw Invalid("Select the exact prepare_for.variant from the existing operation schema.");
        JsonElement schema;
        try { using var parsed = JsonDocument.Parse(GuidanceCatalog.ReadSchema(operation, variant)); schema = parsed.RootElement.Clone(); }
        catch (McpProtocolException exception) { throw Invalid(exception.Message); }
        string? array = ArrayField(operation);
        var branch = array == null ? schema : schema.GetProperty("properties").GetProperty(array).GetProperty("items");
        var stripped = new JsonObject(); var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
        {
            if (!seen.Add(property.Name)) throw Invalid("Duplicate argument: " + property.Name);
            if (property.Name != "prepare_for") stripped.Add(property.Name, JsonNode.Parse(property.Value.GetRawText()));
        }
        return (JsonSerializer.SerializeToElement(stripped), new(operation, variant, schema, branch.Clone()));
    }

    public static JsonObject Build(string reader, ReadPreparationSelection433 selection, Result result)
    {
        var output = new JsonObject
        {
            ["operation"] = selection.Operation,
            ["variant"] = selection.Variant,
            ["status"] = "source_unavailable",
            ["detail"] = "No current context-bound observations were bound. Preparation never changes whether an existing operation is supported.",
            ["source"] = new JsonObject
            {
                ["reader"] = reader,
                ["context"] = result.context == null ? null : JsonSerializer.SerializeToNode(result.context),
                ["scope"] = "this_returned_read_only; no_additional_reads_or_solver_assessment"
            }
        };
        if (selection.Operation == "modify_entities" && selection.Variant is { } variant && NativeOperationLimits.Warning(variant) is { } warning)
            output["host_limit"] = warning;
        if (!result.success || result.context == null || result.data == null) return output;
        var data = Wire.Element(result.data);
        var bindings = new JsonArray();
        void Binding(string argument, JsonNode? value, string pointer, string origin) => bindings.Add(new JsonObject
        { ["argument"] = argument, ["value"] = value, ["source_pointer"] = pointer, ["origin"] = origin });
        selection.Schema.TryGetProperty("properties", out var properties);
        if (PreparationFields.Declares(selection.Schema, "bridge_instance_id")) Binding("/bridge_instance_id", JsonValue.Create(result.context.bridge_instance_id), "/context/bridge_instance_id", "read_context");
        if (PreparationFields.Declares(selection.Schema, "document_id")) Binding("/document_id", JsonValue.Create(result.context.document_id), "/context/document_id", "read_context");
        if (PreparationFields.Declares(selection.Schema, "expected_revision")) Binding("/expected_revision", JsonValue.Create(result.context.revision), "/context/revision", "read_context");
        JsonElement units = default;
        if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty("units", out units) && units.TryGetProperty("const", out var constant))
            Binding("/units", JsonNode.Parse(constant.GetRawText()), "schema:/properties/units/const", "schema_constant");
        if (reader == "get_drawing_views")
        {
            if (PreparationFields.Declares(selection.Schema, "target_space") && data.TryGetProperty("space", out var space) &&
                space.ValueKind == JsonValueKind.String && space.GetString() is "paper" or "model")
                Binding("/target_space", JsonNode.Parse(space.GetRawText()), "/data/space", "read_observation");
        }
        if (ArrayField(selection.Operation) is { } arrayField)
        {
            var choices = PreparationFields.Choices(selection.Branch, arrayField);
            if (choices.Count != 0) output["input_choices"] = choices;
            // Bind only discriminators fixed to the same value in every form.
            var forms = PreparationFields.Forms(selection.Branch).ToArray();
            foreach (string field in new[] { "type", "kind", "operation" })
            {
                if (forms.Length == 0) continue;
                string? constantValue = null;
                foreach (var (shape, _) in forms)
                {
                    if (!shape.TryGetProperty("properties", out var propertiesOfItem) ||
                        !propertiesOfItem.TryGetProperty(field, out var fieldSchema) ||
                        !fieldSchema.TryGetProperty("const", out var value) || value.ValueKind != JsonValueKind.String ||
                        constantValue != null && !value.ValueEquals(constantValue))
                    {
                        constantValue = null;
                        break;
                    }
                    constantValue = value.GetString();
                }
                if (constantValue == null) continue;
                var suffix = forms[0].Alternative == null ? "" : "/oneOf/" + forms[0].Alternative;
                Binding("/" + arrayField + "/0/" + field, JsonValue.Create(constantValue),
                    "schema:/properties/" + arrayField + "/items" + suffix + "/properties/" + field + "/const", "schema_constant");
            }
        }
        output["status"] = "observed";
        output["detail"] = "Observed bindings and current values only, not an executable command or an eligibility/solver guarantee. Choose intended changes, supply remaining required inputs and a fresh operation_id. Do not copy current values as the desired edit. References expire with context; use focused operation help for the complete contract.";
        output["request_bindings"] = bindings;
        var candidates = ReadPreparationBindings433.Candidates(reader, selection.Operation, selection.Variant, data, result.context, selection.Branch);
        var fields = PreparationFields.Describe(selection, ArrayField(selection.Operation));
        var common = bindings.Select(node => node!["argument"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        // A bound first scalar item supplies an array that permits a single item.
        // A partial object or one item of a required pair still needs more input.
        var singleItemArrays = new HashSet<(string Argument, string? Alternative)>();
        if (ArrayField(selection.Operation) is { } listName)
        {
            foreach (var (shape, alternative) in PreparationFields.Forms(selection.Branch))
            {
                if (!shape.TryGetProperty("properties", out var branchFields)) continue;
                foreach (var field in branchFields.EnumerateObject())
                    if (field.Value.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "array" &&
                        (!field.Value.TryGetProperty("minItems", out var min) || min.GetInt32() <= 1) &&
                        field.Value.TryGetProperty("items", out var items) && items.TryGetProperty("type", out var itemType) &&
                        itemType.ValueKind == JsonValueKind.String && itemType.GetString() is "string" or "number" or "integer" or "boolean")
                        singleItemArrays.Add(("/" + listName + "/0/" + field.Name, alternative));
            }
        }
        foreach (var candidate in candidates.OfType<JsonObject>())
        {
            var bound = new HashSet<string>(common, StringComparer.Ordinal);
            if (candidate["bindings"] is JsonArray observed)
                foreach (var binding in observed.OfType<JsonObject>()) if (binding["argument"] is JsonValue argument) bound.Add(argument.GetValue<string>());
            bool Missing(JsonObject field)
            {
                string? alternative = field["alternative"]?.GetValue<string>();
                if (alternative != null && candidate["alternative"] is JsonValue selected && selected.GetValue<string>() != alternative) return false;
                string argument = field["argument"]!.GetValue<string>();
                return field["required"]!.GetValue<bool>() && !bound.Contains(argument) &&
                    !(singleItemArrays.Contains((argument, alternative)) && bound.Contains(argument + "/0"));
            }
            candidate["unbound_required"] = new JsonArray(fields.OfType<JsonObject>().Where(Missing)
                .Select(field => (JsonNode?)new JsonObject { ["argument"] = field["argument"]!.DeepClone(), ["alternative"] = field["alternative"]?.DeepClone() }).ToArray());
        }
        output["candidates"] = candidates;
        output["candidate_count"] = candidates.Count;
        if (candidates.Count == 0)
            output["detail"] = "Request context is available. This read supplied no target candidates for the selected operation. Use the focused schema and the relevant object or driver observation.";
        output["input_fields"] = fields;
        var next = OperationReadHints.For(selection.Operation, selection.Variant, selection.Branch);
        if (next.Count != 0) output["next_reads"] = next;
        if (selection.Operation == "manage_document")
            output["detail"] = "Choose one action. Match fields by alternative and action const. Use the intended document's current identity and revision only when that action requires them. Open and new have no document target.";
        var facts = new JsonObject
        {
            ["request_distance_unit"] = units.ValueKind == JsonValueKind.Object && units.TryGetProperty("const", out var distance) ? JsonNode.Parse(distance.GetRawText()) : null,
            ["request_distance_unit_source"] = "selected input schema units const; does not classify angular/dimensionless controls",
            ["angular_units"] = "field_specific; only explicit field or observation units apply",
            ["observation_units"] = "not inferred from the write tool units; see returned explicit unit/frame facts"
        };
        foreach (string name in new[] { "units", "coordinate_system", "workplane", "parameter_space", "unit_policy", "value_scope", "value_unit", "linear_units", "angular_units" })
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value))
                facts["observed_" + name] = new JsonObject { ["value"] = JsonNode.Parse(value.GetRawText()), ["source_pointer"] = "/data/" + name };
        output["unit_facts"] = facts;
        return output;
    }

    public static JsonElement Attach(JsonElement envelope, JsonObject preparation)
    {
        var copy = JsonNode.Parse(envelope.GetRawText())!.AsObject();
        copy.Add("preparation", preparation.DeepClone());
        return JsonSerializer.SerializeToElement(copy);
    }
    public static JsonObject? Fit(JsonObject preparation, Func<JsonObject?, int> measure, int budget)
    {
        bool Fits(JsonObject candidate)
        {
            try { return measure(candidate) <= budget; }
            catch (Exception error) when (error is JsonException or InvalidOperationException) { return false; }
        }
        if (Fits(preparation)) return preparation;
        var marker = new JsonObject
        {
            ["operation"] = preparation["operation"]!.DeepClone(),
            ["variant"] = preparation["variant"]?.DeepClone(),
            ["status"] = "details_omitted",
            ["details_omitted"] = true,
            ["detail"] = "Optional preparation exceeded remaining response bytes. Original read is unchanged. Use a narrower read and focused operation/schema help; no operation is disabled."
        };
        return Fits(marker) ? marker : null;
    }
    private static string? ArrayField(string operation) => operation == "create_entities" ? "entities" : operation is "modify_entities" or "modify_structure" ? "operations" : null;
    private static DomainException Invalid(string message) => new("INVALID_ARGUMENT", message);
}
