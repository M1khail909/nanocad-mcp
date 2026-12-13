using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class CurveCreateSnapTests
{
    private static readonly object Center = new
    {
        handle = "a1",
        expected_curve_token = new string('a', 64),
        snap = "center"
    };

    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("closed two-arc polyline retains outgoing bulges and resolves source vertices", () =>
        {
            var spec = Parse(new
            {
                type = "Polyline",
                closed = true,
                vertices = new object[] {
                new { point_snap = Center, bulge = 1 }, new { point = new[] { 10, 0 }, bulge = 1 } }
            });
            var result = ((INativeSnappedCreation)spec).Materialize(input => input.Point ?? new Point2(-10, 0));
            Check(result is PolylineSpec { Closed: true, Vertices.Length: 2 } polyline &&
                polyline.Vertices.All(v => v.Bulge == 1) && polyline.Vertices[0].Point.X == -10,
                "A valid two-semicircle contour lost its seam or bulges.");
            Reject(() => ((INativeSnappedCreation)spec).Materialize(_ => new Point2(0, 0)));
            foreach (double bulge in new[] { 0d, 1d })
                Reject(() => Parse(new
                {
                    type = "Polyline",
                    closed = true,
                    vertices = new[] {
                    new { point = new[] { -10, 0 }, bulge }, new { point = new[] { 10, 0 }, bulge = -bulge } }
                }));
            return Task.CompletedTask;
        });
        await test("planar curve snaps retain native intent and materialize through the original geometry parser", () =>
        {
            var circle = Parse(new { type = "Circle", center_snap = Center, radius = 3 });
            Check(circle is CircleFromNativeSnapSpec { Center.Snap.Handle: "A1", Radius: 3 }, "Circle snap source was lost.");
            var resolved = ((INativeSnappedCreation)circle).Materialize(_ => new(12, 25));
            Check(resolved is CircleSpec { Center.X: 12, Center.Y: 25, Radius: 3 }, "Circle resolution changed its radius or center.");
            var arc = Parse(new { type = "Arc", center_snap = Center, radius = 5, start_angle = .25, sweep_angle = 1.5 });
            Check(((INativeSnappedCreation)arc).Materialize(_ => new(-2, 7)) is
                ArcSpec { Center.X: -2, Center.Y: 7, Radius: 5, StartAngle: .25, SweepAngle: 1.5 }, "Arc angles changed.");
            Reject(() => ((INativeSnappedCreation)circle).Materialize(_ => new(1e10, 0)));
            return Task.CompletedTask;
        });
        await test("planar curve snaps reject coordinate conflicts invalid scalars and inline handle references", () =>
        {
            Reject(() => Parse(new { type = "Circle", center = new[] { 0, 0 }, center_snap = Center, radius = 3 }));
            Reject(() => Parse(new { type = "Circle", center_snap = Center, radius = -1 }));
            Reject(() => Parse(new { type = "Arc", center_snap = Center, radius = 3, start_angle = 0, sweep_angle = Math.PI * 2 }));
            Reject(() => CreateValidation.ParseEntities(Wire.Element(new[] { new { type = "Circle", center_snap = Center, radius = 3 } })));
            var legacy = Parse(new { type = "Circle", center = new[] { 4, 8 }, radius = 3 });
            Check(legacy is CircleSpec { Center.X: 4, Center.Y: 8 }, "Existing literal circle creation changed.");
            return Task.CompletedTask;
        });
        await test("planar curve snaps preserve explicit workplanes and normalized replay identity", () =>
        {
            var frame = new { origin = new[] { 5, 6, 7 }, x_axis = new[] { 1, 0, 0 }, y_axis = new[] { 0, 0, 1 } };
            var circle = Parse(new { type = "Circle", center_snap = Center, radius = 3, workplane = frame });
            var resolved = ((INativeSnappedCreation)circle).Materialize(_ => new(12, 9));
            Check(resolved is CircleSpec { Workplane.Origin.Z: 7, Center.X: 12, Center.Y: 9 }, "Materialized workplane was lost.");
            var a = Create(Wire.Element(new { type = "Circle", center_snap = Center, radius = 3 }));
            var b = Create(Wire.Element(new
            {
                radius = 3d,
                layer = "0",
                center_snap = new
                { snap = "center", expected_curve_token = new string('A', 64), handle = "0A1" },
                type = "Circle"
            }));
            Check(a.Fingerprint() == b.Fingerprint(), "Field ordering or normalized token spelling changed replay intent.");
            return Task.CompletedTask;
        });
        await test("Circle and Arc publish callable exclusive center snap fields", () =>
        {
            var schema = ToolCatalog.Tools.Single(tool => tool.Name == "nanocad.create_entities").InputSchema;
            var items = schema.GetProperty("properties").GetProperty("entities").GetProperty("items");
            var variants = items.GetProperty("oneOf");
            foreach (string type in new[] { "Circle", "Arc" })
            {
                var variant = variants.EnumerateArray().Single(item =>
                    item.GetProperty("properties").GetProperty("type").GetProperty("const").GetString() == type &&
                    item.GetProperty("properties").TryGetProperty("center_snap", out _));
                var properties = variant.GetProperty("properties");
                var snap = properties.GetProperty("center_snap");
                if (!snap.TryGetProperty("properties", out _)) snap = items.GetProperty("properties").GetProperty("center_snap");
                Check(snap.GetProperty("properties").TryGetProperty("expected_curve_token", out _),
                    "Client cannot discover the native curve freshness field.");
                Check(!variant.GetProperty("required").EnumerateArray().Any(field => field.GetString() == "center") &&
                    variant.GetProperty("allOf")[0].GetProperty("oneOf").GetArrayLength() == 2, "Point alternatives lost their exclusive validation.");
            }
            return Task.CompletedTask;
        });
        await test("tangent circle input distinguishes fixed and solved radii and retains distinct existing sources", () =>
        {
            var a = new { handle = "01a", near = new[] { 1, 2 } };
            var b = new { handle = "2b", near = new[] { 3, 4 } };
            var c = new { handle = "3c", near = new[] { 5, 6 } };
            var pair = new { type = "Circle", construction = "tangent", sources = new[] { a, b }, radius = 7, contact_tolerance = .1 };
            Check(Parse(new { type = "Circle", construction = "tangent", sources = new[] { a, b }, radius = 7 })
                is TangentCircleSpec { ContactTolerance: null }, "A rough branch pick must work without a contact distance bound.");
            Check(Parse(pair) is TangentCircleSpec { Radius: 7, Sources.Length: 2 } paired &&
                paired.Sources[0].Handle == Validation.NormalizeHandle(a.handle) && paired.Sources[1].Near.Y == 4,
                "Two-source construction did not retain the selected branch.");
            Check(Parse(new { type = "Circle", construction = "tangent", sources = new[] { a, b, c }, contact_tolerance = .1 })
                is TangentCircleSpec { Radius: null }, "Three-source construction must solve the radius.");
            Reject(() => Parse(new { type = "Circle", construction = "tangent", sources = new[] { a, b, c }, radius = 1, contact_tolerance = .1 }));
            Reject(() => Parse(new { type = "Circle", construction = "tangent", sources = new[] { a, b }, contact_tolerance = .1 }));
            Reject(() => Parse(new { type = "Circle", construction = "tangent", sources = new[] { a, a }, radius = 7, contact_tolerance = .1 }));
            Reject(() => Parse(new { type = "Circle", construction = "tangent", sources = new[] { a, b }, radius = 7, contact_tolerance = 0 }));
            Reject(() => CreateValidation.ParseEntities(Wire.Element(new[] { pair }), allowBlockMembers: true));
            Check(AuditServerContractSupport.Help("create_entities", "Circle").Contains("contact_tolerance"),
                "Focused Circle help is missing the tangent option.");
            return Task.CompletedTask;
        });
        await test("a repeated tangent root stays unique between two separated contacts and no contact", () =>
        {
            foreach (double halfWidth in new[] { 10, 20, 40, 50, 60, 100 })
                foreach (int radius in Enumerable.Range(1, 12))
                    foreach (int sourceRadius in Enumerable.Range(1, 10))
                    {
                        var line = new TangentCircleGeometry.Line(new(-halfWidth, 0), new(halfWidth, 0));
                        var source = new TangentCircleGeometry.Round(new(0, 2 * radius + sourceRadius), sourceRadius);
                        var solution = TangentCircleGeometry.Solve([line, source], radius).Single();
                        Check(Math.Abs(solution.Center.X) < 1e-10 && Math.Abs(solution.Center.Y - radius) < 1e-10
                            && Math.Abs(solution.Radius - radius) < 1e-10, "The repeated root lost its exact contact.");
                    }
            TangentCircleGeometry.Solution[] At(double y) => TangentCircleGeometry.Solve(
                [new TangentCircleGeometry.Round(new(0, y), 5), new TangentCircleGeometry.Line(new(20, 0), new(-20, 0))],
                2).OrderBy(s => s.Center.X).ToArray();
            Check(At(9 + 1e-8).Length == 0 && At(9).Length == 1, "An unreachable circle was snapped into contact.");
            double lower = 9 - 1e-8;
            var pair = At(lower);
            double x = Math.Sqrt(49 - (lower - 2) * (lower - 2));
            Check(pair.Length == 2 && Math.Abs(pair[0].Center.X + x) < 1e-9 && Math.Abs(pair[1].Center.X - x) < 1e-9,
                "Nearby distinct contacts were merged.");
            return Task.CompletedTask;
        });
        await test("tangent branch solver covers lines, internal circles and three circular supports", () =>
        {
            var x = new TangentCircleGeometry.Line(new(-60, 0), new(60, 0));
            var y = new TangentCircleGeometry.Line(new(0, -60), new(0, 60));
            var slope = new TangentCircleGeometry.Line(new(60, 0), new(0, 60));
            bool Found(TangentCircleGeometry.Support[] supports, double? r, double cx, double cy, double radius) =>
                TangentCircleGeometry.Solve(supports, r).Any(s => Math.Abs(s.Center.X - cx) < 1e-7 &&
                    Math.Abs(s.Center.Y - cy) < 1e-7 && Math.Abs(s.Radius - radius) < 1e-7);
            foreach (int a in new[] { -5, 5 })
                foreach (int b in new[] { -5, 5 }) Check(Found([x, y], 5, a, b, 5), "Missing perpendicular-line branch.");
            double inner = 60 / (2 + Math.Sqrt(2));
            Check(Found([x, y, slope], null, inner, inner, inner), "Missing triangular incircle.");
            var round = new TangentCircleGeometry.Round(new(80, 11), 5);
            foreach (int cx in new[] { 72, 88 }) Check(Found([x, round], 5, cx, 5, 5), "Missing line/circle branch.");
            Check(Found([x, new TangentCircleGeometry.Round(new(0, 12), 15)], 5, Math.Sqrt(51), 5, 5), "Missing internal tangency.");
            var a1 = new TangentCircleGeometry.Round(new(0, 0), 2);
            var a2 = new TangentCircleGeometry.Round(new(12, 0), 2);
            var a3 = new TangentCircleGeometry.Round(new(6, 6 * Math.Sqrt(3)), 2);
            Check(Found([a1, a2, a3], null, 6, 2 * Math.Sqrt(3), 4 * Math.Sqrt(3) - 2), "Missing three-circle solution.");
            // Known exact contacts on an asymmetric circle offset far from the drawing origin.
            // Exercise all line/circle orderings, including an enclosing source.
            var origin = new Point2(450123, -321567);
            for (int mask = 0; mask < 8; mask++)
            {
                var supports = new TangentCircleGeometry.Support[3];
                for (int i = 0; i < 3; i++)
                {
                    double angle = new[] { .21, 2.46, 4.13 }[i];
                    double dx = Math.Cos(angle), dy = Math.Sin(angle);
                    var contact = new Point2(origin.X + dx * 9, origin.Y + dy * 9);
                    bool enclosing = i == 1;
                    double radius = enclosing ? 17 : 3 + i;
                    double distance = enclosing ? 9 - radius : 9 + radius;
                    supports[i] = (mask & 1 << i) == 0
                        ? new TangentCircleGeometry.Line(new(contact.X + dy * 14, contact.Y - dx * 14),
                            new(contact.X - dy * 14, contact.Y + dx * 14))
                        : new TangentCircleGeometry.Round(new(origin.X + dx * distance, origin.Y + dy * distance), radius);
                }
                Check(Found(supports, null, origin.X, origin.Y, 9), "Missing translated mixed-support branch " + mask);
            }
            return Task.CompletedTask;
        });
    }

    private static EntitySpec Parse(object value) => CreateValidation.ParseEntities(Wire.Element(new[] { value }), allowDimensions: true)[0];

    private static CreateArguments Create(JsonElement entity) => CreateValidation.Parse(Wire.Element(new
    {
        bridge_instance_id = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
        document_id = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
        operation_id = "cccccccc-cccc-cccc-cccc-cccccccccccc",
        expected_revision = "3",
        units = "Millimeters",
        entities = new[] { entity }
    }));

    private static void Reject(Action action)
    {
        try { action(); }
        catch (DomainException) { return; }
        throw new Exception("Invalid snap creation was accepted.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
