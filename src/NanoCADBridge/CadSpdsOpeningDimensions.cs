using Multicad.Architecture;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private sealed record OpeningState(string kind, EntityRef @ref, long template_id, string native_id, string document,
        string owner, string layer, string parent, string[] children, string[] reactors,
        double height, double sill_height, double length, double width, double[] origin, double[] insertion,
        double angle, double[] scale, bool mirror, bool mirror_x, bool mirror_y, string representation,
        double? panel_position, string? wall_handle, WallState? wall, bool wall_layer_writable) : ElementState(kind, @ref, template_id);

    private static OpeningState ObserveOpeningState(Db.Entity entity, McPTWallObjectBase native, DocumentState state,
        Db.Transaction tr, string instance, Action cancel, bool includeWall = true)
    {
        cancel();
        var db = native.DbEntity;
        var wallId = native.WallID;
        string? wallHandle = wallId.IsNull ? null : wallId.Handle.ToString("X");
        WallState? observedWall = null;
        bool wallWritable = false;
        if (includeWall && wallHandle != null && wallId.IdHostTopDoc == native.ID.IdHostTopDoc &&
            state.Document.Database.TryGetObjectId(new Db.Handle(wallId.Handle), out var physical) &&
            !physical.IsErased && physical.OldIdPtr == wallId.ToOldIdPtr() &&
            tr.GetObject(physical, Db.OpenMode.ForRead) is Db.Entity physicalWall && physicalWall.OwnerId == entity.OwnerId)
        {
            using var wall = wallId.GetObjectOfType<McPTWall>();
            if (wall != null && wall.ID == wallId && wall.ID.ToOldIdPtr() == physical.OldIdPtr &&
                wall.DbEntity.DocumentID == db.DocumentID && wall.ID.IdHostDoc == native.ID.IdHostDoc)
            {
                observedWall = ObserveWall(physicalWall, wall, state, instance, cancel);
                var layer = (Db.LayerTableRecord)tr.GetObject(physicalWall.LayerId, Db.OpenMode.ForRead);
                wallWritable = !layer.IsLocked && !layer.IsOff && !layer.IsFrozen && !layer.IsDependent;
            }
        }

        double? panel = null;
        if (native is McPTWindow window)
        {
            try { panel = window.PanelDisposition; }
            catch (NullReferenceException) when (!Detached(window.TemplateID))
            {
                // Some catalog templates omit the frame-offset variable.
            }
        }
        var snapshot = new OpeningState(native is McPTDoor ? "door" : "window", new(instance, state.Id, entity.Handle.ToString()),
            native.TemplateID, native.ID.ToString(), db.DocumentID.ToString(), entity.OwnerId.Handle.ToString(), entity.LayerId.Handle.ToString(),
            db.ParentId.ToString(), db.ChildrenIds.Select(id => id.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            CadSpdsNative.ReactorHandles(entity), native.Height, native.Bottom, native.Length, native.Width, Coordinates(native.Origin),
            Coordinates(native.InsertPoint), native.Angle, [native.Scale, native.ScaleX, native.ScaleY],
            native.IsMirror, native.IsMirrorX, native.IsMirrorY, native.Representation.ToString(), panel, wallHandle, observedWall, wallWritable);
        double[] values = [snapshot.height, snapshot.sill_height, snapshot.length, snapshot.width, snapshot.angle,
            .. snapshot.origin, .. snapshot.insertion, .. snapshot.scale];
        if (values.Any(value => !double.IsFinite(value)) || panel is double position && !double.IsFinite(position))
            throw new DomainException("SPDS_GEOMETRY_UNAVAILABLE", "The native opening reported nonfinite geometry.");
        SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
        return snapshot;
    }

    private static string? OpeningBlockReason(OpeningState opening, string parameter)
    {
        if (parameter == "sill_height" && opening.kind != "window") return "SPDS_WINDOW_REQUIRED";
        if (parameter == "length" && (opening.wall_handle != null || opening.length <= 0))
            return "SPDS_OPENING_LINKED_DEPTH";
        if (parameter == "panel_position" && opening.kind != "window") return "SPDS_WINDOW_REQUIRED";
        if (parameter == "panel_position" && !opening.panel_position.HasValue) return "SPDS_WINDOW_PANEL_FIELD_UNAVAILABLE";
        if (opening.wall_handle != null && opening.wall == null) return "SPDS_OPENING_WALL_UNVERIFIED";
        if (opening.wall != null && (!opening.wall_layer_writable || opening.wall.is_arc ||
            opening.wall.openings.Any(item => !item.height.HasValue))) return "SPDS_OPENING_WALL_SCOPE";
        if (parameter == "panel_position" && (opening.wall == null || opening.length <= 0))
            return "SPDS_WINDOW_PANEL_WALL_REQUIRED";
        if (parameter == "representation" && opening.representation is not ("Full" or "Simple"))
            return "SPDS_OPENING_REPRESENTATION_SCOPE";
        if (parameter == "station_from_wall_start" && (OpeningStation(opening) is not >= 0 || opening.width <= 0))
            return "SPDS_OPENING_STATION_WALL_REQUIRED";
        return null;
    }

    private static void RequireClearance(OpeningState opening, SpdsDimensionEdit edit)
    {
        double height = edit.Parameter == "height" ? edit.Value : opening.height;
        double sill = edit.Parameter == "sill_height" ? edit.Value : opening.sill_height;
        if (opening.wall is not { } wall) return;
        if (height + sill > wall.height)
            throw new DomainException("SPDS_OPENING_WALL_CLEARANCE", "The opening would exceed the observed wall height.",
                false, new { wall_height = wall.height, opening_top = height + sill });
        if (edit.Parameter == "width")
        {
            var baseline = wall.baseline;
            var axis = new Teigha.Geometry.Vector3d(baseline[3] - baseline[0], baseline[4] - baseline[1], baseline[5] - baseline[2]);
            if (edit.Value > axis.Length)
                throw new DomainException("SPDS_OPENING_WALL_WIDTH", "The requested opening is wider than its straight host wall.",
                    false, new { wall_length = axis.Length });
        }
    }

    private static object ReadOpening(OpeningState opening, McPTWallObjectBase native, Db.Entity entity, Action cancel)
    {
        string[] parameters = opening.kind == "window"
            ? ["width", "height", "length", "sill_height", "mirror_x", "mirror_y", "representation", "panel_position", "station_from_wall_start"]
            : ["width", "height", "length", "mirror_x", "mirror_y", "representation", "station_from_wall_start"];
        var catalog = ReadCatalog(native, opening, cancel);
        return new
        {
            opening.kind,
            opening.@ref,
            opening.height,
            opening.sill_height,
            opening.length,
            opening.width,
            opening.origin,
            opening.insertion,
            opening.angle,
            opening.scale,
            opening.mirror,
            opening.mirror_x,
            opening.mirror_y,
            bounds_wcs = ReadSpdsBounds(entity, cancel),
            opening.representation,
            opening.panel_position,
            opening.wall_handle,
            wall_height = opening.wall?.height,
            station_from_wall_start = OpeningStation(opening),
            wall_link = opening.wall != null ? "verified" : opening.wall_handle != null ? "unverified" : "detached",
            template_id = TemplateId(opening.template_id),
            catalog = catalog.Data,
            catalog_unavailable_reason = catalog.Error,
            editable_parameters = parameters.Where(parameter => OpeningBlockReason(opening, parameter) == null).ToArray(),
            blocked_parameters = parameters.Where(parameter => OpeningBlockReason(opening, parameter) != null)
                .ToDictionary(parameter => parameter, parameter => OpeningBlockReason(opening, parameter)),
            expected_spds_token = SpdsAxisLabels.Token(opening)
        };
    }

    internal static object? ReadSpdsBounds(Db.Entity entity, Action cancel) =>
        CadTargetedRead407.ReadBounds(entity, cancel) is { } box &&
            double.IsFinite(box.MinZ) && double.IsFinite(box.MaxZ) && box.MinZ <= box.MaxZ
            ? new { min = new[] { box.MinX, box.MinY, box.MinZ }, max = new[] { box.MaxX, box.MaxY, box.MaxZ } } : null;

    private static object? OpeningProperty(OpeningState state, string parameter) => parameter switch
    {
        "mirror_x" => state.mirror_x,
        "mirror_y" => state.mirror_y,
        "representation" => state.representation,
        "panel_position" => state.panel_position,
        "station_from_wall_start" => OpeningStation(state),
        _ => throw new InvalidOperationException("Unsupported native opening property.")
    };

    private static void PrepareOpeningProperty(OpeningState before, SpdsOpeningPropertyEdit edit)
    {
        if (OpeningBlockReason(before, edit.Parameter) is { } blocked)
            throw new DomainException(blocked, "The selected opening property cannot be edited within the verified native scope.");
        if (SpdsAxisLabels.Token(before) != edit.ExpectedSpdsToken || !Equals(OpeningProperty(before, edit.Parameter), edit.ExpectedValue))
            throw new DomainException("PRECONDITION_FAILED", "The selected SPDS opening or its observed dependencies changed. Inspect it again.");
        if (edit.Parameter == "panel_position" && Math.Abs((double)edit.Value) > before.length / 2)
            throw new DomainException("SPDS_WINDOW_PANEL_RANGE", "The requested frame offset exceeds half the depth of the opening.",
                false, new { maximum_absolute_offset = before.length / 2 });
    }

    private static void SetOpeningProperty(McPTWallObjectBase native, SpdsOpeningPropertyEdit edit, OpeningStationObservation? station)
    {
        switch (edit.Parameter)
        {
            case "mirror_x": native.IsMirrorX = (bool)edit.Value; break;
            case "mirror_y": native.IsMirrorY = (bool)edit.Value; break;
            case "representation":
                native.Representation = (string)edit.Value == "Full" ? WallObjectRepresentation.Full : WallObjectRepresentation.Simple;
                break;
            case "panel_position": ((McPTWindow)native).PanelDisposition = (double)edit.Value; break;
            case "station_from_wall_start": native.InsertPoint += station!.Shift; break;
            default: throw new InvalidOperationException("Unsupported native opening property.");
        }
    }

    private static SpdsOpeningPropertyChange VerifyOpeningProperty(OpeningState before, OpeningState after,
        SpdsOpeningPropertyEdit edit, bool changed)
    {
        var expected = !changed ? before : edit.Parameter switch
        {
            "mirror_x" => before with { mirror_x = (bool)edit.Value, mirror = after.mirror },
            "mirror_y" => before with { mirror_y = (bool)edit.Value, mirror = after.mirror },
            "representation" => before with { representation = (string)edit.Value },
            "panel_position" => before with { panel_position = (double)edit.Value },
            "station_from_wall_start" => ExpectedStation(before, after),
            _ => throw new InvalidOperationException("Unsupported native opening property.")
        };
        string token = SpdsAxisLabels.Token(after);
        if (token != SpdsAxisLabels.Token(expected))
        {
            var observed = Wire.Element(after);
            var changedFields = Wire.Element(expected).EnumerateObject().Where(field =>
                field.Value.GetRawText() != observed.GetProperty(field.Name).GetRawText()).Select(field => field.Name).ToArray();
            throw new DomainException("SPDS_OPENING_PROPERTY_READBACK_MISMATCH",
                "The requested native property and retained opening data could not be verified.", false, new { changed_fields = changedFields });
        }
        return new(after.@ref, after.kind, edit.Parameter, edit.ExpectedValue, OpeningProperty(after, edit.Parameter)!, token);
    }

    private static OpeningState ExpectedOpening(OpeningState before, string parameter, double actual)
    {
        double height = parameter == "height" ? actual : before.height;
        double sill = parameter == "sill_height" ? actual : before.sill_height;
        double width = parameter == "width" ? actual : before.width;
        double depth = parameter == "length" ? actual : before.length;
        var wall = before.wall;
        if (wall != null)
            wall = wall with
            {
                openings = wall.openings.Select(opening => opening.handle == before.@ref.handle
                ? UpdatedOpening(opening) : opening).ToArray()
            };
        return before with { height = height, sill_height = sill, width = width, length = depth, wall = wall };

        Opening UpdatedOpening(Opening opening)
        {
            var placement = opening.placement;
            if (parameter == "width" && placement != null)
            {
                placement = (double[])placement.Clone();
                // ObserveOpening stores origin and insertion (three coordinates each), followed by width.
                placement[6] = width;
            }
            return opening with { height = height, bottom = sill, placement = placement };
        }
    }
}
