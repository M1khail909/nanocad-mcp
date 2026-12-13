using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class DimensionCrossingTests
{
    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        static void Need(bool ok, string reason) { if (!ok) throw new Exception(reason); }
        static DimensionTextRectangle Box(double x0, double y0, double x1, double y1) =>
            DimensionTextRectangle.Create([new(x0, y0), new(x1, y1)], new(1, 0))!;
        static void Reject(Action action)
        {
            try { action(); }
            catch (DomainException) { return; }
            throw new Exception("Expected invalid dimension selection.");
        }

        await test("Dimension crossings require an exclusive explicit paper selection and expose witnesses", () =>
        {
            var fields = new Dictionary<string, object>
            {
                ["bridge_instance_id"] = Guid.NewGuid(),
                ["document_id"] = Guid.NewGuid(),
                ["expected_revision"] = "3",
                ["layout_handle"] = "216",
                ["dimension_crossings"] = new { dimension_handles = new[] { "0544", "55f" } }
            };
            Arguments Parse() => Validation.Parse("get_drawing_views", Wire.Element(fields));
            Need(Parse().DimensionCrossings is ["544", "55F"], "Lost normalized paper dimension handles.");
            fields["geometry_view_handle"] = "A";
            Reject(() => Parse());
            fields.Remove("geometry_view_handle");
            fields["dimension_crossings"] = new { dimension_handles = new[] { "a", "0A" } };
            Reject(() => Parse());
            fields["dimension_crossings"] = new { dimension_handles = Array.Empty<string>() };
            Reject(() => Parse());
            fields["dimension_crossings"] = new { dimension_handles = new[] { "B" }, handles = new[] { "A" } };
            Reject(() => Parse());
            var input = DrawingViewsSchema.Input().GetProperty("properties").GetProperty("dimension_crossings");
            Need(input.GetProperty("properties").GetProperty("dimension_handles").GetProperty("minItems").GetInt32() == 1,
                "A single label must admit its own strokes.");
            var candidate = DimensionCrossingSchema.Output()["properties"]!["candidates"]!["items"]!["properties"]!.AsObject();
            Need(candidate.ContainsKey("same_dimension") && candidate.ContainsKey("point_xy"), "Candidate lacks ownership or witness.");
            return Task.CompletedTask;
        });
        await test("Rotated text rectangles reject empty bounding box corners and retain real line witnesses", () =>
        {
            var label = DimensionTextRectangle.Create([new(3, 5), new(4, 4), new(-1, 1), new(0, 0)], new(1, 1))!;
            Need(label.Line(new(-.5, 4), new(.5, 4), 1e-10) == null, "Empty corner reported as an overlap.");
            var w = label.Line(new(-3, 2), new(6, 2), 1e-10);
            Need(w != null && Math.Abs(w.Y - 2) < 1e-9 && w.X >= 0 && w.X <= 2, "No true stroke witness.");
            Need(label.Text(Box(-.5, 4, .5, 4.5), 1e-10) == null, "Rectangle comparison reduced to axis-aligned bounds.");
            Need(DimensionTextRectangle.Create([new(0, 0), new(0, 2)], new(1, 0)) == null, "Zero-area text sheet accepted.");
            return Task.CompletedTask;
        });
        await test("Dimension labels distinguish text overlap, containment, edge contact and empty space", () =>
        {
            var horizontal = Box(-5, -1, 5, 1);
            Need(horizontal.Text(Box(-1, -5, 1, 5), 0) != null, "Crossed edges with no contained corners missed.");
            Need(horizontal.Text(Box(-.5, -.5, .5, .5), 0) != null, "Contained label missed.");
            Need(horizontal.Text(Box(5, 1, 8, 2), 0) != null, "Closed corner contact missed.");
            Need(horizontal.Text(Box(5.01, 1, 8, 2), 1e-10) == null, "Disjoint labels flagged.");
            return Task.CompletedTask;
        });
        await test("Dimension arc candidates honor tangency, wraparound and visible finite sweep", () =>
        {
            var label = Box(4.5, -.2, 5.5, .2);
            var hit = label.Arc(new(0, 0), 5, Math.Tau - .3, .6, 1e-10);
            Need(hit != null && Math.Abs(hit.X * hit.X + hit.Y * hit.Y - 25) < 1e-8, "Arc crossing lost at angular seam.");
            Need(label.Arc(new(0, 0), 5, .3, Math.PI, 0) == null, "Support circle substituted for arc.");
            Need(Box(-1, 5, 1, 6).Arc(new(0, 0), 5, 0, Math.PI, 1e-10) != null, "Tangent arc missed.");
            Need(Box(-1, 5.1, 1, 6).Arc(new(0, 0), 5, 0, Math.PI, 1e-10) == null, "Clear arc flagged.");
            return Task.CompletedTask;
        });
    }
}
