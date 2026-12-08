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

internal static class CadSpdsDimensions
{
    private sealed record Opening(string handle, double? bottom, double? height, double[]? placement);
    private sealed record Material(string? name, double width, int priority, int color);
    private sealed record WallState(string kind, EntityRef @ref, string native_id, string document, string owner,
        string layer, string parent, string[] children, string[] reactors, long template_id, string? floor,
        string justification, string wall_type, string representation, bool reversed, bool is_arc,
        double[] baseline, Material[] materials, Opening[] openings, double height, double thickness);
    private sealed record Prepared(Db.ObjectId Id, Db.ObjectId Model, WallState Before);

    internal static bool Handles(ModifyArguments args) => args.Operations is [SpdsDimensionEdit];

    private static double[] Coordinates(Point point) => [point.X, point.Y, point.Z];

    private static Opening ObserveOpening(McPTWall wall, McObjectId id)
    {
        string handle = id.Handle.ToString("X");
        using var opening = id.GetObjectOfType<McPTWallObjectBase>();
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

    private static WallState Observe(Db.Entity entity, McPTWall wall, DocumentState state, string instance, Action cancel)
    {
        var db = wall.DbEntity;
        double[] baseline = [.. Coordinates(wall.StartPoint), .. Coordinates(wall.EndPoint), wall.Bulge, wall.BaseLineOffset];
        var budget = new ModelInventoryBudget(cancel);
        var openings = new List<Opening>();
        foreach (var id in wall.SubObjects)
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
            var value = new Material(layer.Material?.Name, layer.Width, layer.Priority, layer.Color.ToArgb());
            budget.Add(value);
            materials.Add(value);
        }
        double height = wall.Height, thickness = wall.Width;
        if (!double.IsFinite(height) || !double.IsFinite(thickness) || baseline.Any(value => !double.IsFinite(value)) ||
            materials.Any(row => !double.IsFinite(row.width)))
            throw new DomainException("SPDS_GEOMETRY_UNAVAILABLE", "The native wall reported nonfinite geometry or layer dimensions.");
        var snapshot = new WallState("wall", new(instance, state.Id, entity.Handle.ToString()), wall.ID.ToString(),
            db.DocumentID.ToString(), entity.OwnerId.Handle.ToString(), entity.LayerId.Handle.ToString(), db.ParentId.ToString(),
            db.ChildrenIds.Select(id => id.ToString()).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            CadSpdsNative.ReactorHandles(entity), wall.TemplateID, wall.FloorDescription, wall.Justtify.ToString(),
            wall.WallType.ToString(), wall.Representation.ToString(), wall.ComponentsAreReversed, wall.IsArc, baseline,
            materials.ToArray(), openings.OrderBy(row => row.handle, StringComparer.Ordinal).ToArray(), height, thickness);
        SerializedCapacity357.Check(snapshot, Wire.PayloadBudget - 16384, cancel);
        return snapshot;
    }

    private static string? BlockReason(WallState wall, string parameter)
    {
        if (!string.IsNullOrWhiteSpace(wall.floor)) return "SPDS_WALL_FLOOR_ASSOCIATION";
        if (wall.openings.Any(item => !item.height.HasValue)) return "SPDS_WALL_OPENING_UNVERIFIED";
        if (parameter == "thickness" && (wall.is_arc || wall.openings.Length != 0 || wall.reactors.Length != 0 ||
            wall.materials is not [{ } layer] || !Near(layer.width, wall.thickness))) return "SPDS_WALL_THICKNESS_SCOPE";
        return null;
    }

    private static double MinimumHeight(WallState wall) => wall.openings.Select(item => item.bottom.GetValueOrDefault() +
        item.height.GetValueOrDefault()).Append(0).Max();

    private static bool Near(double a, double b) => Math.Abs(a - b) <= 1e-8;

    private static bool Detached(long templateId) => templateId is 0 or -1;

    private static string? TemplateId(long id) => Detached(id) ? null : id.ToString(CultureInfo.InvariantCulture);

    internal static object Read(Db.Entity entity, McPTWall native, DocumentState state, string instance, Action cancel)
    {
        var wall = Observe(entity, native, state, instance, cancel);
        var operations = new[] { "height", "thickness" };
        return new
        {
            wall.kind, wall.@ref, wall.height, wall.thickness, wall.floor, wall.is_arc, wall.baseline, template_id = TemplateId(wall.template_id),
            wall.representation, wall.openings, wall.materials,
            editable_parameters = operations.Where(parameter => BlockReason(wall, parameter) == null).ToArray(),
            blocked_parameters = operations.Where(parameter => BlockReason(wall, parameter) != null)
                .ToDictionary(parameter => parameter, parameter => BlockReason(wall, parameter)),
            minimum_height = wall.openings.All(item => item.height.HasValue) ? MinimumHeight(wall) : (double?)null,
            expected_spds_token = SpdsAxisLabels.Token(wall)
        };
    }

    internal static void Preflight(ModifyArguments args, DocumentState state, Db.Transaction tr, Action cancel)
    {
        CadSpdsNative.RequireRuntime();
        Prepare(args, state, tr, cancel);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Prepared Prepare(ModifyArguments args, DocumentState state, Db.Transaction tr, Action cancel)
    {
        cancel();
        var edit = (SpdsDimensionEdit)args.Operations[0];
        var (entity, model) = CadSpdsNative.EditableEntity(tr, state, edit.Handle);
        using var wall = CadSpdsNative.Bind(entity, model, state, id => id.GetObjectOfType<McPTWall>());
        var before = Observe(entity, wall, state, args.BridgeId, cancel);
        double current = edit.Parameter == "height" ? before.height : before.thickness;
        if (SpdsAxisLabels.Token(before) != edit.ExpectedSpdsToken || current != edit.ExpectedValue)
            throw new DomainException("PRECONDITION_FAILED", "The selected SPDS dimension or its observed dependencies changed. Inspect it again.");
        if (BlockReason(before, edit.Parameter) is string code)
            throw new DomainException(code, "The selected wall dimension cannot be edited within the verified native scope.");
        if (edit.Parameter == "height" && edit.Value < MinimumHeight(before))
            throw new DomainException("SPDS_WALL_OPENING_CLEARANCE", "Requested height would clip an opening in this wall.",
                false, new { minimum_height = MinimumHeight(before) });
        if (edit.Value != edit.ExpectedValue && !Detached(before.template_id) && !edit.AllowTemplateDetach)
            throw new DomainException("SPDS_TEMPLATE_DETACH_REQUIRES_CONSENT", "The native wall setter can detach the catalog template. Supply allow_template_detach=true only when that change is authorized.");
        return new(entity.ObjectId, model, before);
    }

    internal static Result Execute(ModifyArguments args, DocumentState state, WriteJob job, ReadContext context)
    {
        bool started = false;
        var edit = (SpdsDimensionEdit)args.Operations[0];
        Result Fail(Exception error)
        {
            if (job.CommittedResult is { } committed) return committed;
            var domain = (error as DomainException)?.Error;
            string cause = domain?.code ?? (error is OperationCanceledException ? "CANCELLED" : "SPDS_DIMENSION_UPDATE_FAILED");
            return job.Error(started ? "WRITE_OUTCOME_UNKNOWN" : cause,
                started ? "Inspect the current native object before any further edit." : error.Message,
                started ? "unknown" : "not_started", context, new { cause, handle = edit.Handle, details = domain?.details }) with
                { warnings = started ? [WriteRecovery.Warning] : [] };
        }

        try
        {
            CadSpdsNative.RequireRuntime();
            var transactions = state.Document.Database.TransactionManager;
            Prepared prepared;
            using (var tr = transactions.StartTransaction()) prepared = Prepare(args, state, tr, job.CheckCancellation);
            bool changed = edit.Value != edit.ExpectedValue;
            if (changed)
            {
                using var undo = new McUndoPoint(false);
                undo.Start();
                try
                {
                    using var tr = transactions.StartTransaction();
                    var entity = (Db.Entity)tr.GetObject(prepared.Id, Db.OpenMode.ForRead);
                    using var wall = CadSpdsNative.Bind(entity, prepared.Model, state, id => id.GetObjectOfType<McPTWall>());
                    job.CheckCancellation();
                    started = true;
                    wall.TryModify((uint)McDbObject.ObjChangesType.Geom);
                    if (edit.Parameter == "height") wall.Height = edit.Value;
                    else
                    {
                        wall.Width = edit.Value;
                        var materials = wall.Materials;
                        var layer = (MaterialLayer)materials[0].Clone();
                        layer.Width = edit.Value;
                        materials[0] = layer;
                    }
                    if (!wall.DbEntity.Update())
                        throw new DomainException("SPDS_DIMENSION_UPDATE_FAILED", "The native wall did not confirm regeneration.");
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
                using var wall = CadSpdsNative.Bind(entity, prepared.Model, state, id => id.GetObjectOfType<McPTWall>());
                var after = Observe(entity, wall, state, args.BridgeId, job.CheckCancellation);
                var before = prepared.Before;
                double actual = edit.Parameter == "height" ? after.height : after.thickness;
                long expectedTemplate = changed && Detached(after.template_id) && (edit.AllowTemplateDetach || Detached(before.template_id))
                    ? after.template_id : before.template_id;
                WallState expected = edit.Parameter == "height" ? before with { height = actual, template_id = expectedTemplate } : before with
                {
                    thickness = actual, template_id = expectedTemplate,
                    materials = [before.materials[0] with { width = actual }]
                };
                var token = SpdsAxisLabels.Token(after);
                bool valueMatches = Near(actual, edit.Value);
                bool retainedStateMatches = token == SpdsAxisLabels.Token(expected);
                if (!valueMatches || !retainedStateMatches)
                {
                    var observed = Wire.Element(after);
                    var changedFields = Wire.Element(expected).EnumerateObject().Where(field =>
                        field.Value.GetRawText() != observed.GetProperty(field.Name).GetRawText()).Select(field => field.Name).ToArray();
                    throw new DomainException("SPDS_DIMENSION_READBACK_MISMATCH", "Native readback did not confirm the requested size and retained wall data.",
                        false, new { value_matches = valueMatches, retained_state_matches = retainedStateMatches, changed_fields = changedFields,
                            previous_template_id = TemplateId(before.template_id), template_id = TemplateId(after.template_id) });
                }

                var result = Result.Ok(job.OriginalRequestId, new ModifiedEntities(args.OperationId, "committed", false,
                    changed ? [after.@ref] : [], [], [], [], "not_guaranteed")
                {
                    spds_dimension_change = new(after.@ref, after.kind, edit.Parameter, edit.ExpectedValue, actual, token,
                        TemplateId(before.template_id), TemplateId(after.template_id))
                }, context, WriteRecovery.Warning);
                job.RecordCommit(result);
                return result;
            }, Fail);
        }
        catch (Exception error) { return Fail(error); }
    }
}
