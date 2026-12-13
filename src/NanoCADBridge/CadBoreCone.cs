using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

internal static partial class CadSolidMeasurement409
{
    internal sealed partial class BoreInspection
    {
        private static bool ConeUnavailable(DomainException e) => RoleUnavailable(e) || e.Error.code is
            "CONE_TRIM_UNAVAILABLE" or "NATIVE_FACE_PLANE_UNAVAILABLE" or "UNSUPPORTED_MEASUREMENT_GEOMETRY"
            or "NATIVE_SURFACE_UNAVAILABLE" or "POINT_OUTSIDE_SECTION_PLANE" or "NATIVE_RELATION_MISMATCH";

        private bool TraceCone(string id, BoreRim near, AnalyticSupport seed, double[] stations,
            Dictionary<string, BoreCone> cones, BoreTraversal traversal, out BoreEnd? terminal)
        {
            terminal = null;
            Check();
            using var surface = faces[id].Native.Surface;
            using var underlying = surface is ExternalBoundedSurface bounded && bounded.IsCone
                ? ReadOwnedBaseSurface(bounded, id, Check) : null;
            var cone = surface as Cone ?? underlying as Cone;
            if (cone == null) return false;
            void Require(bool ok, string message)
            {
                if (!ok) throw new DomainException("CONE_TRIM_UNAVAILABLE", message);
            }

            var apex = cone.Apex;
            var axis = cone.AxisOfSymmetry;
            double half = Math.Abs(Number(cone.HalfAngle));
            Require(Number(axis.Length) > angle && axis.GetNormal().CrossProduct(seed.Direction).Length <= angle
                && (apex - seed.Origin).CrossProduct(seed.Direction).Length <= tol && half > angle && half < Math.PI / 2,
                "The cone does not expose a finite coaxial support.");
            double Station(Point3d p) => Number((p - seed.Origin).DotProduct(seed.Direction));
            var farRims = Rims(faces[id].Edges.Except(near.Edges), seed, false);
            Require(farRims.Count <= 1, "Multiple end rims interrupt the conical span.");
            var trim = farRims.SingleOrDefault();
            // A full revolution can retain a one-owner circle with radius
            // EqualPoint and a point-sized bounding box at the physical tip.
            // Preserve that edge as evidence. A shared rim still needs its
            // actual neighbor, even when its radius is very small.
            var far = trim;
            if (trim != null && trim.Edges.All(key =>
            {
                var box = Geometry(key).Bounds;
                return BoreCone.IsApexEdge(trim.Radius, trim.Center.DistanceTo(apex), box.MinPoint.DistanceTo(apex),
                    box.MaxPoint.DistanceTo(apex), owners[key].SetEquals([id]), tol);
            }))
                far = null;
            var end = far?.Center ?? apex;
            double from = Station(near.Center), to = Station(end), tip = Station(apex);
            double r1 = near.Radius, r2 = far?.Radius ?? 0;
            Require((Math.Abs(from - stations[0]) <= tol ? to < from - tol : to > from + tol)
                && Math.Abs(r2 - r1) > tol && (from - tip) * (to - tip) >= 0,
                "The conical span folds back into the cylindrical stage or crosses the apex.");
            Require(BoreCone.Fits(from, r1, tip, half, tol) && BoreCone.Fits(to, r2, tip, half, tol),
                "The actual circular trims disagree with the supporting cone angle.");

            bool At(Point3d p, Point3d center, double radius) =>
                Math.Abs((p - center).DotProduct(seed.Direction)) <= tol && Math.Abs(p.DistanceTo(center) - radius) <= tol;
            foreach (var key in faces[id].Edges.Except(near.Edges).Except(trim?.Edges ?? []))
            {
                var curve = Geometry(key).Curve;
                Require(owners[key].Count == 1 && curve is Line &&
                    (At(curve.StartPoint, near.Center, r1) && At(curve.EndPoint, end, r2) ||
                     At(curve.EndPoint, near.Center, r1) && At(curve.StartPoint, end, r2)),
                    "A trimmed or intersected cone has no verified complete finite profile.");
            }

            // Prove an internal wall on a transverse section. Using the native
            // support alone would also accept an external taper on a boss.
            var middle = near.Center + (end - near.Center) * .5;
            var radial = seed.Direction.GetPerpendicularVector().GetNormal();
            var normalSpans = Sample(middle, Beyond(middle, radial), seed.Direction);
            Require(normalSpans.Length >= 2 && normalSpans[0].classification == "void" &&
                normalSpans[1].classification == "material" && Math.Abs(normalSpans[0].end_distance - (r1 + r2) / 2) <= tol,
                "A transverse section did not confirm material outside the tapered bore.");
            string kind;
            if (far == null)
            {
                // A support apex can be remote from a truncated face. Confirm the
                // actual void-to-material transition on the common axis as well.
                var towardTip = (apex - middle).GetNormal();
                var axialSpans = Sample(middle, Beyond(middle, towardTip), towardTip.CrossProduct(radial).GetNormal());
                Require(axialSpans.Length >= 2 && axialSpans[0].classification == "void" &&
                    axialSpans[1].classification == "material" && Math.Abs(axialSpans[0].end_distance - middle.DistanceTo(apex)) <= tol,
                    "The axial section did not corroborate a finite material stop at the cone apex.");
                kind = "conical_bottom";
                terminal = new(kind, to, id, (trim?.Edges ?? near.Edges).OrderBy(k => k, StringComparer.Ordinal).ToArray(), Point(apex));
            }
            else
            {
                string? neighbor = AcrossRim(id, far);
                var adjacent = neighbor == null ? null : Support(neighbor);
                if (neighbor == null || adjacent == null)
                    throw new DomainException("CONE_TRIM_UNAVAILABLE", "The far conical rim has no unique supported neighboring face.");
                if (adjacent.Diameter != null)
                {
                    Require(Coaxial(seed, adjacent) && Math.Abs(adjacent.Diameter.Value / 2 - r2) <= tol &&
                        !IsExternal(neighbor, adjacent, Rims(faces[neighbor].Edges, adjacent, true)),
                        "The far conical rim does not connect to an internal coaxial wall.");
                    traversal.Follow(neighbor);
                    kind = "taper_transition";
                }
                else
                {
                    Require(adjacent.Direction.CrossProduct(seed.Direction).Length <= angle, "The far conical end plane is inclined.");
                    string endKind = FloorOrOpening(neighbor, far);
                    Require(endKind != "unresolved", "The far conical end could not be classified from the bounded face.");
                    kind = endKind == "flat_bottom" ? "tapered_floor" : r2 > r1 ? "flared_opening" : "tapered_opening";
                    terminal = new(endKind, to, neighbor, far.Edges.OrderBy(k => k, StringComparer.Ordinal).ToArray(), Point(end));
                }
            }
            cones.Add(id, new(id, kind, Math.Min(from, to), Math.Max(from, to),
                2 * (from < to ? r1 : r2), 2 * (from < to ? r2 : r1), Math.Abs(to - from), half * (360 / Math.PI), Point(apex)));
            return true;
        }

        private BoreBranch ReadBranch(AnalyticSupport seed, string parent, string id, string[] shared, AnalyticSupport side,
            List<BoreRim> rims)
        {
            // Closest points of the infinite axes provide a reproducible station.
            // Actual intersection is established separately by the shared B-rep edges.
            var delta = side.Origin - seed.Origin;
            var cross = seed.Direction.CrossProduct(side.Direction);
            double denominator = cross.DotProduct(cross);
            double station = Number(delta.CrossProduct(side.Direction).DotProduct(cross) / denominator);
            var center = seed.Origin + seed.Direction * station;
            var anchor = side.Origin + side.Direction * (center - side.Origin).DotProduct(side.Direction);
            var rim = rims.Count == 1 ? rims[0] : null;
            string? bound = null;
            bool complete = false;
            if (rim != null && AcrossRim(id, rim) is { } neighbor && Support(neighbor) is { Diameter: null } plane
                && plane.Direction.CrossProduct(side.Direction).Length <= angle)
            {
                try
                {
                    bound = FloorOrOpening(neighbor, rim);
                    complete = bound != "unresolved" && faces[id].Edges.Except(shared).Except(rim.Edges)
                        .All(k => owners[k].Count == 1 && Geometry(k).IsLine);
                }
                catch (DomainException error) when (ConeUnavailable(error)) { }
                catch (Teigha.Runtime.Exception) { }
            }
            return new(parent, id, shared, side.Diameter!.Value, Point(side.Origin), Point(side.Direction), station,
                Point(anchor), rim == null ? null : Point(rim.Center), bound, complete);
        }
    }
}
