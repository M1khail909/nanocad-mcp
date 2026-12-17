using System.Runtime.CompilerServices;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.Symbols;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;
using Point = Multicad.Geometry.Point3d;

namespace NanoCADBridge;

internal static partial class CadSpdsAxisLabels
{
    private sealed record Snapshot(string kind, EntityRef @ref, string native_id, string native_document_id,
        string owner, string layer, string parent, string[] children, string[] reactors, double[]? grid_origin, SpdsAxisItem[] axes);

    internal static bool Handles(ModifyArguments args) => args.Operations is [SpdsAxisLabelEdit or SpdsAxisPropertyEdit];

    internal static void Preflight(ModifyArguments args, DocumentState state, Db.Transaction tr, Action cancel) =>
        Prepare(args, state, tr, cancel);

    internal static object Read(Db.Entity entity, McEntity native, DocumentState state, string instance, Action cancel)
    {
        var source = Observe(entity, native, state, instance, cancel);
        return new { source.kind, source.@ref, source.axes, expected_axis_token = SpdsAxisLabels.Token(source) };
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static McEntity Bind(Db.Entity entity, Db.ObjectId model, DocumentState state) =>
        CadSpdsNative.Bind<McEntity>(entity, model, state, id => (McEntity?)id.GetObjectOfType<McAxisEntity>() ??
            (McEntity?)id.GetObjectOfType<McSpdsGridRect>() ?? id.GetObjectOfType<McSpdsGridPolar>());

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
        return new(direction, index, axis.TypeAxis.ToString(), geometry, methods.Visible, markers.isHideMarker(), rows, namingMode)
        {
            back_markers_hidden = markers.isHideBackMarker(),
            editable_parameters = ["visible", "markers_hidden", "back_markers_hidden"]
        };
    }

    private static Snapshot Observe(Db.Entity entity, McEntity native, DocumentState state, string instance, Action cancel)
    {
        cancel();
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
                    if (rectangular && index > 0 && SpacingVector(axes[^1], row) is { } spacing)
                        row = row with
                        {
                            spacing_from_previous = spacing.Length,
                            editable_parameters = IsSingleAxisGroup(methods, index)
                                ? [.. row.editable_parameters, "spacing_from_previous"] : row.editable_parameters
                        };
                    budget.Add(row);
                    axes.Add(row);
                }
            }
        }
        var snapshot = new Snapshot(kind, new EntityRef(instance, state.Id, entity.Handle.ToString()), native.ID.ToString(),
            db.DocumentID.ToString(), entity.OwnerId.Handle.ToString(), entity.LayerId.Handle.ToString(), db.ParentId.ToString(),
            db.ChildrenIds.Select(id => id.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            CadSpdsNative.ReactorHandles(entity), origin, axes.ToArray());
        SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
        return snapshot;
    }

    private static (Db.ObjectId Id, Db.ObjectId Model, Snapshot Before, Snapshot Expected) Prepare(ModifyArguments args,
        DocumentState state, Db.Transaction tr, Action cancel)
    {
        CadSpdsNative.RequireRuntime();
        cancel();
        var edit = args.Operations[0];
        var (entity, model) = CadSpdsNative.EditableEntity(tr, state, edit.Handles[0]);
        using var native = Bind(entity, model, state);
        var before = Observe(entity, native, state, args.BridgeId, cancel);
        var expectedToken = edit is SpdsAxisLabelEdit label ? label.ExpectedAxisToken : ((SpdsAxisPropertyEdit)edit).ExpectedAxisToken;
        if (SpdsAxisLabels.Token(before) != expectedToken)
            throw new DomainException("PRECONDITION_FAILED", "The selected native axis or grid changed. Inspect it again.");
        var expected = edit is SpdsAxisLabelEdit labelEdit ? before with { axes = SpdsAxisLabels.ExpectedAxes(before.axes, labelEdit) } :
            ExpectedProperty(before, (SpdsAxisPropertyEdit)edit);
        return (entity.ObjectId, model, before, expected);
    }

    private static void SetLabel(McEntity native, SpdsAxisLabelEdit edit)
    {
        if (native is McAxisEntity standalone)
        {
            using var methods = standalone.Axis.Methods;
            using var markers = methods.Markers;
            using var marker = markers[edit.MarkerIndex];
            marker.Value = edit.Label;
            return;
        }
        using var gridMethods = ((McEntitySpdsGrid)native).getAxisMethods(GridDirection(edit.Direction));
        if (gridMethods.NamingMode != Chunk_naming_mode.Chunk_naming_mode_manual)
        {
            if (!edit.AllowManualNumbering)
                throw new DomainException("SPDS_AUTOMATIC_NUMBERING", "The grid now uses automatic numbering.");
            gridMethods.NamingMode = Chunk_naming_mode.Chunk_naming_mode_manual;
        }
        if (!gridMethods.setText((uint)edit.AxisIndex, edit.Label, (uint)edit.MarkerIndex))
            throw new DomainException("SPDS_LABEL_UPDATE_FAILED", "The native grid refused the requested label.");
    }

    internal static Result Execute(ModifyArguments args, DocumentState state, WriteJob job, ReadContext context)
    {
        bool started = false;
        var operation = args.Operations[0];
        var label = operation as SpdsAxisLabelEdit;
        var property = operation as SpdsAxisPropertyEdit;
        Result Fail(Exception error)
        {
            if (job.CommittedResult is { } committed) return committed;
            var domain = (error as DomainException)?.Error;
            string cause = domain?.code ?? (error is OperationCanceledException ? "CANCELLED" : "SPDS_AXIS_UPDATE_FAILED");
            return job.Error(started ? "WRITE_OUTCOME_UNKNOWN" : cause,
                started ? "Inspect the current native axis and marker before any further edit." : error.Message,
                started ? "unknown" : "not_started", context, new { cause, handle = operation.Handles[0], details = domain?.details }) with
            { warnings = started ? [WriteRecovery.Warning] : [] };
        }
        try
        {
            var transactions = state.Document.Database.TransactionManager;
            (Db.ObjectId Id, Db.ObjectId Model, Snapshot Before, Snapshot Expected) prepared;
            using (var read = transactions.StartTransaction()) prepared = Prepare(args, state, read, job.CheckCancellation);
            bool changed = label != null ? label.Label != label.ExpectedLabel : !Equals(property!.ExpectedValue, property.Value);
            if (changed)
            {
                using var undo = new McUndoPoint(false);
                undo.Start();
                try
                {
                    using var read = transactions.StartTransaction();
                    var entity = (Db.Entity)read.GetObject(prepared.Id, Db.OpenMode.ForRead);
                    using var native = Bind(entity, prepared.Model, state);
                    job.CheckCancellation();
                    started = true;
                    native.TryModify((uint)McDbObject.ObjChangesType.Geom);
                    if (label != null) SetLabel(native, label);
                    else SetAxisProperty(native, property!);
                    if (!native.DbEntity.Update())
                        throw new DomainException("SPDS_LABEL_UPDATE_FAILED", "The native axis did not confirm regeneration.");
                    read.Commit();
                }
                finally { undo.Stop(); }
            }

            job.CheckCancellation();
            job.BeginCommit();
            return NativePostCommandVerification422.Defer(job, () =>
            {
                using var read = transactions.StartTransaction();
                var entity = (Db.Entity)read.GetObject(prepared.Id, Db.OpenMode.ForRead);
                using var native = Bind(entity, prepared.Model, state);
                var after = Observe(entity, native, state, args.BridgeId, job.CheckCancellation);
                var expected = property?.Parameter == "spacing_from_previous" ? ExpectedProperty(prepared.Before, property, after) : prepared.Expected;
                var token = SpdsAxisLabels.Token(after);
                if (token != SpdsAxisLabels.Token(expected))
                    throw new DomainException(label != null ? "SPDS_LABEL_READBACK_MISMATCH" : "SPDS_AXIS_PROPERTY_READBACK_MISMATCH",
                        "Native readback did not confirm the requested value and retained axis data.");
                var result = Result.Ok(job.OriginalRequestId, new ModifiedEntities(args.OperationId, "committed", false,
                    changed ? [after.@ref] : [], [], [], [], "not_guaranteed")
                {
                    spds_axis_label_change = label == null ? null : new(after.@ref, label.Direction, label.AxisIndex,
                        label.MarkerIndex, label.ExpectedLabel, label.Label, token),
                    spds_axis_property_change = property == null ? null : new(after.@ref, property.Direction, property.AxisIndex,
                        property.Parameter, property.ExpectedValue, AxisProperty(after.axes[PropertyIndex(after.axes, property)], property.Parameter)!, token)
                }, context, WriteRecovery.Warning);
                job.RecordCommit(result);
                return result;
            }, Fail);
        }
        catch (Exception error) { return Fail(error); }
    }
}
