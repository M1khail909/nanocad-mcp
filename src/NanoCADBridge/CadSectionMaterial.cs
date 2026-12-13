using System.Text.Json;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;
using Edge = NanoCAD.Contracts.SectionCoverage.Edge;
using G = Multicad.Geometry;

namespace NanoCADBridge;

internal static class CadSectionMaterial
{
    private const string Scope = "One local solid in an unbroken root section. Areas in squared drawing units. Polygons and seams in paper WCS. Checks projected hatch boundaries and only explicitly selected independent paper hatches. Confirm the actual graphics with capture_view.";

    internal static object Read(SectionMaterialRequest request, DrawingView view, JsonElement row, BlockTableRecord paper,
        Transaction tx, CancellationToken cancellation)
    {
        object Unknown(string reason) => new { view_handle = request.View, status = "unavailable", reason, scope = Scope };
        try { return Compare(request, view, row, paper, tx, cancellation); }
        catch (DomainException e) when (e.Error.code is "SECTION_UNAVAILABLE" or "SECTION_BOUNDARY_UNAVAILABLE" or "SKETCH_GEOMETRY_UNAVAILABLE")
        {
            return Unknown(e.Error.message);
        }
        catch (Teigha.Runtime.Exception e) { return Unknown("Native geometry unavailable: " + e.ErrorStatus); }
    }

    private static DomainException Unavailable(string reason) => new("SECTION_UNAVAILABLE", reason);
    private static Point2 Paper(G.Point3d p) => new(p.X, p.Y);

    private static object Compare(SectionMaterialRequest request, DrawingView view, JsonElement row, BlockTableRecord paper,
        Transaction tx, CancellationToken cancellation)
    {
        void Check() => cancellation.ThrowIfCancellationRequested();
        var budget = new SerializedCapacity357(Wire.PayloadBudget - 8192, Check);
        if (!view.IsBasedOnSection || !view.IsRootSectionView || view.SectionID.IsNull || !view.ParentViewID.IsNull ||
            view.IsSuppressed || view.PreviewMode || view.Status.ToString() != "Ok" || !view.EnableAutoUpdate ||
            view.IsSlice || view.DependsOnSlice || view.Attached2dBreaks is not { Length: 0 } ||
            view.AttachedLocalCuts is not { Length: 0 } || !view.OuterCutSketch.IsNull)
            throw Unavailable("Select a healthy auto-updating section without clipping or breaks.");
        if (!view.ShowHatches) throw Unavailable("Section hatches are switched off.");
        var section = row.GetProperty("section");
        var ids = row.GetProperty("top_source_ids");
        var sources = row.GetProperty("source_refs");
        if (section.GetProperty("state").GetString() != "Plane" || section.GetProperty("status").GetString() != "Ok" ||
            section.GetProperty("live_section_enabled").GetBoolean() || section.GetProperty("depth").GetDouble() != 0 ||
            ids.ValueKind != JsonValueKind.Array || ids.GetArrayLength() != 1 ||
            sources.ValueKind != JsonValueKind.Array || sources.GetArrayLength() != 1)
            throw Unavailable("The section must cut a single verified local solid with an unrestricted planar cut.");
        var sliced = view.GetSliced3dEntsIds();
        if (sliced == null || !sliced.Select(i => i.ToString()).SequenceEqual(new[] { ids[0].GetString() }))
            throw Unavailable("The selected source is not the unique sliced body.");
        var source = sources[0].GetProperty("handle").GetString()!;
        var db = paper.Database;
        var table = (BlockTable)tx.GetObject(db.BlockTableId, OpenMode.ForRead);
        if (tx.GetObject(CadStructureWriter.Find(db, source), OpenMode.ForRead) is not Solid3d body ||
            body.OwnerId != table[BlockTableRecord.ModelSpace] || body.GetType() != typeof(Solid3d))
            throw Unavailable("The view source is not a current local Model Space solid.");

        // SDK 3DCore.h getWorldToViewTransform: local coordinates use the projection
        // basis with the center of the intersected sources. DScale is the denominator.
        using var vp = view.ViewPlane;
        double scale = view.DbEntity.DScale, tol = Tolerance.Global.EqualPoint;
        if (!(scale > 0) || !double.IsFinite(scale) || view.DbEntity.Scale != 1 ||
            !Same(vp.DirU, Vector3d.XAxis) || !Same(vp.DirV, Vector3d.YAxis) || Math.Abs(vp.Origin.Z) > tol)
            throw Unavailable("Use a section aligned with the paper axes and unit design scale.");
        using var projection = view.ProjPlane;
        var u = Vector(projection.DirU);
        var v = Vector(projection.DirV);
        var center = view.CenterPointOf3dEnts;
        var c = new Point3d(center.X, center.Y, center.Z);
        Point2 Project(Point3d p) => new(vp.Origin.X + (p - c).DotProduct(u) / scale, vp.Origin.Y + (p - c).DotProduct(v) / scale);
        Point3 Axis(Vector3d axis) => new(axis.X, axis.Y, axis.Z);
        var front = section.GetProperty("front_section_line");
        var path = (front.GetArrayLength() == 0 ? section.GetProperty("vertices") : front).EnumerateArray()
            .Select(a => new Point3d(a[0].GetDouble(), a[1].GetDouble(), a[2].GetDouble())).ToArray();
        if (path.Length < 2 || path.Length % 2 != 0) throw Unavailable("Incomplete section path.");
        var hatches = new List<Edge>();
        var lines = new List<Edge>();
        int count = CollectProjection(view, hatches, lines, Check);
        int group = count;
        foreach (var handle in request.PaperHatches)
        {
            Check();
            if (tx.GetObject(CadStructureWriter.Find(db, handle), OpenMode.ForRead) is not Hatch hatch || hatch.OwnerId != paper.ObjectId)
                throw new DomainException("OUT_OF_SCOPE", "An additional hatch must belong to this paper layout.", false, new { handle });
            var layer = (LayerTableRecord)tx.GetObject(hatch.LayerId, OpenMode.ForRead);
            if (!hatch.Normal.IsEqualTo(Vector3d.ZAxis) || Math.Abs(hatch.Elevation) > tol || hatch.HatchStyle != HatchStyle.Normal ||
                hatch.NumberOfLoops == 0 || !hatch.Visible || layer.IsOff || layer.IsFrozen)
                throw Unavailable("Additional hatches must have visible, normal planar loops on the selected paper sheet.");
            for (int i = 0; i < hatch.NumberOfLoops; i++)
            {
                var boundary = HatchLoopGeometry.Read(hatch.GetLoopAt(i), cancellation);
                if (!boundary.Complete || boundary.Vertices.Length < 3 || boundary.Vertices.Any(a => a.bulge != 0))
                    throw Unavailable("Additional paper hatches require complete linear contours.");
                var vertices = boundary.Vertices.Select(a => new Point2(a.point_ocs[0], a.point_ocs[1])).ToArray();
                for (int j = 0; j < vertices.Length; j++)
                    hatches.Add(new(vertices[j], vertices[(j + 1) % vertices.Length], group));
            }
            group++;
        }
        var legs = new List<(int Index, double Left, double Right, SectionCoverage.Report Coverage)>();
        var extents = body.GeometricExtents;
        var envelope = new List<double>();
        foreach (double x in new[] { extents.MinPoint.X, extents.MaxPoint.X })
            foreach (double y in new[] { extents.MinPoint.Y, extents.MaxPoint.Y })
                foreach (double z in new[] { extents.MinPoint.Z, extents.MaxPoint.Z })
                    envelope.Add(Project(new(x, y, z)).X);
        double first = Math.Min(Project(path[0]).X, Project(path[^1]).X), last = Math.Max(Project(path[0]).X, Project(path[^1]).X);
        if (first > envelope.Min() + tol || last < envelope.Max() - tol)
            throw Unavailable("The section path does not span the projected body envelope.");
        // Beyond either end of the path the verified body envelope is empty.
        // Assign any overhanging hatch to the adjoining outer leg as excess.
        double outerLeft = hatches.Count == 0 ? first : Math.Min(first, hatches.Min(h => h.Left));
        double outerRight = hatches.Count == 0 ? last : Math.Max(last, hatches.Max(h => h.Right));
        for (int i = 0; i < path.Length; i += 2)
        {
            Check();
            var origin = path[i];
            var delta = path[i + 1] - origin;
            double x = Project(origin).X, end = Project(path[i + 1]).X;
            if (delta.Length <= tol || !delta.IsParallelTo(u) ||
                (i > 0 && !(origin - path[i - 1]).IsParallelTo(u.CrossProduct(v))))
                throw Unavailable("Only parallel advancing legs separated by offsets normal to the projection plane are supported.");
            var frame = new SketchPlaneSpec(new(origin.X, origin.Y, origin.Z), Axis(u), Axis(v));
            using var cut = CadPlanarSection.Open(body, frame, Check);
            if (cut.Status is not ("area" or "outside")) throw Unavailable("A leg has a tangential or uncertain material section.");
            var edges = new List<Edge>();
            foreach (var curve in cut.BoundaryCurves())
            {
                Check();
                if (curve is not Line line) throw Unavailable("A section loop is curved. Inspect the actual cut before assessing its hatch.");
                edges.Add(new(Project(line.StartPoint), Project(line.EndPoint)));
            }
            double lo = Math.Min(x, end), hi = Math.Max(x, end);
            if (lo == first) lo = outerLeft;
            if (hi == last) hi = outerRight;
            var result = SectionCoverage.Measure(edges.Concat(hatches), lo, hi, tol, Check, budget);
            legs.Add((i / 2, lo, hi, result));
        }
        legs.Sort((a, b) => a.Left.CompareTo(b.Left));
        var seams = new List<object>();
        for (int i = 1; i < legs.Count; i++)
        {
            Check();
            var left = legs[i - 1]; var right = legs[i];
            if (Math.Abs(left.Right - right.Left) > tol) throw Unavailable("The projected legs overlap or leave a gap.");
            foreach (var line in lines)
            {
                Check();
                if (Math.Abs(line.A.X - right.Left) > tol || Math.Abs(line.B.X - right.Left) > tol) continue;
                foreach (var band in SectionCoverage.ThroughMaterial(left.Coverage.Right, right.Coverage.Left, line, tol))
                {
                    var seam = new { x = right.Left, y_from = band.Low, y_to = band.High };
                    budget.Add(seam);
                    seams.Add(seam);
                }
            }
        }
        double areaScale = scale * scale;
        double material = legs.Sum(l => l.Coverage.Material) * areaScale;
        if (!(material > 0)) throw Unavailable("No positive projected material area could be verified.");
        double missing = legs.Sum(l => l.Coverage.Missing) * areaScale;
        double excess = legs.Sum(l => l.Coverage.Excess) * areaScale;
        return new
        {
            view_handle = request.View,
            source_handle = source,
            scope = Scope,
            model_scale = scale,
            projected_hatches = count,
            paper_hatch_handles = request.PaperHatches,
            status = missing > 0 || excess > 0 || seams.Count > 0 ? "review" : "covered",
            material_area = material,
            missing_area = missing,
            excess_area = excess,
            possible_seams = seams,
            legs = legs.Select(l => new
            {
                leg_index = l.Index,
                paper_x = new[] { l.Left, l.Right },
                material_area = l.Coverage.Material * areaScale,
                missing_area = l.Coverage.Missing * areaScale,
                excess_area = l.Coverage.Excess * areaScale,
                regions = l.Coverage.Regions.Select(r => r with { area = r.area * areaScale }).ToArray()
            }).ToArray()
        };
    }

    private static Vector3d Vector(G.Vector3d d) => new(d.X, d.Y, d.Z);
    private static bool Same(G.Vector3d a, Vector3d b) => (Vector(a) - b).Length <= Tolerance.Global.EqualVector;

    private static int CollectProjection(DrawingView view, List<Edge> hatches, List<Edge> lines, Action check)
    {
        var items = view.GetViewGeometry(true, 0) ?? throw Unavailable("The projected geometry is unavailable.");
        int group = 0;
        try
        {
            foreach (var item in items)
            {
                check();
                if (item == null) throw Unavailable("A projection element is missing.");
                if (item.GeometryType == G.EntityGeomType.kLine)
                {
                    using var edge = item.LineSeg;
                    lines.Add(new(Paper(edge.StartPoint), Paper(edge.EndPoint)));
                }
                if (item.GeometryType != G.EntityGeomType.kHatch) continue;
                using var hatch = item.HatchGeom;
                var contours = hatch.Contours ?? throw Unavailable("Projected hatch contours are missing.");
                try
                {
                    if (contours.Count == 0) throw Unavailable("The projected hatch has no contours.");
                    foreach (var loop in contours)
                    {
                        if (loop == null || !loop.ClosedLogically) throw Unavailable("A projected hatch contour is open.");
                        using var segments = loop.Segments;
                        if (segments.Count < 3) throw Unavailable("A projected contour is incomplete.");
                        for (uint k = 0; k < segments.Count; k++)
                        {
                            check();
                            if (segments.SegType(k) != G.SegPlType.sgLine) throw Unavailable("Curved hatch contours require a separate geometry assessment.");
                            using var edge = segments.GetLineSegAt(k);
                            hatches.Add(new(Paper(edge.StartPoint), Paper(edge.EndPoint), group));
                        }
                    }
                }
                finally { foreach (var loop in contours.Distinct(ReferenceEqualityComparer.Instance)) (loop as IDisposable)?.Dispose(); }
                group++;
            }
            return group;
        }
        finally { foreach (var item in items.Distinct(ReferenceEqualityComparer.Instance)) (item as IDisposable)?.Dispose(); }
    }
}
