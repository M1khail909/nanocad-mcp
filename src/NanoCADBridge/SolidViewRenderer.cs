using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;
using Brep = Teigha.BoundaryRepresentation.Brep;
using Edge = Teigha.BoundaryRepresentation.Edge;

namespace NanoCADBridge;

// Read transient native edges or section curves only. This path never calls
// Wblock, creates an editor view, changes visibility or opens an object for write.
internal static class SolidViewRenderer
{
    internal static byte[] Read(Database db, SolidInspectionView view, int maxEdge, Action check, out object observation)
    {
        using var tx = db.TransactionManager.StartOpenCloseTransaction();
        var scene = new InspectionProjection(view, maxEdge, check);
        var members = new List<object>();
        var plane = view.Frame;
        var origin = new Point3d(plane.Origin.X, plane.Origin.Y, plane.Origin.Z);
        var x = new Vector3d(plane.XAxis.X, plane.XAxis.Y, plane.XAxis.Z);
        var y = new Vector3d(plane.YAxis.X, plane.YAxis.Y, plane.YAxis.Z);
        Point2 Project(Point3d point) => new((point - origin).DotProduct(x), (point - origin).DotProduct(y));

        foreach (var handle in view.Handles.Concat(view.Context))
        {
            check();
            bool context = members.Count >= view.Handles.Length;
            var id = CadStructureWriter.Find(db, handle);
            if (id.IsErased || id.IsEffectivelyErased || tx.GetObject(id, OpenMode.ForRead) is not Solid3d solid ||
                solid.GetType() != typeof(Solid3d) || solid.OwnerId != db.CurrentSpaceId)
                throw new DomainException("OUT_OF_SCOPE", "Select current top-level Model Space Solid3d objects.");
            var paths = new List<Point2[]>();
            void ReadCurve(Curve curve)
            {
                check();
                if (!curve.ObjectId.IsNull)
                    throw new DomainException("OBJECT_IDENTITY_MISMATCH", "Expected a detached boundary curve.");
                double first = curve.StartParam, last = curve.EndParam;
                if (!double.IsFinite(first) || !double.IsFinite(last) || last <= first)
                    throw new DomainException("SECTION_BOUNDARY_UNAVAILABLE", "A boundary has no finite parameter interval.");
                var path = scene.Trace(t => Project(curve.GetPointAtParameter(t)), first, last, curve is Line);
                if (curve.Closed) path[^1] = path[0];
                paths.Add(path);
            }
            string status = "edges";
            if (view.Section)
            {
                using var section = CadPlanarSection.Open(solid, plane, check);
                status = section.Status;
                if (section.Region != null)
                {
                    foreach (var curve in section.BoundaryCurves()) ReadCurve(curve);
                    if (paths.Count == 0) throw new DomainException("SECTION_BOUNDARY_UNAVAILABLE", "The native region has no readable edges.");
                }
            }
            else
            {
                using var brep = new Brep(solid);
                if (brep.IsNull) throw new DomainException("OBJECT_READ_FAILED", "The selected B-rep is unavailable.");
                foreach (Edge edge in brep.Edges)
                    using (edge)
                    {
                        check();
                        var path = edge.SubentityPath;
                        var owner = path.GetObjectIds();
                        if (path.IsNull || owner.Length != 1 || (!owner[0].IsNull && owner[0] != id) ||
                            path.SubentId.Type != SubentityType.Edge || path.SubentId.IndexPtr.ToInt64() <= 0)
                            throw new DomainException("SUBENTITY_IDENTITY_UNAVAILABLE", "An edge is outside the selected solid.");
                        using var copy = solid.CopyEdge(path.SubentId);
                        if (copy is not Curve curve || !curve.ObjectId.IsNull)
                            throw new DomainException("SUBENTITY_IDENTITY_UNAVAILABLE", "Could not obtain a bounded edge curve.");
                        ReadCurve(curve);
                    }
                if (paths.Count == 0) status = "no_brep_edges";
            }
            scene.Add(paths, context, Tolerance.Global.EqualPoint);
            members.Add(new { handle, context, status, curves = paths.Count });
        }
        var png = scene.Render(out var window, out var filled);
        double[] Vector(Point3 p) => [p.X, p.Y, p.Z];
        observation = new
        {
            mode = view.Section ? "section" : "edges",
            members,
            window,
            origin = Vector(plane.Origin),
            x_axis = Vector(plane.XAxis),
            y_axis = Vector(plane.YAxis),
            normal = Vector(DrawingWorkplane.Normal(plane)),
            units = db.Insunits.ToString(),
            section_fill = filled,
            hidden_line_removal = false,
            scope = view.Section ? "Native cuts on the specified plane. Verify hidden details with solid_section or section_scan." :
                "All selected native edges, including hidden edges. Smooth silhouettes without an edge are absent. Use ordinary inspection shading to check shape."
        };
        return png;
    }
}
