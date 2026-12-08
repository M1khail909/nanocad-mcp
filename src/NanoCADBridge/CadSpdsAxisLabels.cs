using System.Runtime.CompilerServices;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.Symbols;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;
using Point = Multicad.Geometry.Point3d;

namespace NanoCADBridge;

internal static class CadSpdsAxisLabels
{
    private sealed record Snapshot(string kind, EntityRef @ref, string native_id, string native_document_id,
        string owner, string layer, string parent, string[] children, string[] reactors, double[]? grid_origin, SpdsAxisItem[] axes);

    internal static bool Handles(ModifyArguments args) => args.Operations is [SpdsAxisLabelEdit];

    internal static void Preflight(ModifyArguments args, DocumentState state, Db.Transaction tr, Action cancel) =>
        Prepare(args, state, tr, cancel);

    private static void RequireRuntime()
    {
        if (!AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == "mapimgd"))
            throw new DomainException("SPDS_RUNTIME_UNAVAILABLE", "The active host has not loaded the native MultiCAD runtime.");
    }

    internal static object Read(Db.Entity entity, Db.ObjectId model, DocumentState state, string instance, Action cancel)
    {
        RequireRuntime();
        var source = Observe(entity, model, state, instance, cancel);
        return new { source.kind, source.@ref, source.axes, expected_axis_token = SpdsAxisLabels.Token(source) };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static McEntity Bind(Db.Entity entity, Db.ObjectId model, DocumentState state)
    {
        var drawing = McDocument.ActiveDocument?.TopDoc;
        if (drawing == null || drawing.ModelSpaceId.ToOldIdPtr() != model.OldIdPtr || entity.OwnerId != model ||
            entity.Database?.UnmanagedObject != state.Document.Database.UnmanagedObject)
            throw new DomainException("OUT_OF_SCOPE", "Select a top-level native SPDS object in this drawing's Model Space.");
        var id = McObjectId.FromOldIdPtr(entity.ObjectId.OldIdPtr);
        if (id.IsNull || id.ToOldIdPtr() != entity.ObjectId.OldIdPtr)
            throw new DomainException("SPDS_OBJECT_UNAVAILABLE", "The selected DWG handle has no verified live MultiCAD identity.");
        McEntity? native = (McEntity?)id.GetObjectOfType<McAxisEntity>() ??
            (McEntity?)id.GetObjectOfType<McSpdsGridRect>() ?? id.GetObjectOfType<McSpdsGridPolar>();
        if (native == null)
            throw new DomainException("UNSUPPORTED_SPDS_OBJECT", "This operation supports native standalone SPDS axes and rectangular or polar axis grids.");
        var db = native.DbEntity;
        using var owner = db.Document;
        using var ownerDrawing = owner?.TopDoc;
        bool objectMatches = native.ID == id && native.ID.ToOldIdPtr() == entity.ObjectId.OldIdPtr;
        bool ownerMatches = owner != null && db.DocumentID == owner.ID && owner.ID == id.IdHostDoc &&
            owner.ID.ToOldIdPtr() == model.OldIdPtr;
        bool drawingMatches = ownerDrawing?.ID == drawing.ID && id.IdHostTopDoc == drawing.ID;
        if (!objectMatches || !ownerMatches || !drawingMatches)
            throw new DomainException("OBJECT_IDENTITY_MISMATCH", "The native axis, Model Space owner or top drawing identity differs from the selected DWG entity.",
                false, new { object_matches = objectMatches, owner_matches = ownerMatches, drawing_matches = drawingMatches });
        return native;
    }

    private static double[] Coordinates(Point point) => [point.X, point.Y, point.Z];

    private static AxisGridKind GridDirection(string direction) => direction switch
    {
        "x" => AxisGridKind.AxisGridKind_X,
        "y" => AxisGridKind.AxisGridKind_Y,
        "radial" => AxisGridKind.AxisGridKind_Radial,
        "angular" => AxisGridKind.AxisGridKind_Angular,
        _ => throw new DomainException("SPDS_AXIS_MARKER_NOT_FOUND", "Use a direction reported by the selected grid.")
    };

    private static double[] AxisGeometry(McBasicAxis axis, McBasicAxis.McAxisSpecificBasic methods)
    {
        switch (axis.TypeAxis)
        {
            case Axis_type.Axis_type_linear:
                using (McBasicAxis.McAxisSpecificLinear line = axis)
                    return [methods.Length, .. Coordinates(line.StartPoint), .. Coordinates(line.EndPoint)];
            case Axis_type.Axis_type_arc:
                using (McBasicAxis.McAxisSpecificArc arc = axis)
                    return [methods.Length, arc.Radius, arc.StartAngle, arc.EndAngle, .. Coordinates(arc.Center)];
            case Axis_type.Axis_type_circ:
                using (McBasicAxis.McAxisSpecificCirc circle = axis)
                    return [methods.Length, circle.Radius, .. Coordinates(circle.Center)];
            default:
                throw new DomainException("SPDS_AXIS_GEOMETRY_UNAVAILABLE", "The native axis geometry type could not be verified.");
        }
    }

    private static SpdsAxisItem ObserveAxis(McBasicAxis axis, string direction, int index, Action cancel,
        Func<uint, string>? gridLabel = null, uint? gridMarkerCount = null, string? namingMode = null)
    {
        if (!axis.IsValidAxis()) throw new DomainException("SPDS_AXIS_GEOMETRY_UNAVAILABLE", "The native axis is unavailable.");
        using var methods = axis.Methods;
        using var markers = methods.Markers;
        int count = markers.Count;
        if (count < 0 || (gridMarkerCount.HasValue && gridMarkerCount.Value != (uint)count))
            throw new DomainException("SPDS_AXIS_MARKERS_UNAVAILABLE", "The native marker collection could not be verified.");
        if (count > Wire.PayloadBudget / 32)
            throw new DomainException("RESPONSE_LIMIT_EXCEEDED", "The native marker collection cannot fit in a complete inspection response.");
        var rows = new SpdsAxisMarker[count];
        for (int i = 0; i < count; i++)
        {
            cancel();
            using var marker = markers[i];
            rows[i] = new(i, gridLabel?.Invoke((uint)i) ?? marker.Value ?? "", Coordinates(marker.CenterOCS), marker.Radius);
        }
        var geometry = AxisGeometry(axis, methods);
        if (geometry.Any(value => !double.IsFinite(value)) || rows.Any(row => !double.IsFinite(row.radius) ||
            row.center_ocs.Any(value => !double.IsFinite(value))))
            throw new DomainException("SPDS_AXIS_GEOMETRY_UNAVAILABLE", "The native axis returned nonfinite geometry.");
        return new(direction, index, axis.TypeAxis.ToString(), geometry, methods.Visible, markers.isHideMarker(), rows, namingMode);
    }

    private static Snapshot Observe(Db.Entity entity, Db.ObjectId model, DocumentState state, string instance, Action cancel)
    {
        cancel();
        var native = Bind(entity, model, state);
        var db = native.DbEntity;
        var axes = new List<SpdsAxisItem>();
        var budget = new ModelInventoryBudget(cancel);
        double[]? origin = null;
        string kind;
        if (native is McAxisEntity standalone)
        {
            kind = "axis";
            axes.Add(ObserveAxis(standalone.Axis, "standalone", 0, cancel));
        }
        else
        {
            var grid = (McEntitySpdsGrid)native;
            bool rectangular = grid is McSpdsGridRect;
            kind = rectangular ? "rectangular_axis_grid" : "polar_axis_grid";
            origin = Coordinates(grid.BasePoint);
            foreach (var direction in rectangular ? new[] { "x", "y" } : new[] { "radial", "angular" })
            {
                using var methods = grid.getAxisMethods(GridDirection(direction));
                string namingMode = methods.NamingMode switch
                {
                    Chunk_naming_mode.Chunk_naming_mode_manual => "manual",
                    Chunk_naming_mode.Chunk_naming_mode_inc => "automatic_from_start",
                    Chunk_naming_mode.Chunk_naming_mode_dec => "automatic_from_end",
                    _ => throw new DomainException("SPDS_AXIS_NAMING_MODE_UNAVAILABLE", "The native numbering mode of this direction could not be verified.")
                };
                uint count = methods.Count;
                for (uint i = 0; i < count; i++)
                {
                    cancel();
                    var index = i;
                    var row = ObserveAxis(methods.GetAxis(index), direction, checked((int)index), cancel,
                        marker => methods.getText(index, marker), methods.getMarkersCount(index), namingMode);
                    budget.Add(row);
                    axes.Add(row);
                }
            }
        }
        using var reactors = entity.GetPersistentReactorIds();
        var snapshot = new Snapshot(kind, new EntityRef(instance, state.Id, entity.Handle.ToString()), native.ID.ToString(),
            db.DocumentID.ToString(), entity.OwnerId.Handle.ToString(), entity.LayerId.Handle.ToString(), db.ParentId.ToString(),
            db.ChildrenIds.Select(id => id.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            reactors.Cast<Db.ObjectId>().Select(id => id.Handle.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToArray(), origin, axes.ToArray());
        SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
        return snapshot;
    }

    private static (Db.ObjectId Id, Db.ObjectId Model, Snapshot Before, Snapshot Expected) Prepare(ModifyArguments args,
        DocumentState state, Db.Transaction tr, Action cancel)
    {
        RequireRuntime();
        cancel();
        var edit = (SpdsAxisLabelEdit)args.Operations[0];
        var database = state.Document.Database;
        var model = CadWriteSpace.Resolve(database, tr, "model");
        var id = CadStructureWriter.Find(database, edit.Handle);
        if (tr.GetObject(id, Db.OpenMode.ForRead) is not Db.Entity entity || entity.OwnerId != model)
            throw new DomainException("OUT_OF_SCOPE", "Select a top-level SPDS axis or grid in active Model Space.");
        var layer = (Db.LayerTableRecord)tr.GetObject(entity.LayerId, Db.OpenMode.ForRead);
        if (layer.IsLocked || layer.IsOff || layer.IsFrozen || layer.IsDependent)
            throw new DomainException("LAYER_UNAVAILABLE", "The selected SPDS object's layer must be visible, unlocked and local.");
        var before = Observe(entity, model, state, args.BridgeId, cancel);
        if (SpdsAxisLabels.Token(before) != edit.ExpectedAxisToken)
            throw new DomainException("PRECONDITION_FAILED", "The selected native axis or grid changed. Inspect it again.");
        return (id, model, before, before with { axes = SpdsAxisLabels.ExpectedAxes(before.axes, edit) });
    }

    internal static Result Execute(ModifyArguments args, DocumentState state, WriteJob job, ReadContext context)
    {
        bool started = false;
        var edit = (SpdsAxisLabelEdit)args.Operations[0];
        try
        {
            var transactions = state.Document.Database.TransactionManager;
            (Db.ObjectId Id, Db.ObjectId Model, Snapshot Before, Snapshot Expected) prepared;
            using (var read = transactions.StartTransaction()) prepared = Prepare(args, state, read, job.CheckCancellation);
            bool changed = edit.Label != edit.ExpectedLabel;
            if (changed)
            {
                using var undo = new McUndoPoint(false);
                undo.Start();
                try
                {
                    using var read = transactions.StartTransaction();
                    var entity = (Db.Entity)read.GetObject(prepared.Id, Db.OpenMode.ForRead);
                    var native = Bind(entity, prepared.Model, state);
                    job.CheckCancellation();
                    started = true;
                    native.TryModify((uint)McDbObject.ObjChangesType.Geom);
                    if (native is McAxisEntity standalone)
                    {
                        using var methods = standalone.Axis.Methods;
                        using var markers = methods.Markers;
                        using var marker = markers[edit.MarkerIndex];
                        marker.Value = edit.Label;
                    }
                    else
                    {
                        using var methods = ((McEntitySpdsGrid)native).getAxisMethods(GridDirection(edit.Direction));
                        if (methods.NamingMode != Chunk_naming_mode.Chunk_naming_mode_manual)
                        {
                            if (!edit.AllowManualNumbering)
                                throw new DomainException("SPDS_AUTOMATIC_NUMBERING", "The grid now uses automatic numbering.");
                            methods.NamingMode = Chunk_naming_mode.Chunk_naming_mode_manual;
                        }
                        if (!methods.setText((uint)edit.AxisIndex, edit.Label, (uint)edit.MarkerIndex))
                            throw new DomainException("SPDS_LABEL_UPDATE_FAILED", "The native grid refused the requested label.");
                    }
                    if (!native.DbEntity.Update())
                        throw new DomainException("SPDS_LABEL_UPDATE_FAILED", "The native axis did not confirm regeneration.");
                    read.Commit();
                }
                finally { undo.Stop(); }
            }

            Snapshot after;
            using (var read = transactions.StartTransaction())
                after = Observe((Db.Entity)read.GetObject(prepared.Id, Db.OpenMode.ForRead), prepared.Model, state, args.BridgeId, job.CheckCancellation);
            var token = SpdsAxisLabels.Token(after);
            if (token != SpdsAxisLabels.Token(prepared.Expected))
                throw new DomainException("SPDS_LABEL_READBACK_MISMATCH", "Native readback did not confirm the requested label and retained axis data.");
            var result = Result.Ok(job.OriginalRequestId, new ModifiedEntities(args.OperationId, "committed", false,
                changed ? [after.@ref] : [], [], [], [], "not_guaranteed")
            {
                spds_axis_label_change = new(after.@ref, edit.Direction, edit.AxisIndex, edit.MarkerIndex, edit.ExpectedLabel, edit.Label, token)
            }, context, WriteRecovery.Warning);
            job.CheckCancellation();
            job.BeginCommit();
            job.RecordCommit(result);
            return result;
        }
        catch (Exception error)
        {
            if (job.CommittedResult is { } committed) return committed;
            string cause = error is DomainException domain ? domain.Error.code :
                error is OperationCanceledException ? "CANCELLED" : "SPDS_LABEL_UPDATE_FAILED";
            return job.Error(started ? "WRITE_OUTCOME_UNKNOWN" : cause,
                started ? "Inspect the current native axis and marker before any further edit." : error.Message,
                started ? "unknown" : "not_started", context, new { cause, handle = edit.Handle }) with
            { warnings = started ? [WriteRecovery.Warning] : [] };
        }
    }
}
