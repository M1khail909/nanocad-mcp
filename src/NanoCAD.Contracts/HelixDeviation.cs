namespace NanoCAD.Contracts;

public sealed record HelixWitness(double parameter, double[] point_wcs, double radius, double radial_deviation,
    double axial_position, double signed_turns, double lead_error);
public sealed record HelixMeasurement(int span_count, double nominal_radius, double nominal_pitch, double nominal_turns,
    bool nominal_right_handed, double? radius_tolerance, string radius_status, double maximum_radial_deviation,
    double signed_turns, double turn_error, double? mean_pitch, string handedness,
    HelixWitness start, HelixWitness end, HelixWitness minimum, HelixWitness maximum, HelixWitness worst_lead);

// Work in local homogeneous coordinates. A uniform parameter grid misses radial extrema,
// especially where the native winding changes curvature near its terminals.
public static class HelixDeviation
{
    private readonly record struct H(double X, double Y, double Z, double W)
    {
        public static H operator *(H a, double s) => new(a.X * s, a.Y * s, a.Z * s, a.W * s);
        public static H operator +(H a, H b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z, a.W + b.W);
        public static H Blend(H a, H b, double t) => a * (1 - t) + b * t;
    }
    private static DomainException Unresolved(string reason) => new("HELIX_DEVIATION_UNAVAILABLE", reason);

    public static HelixMeasurement Measure(HelixInspection nominal, int degree, double[] knots, double[][] controls,
        double[] weights, double start, double end, Action check)
    {
        if (degree < 1 || degree >= controls.Length || knots.Length != (long)controls.Length + degree + 1 ||
            weights.Length != 0 && weights.Length != controls.Length || knots.Any(v => !double.IsFinite(v)) ||
            knots.Skip(1).Where((v, i) => v < knots[i]).Any() || !(end > start) ||
            start < knots[degree] || end > knots[controls.Length] ||
            weights.Any(w => !double.IsFinite(w) || !(w > 0)))
            throw Unresolved("Expected a consistent open NURBS domain with finite positive weights.");
        var origin = nominal.AxisOrigin;
        var z = nominal.Axis;
        var x = nominal.Radial;
        var y = DrawingWorkplane.Normal(new(origin, z, x));
        var points = new H[controls.Length];
        double scale = weights.Length == 0 ? 1 : weights.Max();
        for (int i = 0; i < points.Length; i++)
        {
            check();
            var c = controls[i];
            if (c.Length != 3 || c.Any(v => !double.IsFinite(v))) throw Unresolved("Invalid WCS control point.");
            var offset = new Point3(c[0] - origin.X, c[1] - origin.Y, c[2] - origin.Z);
            points[i] = new H(DrawingWorkplane.Dot(offset, x), DrawingWorkplane.Dot(offset, y),
                DrawingWorkplane.Dot(offset, z), 1) * (weights.Length == 0 ? 1 : weights[i] / scale);
        }

        HelixWitness? first = null, last = null, low = null, high = null, lead = null;
        int count = 0, winding = 0, rise = 0;
        double phase = 0, previous = 0;
        double sign = nominal.RightHanded ? 1 : -1;
        for (int span = degree; span < points.Length; span++)
        {
            check();
            double a = Math.Max(start, knots[span]), b = Math.Min(end, knots[span + 1]);
            if (!(a < b)) continue;
            if (a > start && knots[span - degree] == knots[span])
                throw Unresolved("A discontinuous knot prevents continuous phase recovery.");
            count++;
            var bezier = Span(points, knots, degree, span, a, b, check);
            double[] X = bezier.Select(p => p.X).ToArray(), Y = bezier.Select(p => p.Y).ToArray();
            double[] Z = bezier.Select(p => p.Z).ToArray(), W = bezier.Select(p => p.W).ToArray();
            double[] dx = Derivative(X), dy = Derivative(Y), dz = Derivative(Z), dw = Derivative(W);
            double[] Mul(double[] p, double[] q) => Multiply(p, q, check);
            var r2 = Add(Mul(X, X), Mul(Y, Y));
            var radial = Add(Mul(Add(Mul(X, dx), Mul(Y, dy)), W), Mul(r2, dw), -1);
            var angle = Add(Mul(X, dy), Mul(Y, dx), -1);
            var axial = Add(Mul(dz, W), Mul(Z, dw), -1);
            // d(z - pitch * atan2(y,x) / 2pi), with positive denominators cleared.
            var departure = Add(Mul(axial, r2), Mul(angle, Mul(W, W)), -sign * nominal.Pitch / Math.Tau);
            var sites = new SortedSet<double> { 0, 1 };
            foreach (var poly in new[] { X, Y, radial, angle, axial, departure })
                Roots(poly, sites, check);
            foreach (double u in sites)
            {
                check();
                if (u == 0 && last != null) continue;
                H p = Evaluate(bezier, u);
                double px = p.X / p.W, py = p.Y / p.W, height = p.Z / p.W;
                double radius = Math.Sqrt(px * px + py * py);
                if (!double.IsFinite(radius) || !double.IsFinite(height) || !(radius > 0))
                    throw Unresolved("The path touches the axis or has no reliable radial direction.");
                double theta = Math.Atan2(py, px);
                if (last == null) phase = theta;
                else
                {
                    // Both coordinate-axis crossings split the curve into continuous quadrants.
                    double delta = Math.IEEERemainder(theta - previous, Math.Tau);
                    if (Math.Abs(delta) > Math.PI / 2 + 1e-7)
                        throw Unresolved("The path passes too close to the axis to unwrap its angle reliably.");
                    phase += delta;
                    if (Math.Abs(delta) > 1e-12) winding |= delta > 0 ? 1 : 2;
                    if (Math.Abs(height - last.axial_position) > 1e-12 * Math.Max(1, Math.Abs(height)))
                        rise |= height > last.axial_position ? 1 : 2;
                }
                previous = theta;
                double[] wcs = [origin.X+x.X*px+y.X*py+z.X*height, origin.Y+x.Y*px+y.Y*py+z.Y*height,
                    origin.Z+x.Z*px+y.Z*py+z.Z*height];
                double error = height - sign * nominal.Pitch * phase / Math.Tau;
                if (!double.IsFinite(error) || wcs.Any(c => !double.IsFinite(c)))
                    throw Unresolved("The requested comparison exceeds numeric precision.");
                var candidate = new HelixWitness(u == 1 ? b : a + (b - a) * u, wcs, radius, radius - nominal.Radius, height,
                    phase / Math.Tau, error);
                first ??= candidate;
                last = candidate;
                if (low == null || radius < low.radius) low = candidate;
                if (high == null || radius > high.radius) high = candidate;
                if (lead == null || Math.Abs(error) > Math.Abs(lead.lead_error)) lead = candidate;
            }
        }
        if (first == null || last == null || low == null || high == null || lead == null)
            throw Unresolved("The selected curve has no nonempty native spans.");
        double turns = last.signed_turns - first.signed_turns;
        double maximum = Math.Max(Math.Abs(low.radial_deviation), Math.Abs(high.radial_deviation));
        bool monotonic = winding is 1 or 2 && rise is 1 or 2 && Math.Abs(turns) > 1e-12;
        double? pitch = monotonic ? Math.Abs((last.axial_position - first.axial_position) / turns) : null;
        string hand = monotonic ? winding == rise ? "right" : "left" : "undetermined";
        if (!double.IsFinite(turns) || (pitch.HasValue && !double.IsFinite(pitch.Value)))
            throw Unresolved("The winding pitch is numerically unresolved.");
        return new(count, nominal.Radius, nominal.Pitch, nominal.Turns, nominal.RightHanded,
            nominal.RadiusTolerance, nominal.RadiusTolerance is not double tolerance ? "not_requested" :
                maximum > tolerance ? "outside_tolerance" : "within_tolerance",
            maximum, turns, sign * turns - nominal.Turns, pitch, hand, first, last, low, high, lead);
    }

    // Polynomial de Boor recursion in Bernstein form on the active portion of one knot span.
    private static H[] Span(H[] controls, double[] knots, int degree, int span, double a, double b, Action check)
    {
        var row = new H[degree + 1][];
        for (int i = 0; i <= degree; i++) row[i] = [controls[span - degree + i]];
        for (int order = 1; order <= degree; order++)
            for (int j = degree; j >= order; j--)
            {
                check();
                int k = span - degree + j;
                double width = knots[k + degree - order + 1] - knots[k];
                if (!(width > 0) || !double.IsFinite(width)) throw Unresolved("The native knot interval is unresolved.");
                double lo = (a - knots[k]) / width, hi = (b - knots[k]) / width;
                var next = new H[order + 1];
                for (int i = 0; i <= order; i++)
                {
                    double part = (double)i / order;
                    if (i < order) next[i] += H.Blend(row[j - 1][i], row[j][i], lo) * (1 - part);
                    if (i > 0) next[i] += H.Blend(row[j - 1][i - 1], row[j][i - 1], hi) * part;
                }
                row[j] = next;
            }
        return row[degree];
    }

    private static H Evaluate(H[] controls, double u)
    {
        var row = (H[])controls.Clone();
        for (int n = row.Length - 1; n > 0; n--)
            for (int i = 0; i < n; i++) row[i] = H.Blend(row[i], row[i + 1], u);
        return row[0];
    }

    private static double[] Derivative(double[] a) =>
        Enumerable.Range(0, a.Length - 1).Select(i => (a[i + 1] - a[i]) * (a.Length - 1)).ToArray();
    private static double[] Add(double[] a, double[] b, double factor = 1) =>
        a.Select((v, i) => v + factor * b[i]).ToArray();

    // Each product coefficient is a weighted average of products. Start at the largest
    // binomial weight and use ratios to keep even high-degree factors in range.
    private static double[] Multiply(double[] a, double[] b, Action check)
    {
        int m = a.Length - 1, n = b.Length - 1;
        var c = new double[m + n + 1];
        for (int k = 0; k <= m + n; k++)
        {
            check();
            int min = Math.Max(0, k - n), max = Math.Min(k, m);
            int mid = Math.Clamp((int)((double)(k + 1) * (m + 1) / (m + n + 2)), min, max);
            double sum = a[mid] * b[k - mid], total = 1, w = 1;
            for (int i = mid; i < max; i++)
            {
                w *= (double)(m - i) / (i + 1) * (k - i) / (n - k + i + 1);
                total += w;
                sum += w * a[i + 1] * b[k - i - 1];
            }
            w = 1;
            for (int i = mid; i > min; i--)
            {
                w *= (double)i / (m - i + 1) * (n - k + i) / (k - i + 1);
                total += w;
                sum += w * a[i - 1] * b[k - i + 1];
            }
            c[k] = sum / total;
        }
        return c;
    }

    private static void Roots(double[] coefficients, SortedSet<double> sites, Action check,
        double a = 0, double b = 1)
    {
        check();
        if (coefficients.Any(v => !double.IsFinite(v))) throw Unresolved("NURBS polynomial coefficients overflowed.");
        if (coefficients[0] == 0) sites.Add(a);
        if (coefficients[^1] == 0) sites.Add(b);
        if (coefficients.All(v => v >= 0) || coefficients.All(v => v <= 0)) return;
        double mid = a + (b - a) * .5;
        if (b - a <= 1e-13) { sites.Add(mid); return; }
        var values = (double[])coefficients.Clone();
        var left = new double[values.Length];
        var right = new double[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            left[i] = values[0];
            right[values.Length - 1 - i] = values[values.Length - 1 - i];
            for (int j = 0; j < values.Length - 1 - i; j++) values[j] = .5 * values[j] + .5 * values[j + 1];
        }
        Roots(left, sites, check, a, mid);
        Roots(right, sites, check, mid, b);
    }
}
