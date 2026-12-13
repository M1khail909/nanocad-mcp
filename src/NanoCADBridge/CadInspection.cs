using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

internal static partial class CadInspection
{
    internal static object Read(GeometryAnalysisArguments request, DocumentState state, Transaction tx,
        ObjectId model, string instance, Action check)
    {
        var db = state.Document.Database;
        Entity Current(string h)
        {
            check();
            var id = CadStructureWriter.Find(db, h);
            if (id.IsErased || id.IsEffectivelyErased || tx.GetObject(id, OpenMode.ForRead) is not Entity e ||
                e.OwnerId != model)
                throw new DomainException("OUT_OF_SCOPE", "Choose current top-level Model Space sources.");
            return e;
        }
        EntityRef Ref(string h) => new(instance, state.Id, h);
        var handle = request.Read.Handles![0];
        var entity = Current(handle);
        var units = new { name = db.Insunits.ToString(), value = (int)db.Insunits };
        if (request.Inspection is HelixInspection reference)
            return Helix(entity, Ref(handle), reference, units, check);
        if (entity is not Solid3d solid || entity.GetType() != typeof(Solid3d))
            throw new DomainException("UNSUPPORTED_ENTITY_TYPE", "Choose one native Model Space Solid3d.");
        if (request.Inspection is SectionScan scan)
        {
            var other = request.Read.Handles.Length == 2 ? Current(request.Read.Handles[1]) : null;
            if (other != null && other.GetType() != typeof(Solid3d))
                throw new DomainException("UNSUPPORTED_ENTITY_TYPE", "Select two native Model Space solids for section clearance.");
            return Scan(solid, (Solid3d?)other, request.Read.Handles.Select(Ref).ToArray(), scan, units, check);
        }
        if (request.Inspection is WallInspection wall) return Wall(solid, Ref(handle), wall, units, check);

        var passage = (PassageInspection)request.Inspection!;
        var path = Current(passage.Path);
        if (path is not Curve centerline || (path.GetType() != typeof(Line) && path.GetType() != typeof(Arc) &&
            path.GetType() != typeof(Circle) && path.GetType() != typeof(Ellipse) &&
            path.GetType() != typeof(Helix) && path.GetType() != typeof(Spline)))
            throw new DomainException("UNSUPPORTED_ENTITY_TYPE", "Use an independent Line, Arc, Circle, Ellipse, Spline or Helix as the centerline.");
        return Passage(solid, Ref(handle), centerline, Ref(passage.Path), passage, units, check);
    }

    private static double[] P(Point3d point) => [point.X, point.Y, point.Z];
    private static double[] V(Vector3d vector) => [vector.X, vector.Y, vector.Z];

    private static bool LocalFailure(Exception ex) => ex is Teigha.Runtime.Exception native &&
        native.ErrorStatus.ToString() is "NotImplemented" or "NotImplementedYet" or "NotApplicable" or "DegenerateGeometry" ||
        ex is DomainException error && error.Error.code is "SECTION_UNAVAILABLE" or "SECTION_BOUNDARY_UNAVAILABLE" or
            "NATIVE_RELATION_MISMATCH" or "POINT_OUTSIDE_SECTION_PLANE" or "INVALID_GEOMETRY" or "NATIVE_CONTAINMENT_MISMATCH";

    private static string Reason(Exception ex) => ex is DomainException de ? de.Error.code : ((Teigha.Runtime.Exception)ex).ErrorStatus.ToString();

    private static List<SectionRun> Runs(CadPlanarSection section, Point2[] line, Action check)
    {
        var rows = new List<SectionRun>();
        object result = CadSolidSectionAnalysis.Measure(section, line, check, (kind, a, b) => rows.Add(new(kind, a, b)));
        if (result is not bool || rows.Count == 0)
            throw new DomainException("SECTION_BOUNDARY_UNAVAILABLE", "Section boundary intersections could not be measured.");
        return rows;
    }

    private static object Wall(Solid3d solid, EntityRef body, WallInspection plan, object units, Action check)
    {
        var budget = new SerializedCapacity357(Wire.PayloadBudget - 8192, check);
        var probes = new List<WallProbe>();
        WallProbe? smallest = null;
        void Add(WallProbe probe)
        {
            budget.Add(probe);
            probes.Add(probe);
            if (probe.minimum is { } chord && (smallest == null || chord.thickness < smallest.minimum!.thickness))
                smallest = probe;
        }
        for (int i = 0; i < plan.Sections.Length; i++)
        {
            var row = plan.Sections[i];
            int j = 0;
            try
            {
                using var section = CadPlanarSection.Open(solid, row.Plane, check);
                section.BoundaryCurves();
                for (; j < row.Segments.Length; j++)
                {
                    check();
                    try
                    {
                        var pair = row.Segments[j];
                        var runs = Runs(section, pair, check);
                        var origin = section.World(pair[0]);
                        var direction = (section.World(pair[1]) - origin).GetNormal();
                        Add(InspectionIntervals.Wall(runs, i, j, t => P(origin + direction * t)));
                    }
                    catch (Exception ex) when (LocalFailure(ex)) { Add(new(i, j, "unavailable", 0, null, Reason(ex))); }
                }
            }
            catch (Exception ex) when (LocalFailure(ex))
            {
                for (; j < row.Segments.Length; j++) Add(new(i, j, "unavailable", 0, null, Reason(ex)));
            }
        }
        bool complete = probes.All(p => p.status == "measured");
        double tol = Tolerance.Global.EqualPoint;
        return new
        {
            mode = InspectionPlan.Wall,
            coordinate_system = "WCS",
            units,
            body,
            solver = "native_section_material_chords",
            point_tolerance = tol,
            probes,
            minimum = smallest?.minimum,
            section_index = smallest?.section_index,
            segment_index = smallest?.segment_index,
            minimum_material = plan.MinimumMaterial,
            all_probes_measured = complete,
            threshold_status = InspectionIntervals.Threshold(smallest?.minimum?.thickness, plan.MinimumMaterial, complete, tol),
            result_scope = "Minimum bounded material chord on the supplied segments only. Oblique probes can overestimate normal thickness. Missed or clipped walls prevent an all-samples pass."
        };
    }

    private static object Passage(Solid3d solid, EntityRef body, Curve path, EntityRef pathRef,
        PassageInspection plan, object units, Action check)
    {
        var budget = new SerializedCapacity357(Wire.PayloadBudget - 8192, check);
        var stations = new List<PassageStation>();
        double initial = path.GetDistanceAtParameter(path.StartParam);
        double length = path.GetDistanceAtParameter(path.EndParam) - initial;
        double tol = Tolerance.Global.EqualPoint;
        if (!double.IsFinite(length) || !(length > tol))
            throw new DomainException("INVALID_GEOMETRY", "The centerline needs a finite positive length.");
        var bounds = solid.GeometricExtents;
        foreach (double distance in PassageSampling.Stations(plan.Distances, plan.MaxStationSpacing))
        {
            check();
            PassageStation station;
            try { station = At(distance); }
            catch (Exception ex) when (LocalFailure(ex)) { station = new(distance, "unavailable", null, null, [], null, Reason(ex)); }
            budget.Add(station);
            stations.Add(station);
        }
        bool complete = stations.All(s => s.status is "enclosed" or "blocked");
        var minimum = stations.Where(s => s.minimum_radius != null).OrderBy(s => s.minimum_radius).FirstOrDefault();
        return new
        {
            mode = InspectionPlan.Passage,
            coordinate_system = "WCS",
            units,
            body,
            path = pathRef,
            solver = "native_path_normal_sections",
            path_length = length,
            point_tolerance = tol,
            stations,
            minimum_radius = minimum?.minimum_radius,
            minimum_at_distance = minimum?.distance,
            required_radius = plan.MinimumRadius,
            all_sections_enclosed = stations.All(s => s.status == "enclosed"),
            threshold_status = InspectionIntervals.Threshold(minimum?.minimum_radius, plan.MinimumRadius, complete, tol),
            result_scope = "Local normal-section probes from the actual path start. An open ray reaches beyond the native body bounds. These samples do not prove connectivity or clearance between stations or directions."
        };

        PassageStation At(double distance)
        {
            if (distance > length) return new(distance, "out_of_range", null, null, [], null, "Station is past the end of the path.");
            double t = distance == 0 ? path.StartParam : distance == length ? path.EndParam :
                path.GetParameterAtDistance(initial + distance);
            if (!double.IsFinite(t) || t < path.StartParam || t > path.EndParam)
                return new(distance, "unavailable", null, null, [], null, "Native station parameter is out of range.");
            var point = path.GetPointAtParameter(t);
            var d = path.GetFirstDerivative(t);
            if (!double.IsFinite(d.Length) || d.Length <= Tolerance.Global.EqualVector)
                return new(distance, "unavailable", P(point), null, [], null, "No reliable path tangent at this station.");
            var normal = d.GetNormal();
            var reference = plan.RadialDirection is { } v ? new Vector3d(v.X, v.Y, v.Z) :
                new[] { Vector3d.XAxis, Vector3d.YAxis, Vector3d.ZAxis }.OrderBy(axis => Math.Abs(axis.DotProduct(normal))).First();
            var radial = reference - normal * reference.DotProduct(normal);
            if (radial.Length <= Tolerance.Global.EqualVector)
                return new(distance, "unavailable", P(point), V(normal), [], null, "Radial reference is parallel to the path tangent.");
            var x = radial.GetNormal();
            var y = normal.CrossProduct(x).GetNormal();
            var frame = new SketchPlaneSpec(new(point.X, point.Y, point.Z), new(x.X, x.Y, x.Z), new(y.X, y.Y, y.Z));
            using var section = CadPlanarSection.Open(solid, frame, check);
            if (section.Region == null)
                return new(distance, section.Status == "outside" ? "outside" : "unavailable", P(point), V(normal), [], null, section.Status);
            section.BoundaryCurves();
            // Twice the distance to the farthest box corner keeps both probe ends strictly exterior.
            var lo = bounds.MinPoint;
            var hi = bounds.MaxPoint;
            static double Far(double p, double a, double b) => Math.Max(Math.Abs(p - a), Math.Abs(p - b));
            double extent = 2 * new Vector3d(Far(point.X, lo.X, hi.X), Far(point.Y, lo.Y, hi.Y), Far(point.Z, lo.Z, hi.Z)).Length;
            if (!double.IsFinite(extent) || extent <= tol)
                throw new DomainException("INVALID_GEOMETRY", "Cannot bound the requested diameter line.");
            var diameters = new List<PassageDiameter>();
            var stationBudget = new SerializedCapacity357(Wire.PayloadBudget - 8192, check);
            foreach (var angle in plan.Angles)
            {
                check();
                var radians = angle * Math.PI / 180;
                var u = Math.Cos(radians);
                var v2 = Math.Sin(radians);
                var axis = (x * u + y * v2).GetNormal();
                PassageDiameter diameter;
                try
                {
                    Point2[] line = [new(-extent * u, -extent * v2), new(extent * u, extent * v2)];
                    var runs = Runs(section, line, check);
                    var start = section.World(line[0]);
                    double center = point.DistanceTo(start);
                    diameter = InspectionIntervals.Diameter(runs, angle, V(axis), center, tol, t0 => P(start + axis * t0));
                }
                catch (Exception ex) when (LocalFailure(ex)) { diameter = new(angle, V(axis), "unavailable", null, null, null, null, null, Reason(ex)); }
                stationBudget.Add(diameter);
                diameters.Add(diameter);
            }
            bool blocked = diameters.Any(q => q.status == "blocked");
            bool open = diameters.Any(q => q.status == "open_side");
            bool failed = diameters.Any(q => q.status == "unavailable") ||
                blocked && diameters.Any(q => q.status != "blocked");
            string status = failed ? "unavailable" : blocked ? "blocked" : open ? "open_side" : "enclosed";
            return new(distance, status, P(point), V(normal), diameters.ToArray(),
                failed ? null : diameters.Min(q => q.Clearance()), failed ? "At least one diameter is unresolved or inconsistent." : null);
        }
    }

    private static object Helix(Entity entity, EntityRef source, HelixInspection plan, object units, Action check)
    {
        if (entity.GetType() != typeof(Spline) && entity.GetType() != typeof(Helix))
            throw new DomainException("UNSUPPORTED_ENTITY_TYPE", "Select the retained native Spline or Helix curve.");
        var curve = (Curve)entity;
        var data = entity is Helix h ? h.NurbsData : ((Spline)entity).NurbsData;
        using var control = data.GetControlPoints();
        var knots = data.GetKnots();
        var weights = data.GetWeights();
        var points = new double[control.Count][];
        var knotValues = new double[knots.Count];
        var weightValues = new double[weights.Count];
        for (int i = 0; i < points.Length; i++) { check(); points[i] = P(control[i]); }
        for (int i = 0; i < knotValues.Length; i++) { check(); knotValues[i] = knots[i]; }
        for (int i = 0; i < weightValues.Length; i++) { check(); weightValues[i] = weights[i]; }
        if (data.Periodic || data.Closed)
            throw new DomainException("UNSUPPORTED_SPLINE", "Choose an open, nonperiodic winding path.");
        var measured = HelixDeviation.Measure(plan, data.Degree, knotValues, points, weightValues,
            curve.StartParam, curve.EndParam, check);
        foreach (var witness in new[] { measured.minimum, measured.maximum, measured.worst_lead })
        {
            check();
            var observed = curve.GetPointAtParameter(witness.parameter);
            if (observed.DistanceTo(new Point3d(witness.point_wcs)) > Math.Max(Tolerance.Global.EqualPoint,
                    Math.Max(data.ControlPointTolerance, plan.Radius * 1e-10)))
                throw new DomainException("NATIVE_RELATION_MISMATCH", "Stored spline and native point evaluation disagree at an extremum.");
        }
        return new
        {
            mode = InspectionPlan.Helix,
            coordinate_system = "WCS",
            units,
            source,
            runtime_type = entity.GetType().FullName,
            solver = "native_nurbs_span_extrema",
            measurement = measured,
            result_scope = "Radial and axial lead deviations on the stored curve in the supplied cylindrical frame. This does not measure a swept body or imply thread conformance."
        };
    }
}
