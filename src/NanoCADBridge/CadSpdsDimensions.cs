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
    private sealed record Material(string? name, double width, int priority, int color);
    private abstract record ElementState(string kind, EntityRef @ref, long template_id);
    private sealed record WallState(string kind, EntityRef @ref, string native_id, string document, string owner,
        string layer, string parent, string[] children, string[] reactors, long template_id, string? floor,
        string justification, string wall_type, string representation, bool reversed, bool is_arc,
        double[] baseline, Material[] materials, Opening[] openings, double height, double thickness) : ElementState(kind, @ref, template_id);
    private sealed record StairEdges(double start_left, double start_right, double end_left, double end_right);
    private sealed record StairState(string kind, EntityRef @ref, string native_id, string document, string owner,
        string layer, string parent, string[] children, string[] reactors, long template_id, string justification,
        bool is_arc, double[] baseline, double run, int step_count, double step_depth,
        double first_step_offset, double last_step_offset, StairEdges edge_widths, double height, double width) : ElementState(kind, @ref, template_id);
    private sealed record Prepared(Db.ObjectId Id, Db.ObjectId Model, ElementState Before);

    internal static bool Handles(ModifyArguments args) => args.Operations is [SpdsDimensionEdit or SpdsOpeningPropertyEdit];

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

    private static WallState ObserveWall(Db.Entity entity, McPTWall wall, DocumentState state, string instance, Action cancel)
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
        McPTWall wall => ObserveWall(entity, wall, state, instance, cancel),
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
        return null;
    }

    private static string? StairBlockReason(StairState stair, string parameter)
    {
        if (stair.children.Length != 0 || stair.reactors.Length != 0) return "SPDS_STAIR_DEPENDENCY_SCOPE";
        if (parameter is "step_depth" or "step_count" && (stair.is_arc || !Near(stair.first_step_offset, 0) || !Near(stair.last_step_offset, 0) ||
            StepCount(stair.run, stair.step_depth) != stair.step_count)) return "SPDS_STAIR_STEP_LAYOUT_SCOPE";
        if (parameter == "width")
        {
            var edges = stair.edge_widths;
            if (stair.is_arc || stair.width <= 0 || edges.start_left < 0 || edges.start_right < 0 ||
                !Near(edges.start_left, edges.end_left) || !Near(edges.start_right, edges.end_right) ||
                !Near(edges.start_left + edges.start_right, stair.width)) return "SPDS_STAIR_WIDTH_SCOPE";
        }
        return null;
    }

    private static double StepCount(double run, double depth)
    {
        var count = run / depth;
        var integral = Math.Round(count);
        return Near(integral, count) ? integral : Math.Floor(count);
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
        WallState wall => ReadWall(wall),
        StairState stair => ReadStair(stair),
        OpeningState opening => ReadOpening(opening, entity, cancel),
        _ => throw new InvalidOperationException("Unsupported SPDS dimensions.")
    };

    private static object ReadWall(WallState wall)
    {
        var operations = new[] { "height", "thickness" };
        return new
        {
            wall.kind, wall.@ref, wall.height, wall.thickness, wall.floor, wall.is_arc, wall.baseline, template_id = TemplateId(wall.template_id),
            wall.representation, wall.openings, wall.materials,
            editable_parameters = operations.Where(parameter => WallBlockReason(wall, parameter) == null).ToArray(),
            blocked_parameters = operations.Where(parameter => WallBlockReason(wall, parameter) != null)
                .ToDictionary(parameter => parameter, parameter => WallBlockReason(wall, parameter)),
            minimum_height = wall.openings.All(item => item.height.HasValue) ? MinimumHeight(wall) : (double?)null,
            expected_spds_token = SpdsAxisLabels.Token(wall)
        };
    }

    private static object ReadStair(StairState stair)
    {
        var operations = new[] { "height", "width", "step_depth", "step_count" };
        return new
        {
            stair.kind, stair.@ref, stair.height, stair.width, stair.is_arc, stair.baseline, stair.justification,
            stair.run, stair.step_count, stair.step_depth, stair.first_step_offset, stair.last_step_offset, stair.edge_widths,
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
            SpdsDimensions.WallOperation => id.GetObjectOfType<McPTWall>(),
            SpdsDimensions.StairOperation => id.GetObjectOfType<McPTStair>(),
            _ => CadSpdsNative.Opening(id)
        });

    private static double Value(ElementState state, string parameter) => state switch
    {
        WallState wall => parameter == "height" ? wall.height : wall.thickness,
        StairState stair => parameter switch
        {
            "height" => stair.height,
            "step_depth" => stair.step_depth,
            "step_count" => stair.step_count,
            _ => stair.width
        },
        OpeningState opening => parameter switch
        {
            "height" => opening.height,
            "width" => opening.width,
            _ => opening.sill_height
        },
        _ => throw new InvalidOperationException("Unsupported SPDS dimensions.")
    };

    internal static void Preflight(ModifyArguments args, DocumentState state, Db.Transaction tr, Action cancel)
    {
        CadSpdsNative.RequireRuntime();
        Prepare(args, state, tr, cancel);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Prepared Prepare(ModifyArguments args, DocumentState state, Db.Transaction tr, Action cancel)
    {
        cancel();
        var operation = args.Operations[0];
        var (entity, model) = CadSpdsNative.EditableEntity(tr, state, operation.Handles[0]);
        using var native = Bind(entity, model, state, operation);
        var before = Observe(entity, native, state, tr, args.BridgeId, cancel);
        if (operation is SpdsOpeningPropertyEdit property)
        {
            PrepareOpeningProperty((OpeningState)before, property);
            return new(entity.ObjectId, model, before);
        }
        var edit = (SpdsDimensionEdit)operation;
        double current = Value(before, edit.Parameter);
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
        if (before is OpeningState selected) RequireClearance(selected, edit);
        if (before is StairState stepLayout && edit.Parameter is "step_depth" or "step_count" &&
            (edit.Parameter == "step_count" ? edit.Value : StepCount(stepLayout.run, edit.Value)) is not (>= 1 and <= Wire.PayloadBudget / 64))
            throw new DomainException("SPDS_STAIR_STEP_COUNT_RANGE", "The proposed tread depth does not produce a bounded nonempty flight.");
        if (before is not OpeningState && edit.Value != edit.ExpectedValue && !Detached(before.template_id) && !edit.AllowTemplateDetach)
            throw new DomainException("SPDS_TEMPLATE_DETACH_REQUIRES_CONSENT", "The native dimension setter can detach the catalog template. Supply allow_template_detach=true only when that change is authorized.");
        return new(entity.ObjectId, model, before);
    }

    private static void SetNative(McPtObject native, SpdsDimensionEdit edit)
    {
        if (native is McPTWall wall)
        {
            if (edit.Parameter == "height") wall.Height = edit.Value;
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
            else if (edit.Parameter == "step_count") stair.StepWidth = TreadForCount(stair.Length, edit.Value);
            else stair.Width = edit.Value;
        }
        else
        {
            var opening = (McPTWallObjectBase)native;
            if (edit.Parameter == "height") opening.Height = edit.Value;
            else if (edit.Parameter == "width") opening.Width = edit.Value;
            else opening.Bottom = edit.Value;
        }
    }

    private static ElementState Expected(ElementState before, ElementState after, string parameter, double actual, bool changed, bool allowDetach)
    {
        if (!changed) return before;
        if (before is OpeningState opening) return ExpectedOpening(opening, parameter, actual);
        long template = Detached(after.template_id) && (allowDetach || Detached(before.template_id))
            ? after.template_id : before.template_id;
        if (before is WallState wall)
            return parameter == "height" ? wall with { height = actual, template_id = template } : wall with
            {
                thickness = actual, template_id = template, materials = [wall.materials[0] with { width = actual }]
            };

        var stair = (StairState)before;
        if (parameter == "height") return stair with { height = actual, template_id = template };
        if (parameter == "step_depth") return stair with
        {
            step_depth = actual, step_count = (int)StepCount(stair.run, actual), template_id = template
        };
        if (parameter == "step_count")
        {
            var depth = ((StairState)after).step_depth;
            if (!Near(depth, TreadForCount(stair.run, actual)))
                throw new DomainException("SPDS_STAIR_STEP_READBACK_MISMATCH", "The recalculated tread depth was not retained.");
            return stair with { step_depth = depth, step_count = (int)actual, template_id = template };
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
        var dimension = operation as SpdsDimensionEdit;
        var openingProperty = operation as SpdsOpeningPropertyEdit;
        bool changed = openingProperty != null ? !Equals(openingProperty.Value, openingProperty.ExpectedValue) :
            dimension!.Value != dimension.ExpectedValue;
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
                    if (openingProperty != null) SetOpeningProperty((McPTWallObjectBase)native, openingProperty);
                    else SetNative(native, dimension!);
                    if (!native.DbEntity.Update())
                        throw new DomainException("SPDS_DIMENSION_UPDATE_FAILED", "The native SPDS object did not confirm regeneration.");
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
                var before = prepared.Before;
                var modification = new ModifiedEntities(args.OperationId, "committed", false,
                    changed ? [after.@ref] : [], [], [], [], "not_guaranteed");
                if (openingProperty != null)
                {
                    var change = VerifyOpeningProperty((OpeningState)before, (OpeningState)after, openingProperty, changed);
                    var propertyResult = Result.Ok(job.OriginalRequestId, modification with { spds_opening_property_change = change },
                        context, WriteRecovery.Warning);
                    job.RecordCommit(propertyResult);
                    return propertyResult;
                }
                var edit = dimension!;
                double actual = Value(after, edit.Parameter);
                var expected = Expected(before, after, edit.Parameter, actual, changed, edit.AllowTemplateDetach);
                var token = SpdsAxisLabels.Token(after);
                bool valueMatches = Near(actual, edit.Value);
                bool retainedStateMatches = token == SpdsAxisLabels.Token(expected);
                if (!valueMatches || !retainedStateMatches)
                {
                    var observed = Wire.Element(after);
                    var changedFields = Wire.Element(expected).EnumerateObject().Where(field =>
                        field.Value.GetRawText() != observed.GetProperty(field.Name).GetRawText()).Select(field => field.Name).ToArray();
                    throw new DomainException("SPDS_DIMENSION_READBACK_MISMATCH", "Native readback did not confirm the requested size and retained SPDS data.",
                        false, new { value_matches = valueMatches, retained_state_matches = retainedStateMatches, changed_fields = changedFields,
                            previous_template_id = TemplateId(before.template_id), template_id = TemplateId(after.template_id) });
                }

                var result = Result.Ok(job.OriginalRequestId, modification with
                {
                    spds_dimension_change = new(after.@ref, after.kind, edit.Parameter, edit.ExpectedValue, actual, token,
                        TemplateId(before.template_id), TemplateId(after.template_id))
                    {
                        previous_step_count = edit.Parameter is "step_depth" or "step_count" ? ((StairState)before).step_count : null,
                        step_count = edit.Parameter is "step_depth" or "step_count" ? ((StairState)after).step_count : null,
                        previous_step_depth = edit.Parameter == "step_count" ? ((StairState)before).step_depth : null,
                        step_depth = edit.Parameter == "step_count" ? ((StairState)after).step_depth : null
                    }
                }, context, WriteRecovery.Warning);
                job.RecordCommit(result);
                return result;
            }, Fail);
        }
        catch (Exception error) { return Fail(error); }
    }
}
