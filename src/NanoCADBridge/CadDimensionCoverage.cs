using System.Globalization;
using System.Text.Json;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;
using Teigha.Geometry;

namespace NanoCADBridge;

// A read-only observation of a caller-selected scheme. Do not turn a nearby
// dimension into a dependency or assume every circle in a view is a hole.
internal sealed class CadDimensionCoverage(DimensionCoverageRequest request, DocumentState state,
    Transaction tx, string instance, ObjectId owner, ObjectId model, Action cancel)
{
    private sealed record Source(string Key, Point3d A, Point3d B, double Scale, double? Radius = null)
    {
        internal bool Circle => Radius.HasValue;
        internal bool Endpoint(Point3d p) => Same(A, p) || Same(B, p);
    }

    private sealed record Pick(string Key, Point3d Point, ObjectSnapModes? Snap = null);
    private sealed record Evidence(Pick[] Picks, double? Scale, double? Factor, double? Nominal,
        string Association, string? Reason = null, string? NativeText = null);

    private readonly Database db = state.Document.Database;
    private readonly Dictionary<string, Source> sources = new();
    private readonly Dictionary<string, string> depths = new();
    private readonly Dictionary<string, string> diameters = new(), measuredDepths = new();
    private readonly DimensionNetwork xEdges = new(), yEdges = new();
    private readonly DimensionCoverageReview? review = request.IncludeReview ? new() : null;
    private static object Reviewed(object row, object? facts)
    {
        if (facts == null) return row;
        var result = JsonSerializer.SerializeToNode(row, Wire.Json)!.AsObject();
        result["review"] = JsonSerializer.SerializeToNode(facts, Wire.Json);
        return result;
    }
    private readonly List<object> dimensions = new();
    private DimensionAxes axes = DimensionAxes.Sheet;
    private string? viewHandle, bodyId;
    private readonly Dictionary<string, string> viewIds = new(StringComparer.OrdinalIgnoreCase);
    private string xDatum = request.XDatum, yDatum = request.YDatum;
    private int unclassified;

    private static bool Same(Point3d a, Point3d b) => a.DistanceTo(b) <= 1e-7;
    private static Point2 XY(Point3d point) => new(point.X, point.Y);
    private static int Index(string key) => int.Parse(key, CultureInfo.InvariantCulture);
    private static string Handle(ObjectId id) => Validation.NormalizeHandle(id.Handle.ToString());
    private static string Marker(string view, int marker) => view + ":" + marker.ToString(CultureInfo.InvariantCulture);
    private string Key(string circle) => viewHandle == null ? circle : Marker(viewHandle, Index(circle));
    private static DomainException Scope(string message) => new("OUT_OF_SCOPE", message);
    private static bool Unreadable(Exception error) => error is DomainException or NotSupportedException or NotImplementedException ||
        error is Teigha.Runtime.Exception cad && !cad.ErrorStatus.ToString().Contains("Lock", StringComparison.OrdinalIgnoreCase);

    internal static object ReadProjected(DimensionCoverageRequest request, Entity view, List<ObjectId> dimensions,
        DocumentState state, Transaction tx, string instance, Action cancel, int room)
    {
        var table = (BlockTable)tx.GetObject(view.Database.BlockTableId, OpenMode.ForRead);
        var report = new CadDimensionCoverage(request, state, tx, instance, view.OwnerId, table[BlockTableRecord.ModelSpace], cancel);
        var handle = Handle(view.ObjectId);
        var geometry = DrawingViewsReader.ResolveDimensionSources(view, state, tx, instance,
            [Index(request.XDatum), Index(request.YDatum)], request.Circles.Select(Index), request.Axes == "view", cancel);
        report.viewHandle = handle;
        report.viewIds.Add(geometry.ViewId.ToString(), handle);
        report.bodyId = geometry.Body.ToString();
        report.axes = geometry.Axes;
        string Line(string h, DrawingViewsReader.ProjectedLine segment, double scale)
        {
            var key = Marker(h, segment.Marker);
            report.sources.TryAdd(key, new(key, segment.Start, segment.End, scale));
            return key;
        }
        report.xDatum = Line(handle, geometry.Lines[Index(request.XDatum)], geometry.Scale);
        report.yDatum = Line(handle, geometry.Lines[Index(request.YDatum)], geometry.Scale);
        foreach (var circle in geometry.Centers.Values)
        {
            var key = Marker(handle, circle.Marker);
            report.sources.Add(key, new(key, circle.Center, circle.Rim, geometry.Scale, circle.Center.DistanceTo(circle.Rim)));
        }
        foreach (var depth in request.Depths)
        {
            cancel();
            var h = depth.ViewHandle!;
            if (h == handle || tx.GetObject(CadStructureWriter.Find(view.Database, h), OpenMode.ForRead) is not Entity other ||
                other.OwnerId != view.OwnerId) throw Scope("Select a depth line in a different view on this sheet.");
            var line = DrawingViewsReader.ResolveProjectedLine(other, state, tx, instance, Index(depth.Line), cancel, allowPlaneSection: true);
            var sourceView = line.ViewId.GetObjectOfType<Multicad.Mc3D.DrawingView>();
            if (sourceView == null || !sourceView.EnableAutoUpdate || sourceView.DbEntity.Scale != 1 ||
                sourceView.GetTop3dEntitiesInView()?.SingleOrDefault() != geometry.Body ||
                !double.IsFinite(sourceView.DbEntity.DScale) || sourceView.DbEntity.DScale <= 0)
                throw Scope("Depth must use a current view of the same local solid.");
            report.viewIds[line.ViewId.ToString()] = h;
            report.depths.Add(report.Key(depth.Circle), Line(h, line, sourceView.DbEntity.DScale));
        }
        return report.Read(dimensions, room);
    }

    internal static object ReadOrdinary(DimensionCoverageRequest request, DocumentState state, Transaction tx,
        string instance, ObjectId model, Action cancel, int room)
    {
        var db = state.Document.Database;
        Entity Find(string handle)
        {
            cancel();
            var id = CadStructureWriter.Find(db, handle);
            return !id.IsErased && !id.IsEffectivelyErased && tx.GetObject(id, OpenMode.ForRead) is Entity e ? e :
                throw Scope("Select current top-level 2D entities.");
        }
        var owner = Find(request.XDatum).OwnerId;
        if (owner != model && tx.GetObject(owner, OpenMode.ForRead) is not BlockTableRecord { IsLayout: true })
            throw Scope("Select geometry in Model or one paper layout.");
        var report = new CadDimensionCoverage(request, state, tx, instance, owner, model, cancel);
        var dimensions = new HashSet<ObjectId>();
        var selectedLines = request.Depths.Select(d => d.Line).Append(request.XDatum).Append(request.YDatum).ToHashSet();
        foreach (var h in request.Circles.Concat(selectedLines))
        {
            var entity = Find(h);
            if (entity.OwnerId != owner) throw Scope("All selected objects must have the same drawing space.");
            if (selectedLines.Contains(h) && entity is Line l && l.GetType() == typeof(Line) &&
                Math.Abs(l.StartPoint.Z) <= 1e-7 && Math.Abs(l.EndPoint.Z) <= 1e-7 && !Same(l.StartPoint, l.EndPoint))
                report.sources.Add(h, new(h, l.StartPoint, l.EndPoint, 1));
            else if (!selectedLines.Contains(h) && entity is Circle c && c.GetType() == typeof(Circle) &&
                c.Normal == Vector3d.ZAxis && Math.Abs(c.Center.Z) <= 1e-7 && c.Radius > 1e-7)
                report.sources.Add(h, new(h, c.Center, c.Center + Vector3d.XAxis * c.Radius, 1, c.Radius));
            else throw Scope("Use local XY lines for datums and depth, and whole XY circles for holes.");
            if (request.DimensionHandles != null) continue;
            // Use the same resident source reactors as CadDrawingDependencies.
            using var reactors = entity.GetPersistentReactorIds();
            foreach (ObjectId id in reactors)
            {
                cancel();
                if (id.IsNull || !id.IsValid || id.IsErased || id.IsEffectivelyErased) { report.unclassified++; continue; }
                try
                {
                    using var binding = CadNativeDimAssocBinding434.TryBind(tx.GetObject(id, OpenMode.ForRead));
                    if (binding == null) continue;
                    var target = binding.Value.DimObjId;
                    if (target.IsNull || !target.IsValid || target.IsErased || target.IsEffectivelyErased) report.unclassified++;
                    else dimensions.Add(target);
                }
                catch (Exception error) when (Unreadable(error)) { report.unclassified++; }
            }
        }
        foreach (var depth in request.Depths) report.depths.Add(depth.Circle, depth.Line);
        return report.Read(dimensions, room);
    }

    private Evidence Ordinary(Dimension d)
    {
        var snapshot = CadDimensionAssociation385.Capture(d, db, tx, cancel);
        if (!snapshot.Active) return new([], 1, d.Dimlfac, null, snapshot.Association.IsNull ? "independent" : "inactive");
        var picks = snapshot.Points.Select(p => new Pick(Handle(p.Source), p.Evaluated, p.Snap)).ToArray();
        try
        {
            CadDimensionAssociation385.VerifyConnections(
                CadDimensionAssociation385.Connections(d, snapshot.Association, snapshot.Points, tx, cancel), "coverage");
            CadDimensionAssociation385.MatchPoints(d, snapshot.Points);
            CadDimensionAssociation385.CheckCircleDiameter(d, snapshot, tx);
        }
        catch (DomainException error) { return new(picks, 1, d.Dimlfac, null, "inconsistent", error.Error.code); }
        var (sheet, reason) = DimensionMeasurementReader.MeasureProjectedSheet(d, cancel);
        return new(picks, 1, d.Dimlfac, sheet * d.Dimlfac, "verified", reason);
    }

    private Evidence Projected(Dimension d)
    {
        var summary = EntityAdapter.Summary(d, model, instance, state.Id, true);
        var observation = CadProjectedDimensionAssociationReader.ReadLoaded(d, summary, cancel,
            includeDesignSource: false, reportMissingAnchors: true);
        if (observation == null) return new([], null, null, null, "unverified", "no_verified_view_link");
        var stored = Wire.Element(observation);
        if (stored.GetProperty("classification").GetString() == "no_stored_view_anchors")
            return new([], null, null, null, "independent", "no_stored_view_anchors");
        if (stored.GetProperty("native_associative").ValueKind != JsonValueKind.True)
            return new([], null, null, null, "inactive", "native_association_not_active");
        if (!stored.GetProperty("links_complete").GetBoolean())
            return new([], null, null, null, "unverified", stored.GetProperty("unavailable_reason").GetString());
        var snapshot = ModelParameterDimensionBinding.Read(summary.@ref.handle, Handle(owner), stored);
        var reading = snapshot.Reading;
        if (!viewIds.TryGetValue(snapshot.ViewId, out var h) || h != snapshot.ViewHandle ||
            !string.Equals(bodyId, snapshot.BodyId, StringComparison.OrdinalIgnoreCase))
            return new([], null, null, null, "outside_selection");
        if (!string.Equals(stored.GetProperty("drawing_view_mc_id").GetString(), snapshot.ViewId, StringComparison.OrdinalIgnoreCase) ||
            !stored.GetProperty("links")[0].GetProperty("auto_update_enabled").GetBoolean())
            return new([], null, null, null, "inconsistent", "view_identity_or_update");
        var picks = new List<Pick>();
        foreach (var anchor in snapshot.Anchors)
        {
            var row = stored.GetProperty("anchors")[anchor.Slot];
            var p = row.GetProperty("evaluated_point_wcs");
            if (anchor.Parameter == null || anchor.Data == null || p.ValueKind != JsonValueKind.Array || p.GetArrayLength() != 3)
                return new([], null, null, null, "unverified", "stored_point_unavailable");
            picks.Add(new(Marker(h, anchor.Marker), new(p[0].GetDouble(), p[1].GetDouble(), p[2].GetDouble())));
        }
        return new(picks.ToArray(), reading.view_scale_denominator, reading.native_measurement_factor, reading.native_nominal_length,
            "verified", reading.native_value_is_valid == true ? null : "native_value_unavailable",
            stored.GetProperty("measurement").GetProperty("native_text").GetString());
    }

    private static bool At(Source source, Pick pick) => source.Circle
        ? (pick.Snap is null or ObjectSnapModes.ModeCenter) && Same(source.A, pick.Point)
        : (pick.Snap is null or ObjectSnapModes.ModeStartpoint or ObjectSnapModes.ModeEnd) && source.Endpoint(pick.Point);

    private string? Classify(Dimension d, Pick[] picks)
    {
        if (picks.Length is < 1 or > 2 || picks.Any(p => !sources.ContainsKey(p.Key))) return null;
        var a = sources[picks[0].Key];
        var b = sources[picks[^1].Key];
        if (d is DiametricDimension diameter)
        {
            var p = diameter.ChordPoint;
            var q = diameter.FarChordPoint;
            return a.Circle && a == b && (picks.Length == 2 || picks[0].Snap == ObjectSnapModes.ModeQuad) &&
                Math.Abs(a.A.DistanceTo(p) - a.Radius!.Value) <= 1e-7 && Same(q, a.A - (p - a.A)) &&
                (Same(p, picks[0].Point) && (picks.Length == 1 || Same(q, picks[1].Point)) ||
                 picks.Length == 2 && Same(p, picks[1].Point) && Same(q, picks[0].Point)) ? "diameter" : null;
        }
        if (picks.Length != 2 || !At(a, picks[0]) || !At(b, picks[1])) return null;
        var (first, second) = d switch
        {
            AlignedDimension l => (l.XLine1Point, l.XLine2Point),
            RotatedDimension r => (r.XLine1Point, r.XLine2Point),
            _ => throw Scope("Only linear and diameter dimensions can confirm this scheme.")
        };
        if (!(Same(first, picks[0].Point) && Same(second, picks[1].Point) ||
              Same(first, picks[1].Point) && Same(second, picks[0].Point)) || Same(first, second)) return null;
        var along = (second - first).GetNormal();
        var direction = d is RotatedDimension rotated ? new Vector3d(Math.Cos(rotated.Rotation), Math.Sin(rotated.Rotation), 0) : along;
        if (a == b) return !a.Circle && depths.ContainsValue(a.Key) && direction.CrossProduct(along).Length <= 1e-8 ? "depth" : null;
        if (!a.Circle && !b.Circle) return null;
        bool Axis(Point2 axis, string datum) => (a.Circle || a.Key == datum) && (b.Circle || b.Key == datum) &&
            Math.Abs(axis.X * direction.Y - axis.Y * direction.X) <= 1e-8 &&
            Math.Abs(DimensionAxes.Distance(XY(first), XY(second), axis)) > 1e-7;
        return Axis(axes.X, xDatum) ? "x" : Axis(axes.Y, yDatum) ? "y" : null;
    }

    private string[] StoredText(Dimension d)
    {
        var text = new List<string>();
        try
        {
            var id = d.DimBlockId;
            if (!id.IsNull && id.IsValid && !id.IsErased && !id.IsEffectivelyErased &&
                tx.GetObject(id, OpenMode.ForRead) is BlockTableRecord block)
                foreach (ObjectId item in block)
                {
                    cancel();
                    if (item.IsErased || item.IsEffectivelyErased) continue;
                    if (tx.GetObject(item, OpenMode.ForRead) is MText m) text.Add(m.Contents);
                    else if (tx.GetObject(item, OpenMode.ForRead) is DBText t) text.Add(t.TextString);
                }
        }
        catch (Exception error) when (Unreadable(error)) { return []; }
        return text.ToArray();
    }

    private void Inspect(ObjectId id, bool explicitSelection)
    {
        var handle = Handle(id);
        var reference = new EntityRef(instance, state.Id, handle);
        if (tx.GetObject(id, OpenMode.ForRead) is not Dimension d || d.OwnerId != owner)
            throw Scope("Select dimensions in the same drawing space.");
        if (d is not (DiametricDimension or AlignedDimension or RotatedDimension) || d.Normal != Vector3d.ZAxis)
        {
            if (explicitSelection) dimensions.Add(Reviewed(new { dimension_ref = reference, association = "unverified", reason = "unsupported_kind_or_plane" },
                review?.Observe(handle, null, [], "unverified", "unsupported_kind_or_plane")));
            return;
        }
        Evidence observed;
        try { observed = viewHandle == null ? Ordinary(d) : Projected(d); }
        catch (Exception error) when (Unreadable(error))
        {
            observed = new([], null, null, null, "unverified", error is DomainException problem ? problem.Error.code : error.GetType().Name);
        }
        if (!explicitSelection && !observed.Picks.Any(p => sources.ContainsKey(p.Key)))
        {
            if (observed.Association is not ("outside_selection" or "verified")) unclassified++;
            return;
        }
        var (sheet, reason) = DimensionMeasurementReader.MeasureProjectedSheet(d, cancel);
        var physical = sheet * observed.Scale;
        var role = observed.Association == "verified" ? Classify(d, observed.Picks) : null;
        var mode = DimensionTextContent.DisplayMode(d.DimensionText, d.HasFields);
        var display = DimensionCoverageDisplay.Check(mode, d.DimensionText, observed.NativeText, observed.Nominal);
        string? issue = observed.Reason ?? reason;
        if (role == null) issue ??= "no_verified_role_in_selected_scheme";
        else if (observed.Picks.Any(p => observed.Scale != sources[p.Key].Scale) || observed.Factor != observed.Scale)
            issue ??= "measurement_scale_differs";
        else if (physical == null || observed.Nominal == null || !ModelParameterDimensionBinding.NominalMatches(observed.Nominal.Value, physical.Value))
            issue ??= "nominal_not_confirmed";
        else if (display == "requires_review") issue ??= "display_requires_review";
        var text = StoredText(d);
        var layer = (LayerTableRecord)tx.GetObject(d.LayerId, OpenMode.ForRead);
        if (!d.Visible || layer.IsOff || layer.IsFrozen) issue ??= "dimension_hidden";
        var keys = observed.Picks.Select(p => p.Key).ToArray();
        dimensions.Add(Reviewed(new
        {
            dimension_ref = reference,
            kind = d.GetType().Name,
            role,
            association = observed.Association,
            sources = keys,
            points_wcs = observed.Picks.Select(p => new[] { p.Point.X, p.Point.Y, p.Point.Z }).ToArray(),
            counted = issue == null,
            reason = issue,
            sheet_length = sheet,
            physical_length = physical,
            scale_denominator = observed.Scale,
            measurement_factor = observed.Factor,
            nominal_length = observed.Nominal,
            units = db.Insunits.ToString(),
            text_mode = mode,
            dimension_text = d.DimensionText,
            display_check = display,
            native_text = observed.NativeText,
            displayed_text = text,
            display_source = text.Length == 0 ? "unavailable" : "stored_dimension_block"
        }, review?.Observe(handle, role, keys, observed.Association, issue)));
        if (issue != null) return;
        var a = observed.Picks[0].Key;
        switch (role)
        {
            case "x": xEdges.Connect(a, observed.Picks[1].Key, handle); break;
            case "y": yEdges.Connect(a, observed.Picks[1].Key, handle); break;
            case "diameter": diameters.TryAdd(a, handle); break;
            case "depth": measuredDepths.TryAdd(a, handle); break;
        }
    }

    private object Read(IEnumerable<ObjectId> candidates, int room)
    {
        var x = sources[xDatum];
        var y = sources[yDatum];
        if (!DimensionAxes.Perpendicular(XY(x.A), XY(x.B), axes.X) || !DimensionAxes.Perpendicular(XY(y.A), XY(y.B), axes.Y))
            throw Scope("Select a vertical edge for X and a horizontal edge for Y in the requested axes.");
        if (request.DimensionHandles is { } selection)
        {
            foreach (var h in selection)
            {
                cancel();
                Inspect(CadStructureWriter.Find(db, h), true);
            }
        }
        else
        {
            foreach (var id in candidates.OrderBy(id => id.Handle.Value))
            {
                cancel();
                try { Inspect(id, false); }
                catch (Exception error) when (Unreadable(error)) { unclassified++; }
            }
        }
        var xs = xEdges.Paths(xDatum, cancel);
        var ys = yEdges.Paths(yDatum, cancel);
        var positions = new List<object>();
        int confirmed = 0;
        foreach (var circle in request.Circles)
        {
            cancel();
            string key = Key(circle);
            var c = sources[key];
            var depth = depths.GetValueOrDefault(key);
            bool depthRequired = request.RequireDepth || depth != null;
            string? depthDim = depth == null ? null : measuredDepths.GetValueOrDefault(depth);
            var xPath = xs.GetValueOrDefault(key);
            var yPath = ys.GetValueOrDefault(key);
            var diameter = diameters.GetValueOrDefault(key);
            bool ok = xPath != null && yPath != null && diameter != null && (!depthRequired || depthDim != null);
            if (ok) confirmed++;
            positions.Add(Reviewed(new
            {
                source = key,
                status = ok ? "confirmed" : "not_confirmed",
                center_wcs = new[] { c.A.X, c.A.Y, c.A.Z },
                x = xPath ?? new DimensionPath("not_confirmed", null, null, 0),
                y = yPath ?? new DimensionPath("not_confirmed", null, null, 0),
                x_from_datum = DimensionAxes.Distance(XY(x.A), XY(c.A), axes.X) * c.Scale,
                y_from_datum = DimensionAxes.Distance(XY(y.A), XY(c.A), axes.Y) * c.Scale,
                diameter = new { status = diameter == null ? "not_confirmed" : "direct", dimension_handle = diameter, value = 2 * c.Radius * c.Scale },
                depth = new
                {
                    status = depthDim != null ? "direct" : depthRequired ? "not_confirmed" : "not_requested",
                    source = depth,
                    dimension_handle = depthDim,
                    value = depth == null ? (double?)null : sources[depth].A.DistanceTo(sources[depth].B) * sources[depth].Scale
                }
            }, review == null ? null : DimensionCoverageReview.Position(key, xEdges, yEdges,
                xPath != null, yPath != null, diameter != null, depthRequired, depth != null, depthDim != null)));
        }
        int total = positions.Count + dimensions.Count, next = request.StartIndex, bytes = 2048;
        if (next > total) throw new DomainException("INVALID_ARGUMENT", "Coverage start_index exceeds the selected inventory.");
        var selectedPositions = new List<object>();
        var selectedDimensions = new List<object>();
        for (; next < total && next - request.StartIndex < request.PageSize; next++)
        {
            cancel();
            bool isPosition = next < positions.Count;
            var row = isPosition ? positions[next] : dimensions[next - positions.Count];
            int size = JsonSerializer.SerializeToUtf8Bytes(row, Wire.Json).Length + 1;
            if (bytes + (long)size > room)
            {
                if (next == request.StartIndex) throw new DomainException("RESPONSE_LIMIT_EXCEEDED", "A dimension coverage row exceeds the available response budget.");
                break;
            }
            bytes += size;
            (isPosition ? selectedPositions : selectedDimensions).Add(row);
        }
        return new
        {
            scope = "Selected circles and native links only. Depth line correspondence is supplied by the caller. Tables, symmetry, notes and rendered readability are unverified.",
            axes = request.Axes,
            axis_x = new[] { axes.X.X, axes.X.Y },
            axis_y = new[] { axes.Y.X, axes.Y.Y },
            view_handle = viewHandle,
            scale_denominator = x.Scale,
            units = db.Insunits.ToString(),
            x_datum = xDatum,
            y_datum = yDatum,
            candidate_scope = request.DimensionHandles != null ? "explicit_dimensions" :
                viewHandle != null ? "sheet_dimensions" : "selected_curve_reactors",
            unclassified_count = unclassified,
            start_index = request.StartIndex,
            next_index = next == total ? (int?)null : next,
            page_complete = next == total,
            position_count = positions.Count,
            dimension_count = dimensions.Count,
            confirmed_count = confirmed,
            positions = selectedPositions,
            dimensions = selectedDimensions
        };
    }
}
