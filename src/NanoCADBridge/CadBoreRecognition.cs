using System.Globalization;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;
using Brep = Teigha.BoundaryRepresentation.Brep;
using Face = Teigha.BoundaryRepresentation.Face;
using Edge = Teigha.BoundaryRepresentation.Edge;
using Loop = Teigha.BoundaryRepresentation.BoundaryLoop;

namespace NanoCADBridge;

internal static partial class CadSolidMeasurement409
{
    private sealed record BoreArc(Point3d Center, Vector3d Normal, double Radius, Point3d Start, double Sweep);
    private sealed record BoreEdge(BoreArc? Arc, Extents3d Bounds, bool IsLine);
    private sealed record BoreFace(Face Native, HashSet<string> Edges);
    private sealed record BoreRim(Point3d Center, double Radius, HashSet<string> Edges);
    private sealed record BoreStage(string face_id, double diameter, double start_station, double end_station, double depth);
    private sealed record BoreEnd(string kind, double station, string? face_id, string[] edge_ids);
    private sealed record BoreBranch(string stage_face_id, string face_id, string[] edge_ids, double diameter, double[] axis_origin, double[] axis_direction);
    private sealed record BoreIssue(string stage_face_id, string? neighbor_face_id, string[] edge_ids, string reason);

    internal static object ReadBore(Solid3d body, EntityRef source, string token, string selected, Action check)
    {
        using var brep = new Brep(body);
        Need(!brep.IsNull, "Native B-rep is unavailable.", "OBJECT_READ_FAILED");
        using var graph = new BoreInspection(body, check);
        graph.Index(brep);
        return graph.Read(source, token, selected);
    }

    private sealed class BoreInspection(Solid3d body, Action check) : IDisposable
    {
        private readonly Dictionary<string, BoreFace> faces = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> owners = new(StringComparer.Ordinal);
        private readonly Dictionary<string, BoreEdge> edges = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AnalyticSupport?> supports = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> materialInside = new(StringComparer.Ordinal);
        private readonly double tol = Tolerance.Global.EqualPoint;
        private readonly double angle = Tolerance.Global.EqualVector;

        public void Dispose()
        {
            foreach (var face in faces.Values) face.Native.Dispose();
        }

        public void Index(Brep brep)
        {
            var budget = new ModelInventoryBudget(check);
            foreach (Face face in brep.Faces)
            {
                bool retained = false;
                try
                {
                    check();
                    string id = Identity(face, body, SubentityType.Face);
                    var incident = new HashSet<string>(StringComparer.Ordinal);
                    Need(faces.TryAdd(id, new(face, incident)), "Duplicate B-rep face identity.", "SUBENTITY_IDENTITY_UNAVAILABLE");
                    retained = true;
                    foreach (Loop loop in face.Loops)
                        using (loop)
                            foreach (Edge edge in loop.Edges)
                                using (edge)
                                {
                                    check();
                                    var key = Identity(edge, body, SubentityType.Edge);
                                    if (!incident.Add(key)) continue;
                                    if (!owners.TryGetValue(key, out var adjacent)) owners.Add(key, adjacent = new(StringComparer.Ordinal));
                                    adjacent.Add(id);
                                    budget.Add(key);
                                }
                }
                finally { if (!retained) face.Dispose(); }
            }
        }

        private Curve Copy(string id)
        {
            check();
            var edge = body.CopyEdge(new SubentityId(SubentityType.Edge, new IntPtr(long.Parse(id, CultureInfo.InvariantCulture))));
            if (edge == null || !edge.ObjectId.IsNull || !edge.OwnerId.IsNull || edge.UnmanagedObject == IntPtr.Zero || edge.UnmanagedObject == body.UnmanagedObject)
            {
                if (edge != null) GC.SuppressFinalize(edge);
                throw new DomainException("UNSAFE_NATIVE_CLONE", "B-rep edge did not resolve to a detached curve.");
            }
            if (edge is Curve curve) return curve;
            edge.Dispose();
            throw new DomainException("OBJECT_READ_FAILED", "The B-rep edge is not a curve.");
        }

        private BoreEdge Geometry(string id)
        {
            if (edges.TryGetValue(id, out var value)) return value;
            using var copy = Copy(id);
            BoreArc? arc = copy switch
            {
                Circle c => new(c.Center, c.Normal.GetNormal(), c.Radius, c.StartPoint, Math.Tau),
                Arc a => new(a.Center, a.Normal.GetNormal(), a.Radius, a.StartPoint, a.TotalAngle),
                _ => null
            };
            return edges[id] = new(arc, copy.GeometricExtents, copy is Line);
        }

        private AnalyticSupport? Support(string id)
        {
            if (supports.TryGetValue(id, out var support)) return support;
            using var surface = faces[id].Native.Surface;
            if (surface is Cylinder || surface is ExternalBoundedSurface c && c.IsCylinder)
                support = ReadCylinder(surface, id, check);
            else if (surface is Plane || surface is ExternalBoundedSurface p && p.IsPlane)
            {
                var (origin, normal) = ReadPlane(surface, id, check);
                support = new(origin, normal, null);
            }
            return supports[id] = support;
        }

        private bool Coaxial(AnalyticSupport a, AnalyticSupport b) =>
            a.Direction.CrossProduct(b.Direction).Length <= angle && (a.Origin - b.Origin).CrossProduct(b.Direction).Length <= tol;

        // Only complete native circular boundaries form axial limits or annular shoulders.
        private List<BoreRim> Rims(IEnumerable<string> boundary, AnalyticSupport axis, bool sameRadius)
        {
            var groups = new List<BoreRim>();
            var x = axis.Direction.GetPerpendicularVector().GetNormal();
            var y = axis.Direction.CrossProduct(x);
            foreach (var key in boundary)
            {
                if (Geometry(key).Arc is not { } arc || arc.Normal.CrossProduct(axis.Direction).Length > angle
                    || (arc.Center - axis.Origin).CrossProduct(axis.Direction).Length > tol
                    || sameRadius && Math.Abs(arc.Radius - axis.Diameter!.Value / 2) > tol) continue;
                var group = groups.Find(r => r.Center.DistanceTo(arc.Center) <= tol && Math.Abs(r.Radius - arc.Radius) <= tol);
                if (group == null) groups.Add(group = new(arc.Center, arc.Radius, new(StringComparer.Ordinal)));
                group.Edges.Add(key);
            }
            return groups.Where(g => CylindricalFit.CoversRim(g.Edges.Select(k =>
            {
                var arc = Geometry(k).Arc!;
                var v = arc.Start - arc.Center;
                return (Math.Atan2(v.DotProduct(y), v.DotProduct(x)), Math.CopySign(arc.Sweep, arc.Normal.DotProduct(axis.Direction)));
            }), angle)).ToList();
        }

        private static bool RoleUnavailable(DomainException e) => e.Error.code is "CYLINDER_ROLE_UNAVAILABLE" or "SECTION_UNAVAILABLE"
            or "SECTION_BOUNDARY_UNAVAILABLE" or "NATIVE_CONTAINMENT_MISMATCH";

        private bool IsExternal(string id, AnalyticSupport cylinder, List<BoreRim> rims)
        {
            if (materialInside.TryGetValue(id, out var external)) return external;
            // A section midway between the ends can run through a crossing passage.
            // Place the section within a proven uninterrupted strip beside a complete rim.
            var other = faces[id].Edges.Except(rims.SelectMany(r => r.Edges))
                .Where(k => !(owners[k].Count == 1 && Geometry(k).IsLine)).ToArray();
            foreach (var rim in rims)
            {
                var limits = rims.Where(r => r != rim).Select(r =>
                {
                    double z = (r.Center - rim.Center).DotProduct(cylinder.Direction);
                    return (Low: z, High: z);
                }).ToList();
                foreach (var key in other)
                {
                    var box = Geometry(key).Bounds;
                    var lo = box.MinPoint;
                    var hi = box.MaxPoint;
                    var mid = lo + (hi - lo) * .5;
                    var d = cylinder.Direction;
                    var span = (Math.Abs(d.X) * (hi.X - lo.X) + Math.Abs(d.Y) * (hi.Y - lo.Y) + Math.Abs(d.Z) * (hi.Z - lo.Z)) / 2;
                    var station = (mid - rim.Center).DotProduct(d);
                    limits.Add((station - span, station + span));
                }
                if (limits.Count == 0) continue;
                double near = limits.Min(v => v.Low);
                if (near <= 2 * tol)
                {
                    near = limits.Max(v => v.High);
                    if (near >= -2 * tol) continue;
                }
                var band = new CylinderBand(cylinder, rim.Center, rim.Center + cylinder.Direction * near,
                    cylinder.Direction.GetPerpendicularVector().GetNormal());
                try { return materialInside[id] = MaterialInside(body, band, new(body.Handle.ToString(), id), check); }
                catch (DomainException e) when (RoleUnavailable(e)) { }
            }
            throw new DomainException("CYLINDER_ROLE_UNAVAILABLE", "No uninterrupted circular wall strip resolved the material side of this face.", false, new { face_id = id });
        }

        private string[] Others(string face, IEnumerable<string> boundary) =>
            boundary.SelectMany(k => owners[k]).Where(id => id != face).Distinct().OrderBy(value => value, StringComparer.Ordinal).ToArray();

        private string? AcrossRim(string face, BoreRim rim)
        {
            var all = Others(face, rim.Edges);
            return all.Length == 1 && rim.Edges.All(k => owners[k].SetEquals([face, all[0]])) ? all[0] : null;
        }

        private string FloorOrOpening(string planeId, BoreRim rim)
        {
            var plane = faces[planeId];
            if (plane.Edges.SetEquals(rim.Edges)) return "flat_bottom";
            var first = Geometry(rim.Edges.First()).Arc!;
            var radial = (first.Start - rim.Center).GetNormal();
            var witness = rim.Center + radial * rim.Radius;
            double separation = rim.Radius;
            foreach (var key in plane.Edges.Except(rim.Edges))
            {
                using var curve = Copy(key);
                separation = Math.Min(separation, curve.GetClosestPointTo(witness, false).DistanceTo(witness));
            }
            if (separation / 2 <= tol) return "unresolved";
            string Classify(Point3d p)
            {
                check();
                using var container = plane.Native.GetPointContainment(p, out var native);
                return NanoCAD.Contracts.PointContainment.Classify(native.ToString(), container == null || container.IsNull);
            }
            return Classify(witness - radial * (separation / 2)) == "outside"
                && Classify(witness + radial * (separation / 2)) == "inside" ? "opening" : "unresolved";
        }

        public object Read(EntityRef source, string token, string selected)
        {
            var seed = Support(selected);
            if (seed?.Diameter == null) throw new DomainException("UNSUPPORTED_BORE_FACE", "Select a circular cylindrical wall of the bore.");
            double Station(Point3d center) => Number((center - seed.Origin).DotProduct(seed.Direction));
            var stages = new List<BoreStage>();
            var ends = new List<BoreEnd>();
            var branches = new List<BoreBranch>();
            var issues = new List<BoreIssue>();
            var shoulders = new HashSet<string>(StringComparer.Ordinal);
            var queued = new HashSet<string>(StringComparer.Ordinal) { selected };
            var queue = new Queue<string>();
            queue.Enqueue(selected);
            while (queue.TryDequeue(out var id))
            {
                check();
                var cylinder = Support(id)!;
                var rims = Rims(faces[id].Edges, cylinder, true);
                if (rims.Count != 2)
                {
                    if (id == selected) throw new DomainException("UNSUPPORTED_BORE_TRIM", "Two complete coaxial end rims are required to measure this stage's finite depth.", false, new { face_id = id, complete_rims = rims.Count });
                    issues.Add(new(id, null, [], "The connected wall does not expose two complete end rims."));
                    continue;
                }
                bool external;
                try { external = IsExternal(id, cylinder, rims); }
                catch (DomainException e) when (id != selected && RoleUnavailable(e))
                {
                    issues.Add(new(id, null, [], "The material side of the connected wall is unresolved."));
                    continue;
                }
                if (external)
                {
                    if (id == selected) throw new DomainException("CYLINDER_ROLE_MISMATCH", "The selected cylindrical wall surrounds material, not a bore.");
                    issues.Add(new(id, null, [], "The adjacent coaxial wall surrounds material."));
                    continue;
                }
                var stations = rims.Select(r => Station(r.Center)).OrderBy(value => value).ToArray();
                Need(stations[1] - stations[0] > tol, "The stage rims have no measurable separation.", "DEGENERATE_GEOMETRY");
                stages.Add(new(id, cylinder.Diameter!.Value, stations[0], stations[1], stations[1] - stations[0]));
                foreach (var rim in rims)
                {
                    string? next = AcrossRim(id, rim);
                    var support = next == null ? null : Support(next);
                    string kind = "unresolved";
                    if (next != null && support != null && support.Diameter == null && support.Direction.CrossProduct(seed.Direction).Length <= angle)
                    {
                        var rest = faces[next].Edges.Except(rim.Edges).ToHashSet();
                        var other = Rims(rest, cylinder, false);
                        if (other.Count == 1 && rest.SetEquals(other[0].Edges) && Math.Abs(other[0].Radius - rim.Radius) > tol
                            && AcrossRim(next, other[0]) is { } wall && Support(wall) is { Diameter: not null } continuation && Coaxial(cylinder, continuation))
                        {
                            shoulders.Add(next);
                            if (queued.Add(wall)) queue.Enqueue(wall);
                            continue;
                        }
                        kind = FloorOrOpening(next, rim);
                    }
                    ends.Add(new(kind, Station(rim.Center), next, rim.Edges.OrderBy(value => value, StringComparer.Ordinal).ToArray()));
                }
                var interrupted = faces[id].Edges.Except(rims.SelectMany(r => r.Edges)).ToArray();
                foreach (var neighbor in Others(id, interrupted))
                {
                    string[] shared = interrupted.Where(k => owners[k].Contains(neighbor)).OrderBy(value => value, StringComparer.Ordinal).ToArray();
                    var support = Support(neighbor);
                    if (support?.Diameter is { } diameter && support.Direction.CrossProduct(cylinder.Direction).Length > angle
                        && shared.All(k => owners[k].Count == 2))
                    {
                        var otherRims = Rims(faces[neighbor].Edges, support, true);
                        try
                        {
                            if (!IsExternal(neighbor, support, otherRims))
                            {
                                branches.Add(new(id, neighbor, shared, diameter, Point(support.Origin), Point(support.Direction)));
                                continue;
                            }
                        }
                        catch (DomainException e) when (RoleUnavailable(e)) { }
                    }
                    issues.Add(new(id, neighbor, shared, "The lateral boundary is not a verified intersecting cylindrical passage."));
                }
                foreach (var key in interrupted.Where(k => owners[k].Count == 1 && !Geometry(k).IsLine))
                    issues.Add(new(id, null, [key], "Unpaired boundary on the cylindrical wall."));
            }
            var ordered = stages.OrderBy(s => s.start_station).ToArray();
            var terminals = ends.OrderBy(e => e.station).ToArray();
            bool complete = issues.Count == 0 && terminals.Length == 2 && terminals.All(e => e.kind != "unresolved");
            return new
            {
                source_ref = source,
                identity_space = "brep",
                snapshot_token = token,
                coordinate_system = "WCS",
                selected_face_id = selected,
                axis_origin = Point(seed.Origin),
                axis_direction = Point(seed.Direction),
                stages = ordered,
                shoulder_face_ids = shoulders.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                ends = terminals,
                side_passages = branches,
                unresolved = issues,
                complete,
                form = !complete ? "partial" : terminals.All(e => e.kind == "opening") ? "through"
                    : terminals.Count(e => e.kind == "flat_bottom") == 1 ? "blind" : "enclosed",
                result_scope = "Connected cylindrical stages with complete circular end rims and planar terminations. Depths are in drawing units. Side passages describe shared openings between actual wall faces. Reacquire face IDs after edits."
            };
        }
    }
}
