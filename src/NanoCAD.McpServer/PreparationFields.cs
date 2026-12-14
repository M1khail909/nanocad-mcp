using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

// The selected write contract can have different object shapes at its root
// (document actions) or at a batch item. A constraint-only oneOf inside an
// object does not replace the properties declared by that object.
internal static class PreparationFields
{
    internal static IEnumerable<(JsonElement Shape, string? Alternative)> Forms(JsonElement schema)
    {
        if (schema.TryGetProperty("properties", out _) || !schema.TryGetProperty("oneOf", out var choices))
        {
            yield return (schema, null);
            yield break;
        }
        int index = 0;
        foreach (var choice in choices.EnumerateArray())
            yield return (choice, (index++).ToString(CultureInfo.InvariantCulture));
    }

    internal static bool Declares(JsonElement schema, string path)
    {
        if (schema.ValueKind != JsonValueKind.Object) return false;
        int split = path.IndexOf('/');
        string head = split < 0 ? path : path[..split];
        if (schema.TryGetProperty("properties", out var properties))
            return properties.TryGetProperty(head, out var field) && (split < 0 || Declares(field, path[(split + 1)..]));
        if (schema.TryGetProperty("items", out var items) && int.TryParse(head, out _))
            return split < 0 || Declares(items, path[(split + 1)..]);
        // Only expose bindings valid across all unselected shapes.
        return schema.TryGetProperty("oneOf", out var options) && options.GetArrayLength() != 0 &&
            options.EnumerateArray().All(option => Declares(option, path));
    }

    internal static JsonArray Describe(ReadPreparationSelection433 selection, string? array)
    {
        var fields = new JsonArray();
        Add(fields, selection.Schema, "", "schema:");
        if (array != null)
            Add(fields, selection.Branch, "/" + array + "/0", "schema:/properties/" + array + "/items");
        return fields;
    }

    // In a constraint-only oneOf the parent still declares the input fields.
    // Keep the extra requirements separate from unconditional missing values.
    internal static JsonArray Choices(JsonElement branch, string array)
    {
        var result = new JsonArray();
        if (!branch.TryGetProperty("properties", out _) || !branch.TryGetProperty("oneOf", out var choices)) return result;
        string prefix = "/" + array + "/0/";
        foreach (var choice in choices.EnumerateArray())
        {
            string index = result.Count.ToString(CultureInfo.InvariantCulture);
            var entry = new JsonObject
            {
                ["alternative"] = index,
                ["schema_pointer"] = "schema:/properties/" + array + "/items/oneOf/" + index
            };
            if (choice.TryGetProperty("required", out var names))
                entry["required"] = new JsonArray(names.EnumerateArray().Select(name => (JsonNode?)JsonValue.Create(prefix + name.GetString())).ToArray());
            if (choice.TryGetProperty("properties", out var properties))
            {
                var constants = new JsonObject();
                foreach (var field in properties.EnumerateObject())
                    if (field.Value.TryGetProperty("const", out var value)) constants[prefix + field.Name] = JsonNode.Parse(value.GetRawText());
                if (constants.Count > 0) entry["constants"] = constants;
            }
            result.Add(entry);
        }
        return result;
    }

    private static void Add(JsonArray output, JsonElement schema, string prefix, string schemaPointer)
    {
        foreach (var (shape, alternative) in Forms(schema))
        {
            if (!shape.TryGetProperty("properties", out var properties)) continue;
            string root = schemaPointer + (alternative == null ? "" : "/oneOf/" + alternative);
            var required = shape.TryGetProperty("required", out var list)
                ? list.EnumerateArray().Select(v => v.GetString()).ToHashSet(StringComparer.Ordinal) : [];
            foreach (var property in properties.EnumerateObject())
            {
                if (property.Name is "entities" or "operations") continue;
                string argument = prefix + "/" + property.Name;
                string pointer = root + "/properties/" + property.Name;
                var field = new JsonObject
                {
                    ["argument"] = argument,
                    ["required"] = required.Contains(property.Name),
                    ["alternative"] = alternative,
                    ["schema_pointer"] = pointer
                };
                foreach (string key in new[] { "type", "description", "const", "enum", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum", "minItems", "maxItems" })
                    if (property.Value.TryGetProperty(key, out var value)) field[key] = JsonNode.Parse(value.GetRawText());
                if (property.Name == "operation_id") field["role"] = "new_write_identity; never preallocated by a read";
                // Keep conditional fields under their parent. An example item
                // index never establishes the order or completeness of a list.
                if (property.Name == "definition")
                {
                    var members = new JsonArray();
                    Add(members, property.Value, argument, pointer);
                    if (members.Count != 0) field["members"] = members;
                }
                if (property.Name == "profiles" && property.Value.TryGetProperty("items", out var item))
                {
                    var members = new JsonArray();
                    Add(members, item, argument + "/0", pointer + "/items");
                    if (members.Count != 0) field["item_fields"] = members;
                }
                output.Add(field);
            }
        }
    }
}
