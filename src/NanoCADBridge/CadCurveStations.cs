using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

internal static class CadCurveStations
{
    internal static object Read(GeometryAnalysisArguments args, DocumentState state, Transaction tr, string instance, Action check)
    {
        var db = state.Document.Database;
        var handle = args.Read.Handles!.Single();
        var id = CadStructureWriter.Find(db, handle);
        if (tr.GetObject(id, OpenMode.ForRead) is not Curve curve ||
            (curve.GetType() != typeof(Line) && curve.GetType() != typeof(Arc) && curve.GetType() != typeof(Polyline)))
            throw new DomainException("UNSUPPORTED_ENTITY_TYPE", "Select one finite native Line, Arc or lightweight Polyline.", false, new { handle });
        CadBlockSpace.RequireSpace(db, tr, curve.OwnerId);
        if (curve.Closed || curve is Polyline { NumberOfVertices: < 2 })
            throw new DomainException("OUT_OF_SCOPE", "Stations require an open centerline with two endpoints.", false, new { handle });
        var frame = args.Workplane!;
        CadCurveWorkplane.Require(curve, frame, check);
        var request = args.Stations!;
        bool reverse = request.From == "end";
        double length = curve switch { Line line => line.Length, Arc arc => arc.Length, _ => ((Polyline)curve).Length };
        if (!double.IsFinite(length) || length < 0)
            throw new DomainException("INVALID_GEOMETRY", "Native curve length is unavailable.", false, new { handle });
        double start = curve.StartParam, end = curve.EndParam;
        double initial = length == 0 ? 0 : curve.GetDistanceAtParameter(start);
        var stations = new List<object>();
        var budget = new SerializedCapacity357(Wire.PayloadBudget - 8192, check);
        foreach (double distance in request.Distances)
        {
            check();
            object station = At(distance);
            budget.Add(station);
            stations.Add(station);
        }
        var units = new { name = db.Insunits.ToString(), value = (int)db.Insunits };
        return new
        {
            mode = CurveStations.Mode,
            coordinate_system = "WCS",
            units,
            solver = "native_kernel",
            source = new EntityRef(instance, state.Id, handle),
            length,
            station_from = request.From,
            workplane = new { origin = Triple(frame.Origin), x_axis = Triple(frame.XAxis), y_axis = Triple(frame.YAxis) },
            stations
        };

        object At(double distance)
        {
            if (distance < 0 || distance > length) return new { distance, status = "out_of_range" };
            if (length == 0) return new { distance, status = "direction_unavailable", point = Point(curve.StartPoint) };
            double along = reverse ? length - distance : distance;
            double parameter = along == 0 ? start : along == length ? end :
                curve.GetParameterAtDistance(initial + along);
            if (!double.IsFinite(parameter) || parameter < start || parameter > end)
                throw new DomainException("NATIVE_CURVE_READ_FAILED", "Native distance-to-parameter conversion left the selected curve.");
            var position = curve.GetPointAtParameter(parameter);
            Vector3d? tangent;
            if (curve is Polyline poly)
            {
                // Lightweight Polyline parameters use an integer at each vertex. Compare the native
                // distance as well: a nearby station still belongs to its actual incident segment.
                int vertex = (int)Math.Round(parameter);
                // An interior segment parameter needs no second length traversal. This
                // threshold only selects which vertices to check; it never snaps a station.
                bool nearVertex = Math.Abs(parameter - vertex) <= 1e-8;
                double vertexAlong = nearVertex ? poly.GetDistanceAtParameter(vertex) - initial : double.NaN;
                if (nearVertex && (distance == (reverse ? length - vertexAlong : vertexAlong) || along == vertexAlong))
                {
                    position = poly.GetPoint3dAt(vertex);
                    var point = Point(position);
                    bool before = vertex > 0, after = vertex < poly.NumberOfVertices - 1;
                    var incoming = before ? SegmentTangent(poly, vertex - 1, position) : null;
                    var outgoing = after ? SegmentTangent(poly, vertex, position) : null;
                    if ((before && incoming == null) || (after && outgoing == null))
                        return new { distance, status = "direction_unavailable", point };
                    if (incoming is { } a && outgoing is { } b && (a - b).Length > Tolerance.Global.EqualVector)
                        return new
                        {
                            distance,
                            status = "corner",
                            point,
                            incoming_tangent = Directed(reverse ? b : a, reverse),
                            outgoing_tangent = Directed(reverse ? a : b, reverse)
                        };
                    tangent = incoming ?? outgoing;
                }
                else
                {
                    int segment = parameter == vertex ? (along < vertexAlong ? vertex - 1 : vertex) : (int)Math.Floor(parameter);
                    tangent = SegmentTangent(poly, segment, position);
                }
            }
            else tangent = Unit(curve.GetFirstDerivative(parameter));
            if (tangent is not { } direction) return new { distance, status = "direction_unavailable", point = Point(position) };
            return new { distance, status = "oriented", point = Point(position), tangent = Directed(direction, reverse) };
        }
    }

    // Query the finite incident segment itself. Curve.GetFirstDerivative(vertex)
    // may return either side of a join and does not characterize a corner.
    private static Vector3d? SegmentTangent(Polyline poly, int segment, Point3d position)
    {
        if (segment < 0 || segment >= poly.NumberOfVertices - 1) return null;
        // hostdbmgd SegmentType: native Line = 0, Arc = 1.
        switch ((int)poly.GetSegmentType(segment))
        {
            case 0: return Unit(poly.GetPoint3dAt(segment + 1) - poly.GetPoint3dAt(segment));
            case 1:
                using (var arc = poly.GetArcSegmentAt(segment))
                {
                    var tangent = poly.Normal.CrossProduct(position - arc.Center);
                    return Unit(tangent.MultiplyBy(Math.Sign(poly.GetBulgeAt(segment))));
                }
            default: return null;
        }
    }

    private static Vector3d? Unit(Vector3d value)
    {
        double length = value.Length;
        return length > 0 && double.IsFinite(length) ? value.MultiplyBy(1 / length) : null;
    }
    private static double[] Triple(Point3 p) => [p.X, p.Y, p.Z];
    private static double[] Point(Point3d p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z)
        ? [p.X, p.Y, p.Z] : throw new DomainException("NATIVE_CURVE_READ_FAILED", "The native station point is nonfinite.");
    private static double[] Directed(Vector3d v, bool reverse) => reverse ? [-v.X, -v.Y, -v.Z] : [v.X, v.Y, v.Z];
}
