namespace NanoCAD.Contracts;

public sealed partial class SolidRecognition
{
    // Match finite contours only through their real side-face incidence.
    // Parallel supports or equal bounding boxes alone are insufficient.
    private IEnumerable<RecognitionFinding> Profiles()
    {
        foreach (var start in planes.Values)
            foreach (var loop in start.Loops)
            {
                check();
                if (loop.Shape is not ("obround" or "rectangle") || loop.Area <= tol * tol) continue;
                var f = start.Face; var normal = f.Direction;
                var walls = loop.Edges.Select(edge => Other(edge, f.Id)).OfType<string>().ToArray();
                if (walls.Length != loop.Edges.Length || walls.Distinct().Count() != walls.Length) continue;
                bool Eligible(int i)
                {
                    var wall = faces[walls[i]];
                    return edges[loop.Edges[i]].Kind == "line" ? wall.Kind == "plane" && Perpendicular(normal, wall.Direction)
                        : wall.Kind == "cylinder" && Parallel(normal, wall.Direction) && Math.Abs(wall.Radius - loop.Width / 2) <= tol;
                }
                if (!Enumerable.Range(0, walls.Length).All(Eligible)) continue;
                var candidates = faces[walls[0]].Loops.SelectMany(x => x).Select(id => Other(id, walls[0])).OfType<string>().Distinct();
                foreach (var cap in candidates)
                {
                    check();
                    if (cap == f.Id || !planes.TryGetValue(cap, out var finish) || !Parallel(finish.Face.Direction, normal)) continue;
                    foreach (var rim in finish.Loops.Skip(1))
                    {
                        check();
                        if (rim.Shape != loop.Shape || Math.Abs(rim.Width - loop.Width) > tol || Math.Abs(rim.Length - loop.Length) > tol) continue;
                        double h = (rim.Center - loop.Center).Dot(normal);
                        if (Math.Abs(h) <= tol || !Near(loop.Center + normal * h, rim.Center)) continue;
                        bool SameSide(int i)
                        {
                            var e = edges[loop.Edges[i]];
                            bool Match(string edge)
                            {
                                var b = edges[edge]; var offset = normal * h;
                                return Other(edge, cap) == walls[i] && e.Kind == b.Kind &&
                                    (Near(e.A + offset, b.A) && Near(e.B + offset, b.B) || Near(e.A + offset, b.B) && Near(e.B + offset, b.A)) &&
                                    (e.Kind != "arc" || Near(e.Midpoint + offset, b.Midpoint));
                            }
                            return rim.Edges.Count(Match) == 1;
                        }
                        if (!Enumerable.Range(0, walls.Length).All(SameSide)) continue;
                        bool through = loop != start.Outer;
                        if (through && (normal.Dot(finish.Face.Direction) >= 0 || h > 0 || string.CompareOrdinal(f.Id, cap) >= 0) ||
                            !through && normal.Dot(finish.Face.Direction) <= 0) continue;
                        bool raised = !through && h < 0;
                        string[] ids = [f.Id, cap, .. walls];
                        string[] boundary = [.. loop.Edges, .. rim.Edges];
                        (string, double)[] dimensions = [("length",loop.Length),("width",loop.Width),
                        (raised ? "height" : "depth",Math.Abs(h)),("profile_area",loop.Area)];
                        RecognitionFinding Feature(string group, string kind) => Row(group, kind, "candidate",
                            "Translated finite contours share each measured side face. The second contour is an inner loop. Check for side openings on the reported walls.",
                            ids, boundary, [loop.Center, rim.Center], [normal, loop.Along], dimensions);
                        if (raised) yield return Feature("ribs", loop.Length > loop.Width + tol ? "raised_rib" : "raised_pad");
                        else
                        {
                            if (!through) yield return Feature("pockets", loop.Shape == "rectangle" ? "rectangular_pocket" : "obround_pocket");
                            if (loop.Shape == "obround") yield return Feature("slots", through ? "through_obround_slot" : "blind_obround_slot");
                            else if (through) yield return Feature("slots", "through_rectangular_opening");
                        }
                    }
                }
            }
    }

    private sealed record Step(string Low, string High, string Wall, string First, string Second,
        RecognitionPoint Start, RecognitionPoint End, RecognitionPoint Normal, double Height);
    private IEnumerable<Step> Transitions()
    {
        foreach (var wall in planes.Values)
            foreach (var chain in wall.Face.Loops)
            {
                var rails = chain.Where(e => edges[e].Kind == "line" && edges[e].Length > tol).Distinct().ToArray();
                for (int i = 0; i < rails.Length; i++)
                    for (int j = i + 1; j < rails.Length; j++)
                    {
                        check();
                        var first = edges[rails[i]]; var second = edges[rails[j]];
                        string? a = Other(first.Id, wall.Face.Id), b = Other(second.Id, wall.Face.Id);
                        if (a == null || b == null || a == b || !planes.TryGetValue(a, out var p) || !planes.TryGetValue(b, out var q)) continue;
                        var n = p.Face.Direction;
                        if (!Parallel(n, q.Face.Direction) || n.Dot(q.Face.Direction) <= 0 || !Perpendicular(n, wall.Face.Direction)) continue;
                        double h = (second.A - first.A).Dot(n);
                        if (Math.Abs(h) <= tol || !(Near(first.A + n * h, second.A) && Near(first.B + n * h, second.B) ||
                            Near(first.A + n * h, second.B) && Near(first.B + n * h, second.A))) continue;
                        if (h < 0) { (a, b) = (b, a); (first, second) = (second, first); }
                        yield return new(a, b, wall.Face.Id, first.Id, second.Id, first.A, first.B, n, Math.Abs(h));
                    }
            }
    }

    private IEnumerable<RecognitionFinding> Steps()
    {
        var transitions = Transitions().ToArray();
        foreach (var t in transitions)
            yield return Row("steps", "parallel_ledge", "derived",
                "Co-directed planar supports meet opposite translated rails of one perpendicular wall.",
                [t.Low, t.Wall, t.High], [t.First, t.Second], [t.Start, t.Start + t.Normal * t.Height], [t.Normal],
                ("height", t.Height), ("rail_length", (t.End - t.Start).Length));
        // Open channels and standing ribs can end at the outer boundary.
        // Their common land must have two opposite faces with aligned rails.
        foreach (bool raised in new[] { false, true })
            foreach (var group in transitions.GroupBy(t => raised ? t.High : t.Low))
            {
                var land = planes[group.Key];
                if (land.Outer?.Shape != "rectangle") continue;
                var steps = group.ToArray();
                for (int i = 0; i < steps.Length; i++)
                    for (int j = i + 1; j < steps.Length; j++)
                    {
                        check(); var a = steps[i]; var b = steps[j];
                        if (a.Wall == b.Wall || Math.Abs(a.Height - b.Height) > tol) continue;
                        var n = planes[a.Wall].Face.Direction; var m = planes[b.Wall].Face.Direction;
                        if (!Parallel(n, m) || n.Dot(m) >= 0) continue;
                        double width = (b.Start - a.Start).Dot(n); double length = (a.End - a.Start).Length;
                        if ((raised ? width >= -tol : width <= tol) || length <= Math.Abs(width) + tol) continue;
                        if (!(Near(a.Start + n * width, b.Start) && Near(a.End + n * width, b.End) ||
                            Near(a.Start + n * width, b.End) && Near(a.End + n * width, b.Start))) continue;
                        string[] ids = new[] { group.Key, a.Wall, b.Wall, raised ? a.Low : a.High, raised ? b.Low : b.High }.Distinct().ToArray();
                        // A complete translated rim already has a stronger profile result.
                        if (ids.Length == 4 && planes[ids[3]].Loops.Skip(1).Any(loop => loop.Edges.Contains(raised ? a.First : a.Second) &&
                            loop.Edges.Contains(raised ? b.First : b.Second))) continue;
                        yield return Row(raised ? "ribs" : "slots", raised ? "standing_rib" : "straight_channel", "candidate",
                            "Matched ledges flank an elongated rectangular land. End closures and side interruptions need separate inspection.",
                            ids, [a.First, a.Second, b.First, b.Second], [a.Start, a.Start + n * width], [(a.End - a.Start).Unit, n],
                            ("width", Math.Abs(width)), ("length", length), (raised ? "height" : "depth", a.Height));
                    }
            }
    }

    private IEnumerable<RecognitionFinding> Datums()
    {
        foreach (var p in planes.Values.Where(p => p.Area > tol * tol).OrderByDescending(p => p.Area))
        {
            check();
            var loop = p.Outer!;
            yield return Row("datums", "planar_reference", "candidate",
                "Ranked by net area integrated from complete planar boundary loops. The support point need not lie in material.",
                [p.Face.Id], loop.Edges, [loop.Center], [p.Face.Direction], ("area", p.Area!.Value), ("inner_loops", p.Loops.Length - 1));
            if (p.Loops is [{ Shape: "circle" } outer, { Shape: "circle" } inner] && Near(outer.Center, inner.Center))
                yield return Row("datums", "annular_support", "candidate",
                    "Two complete concentric circular trims bound this planar land. A seating function is unconfirmed.",
                    [p.Face.Id], [.. outer.Edges, .. inner.Edges], [outer.Center], [p.Face.Direction],
                    ("outer_diameter", outer.Width), ("inner_diameter", inner.Width), ("radial_width", (outer.Width - inner.Width) / 2));
        }
    }

    private bool Interior(PlaneData plane, RecognitionPoint p)
    {
        bool? Inside(Contour loop)
        {
            var d = p - loop.Center;
            if (loop.Shape == "circle") return d.Length < loop.Width / 2 - tol ? true : d.Length > loop.Width / 2 + tol ? false : null;
            if (loop.Shape is not ("rectangle" or "obround")) return null;
            double axial = Math.Abs(d.Dot(loop.Along));
            double lateral = Math.Abs(d.Dot(plane.Face.Direction.Cross(loop.Along)));
            double gap = loop.Shape == "rectangle" ? Math.Max(axial - loop.Length / 2, lateral - loop.Width / 2) :
                Math.Sqrt(Math.Pow(Math.Max(0, axial - (loop.Length - loop.Width) / 2), 2) + lateral * lateral) - loop.Width / 2;
            return gap < -tol ? true : gap > tol ? false : null;
        }
        return plane.Outer != null && Inside(plane.Outer) == true && plane.Loops.Skip(1).All(loop => Inside(loop) == false);
    }

    private IEnumerable<RecognitionFinding> Walls()
    {
        var bands = cylinders.Select(Band).OfType<CylindricalBand>().OrderBy(b => b.Face.Radius).ToArray();
        for (int i = 0; i < bands.Length; i++)
            for (int j = i + 1; j < bands.Length; j++)
            {
                check(); var a = bands[i]; var b = bands[j]; var n = a.Face.Direction;
                if (!Parallel(n, b.Face.Direction) || (b.Center - a.Center).Cross(n).Length > tol || b.Face.Radius - a.Face.Radius <= tol) continue;
                double offset = (b.Center - a.Center).Dot(n);
                double low = Math.Max(-a.Length / 2, offset - b.Length / 2), high = Math.Min(a.Length / 2, offset + b.Length / 2);
                if (high - low <= 2 * tol) continue;
                var radial = n.Cross(Math.Abs(n.X) < .5 ? new RecognitionPoint(1, 0, 0) : new RecognitionPoint(0, 1, 0)).Unit;
                var center = a.Center + n * ((low + high) / 2);
                yield return Row("walls", "coaxial_supports", "candidate",
                    "A radial sample at the middle of the shared axial span. Support separation alone is not thickness.",
                    [a.Face.Id, b.Face.Id], [], [center + radial * a.Face.Radius, center + radial * b.Face.Radius],
                    [radial, n.Cross(radial)], ("separation", b.Face.Radius - a.Face.Radius));
            }
        var candidates = planes.Values.Where(p => p.Outer?.Shape is "rectangle" or "circle" or "obround").ToArray();
        for (int i = 0; i < candidates.Length; i++)
            for (int j = i + 1; j < candidates.Length; j++)
            {
                check(); var a = candidates[i]; var b = candidates[j];
                var n = a.Face.Direction;
                if (!Parallel(n, b.Face.Direction) || n.Dot(b.Face.Direction) >= 0) continue;
                double height = (a.Face.Origin - b.Face.Origin).Dot(n);
                if (height <= tol) continue;
                var ca = a.Outer!.Center; var cb = b.Outer!.Center + n * height;
                var direction = a.Outer.Along;
                var samples = new List<RecognitionPoint> { ca, cb, ca + (cb - ca) * .5 };
                if (direction.Length > 0)
                {
                    var side = n.Cross(direction);
                    foreach (int sign in new[] { -1, 1 })
                    {
                        samples.Add(ca + direction * (sign * a.Outer.Length / 4));
                        samples.Add(ca + side * (sign * a.Outer.Width / 4));
                    }
                }
                foreach (var p in samples)
                {
                    check();
                    var q = p - n * height;
                    if (!Interior(a, p) || !Interior(b, q)) continue;
                    yield return Row("walls", "opposed_supports", "candidate",
                        "One interior probe between opposed finite faces. Plane separation alone is not material thickness.",
                        [a.Face.Id, b.Face.Id], [], [p, q], [n * (-1)], ("separation", height));
                    break;
                }
            }
    }

    public static RecognitionFinding WallEvidence(RecognitionFinding item, IReadOnlyList<SectionRun> runs,
        double start, double end, double tolerance, double? minimum)
    {
        for (int i = 1; i + 1 < runs.Count; i++)
        {
            var m = runs[i];
            if (m.Kind != "material" || runs[i - 1].Kind != "void" || runs[i + 1].Kind != "void" ||
                runs[i - 1].End - runs[i - 1].Start <= tolerance || runs[i + 1].End - runs[i + 1].Start <= tolerance ||
                Math.Abs(runs[i - 1].End - m.Start) > tolerance || Math.Abs(runs[i + 1].Start - m.End) > tolerance ||
                Math.Abs(m.Start - start) > tolerance || Math.Abs(m.End - end) > tolerance || m.End - m.Start <= tolerance) continue;
            var dimensions = new Dictionary<string, double>(item.measurements) { ["thickness"] = m.End - m.Start };
            if (minimum is double threshold) dimensions["minimum_wall"] = threshold;
            return item with
            {
                kind = minimum != null && m.End - m.Start < minimum ? "below_minimum_wall" : "local_wall",
                confidence = "section_verified",
                evidence = "Both endpoints match a single native material interval bounded by void on each side. This is one sample.",
                measurements = dimensions
            };
        }
        return item with
        {
            kind = "unconfirmed_wall",
            confidence = "unresolved",
            evidence = "No uninterrupted material interval with both endpoint transitions was resolved. The support separation is not a thickness."
        };
    }
}
