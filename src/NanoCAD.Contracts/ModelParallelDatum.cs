namespace NanoCAD.Contracts;

public sealed record DatumSupportPlane(double[] origin_wcs, double[] normal_wcs);
public sealed record ModelParallelDatumRelation(string kind, string source_body_id, string face_id,
    DatumSupportPlane face_geometry, string? second_face_id, DatumSupportPlane? second_face_geometry,
    double signed_offset, double? signed_face_separation, string source_token);

// All signed distances use the first face's measured WCS normal. The SDK may
// choose the opposite normal for the resulting plane or a different U/V origin.
public static class ModelParallelDatumGeometry
{
    private static double Dot(double[] u, double[] v) => u[0] * v[0] + u[1] * v[1] + u[2] * v[2];

    public static void Validate(DatumSupportPlane plane)
    {
        if (plane.origin_wcs.Length != 3 || plane.normal_wcs.Length != 3 ||
            !plane.origin_wcs.All(double.IsFinite) || !plane.normal_wcs.All(double.IsFinite) ||
            Math.Abs(Dot(plane.normal_wcs, plane.normal_wcs) - 1) > 1e-8)
            throw new DomainException("INVALID_GEOMETRY", "A datum source needs a finite origin and a unit normal.");
    }

    public static double SignedDistance(DatumSupportPlane first, DatumSupportPlane other)
    {
        Validate(first);
        Validate(other);
        double sign = Dot(first.normal_wcs, other.normal_wcs) < 0 ? -1 : 1;
        for (int i = 0; i < 3; ++i)
            if (Math.Abs(first.normal_wcs[i] - sign * other.normal_wcs[i]) > 1e-8)
                throw new DomainException("NONPARALLEL_DATUM_PLANES", "The selected planes must be parallel.");
        double d = Dot(other.origin_wcs.Zip(first.origin_wcs, (a, b) => a - b).ToArray(), first.normal_wcs);
        if (!double.IsFinite(d)) throw new DomainException("INVALID_GEOMETRY", "The measured datum distance is not finite.");
        return d;
    }

    public static double Separation(DatumSupportPlane first, DatumSupportPlane second)
    {
        double distance = SignedDistance(first, second);
        if (Math.Abs(distance) <= 1e-7)
            throw new DomainException("COINCIDENT_DATUM_PLANES", "The two supporting planes must be distinct.");
        return distance;
    }

    public static void VerifyDistance(double actual, double expected)
    {
        if (!double.IsFinite(actual) || !double.IsFinite(expected) || Math.Abs(actual - expected) > 1e-7)
            throw new DomainException("NATIVE_DATUM_MISMATCH", "The actual oriented distance differs from the requested dependent plane position.");
    }
}
