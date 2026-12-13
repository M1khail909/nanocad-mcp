using System.Text.Json;

namespace NanoCAD.Contracts;

// These are detached measurements of one validated B-rep. No native object,
// persistent ID or editable feature is reconstructed from a coordinate.
public readonly record struct RecognitionPoint(double X, double Y, double Z)
{
    public static RecognitionPoint operator +(RecognitionPoint a, RecognitionPoint b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static RecognitionPoint operator -(RecognitionPoint a, RecognitionPoint b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static RecognitionPoint operator *(RecognitionPoint a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    public double Dot(RecognitionPoint b) => X * b.X + Y * b.Y + Z * b.Z;
    public RecognitionPoint Cross(RecognitionPoint b) => new(Y * b.Z - Z * b.Y, Z * b.X - X * b.Z, X * b.Y - Y * b.X);
    public double Length => Math.Sqrt(Dot(this));
    public RecognitionPoint Unit => Length > 0 ? this * (1 / Length) : default;
    public double[] Coordinates => [X, Y, Z];
}
public sealed record RecognitionEdge(string Id, string Kind, double? Length, RecognitionPoint A = default,
    RecognitionPoint B = default, RecognitionPoint Center = default, double Radius = 0, RecognitionPoint Midpoint = default,
    RecognitionPoint Axis = default);
public sealed record RecognitionFace(string Id, string Kind, RecognitionPoint Origin, RecognitionPoint Direction,
    double Radius, string[][] Loops, string? Reason = null);
public sealed record RecognitionFinding(string category, string kind, string confidence, string evidence, string[] face_ids,
    string[] edge_ids, double[][] points_wcs, double[][] directions_wcs, Dictionary<string, double> measurements);
public sealed record RecognitionCoverage(int faces, int edges, int planes, int cylinders, int other_surfaces,
    int unmeasured_edge_lengths, int unmeasured_face_areas, int unsupported_plane_boundaries, int non_pair_edges);

public sealed partial class SolidRecognition
{
    private sealed record Contour(string[] Edges, RecognitionPoint[] Vertices, double Area,
        string Shape, RecognitionPoint Center, RecognitionPoint Along, double Length, double Width);
    private sealed record PlaneData(RecognitionFace Face, Contour[] Loops, double? Area)
    {
        internal Contour? Outer => Loops.FirstOrDefault();
    }
    private readonly Dictionary<string, RecognitionEdge> edges;
    private readonly Dictionary<string, RecognitionFace> faces;
    private readonly Dictionary<string, List<string>> owners = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PlaneData> planes = new(StringComparer.Ordinal);
    private readonly RecognitionFace[] cylinders;
    private readonly Dictionary<string, double> areas = new(StringComparer.Ordinal);
    private readonly double tol, angular;
    private readonly Action check;
    public RecognitionCoverage Coverage { get; }
    public SolidRecognition(IEnumerable<RecognitionFace> observedFaces, IEnumerable<RecognitionEdge> observedEdges,
        double pointTolerance, double vectorTolerance, Action cancel)
    {
        check = cancel; tol = pointTolerance; angular = vectorTolerance;
        if (!(tol > 0) || !(angular > 0) || !double.IsFinite(tol + angular)) throw new ArgumentOutOfRangeException(nameof(pointTolerance));
        faces = observedFaces.OrderBy(x => x.Id, StringComparer.Ordinal).ToDictionary(x => x.Id, StringComparer.Ordinal);
        edges = observedEdges.OrderBy(x => x.Id, StringComparer.Ordinal).ToDictionary(x => x.Id, StringComparer.Ordinal);
        foreach (string id in edges.Keys) owners.Add(id, []);
        cylinders = faces.Values.Where(x => x.Kind == "cylinder").ToArray();
        foreach (var f in faces.Values)
        {
            check();
            foreach (string edge in f.Loops.SelectMany(loop => loop).Distinct(StringComparer.Ordinal))
            {
                check();
                if (!owners.TryGetValue(edge, out var ids)) throw new DomainException("SUBENTITY_IDENTITY_UNAVAILABLE",
                    "Recognition found a foreign face boundary edge.");
                ids.Add(f.Id);
            }
            if (f.Kind != "plane") continue;
            var loops = f.Loops.Select(loop => Boundary(f, loop)).OfType<Contour>().OrderByDescending(x => x.Area).ToArray();
            // A connected trimmed planar face has one outer loop. Never infer
            // its net area or a rim from a partial set of measured loops.
            if (loops.Length != f.Loops.Length) loops = [];
            double? area = null;
            if (loops.Length > 0)
            {
                double net = loops[0].Area - loops.Skip(1).Sum(x => x.Area);
                if (net >= 0 && double.IsFinite(net)) { areas[f.Id] = net; area = net; }
                else loops = [];
            }
            planes.Add(f.Id, new(f, loops, area));
        }
        foreach (var cylinder in cylinders)
            if (Band(cylinder) is { } band) areas[cylinder.Id] = 2 * Math.PI * cylinder.Radius * band.Length;
        Coverage = new(faces.Count, edges.Count, planes.Count, cylinders.Length, faces.Count - planes.Count - cylinders.Length,
            edges.Values.Count(x => x.Length == null), faces.Count - areas.Count, planes.Values.Count(x => x.Outer == null),
            owners.Values.Count(ids => ids.Count != 2));
    }
    private bool Near(RecognitionPoint a, RecognitionPoint b) => (a - b).Length <= tol;
    private bool Parallel(RecognitionPoint a, RecognitionPoint b) => a.Cross(b).Length <= angular;
    private bool Perpendicular(RecognitionPoint a, RecognitionPoint b) => Math.Abs(a.Dot(b)) <= angular;
    private string? Other(string edge, string face)
    {
        var pair = owners[edge];
        return pair.Count != 2 ? null : pair[0] == face ? pair[1] : pair[1] == face ? pair[0] : null;
    }

    private Contour? Boundary(RecognitionFace face, string[] ids)
    {
        check();
        if (ids.Length == 0 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) return null;
        var list = ids.Select(id => edges[id]).ToArray();
        var n = face.Direction;
        bool On(RecognitionPoint p) => Math.Abs((p - face.Origin).Dot(n)) <= tol;
        var circle = list[0];
        if (circle.Radius > 0 && On(circle.Center) && CompleteRing(list, n))
            return new(ids, [], Math.PI * circle.Radius * circle.Radius, "circle", circle.Center, default, 2 * circle.Radius, 2 * circle.Radius);
        if (list.Any(x => x.Kind is not ("line" or "arc") || !On(x.A) || !On(x.B))) return null;
        var v = new RecognitionPoint[list.Length];
        bool Chain(RecognitionPoint start)
        {
            var p = start;
            for (int i = 0; i < list.Length; i++)
            {
                check(); var edge = list[i]; v[i] = p;
                if (Near(p, edge.A)) p = edge.B;
                else if (Near(p, edge.B)) p = edge.A;
                else return false;
            }
            return Near(p, start);
        }
        if (!Chain(list[0].A) && !Chain(list[0].B)) return null;
        // Integrate the oriented line/arc loop in a translated frame. Subtract
        // the chord triangle when adding each directed circular segment.
        double area = 0;
        for (int i = 0; i < v.Length; i++)
        {
            var e = list[i]; var a = v[i]; var b = v[(i + 1) % v.Length];
            area += (a - v[0]).Cross(b - v[0]).Dot(n) / 2;
            if (e.Kind != "arc") continue;
            if (e.Length is not double length || e.Radius <= 0 || !On(e.Midpoint) || !On(e.Center) || !Parallel(n, e.Axis)) return null;
            double angle = length / e.Radius;
            double sign = Math.Sign((e.Midpoint - a).Cross(b - a).Dot(n));
            if (angle <= 0 || angle > 2 * Math.PI + angular || sign == 0) return null;
            area += sign * e.Radius * e.Radius * (angle - Math.Sin(angle)) / 2;
        }
        if (!double.IsFinite(area)) return null;
        area = Math.Abs(area);
        if (v.Length == 4 && list.All(x => x.Kind == "line"))
        {
            var u = v[1] - v[0]; var w = v[2] - v[1];
            if (u.Length > tol && w.Length > tol && Perpendicular(u.Unit, w.Unit) &&
                Near(v[0] + w, v[3]) && Near(v[3] + u, v[2]))
                return new(ids, v, area, "rectangle", v[0] + (v[2] - v[0]) * .5, (u.Length >= w.Length ? u : w).Unit,
                    Math.Max(u.Length, w.Length), Math.Min(u.Length, w.Length));
        }
        if (v.Length == 4 && list.Count(x => x.Kind == "arc") == 2)
        {
            int i = Array.FindIndex(list, x => x.Kind == "arc");
            var a = list[i]; var b = list[(i + 2) % 4]; var d = b.Center - a.Center;
            if (b.Kind == "arc" && d.Length > tol && Math.Abs(a.Radius - b.Radius) <= tol &&
                Math.Abs(a.Length!.Value - Math.PI * a.Radius) <= tol && Math.Abs(b.Length!.Value - Math.PI * b.Radius) <= tol &&
                Near(a.Midpoint, a.Center - d.Unit * a.Radius) && Near(b.Midpoint, b.Center + d.Unit * b.Radius) &&
                list.Where(e => e.Kind == "line").All(e => Math.Abs((e.B - e.A).Length - d.Length) <= tol && Parallel((e.B - e.A).Unit, d.Unit)))
                return new(ids, v, area, "obround", a.Center + d * .5, d.Unit, d.Length + 2 * a.Radius, 2 * a.Radius);
        }
        return new(ids, v, area, "profile", v[0], default, 0, 0);
    }

    private static RecognitionFinding Row(string category, string kind, string confidence, string evidence, string[] faceIds,
        string[] edgeIds, RecognitionPoint[] points, RecognitionPoint[] directions, params (string Key, double Value)[] values) =>
        new(category, kind, confidence, evidence, faceIds, edgeIds, points.Select(p => p.Coordinates).ToArray(),
            directions.Select(d => d.Coordinates).ToArray(), values.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal));

    public IEnumerable<RecognitionFinding> Findings(SolidRecognitionQuery query)
    {
        bool Want(string group) => query.Category == "all" || query.Category == group;
        if (query.FaceId != null && !faces.ContainsKey(query.FaceId))
            throw new DomainException("SUBENTITY_NOT_FOUND", "The requested recognition face is absent from this B-rep.");
        IEnumerable<RecognitionFinding> Rows()
        {
            if (Want("pockets") || Want("slots") || Want("ribs"))
                foreach (var row in Profiles()) yield return row;
            if (Want("steps") || Want("slots") || Want("ribs"))
                foreach (var row in Steps()) yield return row;
            if (Want("axes") || Want("repetitions") || Want("symmetry"))
                foreach (var row in Patterns()) yield return row;
            if (Want("datums"))
                foreach (var row in Datums()) yield return row;
            if (Want("quality"))
                foreach (var row in Quality(query)) yield return row;
            if (Want("walls"))
                foreach (var row in Walls()) yield return row;
            if (Want("adjacency"))
                foreach (var row in Adjacency()) yield return row;
        }
        foreach (var row in Rows())
        {
            check();
            if (Want(row.category) && (query.FaceId == null || row.face_ids.Contains(query.FaceId))) yield return row;
        }
    }

    public object Page(SolidRecognitionQuery query, EntityRef source, string token, string units,
        Func<RecognitionFinding, RecognitionFinding> measureWall)
    {
        if (query.SnapshotToken != null && query.SnapshotToken != token)
            throw new DomainException("STALE_TOPOLOGY", "Reacquire recognition candidates on the current solid.");
        var rows = new List<RecognitionFinding>();
        int count = 0, bytes = 0; bool full = false;
        foreach (var item in Findings(query))
        {
            if (count++ < query.StartIndex || full || rows.Count == query.PageSize) continue;
            var row = item.category == "walls" ? measureWall(item) : item;
            bytes += JsonSerializer.SerializeToUtf8Bytes(row, Wire.Json).Length + 1;
            if (bytes > Wire.PayloadBudget - 8192)
            {
                if (rows.Count == 0) throw new DomainException("RESPONSE_LIMIT_EXCEEDED", "One recognition item exceeds the transport budget.");
                full = true; continue;
            }
            rows.Add(row);
        }
        if (query.StartIndex > count) throw new DomainException("INVALID_ARGUMENT", "start_index exceeds the available recognition results.");
        int next = query.StartIndex + rows.Count;
        return new
        {
            source_ref = source,
            identity_space = "brep",
            snapshot_token = token,
            coordinate_system = "WCS",
            units,
            recognition_category = query.Category,
            point_tolerance = tol,
            vector_tolerance = angular,
            coverage = Coverage,
            total_matches = count,
            start_index = query.StartIndex,
            next_index = next < count ? (int?)next : null,
            complete = next == count,
            items = rows,
            result_scope = "Measured B-rep geometry and local candidates only. No feature history, machining intent, certified datum, body-wide symmetry or minimum thickness is inferred. Complete means last result page. Reacquire after any change."
        };
    }
}
