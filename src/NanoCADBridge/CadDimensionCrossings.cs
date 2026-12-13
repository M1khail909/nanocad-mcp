using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

// Observe the graphics actually stored under DimBlockId. The transaction owns all
// resident wrappers. No explosion, layout generation or dimension recomputation.
internal static class CadDimensionCrossings
{
    private sealed record Label(string Dimension, string Member, DimensionTextRectangle Rect);
    private sealed record Stroke(string Dimension, string Member, Point2 A, Point2? B,
        double Radius = 0, double Start = 0, double Sweep = 0);

    private static bool Unavailable(Exception error) => error is Teigha.Runtime.Exception or
        InvalidOperationException or NotSupportedException or NotImplementedException;
    private static string Code(Exception error) => error is Teigha.Runtime.Exception native
        ? native.ErrorStatus.ToString() : error.GetType().Name;
    private static double[] XY(Point2 p) => [p.X, p.Y];
    private static Point2 Paper(Point3d p)
    {
        if (!double.IsFinite(p.X) || !double.IsFinite(p.Y))
            throw new InvalidOperationException("Nonfinite dimension graphics.");
        return new(p.X, p.Y);
    }

    private static DimensionTextRectangle? Rectangle(Entity entity, out string source)
    {
        if (entity is MText m)
        {
            try
            {
                using var points = m.GetBoundingPoints();
                if (points != null && points.Count == 4)
                {
                    var corners = Enumerable.Range(0, 4).Select(i => Paper(points[i])).ToArray();
                    var direction = m.Direction;
                    if (DimensionTextRectangle.Create(corners, new(direction.X, direction.Y)) is { } rect)
                    {
                        source = "oriented_mtext_bounds";
                        return rect;
                    }
                }
            }
            catch (Exception e) when (Unavailable(e)) { /* Conservative stored extents remain a separate observation. */ }
        }
        var extents = entity.GeometricExtents;
        source = "conservative_axis_aligned_extents";
        return DimensionTextRectangle.Create([Paper(extents.MinPoint), Paper(extents.MaxPoint)], new(1, 0));
    }

    internal static object Read(string[] handles, BlockTableRecord paper, Transaction tx, Action check)
    {
        var labels = new List<Label>();
        var strokes = new List<Stroke>();
        var dimensions = new List<object>();
        var candidates = new List<object>();
        var unavailable = new List<object>();
        var capacity = new SerializedCapacity357(Wire.PayloadBudget - 8192, check);
        var tol = Tolerance.Global.EqualPoint;
        void Add(List<object> list, object row) { capacity.Add(row); list.Add(row); }

        foreach (string handle in handles)
        {
            check();
            ObjectId id = CadStructureWriter.Find(paper.Database, handle);
            if (id.IsErased || id.IsEffectivelyErased || tx.GetObject(id, OpenMode.ForRead) is not Dimension original ||
                original.OwnerId != paper.ObjectId)
                throw new DomainException("OUT_OF_SCOPE", "Select existing dimensions directly owned by this paper layout.");
            using var binding = CadNativeDimensionBinding357.Bind(original);
            var dimension = (Dimension)binding.Value;
            var boxes = new List<object>();
            int lines = 0, arcs = 0, excluded = 0;
            string? blockHandle = null;
            void Missing(string? member, string reason) => Add(unavailable, new
            {
                dimension_handle = handle,
                member_handle = member,
                reason
            });
            void ReadGraphics()
            {
                if (!dimension.Visible) { Missing(null, "dimension_hidden"); return; }
                if (!dimension.Normal.IsEqualTo(Vector3d.ZAxis)) { Missing(null, "non_paper_dimension_normal"); return; }
                var blockId = dimension.DimBlockId;
                if (blockId.IsNull || !blockId.IsValid || blockId.IsErased || blockId.IsEffectivelyErased ||
                    tx.GetObject(blockId, OpenMode.ForRead) is not BlockTableRecord block ||
                    block.OwnerId != paper.Database.BlockTableId || block.IsLayout || block.IsDependent || block.IsFromExternalReference)
                {
                    Missing(null, "stored_dimension_block_unavailable");
                    return;
                }
                blockHandle = Validation.NormalizeHandle(block.Handle.ToString());
                // The SDK exposes insertion and origin. Do not mix shifted block coordinates
                // with sheet geometry without a verified mapping to the paper frame.
                var position = Paper(dimension.DimBlockPosition);
                var origin = Paper(block.Origin);
                if (Math.Abs(position.X - origin.X) > tol || Math.Abs(position.Y - origin.Y) > tol)
                {
                    Missing(null, "nonidentity_dimension_block_position");
                    return;
                }
                foreach (ObjectId item in block)
                {
                    check();
                    if (item.IsErased || item.IsEffectivelyErased) continue;
                    string member = Validation.NormalizeHandle(item.Handle.ToString());
                    try
                    {
                        if (tx.GetObject(item, OpenMode.ForRead) is not Entity e || e.OwnerId != blockId)
                        {
                            Missing(member, "stored_graphic_ownership_unverified");
                            continue;
                        }
                        if (!e.Visible) { excluded++; continue; }
                        switch (e)
                        {
                            case MText or DBText:
                                if (Rectangle(e, out var source) is not { } rect)
                                {
                                    Missing(member, "text_bounds_unavailable");
                                    break;
                                }
                                labels.Add(new(handle, member, rect));
                                boxes.Add(new { text_handle = member, source, corners_xy = rect.Corners().Select(XY).ToArray() });
                                break;
                            case Line line:
                                strokes.Add(new(handle, member, Paper(line.StartPoint), Paper(line.EndPoint)));
                                lines++;
                                break;
                            case Arc arc:
                                if (!arc.Normal.IsParallelTo(Vector3d.ZAxis) || !double.IsFinite(arc.Radius) ||
                                    !(arc.Radius > 0) || !double.IsFinite(arc.TotalAngle) || !(arc.TotalAngle > 0))
                                {
                                    Missing(member, "nonplanar_or_invalid_arc");
                                    break;
                                }
                                var center = Paper(arc.Center);
                                var start = Paper(arc.Normal.Z > 0 ? arc.StartPoint : arc.EndPoint);
                                strokes.Add(new(handle, member, center, null, arc.Radius,
                                    Math.Atan2(start.Y - center.Y, start.X - center.X), arc.TotalAngle));
                                arcs++;
                                break;
                            case Curve:
                                Missing(member, "unsupported_stored_curve");
                                break;
                            default:
                                // Definition points, arrowhead solids and nested symbols are outside the check.
                                excluded++;
                                break;
                        }
                    }
                    catch (Exception e) when (Unavailable(e)) { Missing(member, "stored_member_" + Code(e)); }
                }
                if (boxes.Count == 0) Missing(null, "no_stored_text_rectangle");
                if (lines + arcs == 0) Missing(null, "no_stored_lines_or_arcs");
            }
            try { ReadGraphics(); }
            catch (Exception e) when (Unavailable(e)) { Missing(null, "dimension_block_" + Code(e)); }
            Add(dimensions, new
            {
                dimension_handle = handle,
                block_handle = blockHandle,
                text_rectangles = boxes,
                line_count = lines,
                arc_count = arcs,
                excluded_members = excluded
            });
        }

        for (int i = 0; i < labels.Count; i++)
        {
            var label = labels[i];
            void Hit(string dimension, string member, string kind, Point2? point)
            {
                if (point == null) return;
                Add(candidates, new
                {
                    kind,
                    text_dimension = label.Dimension,
                    text_handle = label.Member,
                    other_dimension = dimension,
                    other_handle = member,
                    same_dimension = label.Dimension == dimension,
                    point_xy = XY(point)
                });
            }
            for (int j = i + 1; j < labels.Count; j++)
            {
                check();
                var other = labels[j];
                Hit(other.Dimension, other.Member, "text_text", label.Rect.Text(other.Rect, tol));
            }
            foreach (var stroke in strokes)
            {
                check();
                if (stroke.B is { } end)
                    Hit(stroke.Dimension, stroke.Member, "text_line", label.Rect.Line(stroke.A, end, tol));
                else
                    Hit(stroke.Dimension, stroke.Member, "text_arc", label.Rect.Arc(stroke.A, stroke.Radius, stroke.Start, stroke.Sweep, tol));
            }
        }
        return new
        {
            coordinate_system = "paper_xy",
            point_tolerance = tol,
            dimensions,
            candidates,
            unavailable,
            complete = unavailable.Count == 0,
            result_scope = "Stored text rectangles versus each other and top-level dimension block lines and circular arcs, including the same dimension. Contacts are review candidates. No regeneration, glyph outlines, nested symbols, unrelated sheet content or pixel visibility tests. Inspect the current sheet image."
        };
    }
}
