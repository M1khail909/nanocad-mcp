using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

internal static class CadTangentCircle
{
    private sealed record Source(Curve Curve, Point3d Pick, TangentCircleGeometry.Support Support);
    private sealed record Candidate(Point3d Center, double Radius, TangentContact[] Contacts, double Distance);

    private static double Precision => Math.Max(Tolerance.Global.EqualPoint, 1e-7);

    internal static CircleSpec Resolve(TangentCircleSpec spec, Database db, Transaction tr, ObjectId owner,
        int index, List<TangentCircleReport>? reports, Action cancel)
    {
        var frame = spec.Workplane ?? DrawingWorkplane.XY;
        var normal = DrawingWorkplane.Normal(frame);
        var planeNormal = new Vector3d(normal.X, normal.Y, normal.Z);
        var origin = new Point3d(frame.Origin.X, frame.Origin.Y, frame.Origin.Z);
        bool OnPlane(Point3d point) => Math.Abs((point - origin).DotProduct(planeNormal)) <= Precision;
        var xAxis = new Vector3d(frame.XAxis.X, frame.XAxis.Y, frame.XAxis.Z);
        var yAxis = new Vector3d(frame.YAxis.X, frame.YAxis.Y, frame.YAxis.Z);
        Point2 Local(Point3d point) => new((point - origin).DotProduct(xAxis), (point - origin).DotProduct(yAxis));
        Point3d World(Point2 point) => origin + xAxis * point.X + yAxis * point.Y;

        Source Open(TangentSource input)
        {
            cancel();
            var id = CadStructureWriter.Find(db, input.Handle);
            if (tr.GetObject(id, OpenMode.ForRead) is not Curve curve ||
                (curve.GetType() != typeof(Line) && curve.GetType() != typeof(Arc) && curve.GetType() != typeof(Circle)))
                throw new DomainException("UNSUPPORTED_TANGENT_SOURCE", "Select native Line, Arc or Circle sources.");
            if (curve.OwnerId != owner || curve.Database != db)
                throw new DomainException("OUT_OF_SCOPE", "Every tangent source must belong to the requested drawing space.");
            bool Parallel(Vector3d direction) =>
                direction.GetNormal().CrossProduct(planeNormal).Length <= Math.Max(1e-10, Tolerance.Global.EqualVector);
            bool inPlane = curve switch
            {
                Line line => OnPlane(line.StartPoint) && OnPlane(line.EndPoint),
                Arc arc => OnPlane(arc.Center) && Parallel(arc.Normal),
                Circle circle => OnPlane(circle.Center) && Parallel(circle.Normal),
                _ => false
            };
            if (!inPlane) throw new DomainException("OUT_OF_SCOPE", "The source curves must lie in the specified workplane.");
            TangentCircleGeometry.Support support;
            if (curve is Line segment) support = new TangentCircleGeometry.Line(Local(segment.StartPoint), Local(segment.EndPoint));
            else
            {
                var (center, radius) = SupportCircle(curve);
                support = new TangentCircleGeometry.Round(Local(center), radius);
            }
            return new(curve, World(input.Near), support);
        }

        var sources = spec.Sources.Select(Open).ToArray();
        for (int i = 1; i < sources.Length; i++)
            for (int j = 0; j < i; j++)
                RequireIndependent(sources[j].Curve, sources[i].Curve, spec.Radius.HasValue);
        var candidates = new List<Candidate>();
        // CircularArc3d.Set returns only one seeded solution. Ranking all
        // finite branches is what makes a rough pick useful on either side.
        foreach (var solution in TangentCircleGeometry.Solve(sources.Select(s => s.Support).ToArray(), spec.Radius))
        {
            cancel();
            var center = World(solution.Center);
            double radius = solution.Radius;
            if (spec.Radius is double fixedRadius && Math.Abs(fixedRadius - radius) > Precision) continue;
            if (candidates.Any(c => c.Center.DistanceTo(center) <= Precision && Math.Abs(c.Radius - radius) <= Precision)) continue;
            var contacts = new List<TangentContact>();
            double squaredDistance = 0;
            foreach (var source in sources)
            {
                var matches = Contacts(source.Curve, center, radius).ToArray();
                if (matches.Length != 1) break;
                var contact = matches[0];
                double distance = source.Pick.DistanceTo(contact);
                if (spec.ContactTolerance is double tolerance && distance > tolerance + Precision) break;
                contacts.Add(new(source.Curve.Handle.ToString(), contact.ToArray()));
                squaredDistance += distance * distance;
            }
            if (contacts.Count == sources.Length)
                candidates.Add(new(center, radius, contacts.ToArray(), Math.Sqrt(squaredDistance)));
        }
        if (candidates.Count == 0)
            throw new DomainException("TANGENT_SOLUTION_UNAVAILABLE", "The finite sources have no isolated tangent circle matching the requested radius and contact selections.");
        var ranked = candidates.OrderBy(c => c.Distance).ToArray();
        var result = ranked[0];
        if (ranked.Length > 1 && ranked[1].Distance - result.Distance <= Precision)
            throw new DomainException("AMBIGUOUS_TANGENT_CIRCLE", "Two tangent circles match the contact picks equally well. Place the near points closer to the intended sides.");
        var local = Local(result.Center);
        if (!double.IsFinite(local.X) || !double.IsFinite(local.Y) ||
            Math.Abs(local.X) > CreateValidation.Maximum || Math.Abs(local.Y) > CreateValidation.Maximum)
            throw new DomainException("INVALID_GEOMETRY", "The calculated circle center is outside the supported drawing range.");
        reports?.Add(new(index, result.Center.ToArray(), result.Radius, result.Contacts));
        return new CircleSpec(local, result.Radius, spec.Layer) { Workplane = spec.Workplane };
    }

    private static void RequireIndependent(Curve first, Curve second, bool fixedRadius)
    {
        if (first is Line a && second is Line b)
        {
            var axis = (a.EndPoint - a.StartPoint).GetNormal();
            bool parallel = axis.CrossProduct((b.EndPoint - b.StartPoint).GetNormal()).Length <= Tolerance.Global.EqualVector;
            if (parallel && (fixedRadius || (b.StartPoint - a.StartPoint).CrossProduct(axis).Length <= Precision))
                throw new DomainException("TANGENT_SOLUTION_UNAVAILABLE", "These supporting lines do not independently locate a tangent circle. Select distinct supports that locate an isolated solution.");
        }
        else if (first is not Line && second is not Line)
        {
            var (centerA, radiusA) = SupportCircle(first);
            var (centerB, radiusB) = SupportCircle(second);
            if (centerA.DistanceTo(centerB) <= Precision && (fixedRadius || Math.Abs(radiusA - radiusB) <= Precision))
                throw new DomainException("TANGENT_SOLUTION_UNAVAILABLE", "These concentric supports do not independently locate a tangent circle. Select distinct supports that locate an isolated solution.");
        }
    }

    private static (Point3d Center, double Radius) SupportCircle(Curve curve) =>
        curve is Circle circle ? (circle.Center, circle.Radius) : (((Arc)curve).Center, ((Arc)curve).Radius);

    private static IEnumerable<Point3d> Contacts(Curve source, Point3d center, double radius)
    {
        if (source is Line line)
        {
            var direction = (line.EndPoint - line.StartPoint).GetNormal();
            var foot = line.StartPoint + direction * (center - line.StartPoint).DotProduct(direction);
            if (line.GetClosestPointTo(foot, false).DistanceTo(foot) <= Precision &&
                Math.Abs(center.DistanceTo(foot) - radius) <= Precision)
                yield return foot;
            yield break;
        }
        var (origin, sourceRadius) = SupportCircle(source);
        var delta = center - origin;
        if (!(delta.Length > Precision)) yield break; // Coincident circles do not have an isolated contact.
        var radial = delta.GetNormal() * sourceRadius;
        foreach (var point in new[] { origin + radial, origin - radial })
            if (Math.Abs(point.DistanceTo(center) - radius) <= Precision &&
                source.GetClosestPointTo(point, false).DistanceTo(point) <= Precision)
                yield return point;
    }
}
