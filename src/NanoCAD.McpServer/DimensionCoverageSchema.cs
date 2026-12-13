using System.Text.Json.Nodes;

namespace NanoCAD.McpServer;

internal static class DimensionCoverageSchema
{
    internal static JsonObject Input(bool projected)
    {
        static JsonObject Index(int min = 0) => new() { ["type"] = "integer", ["minimum"] = min, ["maximum"] = int.MaxValue };
        static JsonObject Handle() => new() { ["type"] = "string", ["maxLength"] = 16, ["pattern"] = "^[0-9A-Fa-f]*[1-9A-Fa-f][0-9A-Fa-f]*$" };
        static JsonObject List(JsonObject item) => new() { ["type"] = "array", ["minItems"] = 1, ["uniqueItems"] = true, ["items"] = item };
        JsonObject Key() => projected ? Index() : Handle();
        string x = projected ? "x_datum_line_index" : "x_datum_handle";
        string y = projected ? "y_datum_line_index" : "y_datum_handle";
        string circles = projected ? "circle_markers" : "circle_handles";
        string circle = projected ? "circle_marker" : "circle_handle";
        string line = projected ? "line_index" : "line_handle";
        var depth = new JsonObject { [circle] = Key(), [line] = Key() };
        var required = new JsonArray(x, y, circles);
        var depthFields = new JsonArray(circle, line);
        if (projected) { depth["view_handle"] = Handle(); required.Add("axes"); depthFields.Add("view_handle"); }
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = required,
            ["description"] = (projected ?
                "Select an ordinary view by geometry_view_handle, the current line indices of its X and Y datums, and full-circle GS markers. " :
                "Include the selected 2D Line and Circle handles in handles. Use sections:[] for compact identity reads. ") +
                "Check X from a vertical edge, Y from a horizontal edge, diameter and optional depth. Verified center chains count. Depths map holes to explicit lines. Restrict candidates with dimension_handles to check specific or detached dimensions. Page positions then dimension evidence at the same revision.",
            ["properties"] = new JsonObject
            {
                ["axes"] = projected ? new JsonObject { ["enum"] = new JsonArray("view", "sheet") } : new JsonObject { ["const"] = "wcs" },
                [x] = Key(),
                [y] = Key(),
                [circles] = List(Key()),
                ["require_depth"] = new JsonObject { ["type"] = "boolean" },
                ["include_review"] = new JsonObject
                {
                    ["type"] = "boolean",
                    ["default"] = false,
                    ["description"] = "Add missing roles, disconnected chains, duplicate links, closed dimension loops and review steps to the selected rows."
                },
                ["depths"] = List(new JsonObject { ["type"] = "object", ["required"] = depthFields, ["additionalProperties"] = false, ["properties"] = depth }),
                ["dimension_handles"] = List(Handle()),
                ["start_index"] = Index(),
                ["page_size"] = Index(1)
            }
        };
    }
}
