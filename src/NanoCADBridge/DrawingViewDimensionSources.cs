using Multicad;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using G = Multicad.Geometry;

namespace NanoCADBridge;

internal static partial class DrawingViewsReader
{
    internal sealed record DimensionSources(McObjectId ViewId, McObjectId Body, double Scale, DimensionAxes Axes,
        Dictionary<int, ProjectedLine> Lines, Dictionary<int, ProjectedCenter> Centers);

    // Keep this snapshot local to one operation. Geometry indices are current selection
    // addresses only. Associations use the actual marker and the owning view identity.
    internal static DimensionSources ResolveDimensionSources(Entity entity, DocumentState state, Transaction tx,
        string instance, IEnumerable<int> lineIndices, IEnumerable<int> circleMarkers, bool viewAxes, Action cancel)
    {
        var (view, viewId, source) = ResolveProjectedSource(entity, state, tx, instance, cancel);
        if (!view.EnableAutoUpdate || !view.SectionID.IsNull || view.DbEntity.Scale != 1)
            throw new DomainException("OUT_OF_SCOPE", "Select an ordinary auto-updating view with design scale 1.");
        var local = ReadLocalVisibility(view, source.Id, cancel, true) ??
            throw new DomainException("VIEW_GEOMETRY_UNAVAILABLE", "Local source visibility is unavailable.");
        var geometry = view.GetViewGeometry(true, 0) ??
            throw new DomainException("VIEW_GEOMETRY_UNAVAILABLE", "The view has no projected geometry.");
        var lines = new Dictionary<int, ProjectedLine>();
        var circles = new Dictionary<int, ProjectedCenter>();
        var controls = new List<(Point2 Local, Point2 Sheet)>();
        void Check(int marker, bool line)
        {
            cancel();
            if (!local.Matches(marker, line, cancel) || ReadProjectionSource(view, source, marker).Reason == SourceMismatch)
                throw new DomainException("DRAWING_VIEW_SOURCE_UNAVAILABLE", "A selected marker is not unique and visible on this source.");
        }
        try
        {
            var index = IndexLines(geometry, cancel, true);
            foreach (int i in lineIndices.Distinct())
            {
                if (i < 0 || i >= geometry.Count || geometry[i] is not { GeometryType: G.EntityGeomType.kLine } item)
                    throw new DomainException("VIEW_GEOMETRY_UNAVAILABLE", "Select an actual current view line index.");
                using var line = item.LineSeg;
                var ends = LineEnds.Read(line);
                int marker = item.GSMarker;
                if (marker < 0 || !index.ContainsUnique(marker, ends.Canonical()) ||
                    Math.Abs(ends.Start.Z) > 1e-7 || Math.Abs(ends.End.Z) > 1e-7)
                    throw new DomainException("VIEW_GEOMETRY_UNAVAILABLE", "Select a unique visible XY line.");
                Check(marker, true);
                var l = local.Whole.Markers[marker]!.Value;
                controls.Add((new((l.Start.X + l.End.X) / 2, (l.Start.Y + l.End.Y) / 2),
                    new((ends.Start.X + ends.End.X) / 2, (ends.Start.Y + ends.End.Y) / 2)));
                lines.Add(i, new(viewId, marker, new(ends.Start.X, ends.Start.Y, ends.Start.Z),
                    new(ends.End.X, ends.End.Y, ends.End.Z)));
            }
            var wanted = circleMarkers.ToHashSet();
            foreach (var item in geometry)
            {
                cancel();
                if (item == null || !wanted.Contains(item.GSMarker)) continue;
                int marker = item.GSMarker;
                if (CircularArcShape.Read(item) is not { FullCircle: true } arc || !index.ContainsUnique(marker, arc, cancel))
                    throw new DomainException("VIEW_GEOMETRY_UNAVAILABLE", "Select one unique visible full circle for each marker.");
                Check(marker, false);
                var l = local.Whole.CircularMarkers[marker]!.Center;
                controls.Add((new(l.X, l.Y), new(arc.Center.X, arc.Center.Y)));
                var p = new G.Point3d(arc.Center.X, arc.Center.Y, arc.Center.Z);
                double parameter = double.NaN;
                if (item.GetParamAtPoint(p, out var observed) && double.IsFinite(observed) &&
                    item.GetPointAtParam(observed, out var actual) && (actual - p).Length <= 1e-7) parameter = observed;
                circles.Add(marker, new(viewId, marker, arc.Center,
                    new(arc.Center.X + arc.Radius, arc.Center.Y, arc.Center.Z), parameter));
            }
            if (circles.Count != wanted.Count)
                throw new DomainException("VIEW_GEOMETRY_UNAVAILABLE", "A selected full-circle marker is absent from the current view.");
        }
        finally
        {
            foreach (var item in geometry.Distinct(ReferenceEqualityComparer.Instance))
                if (item is IDisposable owned) owned.Dispose();
        }
        var axes = DimensionAxes.Sheet;
        if (viewAxes)
        {
            // ViewPlane alone omits the additional view rotation. GetViewGeometry
            // returns these same marker loci in scaled view LCS and sheet WCS.
            var (origin, sheetOrigin) = controls[0];
            var far = controls.MaxBy(c => AngularDimensionGeometry.Length(origin, c.Local));
            var z = view.ViewPlane.Normal.Z;
            axes = DimensionAxes.FromRotation(new(far.Local.X - origin.X, far.Local.Y - origin.Y),
                new(far.Sheet.X - sheetOrigin.X, far.Sheet.Y - sheetOrigin.Y), Math.Abs(Math.Abs(z) - 1) <= 1e-8 ? Math.Sign(z) : 0);
            foreach (var (a, b) in controls)
                if (Math.Abs(DimensionAxes.Distance(sheetOrigin, b, axes.X) - (a.X - origin.X)) > 1e-7 ||
                    Math.Abs(DimensionAxes.Distance(sheetOrigin, b, axes.Y) - (a.Y - origin.Y)) > 1e-7)
                    throw new DomainException("VIEW_GEOMETRY_UNAVAILABLE", "The selected markers do not share a rigid planar orientation.");
        }
        return new(viewId, source.Id, local.PaperDenominator, axes, lines, circles);
    }
}
