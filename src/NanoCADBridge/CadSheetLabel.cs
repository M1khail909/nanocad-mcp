using System.Globalization;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using G = Multicad.Geometry;

namespace NanoCADBridge;

internal static partial class CadSheetPlacement
{
    private static bool PrimitiveReadUnavailable(Exception error) => error is NotSupportedException or NotImplementedException ||
        error is DomainException { Error.code: "INVALID_GEOMETRY" } ||
        error is Teigha.Runtime.Exception
        {
            ErrorStatus: Teigha.Runtime.ErrorStatus.InvalidInput or
            Teigha.Runtime.ErrorStatus.DegenerateGeometry or Teigha.Runtime.ErrorStatus.NotApplicable or
            Teigha.Runtime.ErrorStatus.NotImplementedYet
        };

    private static bool? LabelIntersects(G.EntityGeometry? element, SheetBox[] boxes)
    {
        if (element?.GeometryType == G.EntityGeomType.kLine)
        {
            using var line = element.LineSeg;
            if (line == null) return null;
            var a = line.StartPoint; var b = line.EndPoint;
            if (!double.IsFinite(a.X) || !double.IsFinite(a.Y) || !double.IsFinite(b.X) || !double.IsFinite(b.Y)) return null;
            return boxes.Any(box => SheetLabelIntersection.Line(box, new(a.X, a.Y), new(b.X, b.Y)));
        }
        if (element == null || DrawingViewsReader.CircularArcShape.Read(element) is not { } arc) return null;
        var c = arc.Center;
        double start = Math.Atan2(arc.Start.Y - c.Y, arc.Start.X - c.X);
        return boxes.Any(box => SheetLabelIntersection.Arc(box, new(c.X, c.Y), arc.Radius, start,
            arc.FullCircle ? Math.Tau : arc.Sweep));
    }

    private static object CheckLabel(SheetPlacementRequest request, BlockTableRecord space, DrawingView view, Transaction tx, Action check)
    {
        long bits = long.Parse(request.LabelHandle!, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (!space.Database.TryGetObjectId(new Handle(bits), out var id) || id.IsNull || id.IsErased || id.IsEffectivelyErased ||
            tx.GetObject(id, OpenMode.ForRead) is not Dimension dimension || dimension.OwnerId != space.ObjectId)
            throw new DomainException("OUT_OF_SCOPE", "Choose a dimension on the selected Paper layout.");
        using var binding = CadNativeDimensionBinding357.Bind(dimension);
        dimension = (Dimension)binding.Value;
        var text = DimensionParts(dimension, check);
        var glyphs = text.Marks.Where(m => m.Kind == "text").Select(m => m.Bounds).ToArray();
        var current = dimension.TextPosition;
        var position = request.LabelPosition ?? new Point2(current.X, current.Y);
        var boxes = glyphs.Select(b => b.Shift(position.X - current.X, position.Y - current.Y)).ToArray();
        var padded = boxes.Select(b => b.Expand(request.Clearance)).ToArray();
        int tested = 0, missing = 0, conflicts = 0;
        int? firstMarker = null;
        string? unavailable = null;
        if (!Ordinary(view) || !view.EnableAutoUpdate) unavailable = "ordinary_updating_projection_required";
        else if (boxes.Length == 0 || text.Status != "detached_dimension_graphics") unavailable = "complete_text_envelope_unavailable";
        else
        {
            var elements = view.GetViewGeometry(true, 0);
            if (elements == null || elements.Count == 0) unavailable = "projection_geometry_unavailable";
            if (elements != null)
            {
                try
                {
                    foreach (var item in elements)
                    {
                        check();
                        bool? intersects;
                        try { intersects = LabelIntersects(item, padded); }
                        catch (Exception err) when (PrimitiveReadUnavailable(err)) { intersects = null; }
                        if (intersects == null) { missing++; continue; }
                        tested++;
                        if (intersects.Value)
                        {
                            conflicts++;
                            if (firstMarker == null)
                            {
                                try
                                {
                                    int marker = item!.GSMarker;
                                    if (marker >= 0) firstMarker = marker;
                                }
                                catch (Exception err) when (PrimitiveReadUnavailable(err)) { /* The geometric intersection was measured. */ }
                            }
                        }
                    }
                }
                finally { foreach (var item in elements.Distinct(ReferenceEqualityComparer.Instance)) if (item is IDisposable owned) owned.Dispose(); }
            }
        }
        if (unavailable == null && missing != 0) unavailable = "some_projected_primitive_types_unavailable";
        return new
        {
            view_handle = request.View,
            label_handle = request.LabelHandle,
            coordinate_system = "paper_wcs_xy",
            current_text_position = new[] { current.X, current.Y },
            checked_text_position = new[] { position.X, position.Y },
            placement_basis = request.LabelPosition == null ? "measured" : "translated_measured_envelopes",
            text_bounds = boxes.Select(b => b.Coordinates()).ToArray(),
            clearance = request.Clearance,
            checked_primitives = tested,
            unavailable_primitives = missing,
            conflicting_primitives = conflicts,
            first_conflicting_view_marker = firstMarker,
            clear_of_selected_projection = conflicts > 0 ? false : unavailable == null ? true : (bool?)null,
            unavailable_reason = unavailable,
            effective_text_movement = dimension.Dimtmove,
            scope = "Text envelopes against this projection's lines and circular arcs, including contact and axis-aligned paper clearance. Recheck actual glyphs after a write; use the full sheet to review other annotations."
        };
    }
}
