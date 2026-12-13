using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class EngineeringInspectionTests
{
    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        static void Need(bool ok) { if (!ok) throw new Exception("Incorrect engineering observation."); }
        static void Reject(Action call)
        {
            try { call(); } catch (DomainException) { return; }
            throw new Exception("An invalid observation was accepted.");
        }
        var bridge = Guid.NewGuid();
        var document = Guid.NewGuid();
        var frame = new { origin = new[] { 5, 10, 15 }, x_axis = new[] { 0, 1, 0 }, y_axis = new[] { 0, 0, 1 } };
        var window = new[] { new[] { -3, 0 }, new[] { 3, 5 } };
        await test("Projection accepts only unchanged source reads without side headers and never relaxes layout checks", () =>
        {
            using (var projection = new NanoCADBridge.ForeignHeaderPairs((IntPtr)1))
                Need(projection.Finish(true, IntPtr.Zero, true));
            using (var layout = new NanoCADBridge.ForeignHeaderPairs((IntPtr)1))
                Need(!layout.Finish(true, IntPtr.Zero));
            using (var projection = new NanoCADBridge.ForeignHeaderPairs((IntPtr)1))
                Need(!projection.Finish(false, IntPtr.Zero, true));
            using (var projection = new NanoCADBridge.ForeignHeaderPairs((IntPtr)1))
            {
                projection.Conflict("source_object_changed");
                Need(!projection.Finish(true, IntPtr.Zero, true));
            }
            using (var other = new NanoCADBridge.ForeignHeaderPairs((IntPtr)1))
            {
                bool invalidated = false;
                other.Reading = true;
                other.ObserveSide("INSUNITS", (IntPtr)2);
                Need(NanoCADBridge.ForeignHeaderPairs.AttributeForeign("INSUNITS", _ => invalidated = true));
                other.Reading = false;
                Need(!other.Finish(true, (IntPtr)2, true) && invalidated);
            }
            return Task.CompletedTask;
        });
        await test("Directed material changes can request disconnected region evidence independently of continuity", () =>
        {
            GeometryAnalysisArguments Read(string mode, object include) => GeometryAnalysisValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = bridge,
                document_id = document,
                expected_revision = "1",
                mode,
                handles = new[] { "A", "B" },
                include_components = include
            }));
            Need(Read("solid_difference", true).IncludeComponents);
            Need(!Read("solid_difference", false).IncludeComponents);
            Reject(() => Read("solid_difference", 1));
            Reject(() => Read("curve_continuity", true));
            var properties = OutputSchemas.FocusedResult("analyze_geometry", "solid_difference")!.Value.GetProperty("properties")
                .GetProperty("data").GetProperty("anyOf")[0].GetProperty("properties");
            foreach (var name in new[] { "added", "removed" })
                Need(properties.GetProperty(name).GetProperty("properties").TryGetProperty("component_review", out _));
            return Task.CompletedTask;
        });

        await test("Section scan resolves ordered local cells across pages and advertises both native inputs and witnesses", () =>
        {
            GeometryAnalysisArguments Scan(int start, double step, params string[] handles) =>
                GeometryAnalysisValidation.Parse(Wire.Element(new
                {
                    bridge_instance_id = bridge,
                    document_id = document,
                    expected_revision = "10",
                    mode = "section_scan",
                    handles,
                    workplane = frame,
                    window,
                    scan_step = step,
                    start_index = start,
                    page_size = 4
                }));
            var plan = (SectionScan)Scan(0, 2, "A", "B").Inspection!;
            Need(plan.Total == 6 && plan.Count == 4 && plan.Columns == 3);
            Need(plan.At(0).SequenceEqual(new Point2[] { new(-2, 0), new(-2, 5) }));
            var tail = (SectionScan)Scan(4, 2, "A").Inspection!;
            Need(tail.Count == 2 && tail.At(4)[0] == new Point2(-3, 2.5));
            Reject(() => Scan(0, 1, "A", "0A"));
            Reject(() => Scan(6, 2, "1"));
            Reject(() => Scan(0, 0, "2"));
            Reject(() => Scan(0, 1e-200, "2"));
            var input = JsonSerializer.Deserialize<JsonElement>(GuidanceCatalog.ReadSchema("analyze_geometry", "section_scan"));
            Need(input.GetProperty("required").EnumerateArray().Any(v => v.GetString() == "scan_step"));
            var result = OutputSchemas.FocusedResult("analyze_geometry", "section_scan")!.Value;
            Need(result.GetProperty("properties").GetProperty("data").GetProperty("anyOf")[0]
                .GetProperty("properties").TryGetProperty("page_minimum", out _));
            return Task.CompletedTask;
        });
        await test("Two-body section probes retain source order, nearest pockets, overlap and unmeasurable contacts", () =>
        {
            static SectionRun[] Bar(double a, double b) => [new("void", 0, a), new("material", a, b), new("void", b, 20)];
            const double tol = 1e-8;
            var a = Bar(1, 4); var b = Bar(7, 10);
            Need(SectionScan.Gap(a, b, tol) is { distance: 3, first: 4, second: 7, status: "measured" });
            Need(SectionScan.Gap(b, a, tol) is { distance: 3, first: 7, second: 4 });
            Need(SectionScan.Gap(b, Bar(6, 8), tol) is { status: "overlap", distance: 0, first: 7.5 });
            Need(SectionScan.Gap(a, Bar(4, 8), tol) is { status: "unavailable", distance: null });
            Need(SectionScan.Gap(a, [new("void", 0, 20)], tol) is { status: "no_pair", distance: null });
            Need(SectionScan.Gap([new("void",0,1),new("material",1,4),new("void",4,11),
                new("material",11,13),new("void",13,20)], b, tol) is { distance: 1, first: 11, second: 10 });
            Need(SectionScan.Gap(a, [new("boundary", 0, 7), new("material", 7, 20)], tol).distance == null);
            return Task.CompletedTask;
        });
        await test("Channel subdivision retains endpoints and irregular requested stations", () =>
        {
            double[] samples = [3, 7, 13, 14];
            Need(PassageSampling.Stations(samples, null).SequenceEqual(samples));
            Need(PassageSampling.Stations(samples, 2).SequenceEqual(new double[] { 3, 5, 7, 9, 11, 13, 14 }));
            Reject(() => PassageSampling.Stations(samples, 1e-200).ToArray());
            var plan = (PassageInspection)GeometryAnalysisValidation.Parse(Wire.Element(new
            {
                bridge_instance_id = bridge,
                document_id = document,
                expected_revision = "2",
                handles = new[] { "8" },
                mode = "passage_sections",
                path_handle = "9",
                distances = samples,
                max_station_spacing = 1.25
            })).Inspection!;
            Need(plan.MaxStationSpacing == 1.25);
            return Task.CompletedTask;
        });
        await test("Projected solid views are pinned to current drawing geometry and disjoint foreground and context", () =>
        {
            var opt = new
            {
                handles = new[] { "2A" },
                context_handles = new[] { "1C" },
                mode = "section",
                window,
                normal = new[] { 4, 3, 0 },
                origin = new[] { 7, 8, 9 }
            };
            var view = SolidInspectionView.Parse(Wire.Element(opt));
            var n = DrawingWorkplane.Normal(view.Frame);
            Need(Math.Abs(n.X - 0.8) < 1e-10 && Math.Abs(n.Y - 0.6) < 1e-10 && view.Section);
            VisualCaptureArguments Read(string source, object solid) => VisualCaptureSchema.Parse(Wire.Element(new
            { bridge_instance_id = bridge, document_id = document, expected_revision = "2", source, drawing_style = "inspection", solid_view = solid }));
            Need(Read("current_drawing", opt).SolidView != null);
            Reject(() => Read("saved_drawing", opt));
            Reject(() => Read("current_drawing", new { opt.handles, context_handles = new[] { "02a" }, workplane = frame, mode = "edges" }));
            Reject(() => Read("current_drawing", new { opt.handles, opt.normal, opt.origin, workplane = frame, mode = "section" }));
            Reject(() => Read("current_drawing", new { opt.handles, opt.origin, normal = new[] { 0, 0, 0 }, mode = "edges" }));
            var envelope = new
            {
                bridge_instance_id = bridge,
                capture_id = Guid.NewGuid().ToString("N"),
                max_edge = 960,
                inline_image = true,
                source = "current_drawing",
                expected_camera_token = new string('A', 64),
                drawing_style = "inspection",
                solid_view = opt
            };
            Need(VisualCaptureBridgeArguments.Parse(Wire.Element(envelope)).SolidView.HasValue);
            return Task.CompletedTask;
        });
    }
}
