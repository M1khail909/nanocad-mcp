using System.Text.Json.Nodes;
using NanoCAD.Contracts;
using static NanoCAD.McpServer.BasicModelingSchema;

namespace NanoCAD.McpServer;

internal static partial class InspectionSchema
{
    internal static JsonObject Window()
    {
        var xy = Rows(Num(), 2);
        xy["maxItems"] = 2;
        var bounds = Rows(xy, 2);
        bounds["maxItems"] = 2;
        bounds["description"] = "Local [[minX,minY],[maxX,maxY]] with strictly increasing corners.";
        return bounds;
    }

    internal static JsonObject Scan()
    {
        var fields = Envelope(SectionScan.Mode);
        fields["handles"]!["maxItems"] = 2;
        fields["handles"]!["uniqueItems"] = true;
        fields["workplane"] = WorkplaneSchema.Input();
        fields["window"] = Window();
        fields["scan_step"] = Positive();
        var input = Obj(fields);
        fields["required_minimum"] = Positive();
        fields["start_index"] = Index();
        fields["page_size"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["default"] = 64 };
        input["description"] = "Scan a native section of one Solid3d for local wall thickness or two for directional gaps and overlaps. Give a local XY window and maximum pitch scan_step in drawing units. Each axis is evenly partitioned. Vertical centerlines precede horizontal ones. Extend the window into void on both sides of the wall. Follow next_index without changing inputs or revision. Inspect the WCS points at page minima, refine the grid and check other directions. These samples cannot certify a global minimum.";
        return input;
    }

    private static JsonObject ScanResult()
    {
        JsonObject Sample() => Obj(new JsonObject
        {
            ["index"] = Index(),
            ["direction"] = Choice("x", "y"),
            ["coordinate"] = Num(),
            ["status"] = Choice("measured", "no_material", "partial", "unavailable", "no_pair", "overlap"),
            ["distance"] = Maybe(Num()),
            ["start_wcs"] = Maybe(Point()),
            ["end_wcs"] = Maybe(Point()),
            ["reason"] = Maybe(Text())
        });
        var fields = Result(SectionScan.Mode, "native_orthogonal_section_scan");
        fields["sources"] = Rows(Ref(), 1);
        fields["measurement"] = Choice("wall_chord", "directional_clearance");
        fields["point_tolerance"] = Num();
        foreach (string name in new[] { "columns", "rows", "start_index" }) fields[name] = Index();
        fields["next_index"] = Maybe(Index());
        fields["complete"] = Flag();
        fields["samples"] = Rows(Sample(), 1);
        fields["page_minimum"] = Maybe(Sample());
        fields["required_minimum"] = Maybe(Num());
        fields["threshold_status"] = Threshold();
        return Obj(fields);
    }
}
