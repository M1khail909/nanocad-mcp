using System.Globalization;
using System.Runtime.CompilerServices;
using Multicad;
using Multicad.Architecture;
using Multicad.DatabaseServices;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;
using Point = Multicad.Geometry.Point3d;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private sealed record Opening(string handle, double? bottom, double? height, double[]? placement);
    private sealed record WallHatch(string pattern, double scale, double angle, bool double_pattern,
        string native_type, SpdsWallHatchSpec? settings);
    private sealed record Material(string? name, double width, int priority, int color, WallHatch? hatch);
    private abstract record ElementState(string kind, EntityRef @ref, long template_id);
    private sealed record WallState(string kind, EntityRef @ref, string native_id, string document, string owner,
        string layer, string parent, string[] children, string[] reactors, long template_id, string? floor,
        string justification, string wall_type, string representation, bool reversed, bool is_arc,
        double[] baseline, Material[] materials, Opening[] openings, double height, double thickness, double length) : ElementState(kind, @ref, template_id);
    private sealed record StairEdges(double start_left, double start_right, double end_left, double end_right);
    private sealed record StairState(string kind, EntityRef @ref, string native_id, string document, string owner,
        string layer, string parent, string[] children, string[] reactors, long template_id, string justification,
        bool is_arc, double[] baseline, double run, int step_count, double step_depth,
        double first_step_offset, double last_step_offset, StairEdges edge_widths, double height, double width) : ElementState(kind, @ref, template_id);
    private sealed record Prepared(Db.ObjectId Id, Db.ObjectId Model, ElementState Before, OpeningStationObservation? Station = null,
        WallPropertyPreparation? WallProperty = null, CatalogPreparation? Catalog = null, WallLayerOpenings? LayerOpenings = null);

    internal static bool Handles(ModifyArguments args) =>
        args.Operations is [SpdsDimensionEdit or SpdsOpeningPropertyEdit or SpdsOpeningCatalogEdit or SpdsWallPropertyEdit or SpdsOpeningCopyEdit or SpdsNativeEdit];

    private static double[] Coordinates(Point point) => [point.X, point.Y, point.Z];

    private static Opening ObserveOpening(McPTWall wall, McObjectId id)
    {
        string handle = id.Handle.ToString("X");
        using var opening = CadSpdsNative.Opening(id) ?? id.GetObjectOfType<McPTWallObjectBase>();
        if (opening == null || opening.ID != id || opening.WallID != wall.ID ||
            id.IdHostTopDoc != wall.ID.IdHostTopDoc || id.ToOldIdPtr() == IntPtr.Zero)
            return new(handle, null, null, null);
        double bottom = opening.Bottom, height = opening.Height;
        double[] placement = [.. Coordinates(opening.Origin), .. Coordinates(opening.InsertPoint),
            opening.Width, opening.Length, opening.Angle, opening.ScaleX, opening.ScaleY];
        if (!double.IsFinite(bottom) || !double.IsFinite(height) || height <= 0 || !double.IsFinite(bottom + height) ||
            placement.Any(value => !double.IsFinite(value))) return new(handle, null, null, null);
        return new(handle, bottom, height, placement);
    }

    private static WallState ObserveWall(Db.Entity entity, McPTWall wall, DocumentState state, string instance, Action cancel,
        Db.Transaction? scan = null)
    {
        var db = wall.DbEntity;
        double[] baseline = [.. Coordinates(wall.StartPoint), .. Coordinates(wall.EndPoint), wall.Bulge, wall.BaseLineOffset];
        var budget = new ModelInventoryBudget(cancel);
        var openings = new List<Opening>();
        var boundObjects = scan == null ? wall.SubObjects.AsEnumerable() : WallOpeningReferences(scan, entity.OwnerId, wall, cancel);
        foreach (var id in boundObjects)
        {
            cancel();
            var value = ObserveOpening(wall, id);
            budget.Add(value);
            openings.Add(value);
        }
        var materials = new List<Material>();
        foreach (var layer in wall.Materials)
        {
            cancel();
            var value = ObserveWallLayer(layer);
            budget.Add(value);
            materials.Add(value);
        }
        double height = wall.Height, thickness = wall.Width, length = wall.Length;
        if (!double.IsFinite(height) || !double.IsFinite(thickness) || !double.IsFinite(length) || baseline.Any(value => !double.IsFinite(value)) ||
            materials.Any(row => !double.IsFinite(row.width)))
            throw new DomainException("SPDS_GEOMETRY_UNAVAILABLE", "The native wall reported nonfinite geometry or layer dimensions.");
        var snapshot = new WallState("wall", new(instance, state.Id, entity.Handle.ToString()), wall.ID.ToString(),
            db.DocumentID.ToString(), entity.OwnerId.Handle.ToString(), entity.LayerId.Handle.ToString(), db.ParentId.ToString(),
            db.ChildrenIds.Select(id => id.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            CadSpdsNative.ReactorHandles(entity), wall.TemplateID, wall.FloorDescription, wall.Justtify.ToString(),
            wall.WallType.ToString(), wall.Representation.ToString(), wall.ComponentsAreReversed, wall.IsArc, baseline,
            materials.ToArray(), openings.OrderBy(row => row.handle, StringComparer.Ordinal).ToArray(), height, thickness, length);
        SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
        return snapshot;
    }

    private static StairState ObserveStair(Db.Entity entity, McPTStair stair, DocumentState state, string instance, Action cancel)
    {
        cancel();
        var db = stair.DbEntity;
        double[] baseline = [.. Coordinates(stair.StartPoint), .. Coordinates(stair.EndPoint), stair.Bulge];
        var edges = new StairEdges(stair.StartLeftWidth, stair.StartRightWidth, stair.EndLeftWidth, stair.EndRightWidth);
        double height = stair.Height, width = stair.Width, run = stair.Length, stepDepth = stair.StepWidth;
        double firstOffset = stair.StartFootstepOffset, lastOffset = stair.EndFootstepOffset;
        double[] values = [.. baseline, height, width, run, stepDepth, firstOffset, lastOffset,
            edges.start_left, edges.start_right, edges.end_left, edges.end_right];
        if (values.Any(value => !double.IsFinite(value)))
            throw new DomainException("SPDS_GEOMETRY_UNAVAILABLE", "The native stair reported nonfinite geometry or step dimensions.");
        var snapshot = new StairState("stair", new(instance, state.Id, entity.Handle.ToString()), stair.ID.ToString(),
            db.DocumentID.ToString(), entity.OwnerId.Handle.ToString(), entity.LayerId.Handle.ToString(), db.ParentId.ToString(),
            db.ChildrenIds.Select(id => id.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            CadSpdsNative.ReactorHandles(entity), stair.TemplateID, stair.Justify.ToString(), stair.IsArc, baseline,
            run, stair.FootstepCount, stepDepth, firstOffset, lastOffset, edges, height, width);
        SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
        return snapshot;
    }

    private static ElementState Observe(Db.Entity entity, McPtObject native, DocumentState state, Db.Transaction tr, string instance, Action cancel) => native switch
    {
        McPTWall wall => ObserveWall(entity, wall, state, instance, cancel, tr),
        McPTStair stair => ObserveStair(entity, stair, state, instance, cancel),
        McPTWallObjectBase opening => ObserveOpeningState(entity, opening, state, tr, instance, cancel),
        _ => throw new DomainException("UNSUPPORTED_SPDS_OBJECT", "Select a supported native wall, stair or opening.")
    };

    private static string? WallBlockReason(WallState wall, string parameter)
    {
        if (!string.IsNullOrWhiteSpace(wall.floor)) return "SPDS_WALL_FLOOR_ASSOCIATION";
        if (wall.openings.Any(item => !item.height.HasValue)) return "SPDS_WALL_OPENING_UNVERIFIED";
        if (parameter == "thickness" && (wall.is_arc || wall.openings.Length != 0 || wall.reactors.Length != 0 ||
            wall.materials is not [{ } layer] || !Near(layer.width, wall.thickness))) return "SPDS_WALL_THICKNESS_SCOPE";
        if (parameter == "length" && (wall.is_arc || wall.children.Length != 0 || wall.openings.Length != 0 || wall.reactors.Length != 0 ||
            wall.thickness <= 0 || !StraightRun(wall.baseline, wall.length))) return "SPDS_WALL_LENGTH_SCOPE";
        if (parameter == "layer_thickness" && (wall.is_arc || wall.children.Length != 0 || wall.reactors.Length != 0 ||
            wall.thickness <= 0 || !StraightRun(wall.baseline, wall.length) || !Near(AxisVector(wall.baseline).Z, 0) ||
            wall.justification is not ("Left" or "Center" or "Right" or "FromBaseLine") || wall.materials.Length == 0 ||
            wall.materials.Any(layer => layer.width <= 0) || !Near(wall.materials.Sum(layer => layer.width), wall.thickness)))
            return "SPDS_WALL_MATERIAL_LAYER_SCOPE";
        return null;
    }

    private static void RequireIsolatedWall(Db.Transaction tr, Db.ObjectId model, McPTWall native, WallState wall,
        double newLength, Action cancel, double extraMargin = 0, bool retainOpenings = false)
    {
        var points = wall.baseline;
        var end = EndAt(points, newLength);
        double margin = wall.thickness + Math.Abs(points[7]) + extraMargin;
        double minX = Math.Min(Math.Min(points[0], points[3]), end.X) - margin;
        double maxX = Math.Max(Math.Max(points[0], points[3]), end.X) + margin;
        double minY = Math.Min(Math.Min(points[1], points[4]), end.Y) - margin;
        double maxY = Math.Max(Math.Max(points[1], points[4]), end.Y) + margin;
        var owner = (Db.BlockTableRecord)tr.GetObject(model, Db.OpenMode.ForRead);
        foreach (Db.ObjectId candidate in owner)
        {
            cancel();
            if (candidate.IsErased || candidate.OldIdPtr == native.ID.ToOldIdPtr()) continue;
            var id = McObjectId.FromOldIdPtr(candidate.OldIdPtr);
            if (id.IsNull) continue;

            // Some openings have a WallID even when the wall's SubObjects collection is empty.
            if (!retainOpenings)
            {
                using var opening = CadSpdsNative.Opening(id);
                if (opening?.WallID == native.ID)
                    throw new DomainException("SPDS_WALL_LENGTH_ATTACHED_OPENING", "A native opening refers to this wall.");
            }

            using var neighbor = id.GetObjectOfType<McPTWall>();
            if (neighbor == null) continue;
            var entity = (Db.Entity)tr.GetObject(candidate, Db.OpenMode.ForRead);
            var bounds = CadTargetedRead407.ReadBounds(entity, cancel);
            if (bounds is not { } box || box.MinX <= maxX && box.MaxX >= minX && box.MinY <= maxY && box.MaxY >= minY)
                throw new DomainException("SPDS_WALL_LENGTH_NEARBY_WALL", "The current or proposed wall footprint can affect a neighboring wall.",
                    false, new { neighboring_handle = candidate.Handle.ToString() });
        }
    }

    private static string? StairBlockReason(StairState stair, string parameter)
    {
        if (stair.children.Length != 0 || stair.reactors.Length != 0) return "SPDS_STAIR_DEPENDENCY_SCOPE";
        if (StairLayoutParameter(parameter) && (stair.is_arc || !StraightRun(stair.baseline, stair.run) ||
            stair.first_step_offset < 0 || stair.last_step_offset < 0 ||
            StepCount(stair.run - stair.first_step_offset - stair.last_step_offset, stair.step_depth) != stair.step_count ||
            stair.step_count < 1)) return "SPDS_STAIR_STEP_LAYOUT_SCOPE";
        if (parameter == "width")
        {
            var edges = stair.edge_widths;
            if (stair.is_arc || stair.width <= 0 || edges.start_left < 0 || edges.start_right < 0 ||
                !Near(edges.start_left, edges.end_left) || !Near(edges.start_right, edges.end_right) ||
                !Near(edges.start_left + edges.start_right, stair.width)) return "SPDS_STAIR_WIDTH_SCOPE";
        }
        if (StairEdgeParameter(parameter) && (stair.is_arc || !StraightRun(stair.baseline, stair.run) ||
            !Near(stair.width, MaximumWidth(stair.edge_widths)) || !HasStairEdges(stair.edge_widths)))
            return "SPDS_STAIR_WIDTH_SCOPE";
        return null;
    }

    private static bool StairEdgeParameter(string parameter) => parameter is "start_left" or "start_right" or "end_left" or "end_right";

    private static bool HasStairEdges(StairEdges edges) => edges.start_left >= 0 && edges.start_right >= 0 &&
        edges.end_left >= 0 && edges.end_right >= 0 && edges.start_left + edges.start_right > 0 && edges.end_left + edges.end_right > 0;

    private static double MaximumWidth(StairEdges edges) => Math.Max(edges.start_left + edges.start_right, edges.end_left + edges.end_right);

    private static StairEdges UpdatedEdge(StairEdges edges, string parameter, double next) => parameter switch
    {
        "start_left" => edges with { start_left = next },
        "start_right" => edges with { start_right = next },
        "end_left" => edges with { end_left = next },
        "end_right" => edges with { end_right = next },
        _ => throw new InvalidOperationException("Unsupported native stair side width.")
    };

    private static double StepCount(double run, double depth)
    {
        var count = run / depth;
        var integral = Math.Round(count);
        return Near(integral, count) ? integral : Math.Floor(count);
    }

    private static bool StairLayoutParameter(string parameter) =>
        parameter is "step_depth" or "step_count" or "run" or "first_step_offset" or "last_step_offset";

    private static double StairUsableRun(StairState stair, string parameter, double next) =>
        (parameter == "run" ? next : stair.run) -
        (parameter == "first_step_offset" ? next : stair.first_step_offset) -
        (parameter == "last_step_offset" ? next : stair.last_step_offset);

    private static bool StraightRun(double[] points, double observedLength) =>
        observedLength > 0 && Near(observedLength, AxisVector(points).Length);

    private static Multicad.Geometry.Vector3d AxisVector(double[] points) =>
        new(points[3] - points[0], points[4] - points[1], points[5] - points[2]);

    private static Point EndAt(double[] points, double length) =>
        new Point(points[0], points[1], points[2]) + AxisVector(points).GetNormal() * length;

    private static double[] VerifyEnd(double[] before, double[] after, double length)
    {
        var target = Coordinates(EndAt(before, length));
        if (!target.Select((coordinate, index) => Near(coordinate, after[index + 3])).All(match => match))
            throw new DomainException("SPDS_ENDPOINT_READBACK_MISMATCH", "The observed native endpoint did not retain the requested position on its baseline.");
        return [.. before[..3], .. after[3..6], .. before[6..]];
    }

    private static double TreadForCount(double run, double count)
    {
        var depth = run / count;
        return run / depth < count ? Math.BitDecrement(depth) : depth;
    }

    private static double MinimumHeight(WallState wall) => wall.openings.Select(item => item.bottom.GetValueOrDefault() +
        item.height.GetValueOrDefault()).Append(0).Max();

    private static bool Near(double a, double b) => Math.Abs(a - b) <= 1e-8;

    private static bool Detached(long templateId) => templateId is 0 or -1;

    private static string? TemplateId(long id) => Detached(id) ? null : id.ToString(CultureInfo.InvariantCulture);

    internal static object Read(Db.Entity entity, McPtObject native, DocumentState state, Db.Transaction tr, string instance, Action cancel) =>
        Observe(entity, native, state, tr, instance, cancel) switch
        {
            WallState wall => ReadWall(wall, entity, cancel),
            StairState stair => ReadStair(stair, entity, cancel),
            OpeningState opening => ReadOpening(opening, (McPTWallObjectBase)native, entity, cancel),
            _ => throw new InvalidOperationException("Unsupported SPDS dimensions.")
        };

    private static object ReadWall(WallState wall, Db.Entity entity, Action cancel)
    {
        string[] dimensions = ["height", "thickness", "length", "layer_thickness"];
        var choices = WallPropertyBlock(wall, "layer_material") == null ? WallMaterialChoices(cancel) : [];
        var eligibility = dimensions.Select(parameter => (Key: parameter, Reason: WallBlockReason(wall, parameter)))
            .Concat(WallProperties.Select(parameter => (Key: parameter, Reason: parameter is "layer_material" or "layer_insert" && choices.Length == 0
                ? WallPropertyBlock(wall, parameter) ?? "SPDS_WALL_MATERIAL_CATALOG_UNAVAILABLE" : WallPropertyBlock(wall, parameter)))).ToArray();
        return new
        {
            wall.kind,
            wall.@ref,
            wall.height,
            wall.thickness,
            wall.length,
            wall.floor,
            wall.is_arc,
            wall.baseline,
            template_id = TemplateId(wall.template_id),
            wall.representation,
            wall.wall_type,
            wall.justification,
            baseline_offset = wall.baseline[7],
            components_are_reversed = wall.reversed,
            wall.openings,
            wall.materials,
            material_choices = choices,
            bounds_wcs = ReadSpdsBounds(entity, cancel),
            editable_parameters = eligibility.Where(item => item.Reason == null).Select(item => item.Key).ToArray(),
            blocked_parameters = eligibility.Where(item => item.Reason != null).ToDictionary(item => item.Key, item => item.Reason),
            minimum_height = wall.openings.All(item => item.height.HasValue) ? MinimumHeight(wall) : (double?)null,
            expected_spds_token = SpdsAxisLabels.Token(wall)
        };
    }

    private static object ReadStair(StairState stair, Db.Entity entity, Action cancel)
    {
        var operations = new[] { "height", "width", "step_depth", "step_count", "run", "first_step_offset", "last_step_offset",
            "start_left", "start_right", "end_left", "end_right" };
        return new
        {
            stair.kind,
            stair.@ref,
            stair.height,
            stair.width,
            stair.is_arc,
            stair.baseline,
            stair.justification,
            stair.run,
            stair.step_count,
            stair.step_depth,
            stair.first_step_offset,
            stair.last_step_offset,
            stair.edge_widths,
            bounds_wcs = ReadSpdsBounds(entity, cancel),
            template_id = TemplateId(stair.template_id),
            editable_parameters = operations.Where(parameter => StairBlockReason(stair, parameter) == null).ToArray(),
            blocked_parameters = operations.Where(parameter => StairBlockReason(stair, parameter) != null)
                .ToDictionary(parameter => parameter, parameter => StairBlockReason(stair, parameter)),
            expected_spds_token = SpdsAxisLabels.Token(stair)
        };
    }

    private static McPtObject Bind(Db.Entity entity, Db.ObjectId model, DocumentState state, EditSpec edit) =>
        CadSpdsNative.Bind<McPtObject>(entity, model, state, id => edit.Operation switch
        {
            SpdsDimensions.WallOperation or SpdsWallProperties.Operation => id.GetObjectOfType<McPTWall>(),
            SpdsDimensions.StairOperation => id.GetObjectOfType<McPTStair>(),
            _ => CadSpdsNative.Opening(id)
        });

    private static double Value(ElementState state, SpdsDimensionEdit edit)
    {
        string parameter = edit.Parameter;
        return state switch
        {
            WallState wall => parameter switch
            {
                "height" => wall.height,
                "length" => wall.length,
                "layer_thickness" => edit.LayerIndex is int index && index < wall.materials.Length ? wall.materials[index].width :
                    throw new DomainException("SPDS_WALL_MATERIAL_LAYER_NOT_FOUND", "The observed wall material layer is unavailable."),
                _ => wall.thickness
            },
            StairState stair => parameter switch
            {
                "height" => stair.height,
                "step_depth" => stair.step_depth,
                "step_count" => stair.step_count,
                "run" => stair.run,
                "first_step_offset" => stair.first_step_offset,
                "last_step_offset" => stair.last_step_offset,
                "start_left" => stair.edge_widths.start_left,
                "start_right" => stair.edge_widths.start_right,
                "end_left" => stair.edge_widths.end_left,
                "end_right" => stair.edge_widths.end_right,
                _ => stair.width
            },
            OpeningState opening => parameter switch
            {
                "height" => opening.height,
                "width" => opening.width,
                "length" => opening.length,
                _ => opening.sill_height
            },
            _ => throw new InvalidOperationException("Unsupported SPDS dimensions.")
        };
    }

    internal static void Preflight(ModifyArguments args, DocumentState state, Db.Transaction tr, Action cancel)
    {
        CadSpdsNative.RequireRuntime();
        if (args.Operations is [SpdsNativeEdit native]) PrepareNative(args, native, state, tr, cancel);
        else if (args.Operations is [SpdsOpeningCopyEdit copy]) PrepareCopy(args, copy, state, tr, cancel);
        else Prepare(args, state, tr, cancel);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Prepared Prepare(ModifyArguments args, DocumentState state, Db.Transaction tr, Action cancel)
    {
        cancel();
        var operation = args.Operations[0];
        var (entity, model) = CadSpdsNative.EditableEntity(tr, state, operation.Handles[0]);
        using var native = Bind(entity, model, state, operation);
        var before = Observe(entity, native, state, tr, args.BridgeId, cancel);
        if (operation is SpdsOpeningCatalogEdit catalogEdit)
        {
            var catalog = PrepareCatalog((McPTWallObjectBase)native, (OpeningState)before, entity, catalogEdit, cancel);
            return new(entity.ObjectId, model, before, Catalog: catalog);
        }
        if (operation is SpdsWallPropertyEdit wallProperty)
        {
            var wall = (WallState)before;
            var prepared = PrepareWallProperty(tr, model, entity, (McPTWall)native, wall, wallProperty, cancel);
            var openings = SpdsWallProperties.IsLayerProperty(wallProperty.Parameter) && !Equals(wallProperty.ExpectedValue, wallProperty.Value)
                ? PrepareWallLayerOpenings(tr, entity, wall, state, prepared.Composition?.Thickness ?? wall.thickness, cancel) : null;
            return new(entity.ObjectId, model, before, WallProperty: prepared, LayerOpenings: openings);
        }
        if (operation is SpdsOpeningPropertyEdit property)
        {
            var opening = (OpeningState)before;
            PrepareOpeningProperty(opening, property);
            var station = property.Parameter == "station_from_wall_start" ?
                ObserveStation(tr, model, entity, (McPTWallObjectBase)native, opening, (double)property.Value, cancel) : null;
            return new(entity.ObjectId, model, before, station);
        }
        var edit = (SpdsDimensionEdit)operation;
        double current = Value(before, edit);
        if (SpdsAxisLabels.Token(before) != edit.ExpectedSpdsToken || current != edit.ExpectedValue)
            throw new DomainException("PRECONDITION_FAILED", "The selected SPDS dimension or its observed dependencies changed. Inspect it again.");
        string? blocked = before switch
        {
            WallState wall => WallBlockReason(wall, edit.Parameter),
            StairState stair => StairBlockReason(stair, edit.Parameter),
            OpeningState opening => OpeningBlockReason(opening, edit.Parameter),
            _ => throw new InvalidOperationException("Unsupported SPDS dimensions.")
        };
        if (blocked != null)
            throw new DomainException(blocked, "The selected dimension cannot be edited within the verified native scope.");
        if (before is WallState wallWithOpenings && edit.Parameter == "height" && edit.Value < MinimumHeight(wallWithOpenings))
            throw new DomainException("SPDS_WALL_OPENING_CLEARANCE", "Requested height would clip an opening in this wall.",
                false, new { minimum_height = MinimumHeight(wallWithOpenings) });
        if (before is OpeningState selected)
        {
            RequireClearance(selected, edit);
            if (edit.Parameter == "width" && edit.Value > selected.width && selected.wall is { } host)
            {
                var opening = (McPTWallObjectBase)native;
                var (start, end) = NativeInterval(opening, host, edit.Value) ??
                    throw new DomainException("SPDS_OPENING_SCOPE", "Cannot verify the proposed jambs on the host wall.");
                if (start < -1e-8 || end > host.length + 1e-8)
                    throw new DomainException("SPDS_OPENING_STATION_RANGE", "The wider opening would extend beyond the wall.");
                foreach (var neighbor in OpeningNeighbors(tr, model, entity, opening, host, cancel))
                    SpdsOpeningCopy.CheckOverlap(start, end, neighbor.Start, neighbor.End, neighbor.Handle);
            }
        }
        if (before is WallState linearWall && edit.Parameter == "length" && edit.Value != edit.ExpectedValue)
            RequireIsolatedWall(tr, model, (McPTWall)native, linearWall, edit.Value, cancel);
        WallLayerOpenings? layerOpenings = null;
        if (before is WallState layeredWall && edit.Parameter == "layer_thickness" && edit.Value != edit.ExpectedValue)
        {
            double thickness = layeredWall.thickness + (edit.Value - current);
            RequireIsolatedWall(tr, model, (McPTWall)native, layeredWall, layeredWall.length, cancel,
                Math.Max(0, thickness - layeredWall.thickness), retainOpenings: true);
            layerOpenings = PrepareWallLayerOpenings(tr, entity, layeredWall, state, thickness, cancel);
        }
        if (before is StairState stepLayout && StairLayoutParameter(edit.Parameter))
        {
            var usable = StairUsableRun(stepLayout, edit.Parameter, edit.Value);
            var count = edit.Parameter == "step_count" ? edit.Value :
                StepCount(usable, edit.Parameter == "step_depth" ? edit.Value : stepLayout.step_depth);
            if (usable <= 0 || count is not (>= 1 and <= Wire.PayloadBudget / 64))
                throw new DomainException("SPDS_STAIR_STEP_COUNT_RANGE", "The proposed run, offset or tread depth does not produce a bounded nonempty flight.");
        }
        if (before is StairState edged && StairEdgeParameter(edit.Parameter) && !HasStairEdges(UpdatedEdge(edged.edge_widths, edit.Parameter, edit.Value)))
            throw new DomainException("SPDS_STAIR_EDGE_WIDTH_RANGE", "The stair must retain positive width at both ends.");
        if (before is not OpeningState && edit.Value != edit.ExpectedValue && !Detached(before.template_id) && !edit.AllowTemplateDetach)
            throw new DomainException("SPDS_TEMPLATE_DETACH_REQUIRES_CONSENT", "The native dimension setter can detach the catalog template. Supply allow_template_detach=true only when that change is authorized.");
        return new(entity.ObjectId, model, before, LayerOpenings: layerOpenings);
    }

    private static void SetNative(McPtObject native, SpdsDimensionEdit edit, ElementState before)
    {
        if (native is McPTWall wall)
        {
            if (edit.Parameter == "height") wall.Height = edit.Value;
            else if (edit.Parameter == "length") wall.EndPoint = EndAt(((WallState)before).baseline, edit.Value);
            else if (edit.Parameter == "layer_thickness")
            {
                var materials = wall.Materials;
                int index = edit.LayerIndex!.Value;
                var layer = (MaterialLayer)materials[index].Clone();
                layer.Width = edit.Value;
                materials[index] = layer;
            }
            else
            {
                wall.Width = edit.Value;
                var materials = wall.Materials;
                var layer = (MaterialLayer)materials[0].Clone();
                layer.Width = edit.Value;
                materials[0] = layer;
            }
        }
        else if (native is McPTStair stair)
        {
            if (edit.Parameter == "height") stair.Height = edit.Value;
            else if (edit.Parameter == "step_depth") stair.StepWidth = edit.Value;
            else if (edit.Parameter == "step_count") stair.StepWidth = TreadForCount(StairUsableRun((StairState)before, edit.Parameter, edit.Value), edit.Value);
            else if (edit.Parameter == "run") stair.EndPoint = EndAt(((StairState)before).baseline, edit.Value);
            else if (edit.Parameter == "first_step_offset") stair.StartFootstepOffset = edit.Value;
            else if (edit.Parameter == "last_step_offset") stair.EndFootstepOffset = edit.Value;
            else if (edit.Parameter == "start_left") stair.StartLeftWidth = edit.Value;
            else if (edit.Parameter == "start_right") stair.StartRightWidth = edit.Value;
            else if (edit.Parameter == "end_left") stair.EndLeftWidth = edit.Value;
            else if (edit.Parameter == "end_right") stair.EndRightWidth = edit.Value;
            else stair.Width = edit.Value;
        }
        else
        {
            var opening = (McPTWallObjectBase)native;
            if (edit.Parameter == "height") opening.Height = edit.Value;
            else if (edit.Parameter == "width") opening.Width = edit.Value;
            else if (edit.Parameter == "length") opening.Length = edit.Value;
            else opening.Bottom = edit.Value;
        }
    }

    private static ElementState Expected(ElementState before, ElementState after, SpdsDimensionEdit edit, double actual, bool changed)
    {
        string parameter = edit.Parameter;
        if (!changed) return before;
        if (before is OpeningState opening) return ExpectedOpening(opening, parameter, actual);
        long template = Detached(after.template_id) && (edit.AllowTemplateDetach || Detached(before.template_id))
            ? after.template_id : before.template_id;
        if (before is WallState wall)
        {
            if (parameter == "layer_thickness")
            {
                var layers = (Material[])wall.materials.Clone();
                int index = edit.LayerIndex!.Value;
                layers[index] = layers[index] with { width = actual };
                var total = ((WallState)after).thickness;
                if (!Near(total, layers.Sum(layer => layer.width)))
                    throw new DomainException("SPDS_WALL_LAYER_READBACK_MISMATCH", "Total wall thickness did not reflect the changed layer.");
                return wall with { materials = layers, thickness = total, template_id = template };
            }
            return parameter switch
            {
                "height" => wall with { height = actual, template_id = template },
                "length" => wall with { length = actual, baseline = VerifyEnd(wall.baseline, ((WallState)after).baseline, actual), template_id = template },
                _ => wall with { thickness = actual, template_id = template, materials = [wall.materials[0] with { width = actual }] }
            };
        }

        var stair = (StairState)before;
        if (parameter == "height") return stair with { height = actual, template_id = template };
        if (StairEdgeParameter(parameter))
        {
            var updated = UpdatedEdge(stair.edge_widths, parameter, actual);
            return stair with { edge_widths = updated, width = MaximumWidth(updated), template_id = template };
        }
        if (StairLayoutParameter(parameter))
        {
            var usable = StairUsableRun(stair, parameter, actual);
            double depth = parameter switch
            {
                "step_depth" => actual,
                "step_count" => ((StairState)after).step_depth,
                _ => stair.step_depth
            };
            if (parameter == "step_count" && !Near(depth, TreadForCount(usable, actual)))
                throw new DomainException("SPDS_STAIR_STEP_READBACK_MISMATCH", "The recalculated tread depth was not retained.");
            return stair with
            {
                step_depth = depth,
                step_count = parameter == "step_count" ? (int)actual : (int)StepCount(usable, depth),
                run = parameter == "run" ? actual : stair.run,
                baseline = parameter == "run" ? VerifyEnd(stair.baseline, ((StairState)after).baseline, actual) : stair.baseline,
                first_step_offset = parameter == "first_step_offset" ? actual : stair.first_step_offset,
                last_step_offset = parameter == "last_step_offset" ? actual : stair.last_step_offset,
                template_id = template
            };
        }

        var observed = (StairState)after;
        double ratio = actual / stair.width;
        var edges = stair.edge_widths;
        var actualEdges = observed.edge_widths;
        bool scalesUniformly = Near(edges.start_left * ratio, actualEdges.start_left) && Near(edges.start_right * ratio, actualEdges.start_right) &&
            Near(edges.end_left * ratio, actualEdges.end_left) && Near(edges.end_right * ratio, actualEdges.end_right);
        if (!scalesUniformly)
            throw new DomainException("SPDS_STAIR_EDGE_READBACK_MISMATCH", "The native stair did not retain the proportions of the observed side widths.");
        return stair with { width = actual, template_id = template, edge_widths = actualEdges };
    }

    internal static Result Execute(ModifyArguments args, DocumentState state, WriteJob job, ReadContext context)
    {
        bool started = false;
        var operation = args.Operations[0];
        if (operation is SpdsNativeEdit lifecycle) return ExecuteNative(args, lifecycle, state, job, context);
        if (operation is SpdsOpeningCopyEdit copy) return ExecuteCopy(args, copy, state, job, context);
        var dimension = operation as SpdsDimensionEdit;
        var openingProperty = operation as SpdsOpeningPropertyEdit;
        var catalogProperty = operation as SpdsOpeningCatalogEdit;
        var wallProperty = operation as SpdsWallPropertyEdit;
        bool changed = operation switch
        {
            SpdsOpeningPropertyEdit opening => !Equals(opening.Value, opening.ExpectedValue),
            SpdsOpeningCatalogEdit catalog => !Equals(catalog.Value, catalog.ExpectedValue),
            SpdsWallPropertyEdit wall => !Equals(wall.Value, wall.ExpectedValue),
            _ => dimension!.Value != dimension.ExpectedValue
        };
        Result Fail(Exception error)
        {
            if (job.CommittedResult is { } committed) return committed;
            var domain = (error as DomainException)?.Error;
            string cause = domain?.code ?? (error is OperationCanceledException ? "CANCELLED" : "SPDS_DIMENSION_UPDATE_FAILED");
            return job.Error(started ? "WRITE_OUTCOME_UNKNOWN" : cause,
                started ? "Inspect the current native object before any further edit." : error.Message,
                started ? "unknown" : "not_started", context, new { cause, handle = operation.Handles[0], details = domain?.details }) with
            { warnings = started ? [WriteRecovery.Warning] : [] };
        }

        try
        {
            CadSpdsNative.RequireRuntime();
            var transactions = state.Document.Database.TransactionManager;
            Prepared prepared;
            using (var tr = transactions.StartTransaction()) prepared = Prepare(args, state, tr, job.CheckCancellation);
            if (changed)
            {
                using var undo = new McUndoPoint(false);
                undo.Start();
                try
                {
                    using var tr = transactions.StartTransaction();
                    var entity = (Db.Entity)tr.GetObject(prepared.Id, Db.OpenMode.ForRead);
                    using var native = Bind(entity, prepared.Model, state, operation);
                    job.CheckCancellation();
                    started = true;
                    native.TryModify((uint)McDbObject.ObjChangesType.Geom);
                    if (catalogProperty != null) SetCatalogProperty((McPTWallObjectBase)native, catalogProperty, prepared.Catalog!);
                    else if (openingProperty != null) SetOpeningProperty((McPTWallObjectBase)native, openingProperty, prepared.Station);
                    else if (wallProperty != null) SetWallProperty((McPTWall)native, wallProperty, prepared.WallProperty!);
                    else SetNative(native, dimension!, prepared.Before);
                    if (!native.DbEntity.Update())
                        throw new DomainException("SPDS_DIMENSION_UPDATE_FAILED", "The native SPDS object did not confirm regeneration.");
                    if (prepared.LayerOpenings is { } openings)
                        VerifyWallLayerOpenings(tr, entity, state, args.BridgeId, openings, job.CheckCancellation);
                    tr.Commit();
                }
                finally { undo.Stop(); }
            }
            job.CheckCancellation();
            job.BeginCommit();
            return NativePostCommandVerification422.Defer(job, () =>
            {
                using var tr = transactions.StartTransaction();
                var entity = (Db.Entity)tr.GetObject(prepared.Id, Db.OpenMode.ForRead);
                using var native = Bind(entity, prepared.Model, state, operation);
                var after = Observe(entity, native, state, tr, args.BridgeId, job.CheckCancellation);
                if (prepared.LayerOpenings is { } openings)
                {
                    VerifyWallLayerOpenings(tr, entity, state, args.BridgeId, openings, job.CheckCancellation);
                    // nanoCAD exposes the regenerated cut contours after the native command ends.
                    RequireClearWallCuts(entity, openings, job.CheckCancellation);
                }
                var before = prepared.Before;
                var modification = new ModifiedEntities(args.OperationId, "committed", false,
                    changed ? [after.@ref] : [], [], [], [], "not_guaranteed");
                if (catalogProperty != null)
                {
                    var change = VerifyCatalog((McPTWallObjectBase)native, (OpeningState)after, entity, catalogProperty,
                        prepared.Catalog!, changed, job.CheckCancellation);
                    var catalogResult = Result.Ok(job.OriginalRequestId, modification with { spds_opening_catalog_change = change },
                        context, WriteRecovery.Warning);
                    job.RecordCommit(catalogResult);
                    return catalogResult;
                }
                if (wallProperty != null)
                {
                    var change = VerifyWallProperty((WallState)before, (WallState)after, wallProperty, changed,
                        prepared.WallProperty!, CadTargetedRead407.ReadBounds(entity, job.CheckCancellation));
                    var wallResult = Result.Ok(job.OriginalRequestId, modification with { spds_wall_property_change = change }, context, WriteRecovery.Warning);
                    job.RecordCommit(wallResult);
                    return wallResult;
                }
                if (openingProperty != null)
                {
                    if (prepared.Station is { } station)
                        VerifyStation(tr, prepared.Model, entity, (McPTWallObjectBase)native, (OpeningState)after, station, job.CheckCancellation);
                    var change = VerifyOpeningProperty((OpeningState)before, (OpeningState)after, openingProperty, changed);
                    var propertyResult = Result.Ok(job.OriginalRequestId, modification with { spds_opening_property_change = change },
                        context, WriteRecovery.Warning);
                    job.RecordCommit(propertyResult);
                    return propertyResult;
                }
                var edit = dimension!;
                double actual = Value(after, edit);
                var expected = Expected(before, after, edit, actual, changed);
                var token = SpdsAxisLabels.Token(after);
                bool valueMatches = Near(actual, edit.Value);
                bool retainedStateMatches = token == SpdsAxisLabels.Token(expected);
                if (!valueMatches || !retainedStateMatches)
                {
                    var observed = Wire.Element(after);
                    var changedFields = Wire.Element(expected).EnumerateObject().Where(field =>
                        field.Value.GetRawText() != observed.GetProperty(field.Name).GetRawText()).Select(field => field.Name).ToArray();
                    throw new DomainException("SPDS_DIMENSION_READBACK_MISMATCH", "Native readback did not confirm the requested size and retained SPDS data.",
                        false, new
                        {
                            value_matches = valueMatches,
                            retained_state_matches = retainedStateMatches,
                            changed_fields = changedFields,
                            previous_template_id = TemplateId(before.template_id),
                            template_id = TemplateId(after.template_id)
                        });
                }

                var result = Result.Ok(job.OriginalRequestId, modification with
                {
                    spds_dimension_change = new(after.@ref, after.kind, edit.Parameter, edit.ExpectedValue, actual, token,
                        TemplateId(before.template_id), TemplateId(after.template_id))
                    {
                        previous_step_count = StairLayoutParameter(edit.Parameter) ? ((StairState)before).step_count : null,
                        step_count = StairLayoutParameter(edit.Parameter) ? ((StairState)after).step_count : null,
                        previous_step_depth = edit.Parameter == "step_count" ? ((StairState)before).step_depth : null,
                        step_depth = edit.Parameter == "step_count" ? ((StairState)after).step_depth : null,
                        layer_index = edit.LayerIndex,
                        previous_thickness = edit.LayerIndex.HasValue ? ((WallState)before).thickness : null,
                        thickness = edit.LayerIndex.HasValue ? ((WallState)after).thickness : null
                    }
                }, context, WriteRecovery.Warning);
                job.RecordCommit(result);
                return result;
            }, Fail);
        }
        catch (Exception error) { return Fail(error); }
    }
}
