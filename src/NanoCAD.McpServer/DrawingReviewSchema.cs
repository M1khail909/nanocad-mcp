using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

internal static class DrawingReviewSchema
{
    static JsonObject Full(JsonObject properties) => new()
    {
        ["type"] = "object",
        ["additionalProperties"] = false,
        ["properties"] = properties,
        ["required"] = new JsonArray(properties.Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray())
    };

    static JsonObject Number(int minimum = 0) => new() { ["type"] = "integer", ["minimum"] = minimum, ["maximum"] = int.MaxValue };
    static JsonObject Nullable(string type) => new() { ["type"] = new JsonArray(type, "null") };
    static JsonObject Text() => new() { ["type"] = "string" };

    internal static JsonObject Input() => new()
    {
        ["type"] = "object",
        ["additionalProperties"] = false,
        ["properties"] = new JsonObject { ["start_index"] = Number(), ["page_size"] = Number(1) },
        ["description"] = "Request {} separately on a paper layout for view visibility, cuts, unverified projection links, repeated anchors and value conflicts. Follow next_index at the same revision. Use dimension_coverage with include_review for a selected datum scheme."
    };

    internal static JsonObject Output()
    {
        var finding = Full(new JsonObject
        {
            ["code"] = Text(),
            ["view_handle"] = Nullable("string"),
            ["dimension_handle"] = Nullable("string"),
            ["related_dimension_handle"] = Nullable("string"),
            ["evidence"] = Nullable("string"),
            ["nominal_length"] = Nullable("number"),
            ["projected_length"] = Nullable("number"),
            ["action"] = Text()
        });
        return Full(new JsonObject
        {
            ["scope"] = Text(),
            ["view_count"] = Number(),
            ["dimension_count"] = Number(),
            ["verified_link_count"] = Number(),
            ["finding_count"] = Number(),
            ["start_index"] = Number(),
            ["next_index"] = Nullable("integer"),
            ["page_complete"] = new JsonObject { ["type"] = "boolean" },
            ["findings"] = new JsonObject { ["type"] = "array", ["items"] = finding }
        });
    }
}
