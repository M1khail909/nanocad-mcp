using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;
using End = NanoCAD.Contracts.JointQuality.End;

namespace NanoCADBridge;

internal static class CadCurveContinuity
{
    private sealed record Span(EntityRef Source, int? Segment, End Start, End End, bool Reversed);

    internal static object Read(GeometryAnalysisArguments args, DocumentState state, Transaction tx, ObjectId modelId,
        string instance, Action cancel)
    {
        var request = args.Continuity!;
        var db = state.Document.Database;
        var handles = args.Read.Handles!;
        var joints = new List<object>();
        var budget = new SerializedCapacity357(Wire.PayloadBudget - 8192, cancel);
        double gap = request.GapTolerance ?? Tolerance.Global.EqualPoint;
        double angle = request.AngleTolerance ?? 2 * Math.Asin(Math.Min(1, Tolerance.Global.EqualVector / 2)) * 180 / Math.PI;
        Span? first = null, last = null;
        bool closed = request.Closed;
        void Joint(Span left, Span right)
        {
            cancel();
            int index = joints.Count;
            var result = JointQuality.Compare(left.End, right.Start, gap, angle, request.CurvatureTolerance,
                request.Expectations.GetValueOrDefault(index));
            var row = new
            {
                joint_index = index,
                incoming = Describe(left, left.End, !left.Reversed),
                outgoing = Describe(right, right.Start, right.Reversed),
                measurement = result
            };
            budget.Add(row);
            joints.Add(row);
        }

        foreach (var handle in handles)
        {
            cancel();
            var id = CadStructureWriter.Find(db, handle);
            if (id.IsErased || id.IsEffectivelyErased || tx.GetObject(id, OpenMode.ForRead) is not Curve curve ||
                curve.OwnerId != modelId || curve is not (Line or Arc or Polyline or Ellipse or Spline))
                throw new DomainException("OUT_OF_SCOPE", "Choose current Model Space lines, arcs, lightweight polylines, ellipses or splines.", false, new { handle });
            if (curve.Closed)
            {
                if (handles.Length > 1) throw new DomainException("INVALID_ARGUMENT", "A closed curve is a complete traversal. Read it on its own.");
                closed = true;
            }
            var source = new EntityRef(instance, state.Id, handle);
            bool reverse = request.ReverseHandles.Contains(handle);
            int count = curve is Polyline p ? p.NumberOfVertices - (p.Closed ? 0 : 1) : 1;
            if (count < 1) throw new DomainException("DEGENERATE_GEOMETRY", "The selected polyline has no segments.");
            for (int i = 0; i < count; i++)
            {
                cancel();
                int j = reverse ? count - i - 1 : i;
                (End start, End end) = curve is Polyline poly ? Segment(poly, j) :
                    (Endpoint(curve, curve.StartParam), Endpoint(curve, curve.EndParam));
                if (reverse) (start, end) = (Reverse(end), Reverse(start));
                var span = new Span(source, curve is Polyline ? j : null, start, end, reverse);
                first ??= span;
                if (last != null) Joint(last, span);
                last = span;
            }
        }
        if (closed) Joint(last!, first!);
        if (joints.Count == 0 || request.Expectations.Keys.Any(i => i >= joints.Count))
            throw new DomainException("INVALID_ARGUMENT", "Select at least one joint. Joint indices follow the actual traversal, starting at zero.");
        return new
        {
            mode = GeometryReview.Continuity,
            coordinate_system = "WCS",
            solver = "native_kernel",
            units = new { name = db.Insunits.ToString(), value = (int)db.Insunits },
            closed,
            gap_tolerance = gap,
            angle_tolerance_degrees = angle,
            curvature_tolerance = request.CurvatureTolerance,
            joints
        };
    }

    private static object Describe(Span s, End end, bool atEnd) => new
    {
        source = s.Source,
        segment_index = s.Segment,
        endpoint = atEnd ? "end" : "start",
        point = end.Point,
        tangent = end.Tangent,
        curvature_vector = end.Curvature
    };

    private static End Reverse(End e) => e with { Tangent = e.Tangent?.Select(x => -x).ToArray() };
    private static double[] Point(Point3d p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z)
        ? [p.X, p.Y, p.Z] : throw new DomainException("INVALID_GEOMETRY", "Nonfinite curve endpoint.");
    private static double[]? Vector(Vector3d v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z)
        ? [v.X, v.Y, v.Z] : null;

    private static End Endpoint(Curve curve, double parameter)
    {
        var point = curve.GetPointAtParameter(parameter);
        var xyz = Point(point);
        double[]? tangent = null;
        try
        {
            var d = curve.GetFirstDerivative(parameter);
            double speed = d.Length;
            if (speed <= 0 || !double.IsFinite(speed)) return new(xyz, null, null);
            var unit = d.MultiplyBy(1 / speed);
            tangent = Vector(unit);
            if (curve is Line) return new(xyz, tangent, [0, 0, 0]);
            if (curve is Arc arc) return new(xyz, tangent, Vector((arc.Center - point).MultiplyBy(1 / (arc.Radius * arc.Radius))));
            var second = curve.GetSecondDerivative(parameter);
            return new(xyz, tangent, Vector((second - unit * second.DotProduct(unit)).MultiplyBy(1 / (speed * speed))));
        }
        catch (Teigha.Runtime.Exception) { return new(xyz, tangent, null); }
    }

    // A derivative at an integer polyline parameter cannot identify both incident sides.
    private static (End, End) Segment(Polyline poly, int index)
    {
        var a = poly.GetPoint3dAt(index);
        var b = poly.GetPoint3dAt((index + 1) % poly.NumberOfVertices);
        if ((int)poly.GetSegmentType(index) == 0 && (b - a).Length > 0)
        {
            var direction = Vector((b - a).GetNormal());
            return (new(Point(a), direction, [0, 0, 0]), new(Point(b), direction, [0, 0, 0]));
        }
        if ((int)poly.GetSegmentType(index) == 1)
        {
            using var arc = poly.GetArcSegmentAt(index);
            var normal = poly.Normal * Math.Sign(poly.GetBulgeAt(index));
            End At(Point3d p)
            {
                var radius = p - arc.Center;
                return new(Point(p), Vector(normal.CrossProduct(radius).GetNormal()), Vector(radius.MultiplyBy(-1 / radius.DotProduct(radius))));
            }
            return (At(a), At(b));
        }
        return (new(Point(a), null, null), new(Point(b), null, null));
    }
}
