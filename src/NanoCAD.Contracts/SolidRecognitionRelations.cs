namespace NanoCAD.Contracts;

public sealed partial class SolidRecognition
{
    private sealed record CylindricalBand(RecognitionFace Face, RecognitionPoint Center, double Length, string[] Rings);
    private bool CompleteRing(RecognitionEdge[] rim, RecognitionPoint axis)
    {
        var first = rim[0];
        if (first.Radius <= 0 || rim.Any(e => e.Kind is not ("circle" or "arc") || !Near(e.Center, first.Center) ||
            Math.Abs(e.Radius - first.Radius) > tol || e.Axis.Length <= angular || !Parallel(axis, e.Axis))) return false;
        if (rim.Length == 1 && first.Kind == "circle") return true;
        if (rim.Any(e => e.Kind != "arc" || e.Length == null || e.Radius <= 0)) return false;
        var x = (first.A - first.Center).Unit; var y = axis.Cross(x);
        return CylindricalFit.CoversRim(rim.Select(edge =>
        {
            check(); var delta = edge.A - edge.Center;
            return (Math.Atan2(delta.Dot(y), delta.Dot(x)), edge.Length!.Value / edge.Radius * Math.Sign(edge.Axis.Dot(axis)));
        }), angular);
    }
    private CylindricalBand? Band(RecognitionFace cylinder)
    {
        var ids = cylinder.Loops.SelectMany(x => x).ToArray();
        var rings = ids.Distinct().Select(id => edges[id]).Where(e => e.Kind is "circle" or "arc").ToArray();
        if (rings.Length < 2 || rings.Any(e => Math.Abs(e.Radius - cylinder.Radius) > tol ||
            !Parallel(e.Axis, cylinder.Direction) || (e.Center - cylinder.Origin).Cross(cylinder.Direction).Length > tol)) return null;
        var low = rings.Where(e => Near(e.Center, rings[0].Center)).ToArray();
        var high = rings.Where(e => !Near(e.Center, rings[0].Center)).ToArray();
        if (high.Length == 0 || !CompleteRing(low, cylinder.Direction) || !CompleteRing(high, cylinder.Direction)) return null;
        // A repeated straight seam on the same face is not an opening.
        foreach (var group in ids.Where(id => edges[id].Kind is not ("circle" or "arc")).GroupBy(id => id))
        {
            check(); var edge = edges[group.Key];
            if (edge.Kind != "line" || group.Count() != 2 || owners[edge.Id].Count != 1 ||
                !Parallel((edge.A - edge.B).Unit, cylinder.Direction)) return null;
        }
        var delta = high[0].Center - low[0].Center;
        if (delta.Length <= tol) return null;
        return new(cylinder, rings[0].Center + delta * .5, delta.Length, rings.Select(r => r.Id).ToArray());
    }

    private IEnumerable<RecognitionFinding> Patterns()
    {
        var bands = new List<CylindricalBand>();
        for (int i = 0; i < cylinders.Length; i++)
        {
            check(); var a = cylinders[i];
            var band = Band(a);
            if (band != null) bands.Add(band);
            yield return Row("axes", "cylinder_axis", "native_support",
                "Infinite circular support. A cylindrical patch alone does not establish a bore or boss.",
                [a.Id], band?.Rings ?? [], [band?.Center ?? a.Origin], [a.Direction], ("diameter", 2 * a.Radius));
            for (int j = i + 1; j < cylinders.Length; j++)
            {
                check(); var b = cylinders[j];
                if (!Parallel(a.Direction, b.Direction)) continue;
                double offset = (b.Origin - a.Origin).Cross(a.Direction).Length;
                if (offset > tol) continue;
                yield return Row("axes", "common_axis", "derived",
                    "The two analytic cylinder axes are parallel and coincident within the reported native tolerances.",
                    [a.Id, b.Id], [], [a.Origin, b.Origin], [a.Direction], ("axis_offset", offset), ("diameter_1", 2 * a.Radius), ("diameter_2", 2 * b.Radius));
            }
        }
        bool Compatible(CylindricalBand a, CylindricalBand b)
        {
            check();
            return Parallel(a.Face.Direction, b.Face.Direction) && Math.Abs(a.Face.Radius - b.Face.Radius) <= tol &&
                Math.Abs(a.Length - b.Length) <= tol && Math.Abs((b.Center - a.Center).Dot(a.Face.Direction)) <= tol && !Near(a.Center, b.Center);
        }
        var groups = new List<List<CylindricalBand>>();
        foreach (var band in bands)
        {
            var peers = groups.FirstOrDefault(group => group.All(other => Compatible(other, band)));
            if (peers == null) groups.Add([band]); else peers.Add(band);
        }
        foreach (var group in groups.Where(g => g.Count >= 2))
        {
            check();
            var points = group.Select(x => x.Center).ToArray();
            var ids = group.Select(x => x.Face.Id).ToArray();
            var n = group[0].Face.Direction;
            var origin = points[0];
            var centroid = origin + points.Aggregate(default(RecognitionPoint), (sum, p) => sum + (p - origin)) * (1d / points.Length);
            var u = (points[1] - origin).Unit;
            var v = n.Cross(u).Unit;
            double[] stations = points.Select(p => (p - origin).Dot(u)).OrderBy(x => x).ToArray();
            double pitch = (stations[^1] - stations[0]) / (points.Length - 1);
            bool row = points.All(p => (p - origin).Cross(u).Length <= tol) &&
                stations.Select((t, i) => Math.Abs(t - stations[0] - i * pitch)).All(error => error <= tol);
            var dimensions = new List<(string, double)> { ("count", group.Count), ("diameter", 2 * group[0].Face.Radius), ("span", group[0].Length) };
            string kind = "repeated_cylindrical_bands";
            if (row) { kind = points.Length == 2 ? "matching_band_pair" : "uniform_linear_group"; dimensions.Add(("pitch", pitch)); }
            else
            {
                double radius = (origin - centroid).Length;
                var angles = points.Select(p => Math.Atan2((p - centroid).Dot(v), (p - centroid).Dot(u))).OrderBy(x => x).ToArray();
                double step = 2 * Math.PI / points.Length;
                if (radius > tol && points.All(p => Math.Abs((p - centroid).Length - radius) <= tol) &&
                    angles.Select((angle, i) => Math.Abs((angle - angles[0] - i * step) * radius)).All(error => error <= tol))
                {
                    kind = "uniform_circular_group";
                    dimensions.Add(("pitch_radius", radius)); dimensions.Add(("step_degrees", 360d / points.Length));
                }
            }
            yield return Row("repetitions", kind, "derived",
                "Full two-ring cylindrical bands share radius, parallel direction, span and mid-plane. The first point is the group center. Adjoining features and material sides are not compared.",
                ids, [], [centroid, .. points], [n, u], dimensions.ToArray());

            // Check the bisector of one pair and the radial plane through
            // the first station. Neither axis alignment nor global symmetry is assumed.
            var testNormals = new List<RecognitionPoint> { u };
            var radial = n.Cross(origin - centroid);
            if (radial.Length > tol && !Parallel(u, radial.Unit)) testNormals.Add(radial.Unit);
            foreach (var normal in testNormals)
            {
                bool valid = true; int swapped = 0; double maximum = 0;
                var used = new HashSet<int>();
                for (int i = 0; i < points.Length; i++)
                {
                    var p = points[i]; var reflected = p - normal * (2 * (p - centroid).Dot(normal));
                    int index = -1;
                    for (int j = 0; j < points.Length; j++)
                    {
                        check(); double error = (reflected - points[j]).Length;
                        if (error > tol) continue;
                        if (index != -1) { valid = false; break; }
                        index = j; maximum = Math.Max(maximum, error);
                    }
                    if (!valid || index < 0 || !used.Add(index)) { valid = false; break; }
                    if (index != i) swapped++;
                }
                if (valid && swapped > 0) yield return Row("symmetry", "band_reflection_plane", "candidate",
                    "Reflection through the reported plane bijectively matches these cylindrical band centers. No claim is made for other geometry.",
                    ids, [], [centroid], [normal], ("matched_pairs", swapped / 2), ("fixed_centers", points.Length - swapped), ("max_residual", maximum));
            }
        }
    }

    private IEnumerable<RecognitionFinding> Quality(SolidRecognitionQuery query)
    {
        foreach (var edge in edges.Values)
        {
            check(); bool small = edge.Length <= tol || edge.Length < query.MinimumEdgeLength;
            if (small) yield return Row("quality", edge.Length <= tol ? "edge_at_tolerance" : "short_edge", "derived",
                "Actual curve length in drawing units. A small edge alone does not establish an invalid solid.",
                owners[edge.Id].ToArray(), [edge.Id], edge.Kind == "circle" ? [edge.Center] : [edge.A, edge.B], [],
                ("length", edge.Length!.Value), ("threshold", edge.Length <= tol ? tol : query.MinimumEdgeLength!.Value));
            if (edge.Length == null && query.MinimumEdgeLength != null)
                yield return Row("quality", "edge_length_unavailable", "unresolved", "No supported finite analytic length for this edge.",
                    owners[edge.Id].ToArray(), [edge.Id], [], []);
            if (owners[edge.Id].Count != 2)
                yield return Row("quality", "edge_incidence", "derived", "Distinct adjacent face count differs from two. Periodic seams are possible.",
                    owners[edge.Id].ToArray(), [edge.Id], [], [], ("adjacent_faces", owners[edge.Id].Count));
        }
        foreach (var f in faces.Values)
        {
            check();
            if (!areas.TryGetValue(f.Id, out double area))
            {
                if (query.MinimumFaceArea != null || f.Reason != null)
                    yield return Row("quality", "face_area_unavailable", "unresolved",
                        f.Reason ?? "No complete line/arc/circle planar trim or two-ring cylindrical band was available.",
                        [f.Id], [], [], []);
                continue;
            }
            if (area <= tol * tol || area < query.MinimumFaceArea)
                yield return Row("quality", area <= tol * tol ? "face_at_tolerance" : "small_face", "derived",
                    "Area integrates a complete planar trim or a full cylindrical band. The native face-area getter was not used.",
                    [f.Id], [], [f.Origin], [f.Direction], ("area", area), ("threshold", area <= tol * tol ? tol * tol : query.MinimumFaceArea!.Value));
        }
    }

    private IEnumerable<RecognitionFinding> Adjacency()
    {
        foreach (var edge in edges.Values)
        {
            check(); var pair = owners[edge.Id];
            if (pair.Count != 2) continue;
            var a = faces[pair[0]]; var b = faces[pair[1]];
            if (a.Kind == "cylinder" && b.Kind == "plane") (a, b) = (b, a);
            string kind = "shared_edge", confidence = "native_incidence";
            string basis = "Both native face loops contain this exact edge. No smoothness is inferred.";
            var dimensions = new List<(string, double)>();
            if (a.Kind == "plane" && b.Kind == "plane")
            {
                double angle = Math.Atan2(a.Direction.Cross(b.Direction).Length, a.Direction.Dot(b.Direction)) * 180 / Math.PI;
                dimensions.Add(("normal_angle_degrees", angle));
                kind = Parallel(a.Direction, b.Direction) && a.Direction.Dot(b.Direction) > 0 ? "coplanar_joint" :
                    Perpendicular(a.Direction, b.Direction) ? "perpendicular_joint" : "planar_joint";
                confidence = "derived"; basis = "Angle between oriented support normals along a shared edge.";
            }
            else if (a.Kind == "plane" && b.Kind == "cylinder" && edge.Kind is "circle" or "arc" &&
                Parallel(a.Direction, b.Direction) && (edge.Center - b.Origin).Cross(b.Direction).Length <= tol &&
                Math.Abs(edge.Radius - b.Radius) <= tol)
            {
                kind = "cylinder_rim"; confidence = "derived";
                basis = "A transverse planar face meets a cylindrical wall. Inspect the rim and material side before using it as a seat.";
                dimensions.Add(("diameter", 2 * b.Radius));
            }
            else if (edge.Kind == "line" && edge.Length > tol && b.Kind == "cylinder" &&
                Parallel((edge.B - edge.A).Unit, b.Direction) && a.Kind is "plane" or "cylinder")
            {
                RecognitionPoint Radial(RecognitionFace c) => edge.A - c.Origin - c.Direction * ((edge.A - c.Origin).Dot(c.Direction));
                var ra = a.Kind == "plane" ? a.Direction : Radial(a); var rb = Radial(b);
                if ((a.Kind == "plane" || Parallel(a.Direction, b.Direction) && Math.Abs(ra.Length - a.Radius) <= tol) &&
                    Math.Abs(rb.Length - b.Radius) <= tol && Parallel(ra.Unit, rb.Unit))
                {
                    kind = "tangent_generator"; confidence = "derived";
                    basis = "Analytic normals are parallel along the shared straight cylinder generator. Curvature continuity is not evaluated.";
                }
            }
            yield return Row("adjacency", kind, confidence, basis, [a.Id, b.Id], [edge.Id],
                edge.Kind == "line" ? [edge.A, edge.B] : edge.Kind is "arc" or "circle" ? [edge.Center] : [], [], dimensions.ToArray());
        }
    }
}
