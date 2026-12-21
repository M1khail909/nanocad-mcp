using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record DraftingHygieneRequest(double Tolerance, bool IgnoreSameEntity);

public sealed record DraftingSegment(string Handle, int SegmentIndex, string Layer, double X1, double Y1, double Z1, double X2, double Y2, double Z2);

public sealed record ZeroLengthFinding(string handle, int segment_index, string layer, double[] point, double length);

public sealed record CollinearOverlapFinding(string first_handle, int first_segment_index, string first_layer,
    string second_handle, int second_segment_index, string second_layer, string kind,
    double[] overlap_start, double[] overlap_end, double overlap_length);

public sealed record DraftingHygieneAuditResult(ZeroLengthFinding[] ZeroLengthSegments, CollinearOverlapFinding[] Overlaps);

public static class DraftingHygiene
{
    public const string Mode = "drafting_hygiene";
    public const double DefaultTolerance = 1e-3;

    public const int MaxSegments = 2048;

    public static void CheckSize(int count)
    {
        if (count > MaxSegments)
            throw new DomainException("RESULT_TOO_LARGE", $"Select at most {MaxSegments} segments per audit, including curved spans.");
    }

    public static GeometryAnalysisArguments Parse(JsonElement input)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var read = new Dictionary<string, JsonElement>();
        double tolerance = DefaultTolerance;
        bool ignoreSameEntity = true;
        foreach (var p in input.EnumerateObject())
        {
            if (!names.Add(p.Name)) throw new DomainException("INVALID_ARGUMENT", "Duplicate argument: " + p.Name);
            switch (p.Name)
            {
                case "mode":
                    break;
                case "tolerance":
                    if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetDouble(out tolerance) ||
                        !double.IsFinite(tolerance) || tolerance < 1e-9 || tolerance > 1000.0)
                        throw new DomainException("INVALID_ARGUMENT", "tolerance must be a finite number between 1e-9 and 1000.");
                    break;
                case "ignore_same_entity":
                    if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new DomainException("INVALID_ARGUMENT", "ignore_same_entity must be a boolean.");
                    ignoreSameEntity = p.Value.GetBoolean();
                    break;
                default:
                    read.Add(p.Name, p.Value);
                    break;
            }
        }
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "bridge_instance_id", "document_id", "expected_revision", "mode", "handles", "tolerance", "ignore_same_entity"
        };
        if (names.Except(allowed).Any())
            throw new DomainException("INVALID_ARGUMENT", "drafting_hygiene accepts bridge_instance_id, document_id, expected_revision, mode, handles, and optional tolerance and ignore_same_entity.");
        var args = Validation.Parse("inspect_objects", Wire.Element(read));
        if (args.BridgeId == null || args.DocumentId == null || args.ExpectedRevision == null || args.Handles is not { Length: > 0 })
            throw new DomainException("INVALID_ARGUMENT", "drafting_hygiene requires bridge_instance_id, document_id, expected_revision and a nonempty handles list.");
        return new(args, Mode, null) { DraftingHygiene = new(tolerance, ignoreSameEntity) };
    }

    public static DraftingHygieneAuditResult Audit(IReadOnlyList<DraftingSegment> segments, double tolerance = DefaultTolerance, bool ignoreSameEntity = true, Action? cancel = null)
    {
        CheckSize(segments.Count);
        var zeroLength = new List<ZeroLengthFinding>();
        var valid = new List<(DraftingSegment Seg, double Len, double Ux, double Uy, double Uz)>();

        foreach (var seg in segments)
        {
            double dx = seg.X2 - seg.X1, dy = seg.Y2 - seg.Y1, dz = seg.Z2 - seg.Z1;
            double len = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (!double.IsFinite(len)) throw new DomainException("INVALID_GEOMETRY", "Segment length is not finite.");
            if (len <= tolerance)
                zeroLength.Add(new(seg.Handle, seg.SegmentIndex, seg.Layer, [seg.X1, seg.Y1, seg.Z1], len));
            else
                valid.Add((seg, len, dx / len, dy / len, dz / len));
        }

        var overlaps = new List<CollinearOverlapFinding>();
        for (int i = 0; i < valid.Count; i++)
        {
            cancel?.Invoke();
            var (a, lenA, uxA, uyA, uzA) = valid[i];
            for (int j = i + 1; j < valid.Count; j++)
            {
                var (b, lenB, uxB, uyB, uzB) = valid[j];
                if (ignoreSameEntity && string.Equals(a.Handle, b.Handle, StringComparison.Ordinal)) continue;

                // Parallel check via cross product magnitude
                double cx = uyA * uzB - uzA * uyB;
                double cy = uzA * uxB - uxA * uzB;
                double cz = uxA * uyB - uyA * uxB;
                double sinAngle = Math.Sqrt(cx * cx + cy * cy + cz * cz);
                double maxLen = Math.Max(lenA, lenB);
                if (sinAngle * maxLen > tolerance) continue;

                // Collinearity check: perpendicular distance from B endpoints to infinite line A
                if (PointToLineDistance(b.X1, b.Y1, b.Z1, a.X1, a.Y1, a.Z1, uxA, uyA, uzA) > tolerance) continue;
                if (PointToLineDistance(b.X2, b.Y2, b.Z2, a.X1, a.Y1, a.Z1, uxA, uyA, uzA) > tolerance) continue;

                // Project B endpoints onto A's parameter axis [0, lenA]
                double t1 = (b.X1 - a.X1) * uxA + (b.Y1 - a.Y1) * uyA + (b.Z1 - a.Z1) * uzA;
                double t2 = (b.X2 - a.X1) * uxA + (b.Y2 - a.Y1) * uyA + (b.Z2 - a.Z1) * uzA;
                double bMin = Math.Min(t1, t2);
                double bMax = Math.Max(t1, t2);

                double oStart = Math.Max(0.0, bMin);
                double oEnd = Math.Min(lenA, bMax);
                double oLen = oEnd - oStart;
                if (oLen <= tolerance) continue;

                bool exact = Math.Abs(bMin) <= tolerance && Math.Abs(bMax - lenA) <= tolerance;
                double[] pStart = [a.X1 + uxA * oStart, a.Y1 + uyA * oStart, a.Z1 + uzA * oStart];
                double[] pEnd = [a.X1 + uxA * oEnd, a.Y1 + uyA * oEnd, a.Z1 + uzA * oEnd];
                if (overlaps.Count >= 1024) throw new DomainException("RESULT_TOO_LARGE", "More than 1024 overlaps. Reduce the selection.");
                overlaps.Add(new(a.Handle, a.SegmentIndex, a.Layer, b.Handle, b.SegmentIndex, b.Layer,
                    exact ? "exact_duplicate" : "collinear_overlap", pStart, pEnd, oLen));
            }
        }
        return new(zeroLength.ToArray(), overlaps.ToArray());
    }

    private static double PointToLineDistance(double px, double py, double pz, double ox, double oy, double oz, double ux, double uy, double uz)
    {
        double vx = px - ox, vy = py - oy, vz = pz - oz;
        double proj = vx * ux + vy * uy + vz * uz;
        double rx = vx - proj * ux, ry = vy - proj * uy, rz = vz - proj * uz;
        return Math.Sqrt(rx * rx + ry * ry + rz * rz);
    }
}
