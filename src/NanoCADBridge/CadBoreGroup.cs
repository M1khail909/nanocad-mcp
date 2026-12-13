using NanoCAD.Contracts;
using Teigha.Geometry;

namespace NanoCADBridge;

internal static partial class CadSolidMeasurement409
{
    internal sealed partial class BoreInspection
    {
        private sealed record Missing(string face_id, string code, string reason);
        private sealed record Selection(string requested_face_id, string profile_face_id);
        private sealed record Band(string face, double low, double high);
        private sealed record ProbeLine(string kind, string selected_face_id, string wall_face_id, string? other_selected_face_id,
            string? other_face_id, double station, double? other_station, double[] from_wcs, double[] to_wcs,
            double[]? section_normal);
        private sealed record Probe(string kind, string selected_face_id, string wall_face_id, string? other_selected_face_id,
            string? other_face_id, double station, double? other_station, double[] from_wcs, double[] to_wcs,
            double[]? section_normal, BoreInterval[] intervals, BoreMaterialResult result);
        private sealed record Gap(string selected_face_id, string? other_face_id, double[]? section_point, string reason);
        private sealed record Observations(double minimum_material, Probe[] probes, Gap[] unmeasured, bool all_samples_resolved,
            string coverage);

        internal object ReadGroup(EntityRef source, string token, BoreGroupQuery query)
        {
            var size = new SerializedCapacity357(Wire.PayloadBudget, Check);
            var profiles = new List<BoreProfile>();
            var byStage = new Dictionary<string, string>(StringComparer.Ordinal);
            var selections = new List<Selection>();
            var missing = new List<Missing>();
            foreach (var id in query.FaceIds)
            {
                Check();
                if (!byStage.TryGetValue(id, out var profileId))
                {
                    try
                    {
                        var profile = Trace(id);
                        if (profile.stages.Any(stage => byStage.ContainsKey(stage.face_id)))
                        {
                            missing.Add(new(id, "OVERLAPPING_PROFILE", "The measured profile overlaps an earlier stage selection."));
                            continue;
                        }
                        size.Add(profile);
                        profiles.Add(profile);
                        profileId = profile.selected_face_id;
                        foreach (var stage in profile.stages) byStage.Add(stage.face_id, profileId);
                        if (!profile.Comparable(tol))
                            missing.Add(new(id, "INCOMPLETE_PROFILE", "The profile or a side passage has incomplete limits. It was excluded from grouping."));
                    }
                    catch (DomainException error) when (ConeUnavailable(error) || error.Error.code is
                        "UNSUPPORTED_BORE_FACE" or "UNSUPPORTED_BORE_TRIM" or "CYLINDER_ROLE_MISMATCH" or "DEGENERATE_GEOMETRY")
                    {
                        missing.Add(new(id, error.Error.code, error.Error.message));
                        continue;
                    }
                    catch (Teigha.Runtime.Exception error)
                    {
                        missing.Add(new(id, "NATIVE_FACE_UNAVAILABLE", "The native wall could not be measured (" + error.ErrorStatus + ")."));
                        continue;
                    }
                }
                var selection = new Selection(id, profileId);
                size.Add(selection);
                selections.Add(selection);
            }
            var groups = BoreProfile.Groups(profiles, tol, angle, Check).Select(members =>
                new { member_face_ids = members, count = members.Length }).ToArray();
            var observations = query.MaterialCheck == null ? null : InspectMaterial(profiles, query.MaterialCheck, size, missing.Count != 0);
            var result = new
            {
                source_ref = source,
                identity_space = "brep",
                snapshot_token = token,
                coordinate_system = "WCS",
                units = Body.Database.Insunits.ToString(),
                point_tolerance = tol,
                vector_tolerance = angle,
                selections,
                profiles,
                groups,
                unresolved = missing,
                material_check = observations,
                complete = missing.Count == 0 && observations?.all_samples_resolved != false,
                result_scope = "Selected bores on one solid. Counts compare complete translated profiles, including finite side passages. Repeated stage selections count once. No manufacturing process, thread or global minimum is inferred."
            };
            SerializedCapacity357.Check(result, Wire.PayloadBudget, Check);
            return result;
        }

        private Point3d Beyond(Point3d origin, Vector3d direction)
        {
            Check();
            var bounds = Body.GeometricExtents;
            var low = bounds.MinPoint;
            var high = bounds.MaxPoint;
            var far = new Point3d(direction.X > 0 ? high.X : low.X, direction.Y > 0 ? high.Y : low.Y, direction.Z > 0 ? high.Z : low.Z);
            return origin + direction * Number((far - origin).DotProduct(direction) + high.DistanceTo(low));
        }

        private CadPlanarSection OpenSection(Point3d from, Point3d to, Vector3d normal)
        {
            Check();
            Need(Number(from.DistanceTo(to)) > tol, "The section segment has no measurable length.", "SECTION_UNAVAILABLE");
            var x = (to - from).GetNormal();
            var y = normal.CrossProduct(x);
            Need(y.Length > angle, "The probe cannot establish a section plane.", "SECTION_UNAVAILABLE");
            y = y.GetNormal();
            var frame = new SketchPlaneSpec(new(from.X, from.Y, from.Z), new(x.X, x.Y, x.Z), new(y.X, y.Y, y.Z));
            return CadPlanarSection.Open(Body, frame, Check);
        }

        private BoreInterval[] Sample(Point3d from, Point3d to, Vector3d normal)
        {
            using var section = OpenSection(from, to, normal);
            return Sample(section, from, to);
        }

        // Use the same finite intersections and native containment as
        // section_material_intervals. The callback returns unrounded spans.
        private BoreInterval[] Sample(CadPlanarSection section, Point3d from, Point3d to)
        {
            Check();
            Need(section.Region != null, "The section has no verified finite-area material.", "SECTION_UNAVAILABLE");
            Point2 Local(Point3d p)
            {
                var uv = section.Local(p);
                var q = new Point2(uv[0], uv[1]);
                Need(section.World(q).DistanceTo(p) <= tol, "The measured point lies outside the common plane.", "POINT_OUTSIDE_SECTION_PLANE");
                return q;
            }
            Point2[] endpoints = [Local(from), Local(to)];
            var start = section.World(endpoints[0]);
            var x = (section.World(endpoints[1]) - start).GetNormal();
            var spans = new List<BoreInterval>();
            CadSolidSectionAnalysis.Measure(section, endpoints, Check, (classification, a, b) =>
                spans.Add(new(classification, a, b, b - a, Point(start + x * a), Point(start + x * b))));
            Need(spans.Count != 0, "The section boundaries cannot provide actual finite intervals.", "SECTION_BOUNDARY_UNAVAILABLE");
            return BoreInterval.ResolveCrossings(spans, tol);
        }

        private static Band[] Bands(BoreProfile p) =>
            p.stages.Select(s => new Band(s.face_id, s.start_station, s.end_station))
            .Concat(p.conical_sections.Select(c => new Band(c.face_id, c.start_station, c.end_station))).OrderBy(b => b.low).ToArray();

        private Observations InspectMaterial(List<BoreProfile> profiles, BoreMaterialCheck request, SerializedCapacity357 size, bool incomplete)
        {
            var probes = new List<Probe>();
            var gaps = new List<Gap>();
            // Charge the actual line records while planning pairwise checks. A
            // common plane owns one detached Region and one set of finite trims.
            var planned = new SerializedCapacity357(Wire.PayloadBudget, Check);
            var lines = new Dictionary<(double, double, double, double), List<(ProbeLine line, double? floor)>>();
            void GapAt(BoreProfile first, string? second, string reason, Point3d? point = null)
            {
                var item = new Gap(first.selected_face_id, second, point.HasValue ? Point(point.Value) : null, reason);
                size.Add(item);
                gaps.Add(item);
            }
            void Record(string kind, BoreProfile first, string wall, double station, Point3d from, Point3d to,
                Vector3d normal, BoreProfile? second = null, string? other = null, double? secondStation = null, double? floor = null)
            {
                Check();
                var delta = to - from;
                if (delta.Length <= tol || normal.CrossProduct(delta.GetNormal()).Length <= angle)
                {
                    GapAt(first, second?.selected_face_id ?? other, "The section endpoints or directions coincide.", from);
                    return;
                }
                var plane = delta.GetNormal().CrossProduct(normal.CrossProduct(delta.GetNormal())).GetNormal();
                var key = (plane.X, plane.Y, plane.Z, Number((from - Point3d.Origin).DotProduct(plane)));
                var line = new ProbeLine(kind, first.selected_face_id, wall, second?.selected_face_id, other, station,
                    secondStation, Point(from), Point(to), Point(plane));
                planned.Add(line);
                if (!lines.TryGetValue(key, out var list)) lines.Add(key, list = new());
                list.Add((line, floor));
            }
            for (int index = 0; index < profiles.Count; index++)
            {
                Check();
                var profile = profiles[index];
                var origin = new Point3d(profile.axis_origin);
                var axis = new Vector3d(profile.axis_direction);
                var bands = Bands(profile);
                if (!profile.complete)
                    GapAt(profile, null, "Unresolved ends or lateral connections prevent full coverage of this profile.");
                foreach (var end in profile.ends.Where(e => e.kind is "flat_bottom" or "conical_bottom"))
                {
                    Check();
                    bool high = end.station > bands[0].low + tol;
                    var last = high ? bands[^1] : bands[0];
                    if (Math.Abs((high ? last.high : last.low) - end.station) > tol)
                    {
                        GapAt(profile, end.face_id, "The bottom is outside the terminal finite stage.");
                        continue;
                    }
                    var direction = high ? axis : -axis;
                    double offset = (last.high - last.low) * .5;
                    var from = new Point3d(end.center_wcs) - direction * offset;
                    Record("bottom", profile, last.face, end.station, from, Beyond(from, direction),
                        direction.GetPerpendicularVector().GetNormal(), other: end.face_id, floor: offset);
                }
                foreach (var side in profile.side_passages)
                {
                    Check();
                    var stage = profile.stages.Single(s => s.face_id == side.stage_face_id);
                    if (side.rim_center_wcs == null || side.station <= stage.start_station + tol || side.station >= stage.end_station - tol)
                    {
                        GapAt(profile, side.face_id, "The shared lateral boundary has no unique finite passage witness in this stage.");
                        continue;
                    }
                    var entry = new Point3d(side.rim_center_wcs);
                    var anchor = new Point3d(side.axis_anchor_wcs);
                    var delta = anchor - entry;
                    if (delta.Length <= tol)
                    {
                        GapAt(profile, side.face_id, "The passage has no measurable run to its end rim.");
                        continue;
                    }
                    var from = origin + axis * side.station;
                    var to = entry + delta.GetNormal() * Math.Min(delta.Length / 2, side.diameter / 2);
                    Record("side_passage", profile, stage.face_id, side.station, from, to,
                        axis.CrossProduct(new Vector3d(side.axis_direction)).GetNormal(),
                        other: side.face_id);
                }

                for (int j = index + 1; j < profiles.Count; j++)
                {
                    Check();
                    var other = profiles[j];
                    var next = new Point3d(other.axis_origin);
                    var direction = new Vector3d(other.axis_direction);
                    var secondBands = Bands(other);
                    var cross = axis.CrossProduct(direction);
                    if (cross.Length > angle)
                    {
                        // Use the actual bounded spans at the closest approach.
                        double t = Number((next - origin).CrossProduct(direction).DotProduct(cross) / cross.DotProduct(cross));
                        var firstCenter = origin + axis * t;
                        double u = Number((firstCenter - next).DotProduct(direction));
                        var a = bands.FirstOrDefault(b => b.low + tol < t && t < b.high - tol);
                        var b = secondBands.FirstOrDefault(b => b.low + tol < u && u < b.high - tol);
                        if (a == null || b == null)
                            GapAt(profile, other.selected_face_id, "The closest approach of the axes falls outside the observed channel interiors.");
                        else
                        {
                            var secondCenter = next + direction * u;
                            var normal = axis.CrossProduct(cross);
                            if (firstCenter.DistanceTo(secondCenter) <= tol)
                            {
                                t += (a.high - t) * .5;
                                u += (b.high - u) * .5;
                                firstCenter = origin + axis * t;
                                secondCenter = next + direction * u;
                                normal = cross;
                            }
                            Record("web", profile, a.face, t, firstCenter, secondCenter, normal.GetNormal(), other, b.face, u);
                        }
                        foreach (var point in request.SectionPoints)
                            GapAt(profile, other.selected_face_id, "An extra transverse depth is only defined for parallel channels.", new(point.X, point.Y, point.Z));
                        continue;
                    }

                    double Project(Point3d point) => Number((point - origin).DotProduct(axis));
                    var locations = new SortedSet<double>();
                    foreach (var a in bands)
                        foreach (var b in secondBands)
                        {
                            Check();
                            double x = Project(next + direction * b.low), y = Project(next + direction * b.high);
                            double low = Math.Max(a.low, Math.Min(x, y)), high = Math.Min(a.high, Math.Max(x, y));
                            if (high - low > 2 * tol) locations.Add((low + high) / 2);
                        }
                    if (locations.Count == 0)
                        GapAt(profile, other.selected_face_id, "The axial spans have no common interior station.");
                    foreach (var branch in profile.side_passages) locations.Add(branch.station);
                    foreach (var branch in other.side_passages) locations.Add(Project(next + direction * branch.station));
                    foreach (var point in request.SectionPoints) locations.Add(Project(new(point.X, point.Y, point.Z)));
                    double? previous = null;
                    foreach (double station in locations)
                    {
                        Check();
                        if (previous.HasValue && station - previous.Value <= tol) continue;
                        previous = station;
                        var from = origin + axis * station;
                        double u = Number((from - next).DotProduct(direction));
                        var a = bands.FirstOrDefault(b => b.low + tol < station && station < b.high - tol);
                        var b = secondBands.FirstOrDefault(b => b.low + tol < u && u < b.high - tol);
                        if (a == null || b == null)
                        {
                            GapAt(profile, other.selected_face_id, "The requested or branch station does not lie inside both finite profiles.", from);
                            continue;
                        }
                        Record("web", profile, a.face, station, from, next + direction * u, axis, other, b.face, u);
                    }
                }
            }
            if (profiles.Count == 1 && request.SectionPoints.Length > 0)
                GapAt(profiles[0], null, "Extra transverse web depths require two distinct parallel profiles.");
            foreach (var batch in lines.Values)
            {
                CadPlanarSection? section = null;
                try
                {
                    foreach (var (line, floor) in batch)
                    {
                        Check();
                        BoreInterval[] spans = [];
                        BoreMaterialResult verdict;
                        try
                        {
                            var from = new Point3d(line.from_wcs);
                            var to = new Point3d(line.to_wcs);
                            section ??= OpenSection(from, to, new Vector3d(line.section_normal!));
                            spans = Sample(section, from, to);
                            verdict = BoreMaterialResult.Evaluate(line.kind, spans, request.MinimumMaterial, tol, floor);
                        }
                        catch (DomainException error) when (ConeUnavailable(error) || error.Error.code == "INVALID_GEOMETRY")
                        {
                            verdict = BoreMaterialResult.Unknown(error.Error.message);
                        }
                        catch (Teigha.Runtime.Exception error)
                        {
                            verdict = BoreMaterialResult.Unknown("The native section was unavailable (" + error.ErrorStatus + ").");
                        }
                        var item = new Probe(line.kind, line.selected_face_id, line.wall_face_id, line.other_selected_face_id,
                            line.other_face_id, line.station, line.other_station, line.from_wcs, line.to_wcs, line.section_normal, spans, verdict);
                        size.Add(item);
                        probes.Add(item);
                    }
                }
                finally { section?.Dispose(); }
            }
            return new(request.MinimumMaterial, probes.ToArray(), gaps.ToArray(),
                !incomplete && gaps.Count == 0 && probes.Count > 0 && probes.All(p => p.result.condition != "unresolved"),
                "Only measured WCS segments are classified. Parallel web samples use shared depth midpoints, branch stations and requested planes. Other pairs use the closest approach. Coincident crossings within point_tolerance retain the shorter material interval. Bottom thickness uses the first material interval past the floor. No global minimum or coverage between samples is claimed.");
        }
    }
}
