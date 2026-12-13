// Exercise the production projection code on Windows without loading nanoCAD.
// Compare regions within one image so palette and antialiasing changes remain valid.
using System.Drawing;
using NanoCAD.Contracts;
using NanoCADBridge;

static InspectionProjection Section(int radius)
{
    var plan = SolidInspectionView.Parse(Wire.Element(new
    {
        mode = "section",
        handles = new[] { "13" },
        context_handles = new[] { "14" },
        origin = new[] { 0, 0, 0 },
        normal = new[] { 0, 0, 1 },
        window = new[] { new[] { -radius, -radius }, new[] { radius, radius } }
    }));
    return new InspectionProjection(plan, 500, () => { });
}

static Point2[] Circle(InspectionProjection scene, double radius, double x = 0)
{
    var path = scene.Trace(t => new Point2(x + radius * Math.Cos(t), radius * Math.Sin(t)), 0, Math.Tau, false);
    path[^1] = path[0];
    return path;
}

static void Inspect(InspectionProjection scene, bool expectFill, Action<Func<int, int, int>> examine)
{
    using var stream = new MemoryStream(scene.Render(out var window, out var filled));
    using var image = new Bitmap(stream);
    if (filled != expectFill) throw new Exception("Section fill status differs from the boundary topology.");
    int Sample(int x, int y)
    {
        int col = (int)((x - window[0][0]) / (window[1][0] - window[0][0]) * image.Width);
        int row = (int)((window[1][1] - y) / (window[1][1] - window[0][1]) * image.Height);
        return image.GetPixel(col, row).ToArgb();
    }
    examine(Sample);
}

var ring = Section(25);
ring.Add([Circle(ring, 20), Circle(ring, 12), Circle(ring, 4)], false);
ring.Add([Circle(ring, 7, -11)], true);
Inspect(ring, true, pixel =>
{
    int material = pixel(0, 0), empty = pixel(23, 0), behind = pixel(-8, 0);
    if (empty == material || pixel(8, 0) != empty || pixel(16, 0) != material ||
        pixel(-16, 0) != material || behind == material || behind == empty)
        throw new Exception("Lost a hole or island, or context obscured a foreground region.");
});

var open = Section(25);
open.Add([[new(-10, -10), new(-10, 10)], [new(10, -10), new(10, 10)]], false);
Inspect(open, false, pixel =>
{
    if (pixel(0, 0) != pixel(20, 0)) throw new Exception("Two open lines fabricated material.");
});

var inside = Section(3);
var seam = inside.Trace(t => new Point2(6 * Math.Cos(t), 6 * Math.Sin(t)), 0, Math.Tau, false);
inside.Add([seam], false, 1e-9);
Inspect(inside, true, pixel =>
{
    if (pixel(0, 0) != pixel(2, 2)) throw new Exception("A closed-circle seam left a gap inside a filled crop.");
});

var hole = Section(3);
hole.Add([Circle(hole, 16), Circle(hole, 8)], false);
hole.Add([Circle(hole, 2)], true);
try
{
    hole.Render(out _, out _);
    throw new Exception("A context-only crop appeared to show the selected body.");
}
catch (DomainException ex) when (ex.Error.code == "DRAWING_RENDER_UNAVAILABLE") { }

var wave = Section(25).Trace(t => new Point2(40 * t - 20, 6 * Math.Sin(16 * Math.Tau * t)), 0, 1, false);
if (wave.Max(p => p.Y) < 5.9 || wave.Min(p => p.Y) > -5.9)
    throw new Exception("Sampling lost extrema of a periodic curve.");
Console.WriteLine("Five projection checks passed using synthetic boundaries.");
