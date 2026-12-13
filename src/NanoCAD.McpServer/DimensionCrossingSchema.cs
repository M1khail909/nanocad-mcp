using System.Text.Json.Nodes;
using static NanoCAD.McpServer.BasicModelingSchema;

namespace NanoCAD.McpServer;

internal static class DimensionCrossingSchema
{
    internal static JsonObject Input(JsonNode handle)
    {
        var input = Obj(new JsonObject
        {
            ["dimension_handles"] = new JsonObject { ["type"] = "array", ["items"] = handle, ["uniqueItems"] = true, ["minItems"] = 1 }
        });
        input["description"] = "Select explicit paper dimensions on this layout. Compare their stored text rectangles against other labels and stored dimension lines and arcs, including each label's own graphics. Inspect candidates and unavailable members on the sheet image. Use separately from all other view selections.";
        return input;
    }

    internal static JsonObject Output()
    {
        JsonObject Text() => new() { ["type"] = "string" };
        JsonObject Count() => new() { ["type"] = "integer", ["minimum"] = 0 };
        JsonObject Rows(JsonObject items) => new() { ["type"] = "array", ["items"] = items };
        JsonObject MaybeHandle() => new() { ["anyOf"] = new JsonArray(Handle(), new JsonObject { ["type"] = "null" }) };
        JsonObject PointXY() => new() { ["type"] = "array", ["minItems"] = 2, ["maxItems"] = 2, ["items"] = Num() };
        var box = Obj(new JsonObject
        {
            ["text_handle"] = Handle(),
            ["source"] = Text(),
            ["corners_xy"] = new JsonObject { ["type"] = "array", ["minItems"] = 4, ["maxItems"] = 4, ["items"] = PointXY() }
        });
        var dimension = Obj(new JsonObject
        {
            ["dimension_handle"] = Handle(),
            ["block_handle"] = MaybeHandle(),
            ["text_rectangles"] = Rows(box),
            ["line_count"] = Count(),
            ["arc_count"] = Count(),
            ["excluded_members"] = Count()
        });
        var candidate = Obj(new JsonObject
        {
            ["kind"] = new JsonObject { ["enum"] = new JsonArray("text_text", "text_line", "text_arc") },
            ["text_dimension"] = Handle(),
            ["text_handle"] = Handle(),
            ["other_dimension"] = Handle(),
            ["other_handle"] = Handle(),
            ["same_dimension"] = Flag(),
            ["point_xy"] = PointXY()
        });
        var unavailable = Obj(new JsonObject { ["dimension_handle"] = Handle(), ["member_handle"] = MaybeHandle(), ["reason"] = Text() });
        return Obj(new JsonObject
        {
            ["coordinate_system"] = new JsonObject { ["const"] = "paper_xy" },
            ["point_tolerance"] = Num(),
            ["dimensions"] = Rows(dimension),
            ["candidates"] = Rows(candidate),
            ["unavailable"] = Rows(unavailable),
            ["complete"] = Flag(),
            ["result_scope"] = Text()
        });
    }
}
