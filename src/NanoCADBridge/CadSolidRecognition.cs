using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

// Consume the topology reader's current wrappers while they are still live.
// Only finite value types leave this scope. See SDK 26 ncNET_ref_en.chm,
// Brep.Faces, Face.Loops, ExternalBoundedSurface.BaseSurface and Solid3d.CopyEdge.
internal static partial class CadSolidMeasurement409
{
    private static RecognitionPoint RP(Point3d p) => new(Number(p.X), Number(p.Y), Number(p.Z));
    private static RecognitionPoint RV(Vector3d v) => new(Number(v.X), Number(v.Y), Number(v.Z));
    internal static RecognitionFace RecognitionSupport(string key, Teigha.Geometry.Surface surface, bool planar,
        bool oriented, string[][] loops, Action cancel)
    {
        RecognitionFace Other(string reason) => new(key, "other", default, default, 0, loops, reason);
        try
        {
            cancel();
            if (planar)
            {
                var p = ReadPlane(surface, key, cancel);
                return new(key, "plane", RP(p.Origin), RV(oriented ? p.Normal : -p.Normal), 0, loops);
            }
            if (surface is Cylinder || surface is ExternalBoundedSurface bounded && bounded.IsCylinder)
            {
                var c = ReadCylinder(surface, key, cancel);
                return new(key, "cylinder", RP(c.Origin), RV(c.Direction), c.Diameter!.Value / 2, loops);
            }
            return Other("This surface does not expose a supported plane or circular cylinder.");
        }
        catch (DomainException ex) when (ex.Error.code is "NATIVE_FACE_PLANE_UNAVAILABLE" or "UNSUPPORTED_MEASUREMENT_GEOMETRY" or "DEGENERATE_GEOMETRY")
        { return Other(ex.Error.code); }
        catch (Teigha.Runtime.Exception ex) { return Other(ex.ErrorStatus.ToString()); }
    }
    internal static RecognitionEdge RecognitionBoundary(string key, Curve copy)
    {
        return copy switch
        {
            Line line => new(key, "line", Number(line.StartPoint.DistanceTo(line.EndPoint)), RP(line.StartPoint), RP(line.EndPoint)),
            Circle ring => new(key, "circle", Number(2 * Math.PI * ring.Radius), Center: RP(ring.Center), Radius: Number(ring.Radius),
                Axis: RV(ring.Normal.GetNormal())),
            Arc arc => new(key, "arc", Number(arc.Length), RP(arc.StartPoint), RP(arc.EndPoint), RP(arc.Center), Number(arc.Radius),
                RP(arc.GetPointAtParameter((arc.StartParam + arc.EndParam) / 2)), RV(arc.Normal.GetNormal())),
            _ => new(key, "other", null)
        };
    }

    // The original B-rep and every copied edge have already been released.
    // Native sectioning is restricted to wall candidates on the requested page.
    internal static RecognitionFinding RecognitionWall(Solid3d body, RecognitionFinding item, double? minimum, Action check)
    {
        RecognitionFinding Unknown(string reason) => item with
        {
            kind = "unconfirmed_wall",
            confidence = "unresolved",
            evidence = "Native section unavailable. Support separation is not thickness. " + reason
        };
        try
        {
            check(); var a = item.points_wcs[0]; var b = item.points_wcs[1];
            var start = new Point3d(a[0], a[1], a[2]); var end = new Point3d(b[0], b[1], b[2]);
            var x = (end - start).GetNormal();
            var seed = Math.Abs(x.X) <= Math.Abs(x.Y) && Math.Abs(x.X) <= Math.Abs(x.Z) ? Vector3d.XAxis :
                Math.Abs(x.Y) <= Math.Abs(x.Z) ? Vector3d.YAxis : Vector3d.ZAxis;
            var y = item.directions_wcs.Length == 2 && item.directions_wcs[1] is [var u, var v, var w]
                ? new Vector3d(u, v, w).GetNormal() : x.CrossProduct(seed).GetNormal();
            var frame = new SketchPlaneSpec(new(start.X, start.Y, start.Z), new(x.X, x.Y, x.Z), new(y.X, y.Y, y.Z));
            using var section = CadPlanarSection.Open(body, frame, check);
            if (section.Region == null) return Unknown(section.Status);
            section.BoundaryCurves();
            double span = Number(start.DistanceTo(end));
            double margin = Math.Max(span, Tolerance.Global.EqualPoint * 4);
            var runs = new List<SectionRun>();
            object measured = CadSolidSectionAnalysis.Measure(section, [new(-margin, 0), new(span + margin, 0)], check,
                (kind, from, to) => runs.Add(new(kind, from, to)));
            check();
            if (measured is not bool || runs.Count == 0) return Unknown("No section intervals.");
            return SolidRecognition.WallEvidence(item, runs, margin, margin + span, Tolerance.Global.EqualPoint, minimum);
        }
        catch (DomainException ex) when (ex.Error.code is "SECTION_UNAVAILABLE" or "SECTION_BOUNDARY_UNAVAILABLE" or
            "NATIVE_RELATION_MISMATCH" or "POINT_OUTSIDE_SECTION_PLANE" or "INVALID_GEOMETRY" or "NATIVE_CONTAINMENT_MISMATCH")
        { return Unknown(ex.Error.code); }
        catch (Teigha.Runtime.Exception ex) { return Unknown(ex.ErrorStatus.ToString()); }
    }
}
