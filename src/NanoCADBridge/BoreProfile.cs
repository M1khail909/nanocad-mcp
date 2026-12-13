namespace NanoCADBridge;

internal sealed record BoreStage(string face_id, double diameter, double start_station, double end_station, double depth);
internal sealed record BoreCone(string face_id, string kind, double start_station, double end_station, double start_diameter,
    double end_diameter, double depth, double included_angle_degrees, double[] supporting_apex_wcs)
{
    // Measure the residual normal to the cone. A radius comparison via
    // tan(halfAngle) would amplify round-off on a near-planar taper.
    internal static bool Fits(double station, double radius, double apex, double halfAngle, double tol) =>
        Math.Abs(Math.Abs(station - apex) * Math.Sin(halfAngle) - radius * Math.Cos(halfAngle)) <= tol;

    internal static bool IsApexEdge(double radius, double centerOffset, double minOffset, double maxOffset,
        bool soleOwner, double tol) =>
        soleOwner && radius <= tol && centerOffset <= tol && minOffset <= tol && maxOffset <= tol;
}
internal sealed record BoreEnd(string kind, double station, string? face_id, string[] edge_ids, double[] center_wcs);
internal sealed record BoreBranch(string stage_face_id, string face_id, string[] edge_ids, double diameter, double[] axis_origin,
    double[] axis_direction, double station, double[] axis_anchor_wcs, double[]? rim_center_wcs, string? rim_kind, bool profile_complete);
internal sealed record BoreIssue(string stage_face_id, string? neighbor_face_id, string[] edge_ids, string reason);

internal sealed record BoreProfile(string selected_face_id, double[] axis_origin, double[] axis_direction, BoreStage[] stages,
    BoreCone[] conical_sections, string[] shoulder_face_ids, BoreEnd[] ends, BoreBranch[] side_passages, BoreIssue[] unresolved,
    double cylindrical_depth, double? total_depth, string form, bool complete)
{
    // A stepped profile must tile the full measured span exactly once before
    // it can contribute to a drawing count. IDs are local to each occurrence.
    internal bool Comparable(double tol)
    {
        if (!complete || total_depth == null || ends.Length != 2 || stages.Length == 0 || unresolved.Length != 0 ||
            side_passages.Any(b => !b.profile_complete || b.rim_center_wcs == null)) return false;
        return Continuous(stages, conical_sections, ends, tol);
    }

    internal static bool Continuous(BoreStage[] stages, BoreCone[] conical_sections, BoreEnd[] ends, double tol)
    {
        if (ends.Length != 2) return false;
        double cursor = ends[0].station;
        var spans = stages.Select(s => (s.start_station, s.end_station))
            .Concat(conical_sections.Select(c => (c.start_station, c.end_station))).OrderBy(s => s.start_station);
        foreach (var span in spans)
        {
            if (Math.Abs(span.start_station - cursor) > tol || span.end_station <= span.start_station) return false;
            cursor = span.end_station;
        }
        return Math.Abs(cursor - ends[1].station) <= tol;
    }

    // Compare profiles after translation only. Native axis signs and the choice
    // of cylindrical seed may differ. No caller-selected rounding or binning.
    internal bool Matches(BoreProfile other, double tol, double vectorTol)
    {
        if (!Comparable(tol) || !other.Comparable(tol) || form != other.form || stages.Length != other.stages.Length ||
            conical_sections.Length != other.conical_sections.Length || shoulder_face_ids.Length != other.shoulder_face_ids.Length ||
            side_passages.Length != other.side_passages.Length || Math.Abs(total_depth!.Value - other.total_depth!.Value) > tol)
            return false;
        static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        bool Parallel(double[] a, double[] b)
        {
            double sign = Dot(a, b) < 0 ? -1 : 1;
            double x = a[0] - sign * b[0], y = a[1] - sign * b[1], z = a[2] - sign * b[2];
            return x * x + y * y + z * z <= vectorTol * vectorTol;
        }
        if (!Parallel(axis_direction, other.axis_direction)) return false;
        bool flip = Dot(axis_direction, other.axis_direction) < 0;
        var anchor = other.ends[flip ? 1 : 0];
        if (ends[0].kind != anchor.kind || ends[1].kind != other.ends[flip ? 0 : 1].kind) return false;
        bool Position(double a, double b) => Math.Abs((a - ends[0].station) - (flip ? anchor.station - b : b - anchor.station)) <= tol;
        bool SameOffset(double[] a, double[] b)
        {
            double squared = 0;
            for (int k = 0; k < 3; k++)
            {
                double d = (a[k] - ends[0].center_wcs[k]) - (b[k] - anchor.center_wcs[k]);
                squared += d * d;
            }
            return squared <= tol * tol;
        }
        if (!SameOffset(ends[1].center_wcs, other.ends[flip ? 0 : 1].center_wcs)) return false;
        for (int i = 0; i < stages.Length; i++)
        {
            var a = stages[i];
            var b = other.stages[flip ? stages.Length - i - 1 : i];
            if (Math.Abs(a.diameter - b.diameter) > tol || Math.Abs(a.depth - b.depth) > tol ||
                !Position(a.start_station, flip ? b.end_station : b.start_station) ||
                !Position(a.end_station, flip ? b.start_station : b.end_station)) return false;
            var pending = other.side_passages.Where(s => s.stage_face_id == b.face_id).ToList();
            foreach (var side in side_passages.Where(s => s.stage_face_id == a.face_id))
            {
                int match = pending.FindIndex(p => Math.Abs(side.diameter - p.diameter) <= tol && Position(side.station, p.station)
                    && side.rim_kind == p.rim_kind && Parallel(side.axis_direction, p.axis_direction)
                    && SameOffset(side.axis_anchor_wcs, p.axis_anchor_wcs) && SameOffset(side.rim_center_wcs!, p.rim_center_wcs!));
                if (match < 0) return false;
                pending.RemoveAt(match);
            }
            if (pending.Count != 0) return false;
        }
        for (int i = 0; i < conical_sections.Length; i++)
        {
            var a = conical_sections[i];
            var b = other.conical_sections[flip ? conical_sections.Length - i - 1 : i];
            if (a.kind != b.kind || Math.Abs(a.depth - b.depth) > tol ||
                !Position(a.start_station, flip ? b.end_station : b.start_station) ||
                !Position(a.end_station, flip ? b.start_station : b.end_station) ||
                Math.Abs(a.start_diameter - (flip ? b.end_diameter : b.start_diameter)) > tol ||
                Math.Abs(a.end_diameter - (flip ? b.start_diameter : b.end_diameter)) > tol ||
                Math.Abs(a.included_angle_degrees - b.included_angle_degrees) * (Math.PI / 180) > vectorTol) return false;
        }
        return true;
    }

    internal static string[][] Groups(IEnumerable<BoreProfile> profiles, double tol, double vectorTol, Action check)
    {
        var groups = new List<List<BoreProfile>>();
        foreach (var profile in profiles.OrderBy(p => p.selected_face_id, StringComparer.Ordinal))
        {
            check();
            if (!profile.Comparable(tol)) continue;
            // Matching only a representative can chain two out-of-tolerance members.
            var group = groups.Find(g => g.All(p => { check(); return p.Matches(profile, tol, vectorTol); }));
            if (group == null) groups.Add(group = new());
            group.Add(profile);
        }
        return groups.Select(g => g.Select(p => p.selected_face_id).ToArray()).ToArray();
    }
}

internal sealed record BoreInterval(string classification, double start_distance, double end_distance,
    double length, double[] start_wcs, double[] end_wcs)
{
    // Adjacent trims can report the same crossing a few floating point
    // increments apart. Keep the observed material end and adjust only the
    // void witness. Tangencies and unresolved intervals of measurable width
    // cannot establish a crossing.
    internal static BoreInterval[] ResolveCrossings(IReadOnlyList<BoreInterval> spans, double tol)
    {
        var result = new List<BoreInterval>(spans.Count);
        for (int i = 0; i < spans.Count; i++)
        {
            var current = spans[i];
            if (current.classification == "undetermined" && result.Count > 0 && result[^1].classification is "void" or "material")
            {
                var before = result[^1];
                int j = i;
                while (j < spans.Count && spans[j].classification == "undetermined" &&
                    spans[j].start_distance == spans[j - 1].end_distance &&
                    spans[j].end_distance - before.end_distance <= tol) j++;
                if (j > i && j < spans.Count && spans[j].start_distance == spans[j - 1].end_distance)
                {
                    var after = spans[j];
                    if (before.classification == "void" && after.classification == "material")
                    {
                        result[^1] = before with
                        {
                            end_distance = after.start_distance,
                            end_wcs = after.start_wcs,
                            length = after.start_distance - before.start_distance
                        };
                        result.Add(after);
                        i = j;
                        continue;
                    }
                    if (before.classification == "material" && after.classification == "void")
                    {
                        result.Add(after with
                        {
                            start_distance = before.end_distance,
                            start_wcs = before.end_wcs,
                            length = after.end_distance - before.end_distance
                        });
                        i = j;
                        continue;
                    }
                }
            }
            result.Add(current);
        }
        return result.ToArray();
    }
}

internal sealed record BoreMaterialResult(string condition, double? measured_material, bool? breakthrough, string threshold_status,
    string? unavailable_reason)
{
    internal static BoreMaterialResult Unknown(string reason) => new("unresolved", null, null, "unresolved", reason);

    internal static BoreMaterialResult Evaluate(string kind, IReadOnlyList<BoreInterval> segments,
        double required, double tol, double? floorDistance = null)
    {
        if (segments.Count == 0 || segments.Any(s => s.classification is not ("void" or "material") || s.length <= tol)
            || segments[0].classification != "void" || segments[^1].classification != "void")
            return Unknown("A complete unambiguous segment between void witnesses is required.");
        for (int i = 1; i < segments.Count; i++)
            if (segments[i].classification == segments[i - 1].classification ||
                Math.Abs(segments[i].start_distance - segments[i - 1].end_distance) > tol)
                return Unknown("A tangency or a gap in the section intervals prevents a continuity verdict.");
        var spans = segments.Where(s => s.classification == "material").ToArray();
        if (kind == "bottom" && (floorDistance == null || spans.Length == 0 || Math.Abs(spans[0].start_distance - floorDistance.Value) > tol))
            return Unknown("The first material boundary does not corroborate the measured bore bottom.");
        if (kind == "side_passage" && spans.Length > 0)
            return Unknown("The side opening has no uninterrupted void on the measured section segment.");
        double measured = spans.Length == 0 ? 0 : kind == "bottom" ? spans[0].length : spans.Min(s => s.length);
        string condition = spans.Length == 0 ? "breakthrough" : spans.Length > 1 ? "interrupted" : "continuous";
        return new(condition, measured, spans.Length == 0,
            measured < required ? "below_minimum" : "meets_minimum", null);
    }
}
