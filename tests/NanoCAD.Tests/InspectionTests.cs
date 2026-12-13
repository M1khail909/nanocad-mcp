using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class InspectionTests
{
    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        static void Need(bool ok, string detail) { if (!ok) throw new Exception(detail); }
        static void Near(double a, double b, double epsilon = 1e-9) => Need(Math.Abs(a - b) < epsilon, $"Expected {b:R}, measured {a:R}.");
        static double[] Point(double t) => [7, t + 4, 2];
        static void Reject(Action action)
        {
            try { action(); }
            catch (DomainException) { return; }
            throw new Exception("Expected a refused observation.");
        }
        static GeometryAnalysisArguments Parse(string mode, object options)
        {
            var row = new Dictionary<string, object>
            {
                ["bridge_instance_id"] = Guid.NewGuid(),
                ["document_id"] = Guid.NewGuid(),
                ["expected_revision"] = "2",
                ["handles"] = new[] { "A" },
                ["mode"] = mode
            };
            foreach (var p in Wire.Element(options).EnumerateObject()) row.Add(p.Name, p.Value);
            return GeometryAnalysisValidation.Parse(Wire.Element(row));
        }

        await test("Inspection plans keep analysis inputs distinct and publish focused measurements", () =>
        {
            var frame = new { origin = new[] { 1, 2, 3 }, x_axis = new[] { 0, 1, 0 }, y_axis = new[] { 0, 0, 1 } };
            var section = new { workplane = frame, segments = new[] { new[] { new[] { -4, 0 }, new[] { 8, 0 } } } };
            Need(Parse(InspectionPlan.Wall, new { sections = new[] { section }, minimum_material = 3 }).Inspection is
                WallInspection { Sections.Length: 1, MinimumMaterial: 3 }, "Wall samples lost.");
            Need(Parse(InspectionPlan.Passage, new { path_handle = "0b", distances = new[] { 0, 1 } }).Inspection is
                PassageInspection { Path: "B", Angles.Length: 2 }, "Centerline was lost.");
            Need(Parse(InspectionPlan.Helix, new
            {
                axis_origin = frame.origin,
                axis_direction = frame.y_axis,
                radial_direction = frame.x_axis,
                radius = 8,
                pitch = 4,
                turns = 2.5,
                right_handed = false
            }).Inspection is
                HelixInspection { RightHanded: false, Turns: 2.5 }, "Nominal winding was lost.");
            Reject(() => Parse(InspectionPlan.Passage, new { path_handle = "A", distances = new[] { 0, 1 } }));
            Reject(() => Parse(InspectionPlan.Passage, new { path_handle = "B", distances = new[] { 2, 1 } }));
            Reject(() => Parse(InspectionPlan.Passage, new { path_handle = "B", distances = new[] { 1, 2 }, angles_degrees = new[] { 180 } }));
            Reject(() => Parse(InspectionPlan.Wall, new { sections = new[] { section }, minimum_material = 0 }));
            Reject(() => Parse(InspectionPlan.Wall, new { sections = new[] { section }, path_handle = "C" }));
            Reject(() => Parse(InspectionPlan.Helix, new
            {
                axis_origin = frame.origin,
                axis_direction = frame.y_axis,
                radial_direction = frame.y_axis,
                radius = 8,
                pitch = 4,
                turns = 1,
                right_handed = true
            }));
            foreach (var (mode, input, output) in new[] { (InspectionPlan.Wall,"sections","probes"),
                (InspectionPlan.Passage,"distances","stations"), (InspectionPlan.Helix,"pitch","measurement") })
            {
                Need(GeometryAnalysisValidation.Modes.Contains(mode), "Unavailable analysis mode.");
                var schema = JsonSerializer.Deserialize<JsonElement>(GuidanceCatalog.ReadSchema("analyze_geometry", mode));
                Need(schema.GetProperty("required").EnumerateArray().Any(v => v.GetString() == input), "Missing required field.");
                var result = OutputSchemas.FocusedResult("analyze_geometry", mode)!.Value;
                var properties = result.GetProperty("properties").GetProperty("data").GetProperty("anyOf")[0].GetProperty("properties");
                Need(properties.TryGetProperty(output, out _) && properties.GetProperty("mode").GetProperty("const").GetString() == mode,
                    "Missing focused measurement.");
            }
            return Task.CompletedTask;
        });

        await test("Minimum wall reports bounded witnesses and never passes a clipped probe", () =>
        {
            SectionRun[] full = [new("void", 0, 1), new("material", 1, 5), new("void", 5, 7), new("material", 7, 9), new("void", 9, 12)];
            var result = InspectionIntervals.Wall(full, 3, 2, Point);
            Need(result.status == "measured" && result.measured_walls == 2, "Missed a wall.");
            Near(result.minimum!.thickness, 2);
            Near(result.minimum.start_wcs[1], 11);
            Near(result.minimum.end_wcs[1], 13);
            var clipped = InspectionIntervals.Wall(full[..4], 0, 0, Point);
            Need(clipped.status == "partial" && clipped.minimum!.thickness == 4, "Clipped wall admitted.");
            var ambiguous = InspectionIntervals.Wall([new("void", 0, 2), new("material", 2, 3), new("material", 3, 5), new("void", 5, 7)], 0, 0, Point);
            Need(ambiguous.minimum == null, "A tangency split one wall into two.");
            Need(InspectionIntervals.Threshold(4, 3, false, 1e-9) == "undetermined" &&
                 InspectionIntervals.Threshold(2, 3, false, 1e-9) == "below_minimum", "Coverage erased a low observation.");
            return Task.CompletedTask;
        });

        await test("Local passage selects the void containing the path point and distinguishes exterior rays", () =>
        {
            SectionRun[] train = [new("void",0,1),new("material",1,2),new("void",2,4),new("material",4,7),
                new("void",7,14),new("material",14,17),new("void",17,20)];
            PassageDiameter Read(double center) => InspectionIntervals.Diameter(train, 0, [0, 1, 0], center, 1e-9, Point);
            var d = Read(10);
            Need(d.status == "enclosed" && d.width == 7 && d.Clearance() == 3, "Wrong passage or symmetric approximation.");
            Near(d.negative_wcs![1], 11);
            Near(d.positive_wcs![1], 18);
            Need(Read(6).status == "blocked" && Read(7).status == "unavailable", "Center on a wall misclassified.");
            Need(Read(18) is { status: "open_side", positive_radius: null, width: null }, "Escaping ray hidden.");
            return Task.CompletedTask;
        });

        var nominal = new HelixInspection(new(0, 0, 0), new(0, 0, 1), new(1, 0, 0), 2, 4, .25, true, .05);
        await test("Helix comparison finds interior radial and lead extrema between exact endpoints", () =>
        {
            var m = HelixDeviation.Measure(nominal, 1, [2, 2, 9, 9], [[2, 0, 0], [0, 2, 1]], [], 2, 9, () => { });
            Near(m.minimum.radius, Math.Sqrt(2));
            Near(m.minimum.parameter, 5.5);
            Near(m.signed_turns, .25);
            Near(m.mean_pitch!.Value, 4);
            var u = (1 - Math.Sqrt(4 / Math.PI - 1)) / 2;
            Near(Math.Abs(m.worst_lead.lead_error), u - 4 * Math.Atan2(u, 1 - u) / Math.Tau);
            Need(m.radius_status == "outside_tolerance" && m.handedness == "right", "Lost radial failure or winding sense.");
            return Task.CompletedTask;
        });
        await test("Rational helix witnesses retain a translated tilted frame and handedness", () =>
        {
            var reference = nominal with { AxisOrigin = new(40, -3, 7), Axis = new(1, 0, 0), Radial = new(0, 1, 0), RightHanded = false };
            var m = HelixDeviation.Measure(reference, 2, [0, 0, 0, 1, 1, 1], [[40, -1, 7], [40.5, -1, 5], [41, -3, 5]],
                [1, Math.Sqrt(.5), 1], 0, 1, () => { });
            Near(m.minimum.radius, 2);
            Near(m.maximum.radius, 2);
            Near(m.signed_turns, -.25);
            Near(m.turn_error, 0);
            Need(m.handedness == "left" && m.radius_status == "within_tolerance", "Rational curve lost its orientation.");
            return Task.CompletedTask;
        });
        await test("Helix comparison unwraps repeated revolutions and refuses an axis crossing", () =>
        {
            double[][] points = Enumerable.Range(0, 9).Select(i => new[] { 2 * Math.Cos(i * Math.PI / 2), 2 * Math.Sin(i * Math.PI / 2), (double)i }).ToArray();
            var m = HelixDeviation.Measure(nominal with { Turns = 2 }, 1, [0, 0, 1, 2, 4, 7, 10, 11, 16, 19, 19], points, [], 0, 19, () => { });
            Near(m.signed_turns, 2);
            Near(m.mean_pitch!.Value, 4);
            Near(m.maximum_radial_deviation, 2 - Math.Sqrt(2));
            Need(m.span_count == 8, "Lost a knot span.");
            Reject(() => HelixDeviation.Measure(nominal, 1, [0, 0, 1, 1], [[-2, 0, 0], [2, 0, 1]], [], 0, 1, () => { }));
            return Task.CompletedTask;
        });
    }
}
