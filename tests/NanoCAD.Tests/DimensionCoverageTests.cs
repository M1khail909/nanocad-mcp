using System.Text.Json.Nodes;
using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class DimensionCoverageTests
{
    private const string Bridge = "11111111-1111-4111-8111-111111111111";
    private const string Doc = "22222222-2222-4222-8222-222222222222";

    private static void Check(bool value, string reason)
    {
        if (!value) throw new Exception(reason);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (DomainException) { return; }
        throw new Exception("Accepted an ambiguous dimension selection.");
    }

    private static CreateArguments Create(JsonObject dimension, string target = "paper") => CreateValidation.Parse(Wire.Element(new
    {
        bridge_instance_id = Bridge,
        document_id = Doc,
        expected_revision = "4",
        operation_id = "33333333-3333-4333-8333-333333333333",
        units = "Millimeters",
        target_space = target,
        entities = new[] { dimension }
    }));

    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("dimension coverage coordinate selectors and replay retain both real anchors and axes", () =>
        {
            var dim = new JsonObject
            {
                ["type"] = "Dimension",
                ["kind"] = "projected_aligned",
                ["view_handle"] = "000a",
                ["dimline_point"] = new JsonArray(45, 65),
                ["direction"] = "horizontal",
                ["axes"] = "view",
                ["line_index"] = 0,
                ["endpoint"] = "start",
                ["circle_center_marker"] = 19
            };
            var start = Create(dim);
            WriteSpace.Check(start);
            Check(start.Entities.Single() is ProjectedCoordinateDimensionSpec
            {
                ViewHandle: "A", LineIndex: 0,
                Endpoint: "start", SecondCenterMarker: 19, Direction: "horizontal", Axes: "view"
            }, "Lost datum association.");
            Reject(() => WriteSpace.Check(Create(dim, "model")));
            var intents = new HashSet<string> { start.Fingerprint() };
            foreach (var (key, value) in new[] { ("endpoint", "end"), ("axes", "sheet"), ("direction", "vertical") })
            {
                var copy = dim.DeepClone().AsObject();
                copy[key] = value;
                Check(intents.Add(Create(copy).Fingerprint()), "Distinct measurement intent collapsed.");
            }
            foreach (var key in new[] { "line_index", "circle_center_marker", "endpoint", "axes", "direction" })
            {
                var copy = dim.DeepClone().AsObject();
                copy.Remove(key);
                Reject(() => Create(copy));
            }
            dim["circle_center_markers"] = new JsonArray(11, 19);
            Reject(() => Create(dim));
            dim.Remove("endpoint"); dim.Remove("line_index"); dim.Remove("circle_center_marker");
            var pair = Create(dim);
            Check(pair.Entities.Single() is ProjectedCoordinateDimensionSpec { FirstCenterMarker: 11, SecondCenterMarker: 19 },
                "Center pair was treated as an aligned distance.");
            dim.Remove("direction"); dim.Remove("axes");
            Check(intents.Add(pair.Fingerprint()) && intents.Add(Create(dim).Fingerprint()), "Aligned and coordinate intents collapsed.");
            return Task.CompletedTask;
        });
        await test("dimension coverage uses physical axis components, rotated views and perpendicular datums", () =>
        {
            var a = new Point2(5, 5); var b = new Point2(20, 25);
            Check(DimensionAxes.Distance(a, b, DimensionAxes.Sheet.X) * 2 == 30 &&
                  DimensionAxes.Distance(a, b, DimensionAxes.Sheet.Y) * 2 == 40 &&
                  AngularDimensionGeometry.Length(a, b) * 2 == 50, "A 1:2 oblique pair needs distinct X, Y and aligned values.");
            var basis = DimensionAxes.FromRotation(new(15, 20), new(-20, 15), 1);
            Check(basis.X == new Point2(0, 1) && basis.Y == new Point2(-1, 0) &&
                  DimensionAxes.Perpendicular(new(2, 9), new(12, 9), basis.X) &&
                  !DimensionAxes.Perpendicular(new(2, 9), new(12, 9.1), basis.X), "Rotated datum mismatch.");
            var reflected = DimensionAxes.FromRotation(new(1, 0), new(0, 1), -1);
            Check(reflected.Y == new Point2(1, 0), "Reflected view axes changed handedness.");
            Reject(() => DimensionAxes.FromRotation(new(1, 0), new(0, 2), 1));
            Reject(() => DimensionAxes.FromRotation(new(0, 0), new(0, 0), 1));
            Reject(() => DimensionAxes.CheckPlacement(a, b, basis.X, new(20, 47)));
            Reject(() => DimensionAxes.CheckPlacement(a, new(5, 8), DimensionAxes.Sheet.X, new(12, 16)));
            DimensionAxes.CheckPlacement(a, b, basis.X, new(40, 47));
            return Task.CompletedTask;
        });
        await test("dimension coverage proves reachable center chains without relying on a redundant edge", () =>
        {
            var network = new DimensionNetwork();
            network.Connect("A", "B", "AB");
            network.Connect("B", "C", "BC");
            network.Connect("C", "A", "CA");
            network.Connect("D", "E", "DE");
            network.Connect("A", "datum", "XA");
            var before = network.Paths("datum", () => { });
            Check(before["B"] == new DimensionPath("chain", "A", "AB", 2) &&
                before["C"].steps == 2 && !before.ContainsKey("D"), "A disconnected chain implied a datum.");
            network.Connect("datum", "B", "XB");
            var after = network.Paths("datum", () => { });
            Check(after["B"].status == "direct" && after.Count == before.Count, "Removing one redundant dimension must preserve reachability.");
            Check(network.Paths("other", () => { }).Count == 1, "A second axis inherited the first axis path.");
            return Task.CompletedTask;
        });
        await test("dimension coverage distinguishes a materialized projected nominal from unrelated literal text", () =>
        {
            string Read(string text, string? native, double? value) =>
                DimensionCoverageDisplay.Check(DimensionTextContent.DisplayMode(text, false), text, native, value);
            Check(Read("60.0000", "60.0000", 60) == "current_literal_matches_native_value" &&
                Read("60,0", "60,0", 60) == "current_literal_matches_native_value" &&
                Read("60.0000", "60.0000", 50) == "requires_review" && Read("60", null, 60) == "requires_review" &&
                Read("60", "60", null) == "requires_review" && Read("M6", "M6", 6) == "requires_review" &&
                Read("R<>", null, 10) == "measurement_template", "Text alone cannot establish a measured coordinate.");
            return Task.CompletedTask;
        });
        await test("dimension coverage enforces independent view and ordinary selections with explicit depths", () =>
        {
            var projection = new JsonObject
            {
                ["bridge_instance_id"] = Bridge,
                ["document_id"] = Doc,
                ["expected_revision"] = "2",
                ["layout_handle"] = "001f",
                ["geometry_view_handle"] = "002b",
                ["dimension_coverage"] = new JsonObject
                {
                    ["axes"] = "sheet",
                    ["x_datum_line_index"] = 5,
                    ["y_datum_line_index"] = 6,
                    ["circle_markers"] = new JsonArray(0, 10),
                    ["require_depth"] = true,
                    ["depths"] = new JsonArray(new JsonObject { ["circle_marker"] = 0, ["view_handle"] = "0c1", ["line_index"] = 3 })
                }
            };
            Arguments Parse() => Validation.Parse("get_drawing_views", Wire.Element(projection));
            var read = Parse();
            Check(read.GeometryViewHandle == "2B" && read.DimensionCoverage is { Axes: "sheet", RequireDepth: true } coverage &&
                coverage.Depths.Single() == new CoverageDepth("0", "C1", "3"), "Lost current marker or depth line.");
            projection["geometry_page_size"] = 1; Reject(() => Parse()); projection.Remove("geometry_page_size");
            var options = projection["dimension_coverage"]!;
            options["depths"]![0]!["circle_marker"] = 9; Reject(() => Parse());
            options["depths"]![0]!["circle_marker"] = 0;
            options["circle_markers"] = new JsonArray(10, 10); Reject(() => Parse());
            options["circle_markers"] = new JsonArray(0, 10); options["axes"] = "wcs"; Reject(() => Parse());
            var ordinary = new JsonObject
            {
                ["document_id"] = Doc,
                ["handles"] = new JsonArray("a", "b", "c", "d"),
                ["sections"] = new JsonArray(),
                ["dimension_coverage"] = new JsonObject
                {
                    ["x_datum_handle"] = "00a",
                    ["y_datum_handle"] = "B",
                    ["circle_handles"] = new JsonArray("0c"),
                    ["dimension_handles"] = new JsonArray("00e", "f"),
                    ["page_size"] = 1,
                    ["depths"] = new JsonArray(new JsonObject { ["circle_handle"] = "C", ["line_handle"] = "d" })
                }
            };
            DimensionCoverageRequest Inspect() => Validation.Parse("inspect_objects", Wire.Element(ordinary)).DimensionCoverage!;
            var plan = Inspect();
            Check(plan.XDatum == "A" && plan.Circles.Single() == "C" && plan.Depths.Single().Line == "D" &&
                plan.Axes == "wcs" && plan.DimensionHandles!.SequenceEqual(["E", "F"]), "Ordinary selections were not normalized.");
            ordinary["erase_assessment"] = true; Reject(() => Inspect()); ordinary.Remove("erase_assessment");
            ordinary["dimension_coverage"]!["circle_handles"] = new JsonArray("0C", "c"); Reject(() => Inspect());
            ordinary["dimension_coverage"]!["circle_handles"] = new JsonArray("C");
            ordinary["handles"] = new JsonArray("A", "C", "D"); Reject(() => Inspect());
            return Task.CompletedTask;
        });
        await test("dimension coverage is present in both read schemas and projected creation guidance", () =>
        {
            foreach (var name in new[] { "nanocad.get_drawing_views", "nanocad.inspect_objects" })
            {
                var tool = ToolCatalog.Tools.Single(t => t.Name == name);
                Check(tool.InputSchema.GetRawText().Contains("\"dimension_coverage\"") &&
                    tool.OutputSchema!.Value.GetRawText().Contains("\"dimension_coverage\""), "Missing coverage schema " + name);
            }
            var fields = AuditServerContractSupport.Branch("create_entities", "projected_aligned").GetProperty("properties");
            foreach (var key in new[] { "direction", "axes", "circle_center_marker", "endpoint" })
                Check(fields.TryGetProperty(key, out _), "Missing coordinate selector " + key);
            return Task.CompletedTask;
        });
    }
}
