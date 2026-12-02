using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class HatchBoundaryReadTests
{
    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("associated Hatch edge inventory preserves primitive multiplicity and the side of a semicircle", () =>
        {
            HatchBoundaryGeometry.Piece Line((double, double) a, (double, double) b) => new("line", a, b, default, 0, 0, false);
            var a = Line((0, -10), (50, -10));
            var arc = new HatchBoundaryGeometry.Piece("circle", (50, -10), (50, 10), (50, 0), 10, Math.PI, false);
            var b = Line((50, 10), (0, 10)); var c = Line((0, 10), (-6, 0)); var d = Line((-6, 0), (0, -10));
            HatchBoundaryGeometry.Piece[] requested = [a, arc, b, c, d];
            bool Check(params HatchBoundaryGeometry.Piece[] actual) =>
                HatchBoundaryGeometry.SameAssociatedPieces(requested, actual, 1e-8, 1e-10, () => { });
            var reversed = arc with { Start = arc.End, End = arc.Start, Clockwise = true };
            if (!Check(d, c with { Start = c.End, End = c.Start }, a, b, reversed) ||
                Check(a, arc with { Clockwise = true }, b, c, d) || Check(a, reversed with { Sweep = Math.PI / 2 }, b, c, d) ||
                Check(a, arc, b, c) || Check(a, arc, b, c, c))
                throw new Exception("Native curve storage order must preserve every exact line and arc once.");
            return Task.CompletedTask;
        });
        await test("hatch boundary reader exposes association and functional creation with recovery notice", () =>
        {
            var create = ToolCatalog.Tools.Single(t => t.Name == "nanocad.create_entities").InputSchema;
            if (!create.GetProperty("properties").GetProperty("entities").GetProperty("items").GetProperty("oneOf").EnumerateArray().Any(v => v.GetProperty("properties").TryGetProperty("boundary_handle", out _))) throw new Exception("Functional writer absent.");
            var hatch = ToolCatalog.Tools.Single(t => t.Name == "nanocad.inspect_objects").OutputSchema!.Value.GetProperty("$defs").GetProperty("hatch");
            var refs = hatch.GetProperty("properties").GetProperty("loops").GetProperty("items").GetProperty("properties").GetProperty("associated_handles");
            if (refs.GetProperty("type").GetString() != "array") throw new Exception("Stored reference schema/version missing.");
            return Task.CompletedTask;
        });
        await test("hatch boundary reference write normalizes identity without a rollback gate", () =>
        {
            var entities = CreateValidation.ParseEntities(Wire.Element(new[] { new { type = "Hatch", boundary_handle = "00ab" } }), allowDimensions: true);
            if (entities[0] is not AssociativeHatchSpec h || h.BoundaryHandle != "AB") throw new Exception("Boundary handle not normalized.");
            return Task.CompletedTask;
        });
    }
}



