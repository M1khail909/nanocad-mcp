using NanoCAD.Contracts;

namespace NanoCADBridge;

// These checks compare a complete physical pattern after independent ownership
// checks. They never establish a correspondence between native object IDs.
internal static class ArrayPlacement
{
    internal static AssociativeArrayPitchObservation Measure(
        IReadOnlyList<(double Station, double Distance)> locations, int count,
        double pitch, double length, Action cancel)
    {
        AssociativeArrayPitchObservation Missing(string reason) => new("unavailable", pitch, null, null, reason);
        if (count < 2 || locations.Count != count) return Missing("incomplete_insertion_run");
        if (!double.IsFinite(length) || length <= 0 || !double.IsFinite(pitch) || pitch <= 0)
            return Missing("invalid_measure_frame");
        double tolerance = Math.Max(1e-8, 1e-9 * pitch);
        if (pitch <= 2 * tolerance) return Missing("spacing_below_measurement_resolution");
        var stations = new double[count];
        for (int i = 0; i < count; i++)
        {
            cancel();
            var (station, distance) = locations[i];
            if (!double.IsFinite(station) || !double.IsFinite(distance)) return Missing("invalid_insertion");
            if (Math.Abs(distance) > tolerance) return Missing("insertion_off_path");
            if (station < -tolerance || station > length + tolerance) return Missing("insertion_beyond_path");
            stations[i] = station;
        }
        Array.Sort(stations);
        double minimum = double.PositiveInfinity, maximum = 0;
        for (int i = 1; i < count; i++)
        {
            cancel();
            double gap = stations[i] - stations[i - 1];
            minimum = Math.Min(minimum, gap);
            maximum = Math.Max(maximum, gap);
        }
        if (Math.Abs(minimum - pitch) > tolerance || Math.Abs(maximum - pitch) > tolerance)
            return new("mismatch", pitch, minimum, maximum, "measured_spacing_differs");
        // The installed direction flag is write-only. An unoffset run may
        // start at either end, but a shifted set is not a verified placement.
        if (Math.Abs(stations[0]) > tolerance && Math.Abs(stations[^1] - length) > tolerance)
            return new("unavailable", pitch, minimum, maximum, "insertion_run_not_anchored");
        return new("matches", pitch, minimum, maximum, null);
    }

    internal static string? PitchWarning(AssociativeArrayPitchObservation pitch, bool spacingRequested)
    {
        if (pitch.state == "mismatch")
            return FormattableString.Invariant($"NATIVE_ARRAY_ITEM_REGENERATION_MISMATCH: Stored spacing {pitch.stored_spacing:R}. Measured adjacent insertions on the live straight path have minimum spacing {pitch.minimum_spacing:R} and maximum spacing {pitch.maximum_spacing:R}. The physical pattern does not match the stored parameter. Inspect the drawing and any item overrides before using these positions.");
        return pitch.state == "unavailable" && spacingRequested
            ? "NATIVE_ARRAY_ITEM_REGENERATION_UNCONFIRMED: The stored spacing could not be verified against native insertions (" +
                pitch.reason + "). Inspect the physical pattern before relying on the parameter."
            : null;
    }

    internal static bool Polar(IReadOnlyList<Point2> anchors, Point2 center, int count, double radius,
        double startDegrees, double stepDegrees, Action cancel)
    {
        if (count <= 0 || anchors.Count != count || !double.IsFinite(radius) || radius <= 0 ||
            !double.IsFinite(startDegrees) || !double.IsFinite(stepDegrees)) return false;
        var observed = new double[count];
        var expected = new double[count];
        double tolerance = Math.Max(1e-8, radius * 1e-9);
        static double Angle(double value)
        {
            double normalized = value % 360;
            if (normalized < 0) normalized += 360;
            return normalized > 360 - 1e-7 || normalized < 1e-7 ? 0 : normalized;
        }
        for (int i = 0; i < count; i++)
        {
            cancel();
            double x = anchors[i].X - center.X, y = anchors[i].Y - center.Y;
            double length = Math.Sqrt(x * x + y * y);
            if (!double.IsFinite(length) || Math.Abs(length - radius) > tolerance) return false;
            observed[i] = Angle(Math.Atan2(y, x) * 180 / Math.PI);
            expected[i] = Angle(startDegrees % 360 + i * (stepDegrees % 360));
        }
        Array.Sort(observed);
        Array.Sort(expected);
        for (int i = 0; i < count; i++)
        {
            cancel();
            if (Math.Abs(observed[i] - expected[i]) > 1e-7) return false;
        }
        return true;
    }
}
