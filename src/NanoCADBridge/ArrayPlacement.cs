using NanoCAD.Contracts;

namespace NanoCADBridge;

// These checks compare a complete physical pattern after independent ownership
// checks. They never establish a correspondence between native object IDs.
internal static class ArrayPlacement
{
    internal static PathArrayInsertionObservation MissingOrigins(string reason) => new("unavailable", null, null, reason);

    // Count exact WCS origins only. Near points, orientations and path stations
    // require separate observations. A partial scan cannot give either total.
    internal static PathArrayInsertionObservation ObserveOrigins(IEnumerable<(double X, double Y, double Z)> origins, Action cancel)
    {
        var distinct = new HashSet<(double, double, double)>();
        long count = 0;
        foreach (var point in origins)
        {
            cancel();
            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z))
                return MissingOrigins("nonfinite_insertion_origin");
            distinct.Add(point);
            count++;
        }
        return count == 0 ? MissingOrigins("no_materialized_insertions") : new("observed", count, distinct.Count, null);
    }

    internal static string? InsertionWarning(PathArrayInsertionObservation value) =>
        value.state == "observed" && value.insertion_count > value.distinct_origin_count
            ? $"PATH_ARRAY_COINCIDENT_ORIGINS: {value.insertion_count} non-erased nested insertions share {value.distinct_origin_count} distinct WCS origins. " +
              "Origins alone cannot establish identical transforms or visible item count. Do not remove inserts on this evidence. Recheck after a DWG save and reopen."
            : null;

    // nanoCAD 26 can expose repeated locators AND coincident nested inserts
    // after a DWG open. Check the two multisets independently. A location
    // never establishes correspondence between an insertion and a locator.
    internal sealed record Run(int Count, string Owner, Dictionary<int, int> Locators,
        Dictionary<string, double[]> Inserts)
    {
        internal bool Complete(Action cancel)
        {
            if (Count <= 0 || Locators.Count != Count || Inserts.Count < Count) return false;
            var positions = new Dictionary<(double, double, double), int>();
            foreach (var m in Inserts.Values)
            {
                cancel();
                if (m.Length != 16 || !m.All(double.IsFinite)) return false;
                var key = (m[3], m[7], m[11]);
                positions[key] = positions.GetValueOrDefault(key) + 1;
            }
            if (positions.Count != Count) return false;
            var sizes = new Dictionary<int, int>();
            foreach (var (index, copies) in Locators)
            {
                cancel();
                if (index < 0 || index >= Count || copies <= 0) return false;
                sizes[copies] = sizes.GetValueOrDefault(copies) + 1;
            }
            foreach (int copies in positions.Values)
            {
                cancel();
                if (sizes.GetValueOrDefault(copies) == 0) return false;
                sizes[copies]--;
            }
            return true;
        }

        internal bool RetainsPriorDuplicates(Run before, Action cancel)
        {
            if (Owner != before.Owner || Count <= before.Count || before.Inserts.Count <= before.Count ||
                Inserts.Count - before.Inserts.Count != Count - before.Count ||
                !before.Complete(cancel) || !Complete(cancel)) return false;
            foreach (var (index, copies) in Locators)
            {
                cancel();
                if (copies != before.Locators.GetValueOrDefault(index, 1)) return false;
            }
            foreach (var (id, original) in before.Inserts)
            {
                cancel();
                if (!Inserts.TryGetValue(id, out var current) || !original.SequenceEqual(current)) return false;
            }
            return true;
        }
    }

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
