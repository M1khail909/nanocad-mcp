using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

internal static class GeometryModeSchema
{
    // Work on a private schema. A oneOf below the mode discriminator can
    // constrain individual request fields or different valid result shapes.
    internal static JsonObject? Select(JsonObject schema, string mode)
    {
        if (schema["properties"]?["mode"] is JsonObject discriminator)
        {
            if (discriminator["const"] is JsonValue single)
                return single.GetValue<string>() == mode ? schema : null;
            if (discriminator["enum"] is not JsonArray values || !Contains(values, mode))
                return null;

            discriminator.Remove("enum");
            discriminator["const"] = mode;
            if (schema["allOf"] is JsonArray rules)
            {
                SimplifyModeConditions(rules, mode);
                if (rules.Count == 0) schema.Remove("allOf");
            }
            return schema;
        }

        if (schema["oneOf"] is not JsonArray alternatives) return null;
        var matches = alternatives.OfType<JsonObject>().Select(branch => Select(branch, mode)).OfType<JsonObject>().ToArray();
        if (matches.Length == 0) return null;
        if (matches.Length == 1 && schema.Count == 1) return matches[0];
        // A plain object union adds no validation to its sole remaining object.
        // For unions with sibling constraints, retain those constraints in place.
        if (matches.Length == 1 && matches[0]["type"]?.GetValue<string>() == "object" &&
            schema["type"]?.GetValue<string>() == "object" && schema.All(p => p.Key is "type" or "description" or "oneOf"))
            return matches[0];
        schema["oneOf"] = new JsonArray(matches.Select(branch => branch.DeepClone()).ToArray());
        return schema;
    }

    private static void SimplifyModeConditions(JsonArray rules, string mode)
    {
        for (int i = rules.Count - 1; i >= 0; i--)
        {
            // Only a condition whose entire predicate tests mode has a known
            // outcome. For example, containment still depends on workplane.
            if (rules[i] is not JsonObject rule || rule.Any(p => p.Key is not ("if" or "then" or "else")) ||
                rule["if"] is not JsonObject { Count: 1 } predicate ||
                predicate["properties"] is not JsonObject { Count: 1 } fields ||
                fields["mode"] is not JsonObject { Count: 1 } constraint) continue;
            bool matches;
            if (constraint["const"] is JsonValue single) matches = single.GetValue<string>() == mode;
            else if (constraint["enum"] is JsonArray values) matches = Contains(values, mode);
            else continue;
            if (rule[matches ? "then" : "else"] is JsonNode result) rules[i] = result.DeepClone();
            else rules.RemoveAt(i);
        }
    }

    private static bool Contains(JsonArray values, string mode) => values.Any(value => value?.GetValue<string>() == mode);
}
