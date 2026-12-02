using System.Text.Json;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.Dimensions;
using NanoCAD.Contracts;
using NanoCAD.Ipc;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

// The paper diameter's authoritative endpoint references belong to McDimensionData.
// The resident DWG position and the owning MCS geometry must agree after commit.
internal static class CadProjectedDiameterTextPosition
{
    internal sealed record Target(EntityRef Ref, string Witness, McDiametralDimension Dimension, Point2 Position);
    internal static bool Candidate(ModifyArguments args) => args.TargetSpace == "paper" && args.Operations.Any(x => x is SetDimensionTextPositionSpec);

    private static void Need(bool valid, string message)
    {
        if (!valid) throw new DomainException("UNSUPPORTED_DIMENSION_CONTENT", message);
    }

    private static Target? Read(EntityRef reference, Db.Database db, Db.Transaction tx, Db.ObjectId space, Action check)
    {
        check();
        var id = CadStructureWriter.Find(db, reference.handle);
        if (tx.GetObject(id, Db.OpenMode.ForRead) is not Db.Dimension raw || raw.OwnerId != space) return null;
        using var binding = CadNativeDimensionBinding357.Bind(raw);
        if (binding.Value is not Db.DiametricDimension dim) return null;
        var lookup = McDocument.ActiveDocument;
        if (lookup == null || lookup.ID.IsNull || string.IsNullOrWhiteSpace(lookup.Path) || string.IsNullOrWhiteSpace(db.Filename) ||
            !string.Equals(Path.GetFullPath(lookup.Path), Path.GetFullPath(db.Filename), StringComparison.OrdinalIgnoreCase)) return null;
        var nativeId = McObjectId.FromHandle(dim.Handle.Value, lookup.ID);
        if (nativeId.IsNull || nativeId.GetObject() is not McDiametralDimension native || native.ID != nativeId) return null;
        var summary = new EntitySummary(reference, "Dimension", "DIMENSION", null, "paper", "geometry");
        var observed = CadProjectedDimensionAssociationReader.ReadLoaded(dim, summary, check, includeDesignSource: false);
        if (observed == null) return null;
        var data = Wire.Element(observed);
        Need(dim.Dimtmove == 2, "An existing projected diameter requires effective DIMTMOVE=2 to move its label.");
        Need(!dim.HasFields && dim.Normal == Teigha.Geometry.Vector3d.ZAxis && dim.Elevation == 0 &&
            DimensionTextContent.IsPlain(dim.DimensionText), "Choose a plain projected diameter in the active paper plane.");
        var layer = (Db.LayerTableRecord)tx.GetObject(dim.LayerId, Db.OpenMode.ForRead);
        Need(!layer.IsLocked && !layer.IsDependent, "The projected diameter's local layer must allow edits.");
        Need(data.ValueKind == JsonValueKind.Object && data.GetProperty("links_complete").GetBoolean() &&
            data.GetProperty("active").GetBoolean() && data.GetProperty("dimension_mc_id").GetString() == nativeId.ToString(),
            "The selected diameter has no complete current stored view association.");
        var links = data.GetProperty("links");
        Need(links.GetArrayLength() == 1 && links[0].GetProperty("healthy").GetBoolean() && links[0].GetProperty("auto_update_enabled").GetBoolean() &&
            links[0].GetProperty("source_refs").GetArrayLength() == 1 && links[0].GetProperty("source_gs_marker").ValueKind == JsonValueKind.Number,
            "The existing diameter requires one healthy updating view, local solid and stored circle marker.");
        var anchors = data.GetProperty("anchors").EnumerateArray().Where(a => !a.GetProperty("is_null").GetBoolean()).ToArray();
        var link = links[0]; var marker = link.GetProperty("source_gs_marker").GetInt32();
        Need(anchors.Length == 2 && anchors[0].GetProperty("slot").GetInt32() == 0 && anchors[1].GetProperty("slot").GetInt32() == 1 &&
            anchors.All(a => a.GetProperty("source_mc_id").GetString() == link.GetProperty("view_mc_id").GetString() &&
                a.GetProperty("gs_marker").GetInt32() == marker && a.GetProperty("parameter").ValueKind == JsonValueKind.Number &&
                a.GetProperty("evaluated_point_wcs").ValueKind == JsonValueKind.Array), "Both measured diameter endpoints must resolve on the same projected circle.");
        static Teigha.Geometry.Point3d Point(JsonElement a)
        {
            var coords = a.GetProperty("evaluated_point_wcs");
            return new(coords[0].GetDouble(), coords[1].GetDouble(), coords[2].GetDouble());
        }
        var first = Point(anchors[0]); var second = Point(anchors[1]);
        Need(first.DistanceTo(dim.ChordPoint) <= 1e-7 && second.DistanceTo(dim.FarChordPoint) <= 1e-7 ||
            second.DistanceTo(dim.ChordPoint) <= 1e-7 && first.DistanceTo(dim.FarChordPoint) <= 1e-7,
            "The current diameter chord must coincide with both evaluated native anchor points.");
        var measure = data.GetProperty("measurement");
        Need(measure.ValueKind == JsonValueKind.Object && measure.GetProperty("unavailable_reason").ValueKind == JsonValueKind.Null &&
            measure.GetProperty("native_value_is_valid").GetBoolean() && measure.GetProperty("native_nominal_length").ValueKind == JsonValueKind.Number &&
            measure.GetProperty("physical_length_from_projection").ValueKind == JsonValueKind.Number &&
            ModelParameterDimensionBinding.NominalMatches(measure.GetProperty("native_nominal_length").GetDouble(), measure.GetProperty("physical_length_from_projection").GetDouble()),
            "The stored projected diameter must agree with its physical measurement.");
        var position = dim.TextPosition;
        var nativePosition = native.TextPosition;
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || Math.Abs(position.Z) > 1e-7 ||
            !Near(new(position.X, position.Y), new(nativePosition.X, nativePosition.Y)))
            throw new DomainException("NATIVE_DIMENSION_ASSOCIATION_MISMATCH", "The resident DWG and MCS diameter text positions disagree.",
                false, new
                {
                    dwg_position = new[] { position.X, position.Y },
                    dwg_default = dim.UsingDefaultTextPosition,
                    native_position = new[] { nativePosition.X, nativePosition.Y },
                    native_default = native.IsTextPositionDefault
                });
        var witness = Wire.Element(new
        {
            association = data,
            dim.DimensionText,
            dim.TextRotation,
            layer = dim.LayerId.Handle.ToString(),
            style = dim.DimensionStyle.Handle.ToString(),
            color = new { dim.Color.ColorMethod, dim.Color.ColorIndex, dim.Color.Red, dim.Color.Green, dim.Color.Blue },
            format = CadDimensionFormatEditor.Read(dim),
            display = Wire.Element(CadDimensionEditing341.ReadDisplay(dim)).EnumerateObject()
                .Where(p => p.Name != "automatic_text_position").ToDictionary(p => p.Name, p => p.Value),
            movement = dim.Dimtmove,
            chord = new[] { dim.ChordPoint.X, dim.ChordPoint.Y, dim.ChordPoint.Z },
            opposite = new[] { dim.FarChordPoint.X, dim.FarChordPoint.Y, dim.FarChordPoint.Z }
        });
        return new(reference, witness.GetRawText(), native, new(position.X, position.Y));
    }

    internal static Dictionary<string, Target>? Prepare(ModifyArguments args, DocumentState state, Db.Transaction tx, Action check)
    {
        if (!Candidate(args) || !AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "mapimgd")) return null;
        var db = state.Document.Database;
        var space = CadWriteSpace.Resolve(db, tx, "paper");
        var targets = new Dictionary<string, Target>();
        foreach (var handle in args.Operations.OfType<SetDimensionTextPositionSpec>().SelectMany(op => op.Handles).Distinct())
        {
            var target = Read(new(args.BridgeId, args.DocumentId, handle), db, tx, space, check);
            if (target != null) targets.Add(handle, target);
        }
        if (targets.Count == 0) return null;
        Need(args.Operations.All(op => op is SetDimensionTextPositionSpec && op.Handles.All(targets.ContainsKey)),
            "Group projected diameter label placements in their own native write request.");
        var positions = targets.ToDictionary(e => e.Key, e => e.Value.Position);
        foreach (var edit in args.Operations.Cast<SetDimensionTextPositionSpec>())
            foreach (var h in edit.Handles)
            {
                if (!Near(positions[h], edit.Expected))
                    throw new DomainException("PRECONDITION_FAILED", "Read the current paper diameter text_position before moving its label.");
                positions[h] = edit.Position;
            }
        return targets;
    }

    private static bool Near(Point2 a, Point2 b) => Math.Abs(a.X - b.X) <= 1e-7 && Math.Abs(a.Y - b.Y) <= 1e-7;

    internal static Result Execute(ModifyArguments args, DocumentState state, WriteJob job, ReadContext context, Dictionary<string, Target> targets)
    {
        var db = state.Document.Database;
        bool started = false;
        try
        {
            var receipt = Result.Ok(job.OriginalRequestId, new ModifiedEntities(args.OperationId, "committed", false,
                targets.Values.Select(t => t.Ref).ToArray(), [], [], [], "not_guaranteed"), context, WriteRecovery.Warning);
            SerializedCapacity357.Check(receipt, Wire.PayloadBudget - 16384, job.CheckCancellation);
            var positions = new Dictionary<string, Point2>();
            using (var tx = db.TransactionManager.StartTransaction())
            {
                foreach (var edit in args.Operations.Cast<SetDimensionTextPositionSpec>())
                    foreach (var handle in edit.Handles)
                    {
                        job.CheckCancellation();
                        var id = CadStructureWriter.Find(db, handle);
                        using var binding = CadNativeDimensionBinding357.Bind((Db.Dimension)tx.GetObject(id, Db.OpenMode.ForWrite));
                        var dim = (Db.DiametricDimension)binding.Value;
                        var position = dim.TextPosition;
                        if (!Near(new(position.X, position.Y), edit.Expected)) throw new DomainException("PRECONDITION_FAILED", "The projected diameter label moved before the edit.");
                        Need(dim.Dimtmove == 2, "The resident diameter no longer uses the required text movement mode.");
                        started = true;
                        // The installed DWG setter calls useSetTextPosition and setTextPosition.
                        // It retains the effective movement mode and the source view references.
                        dim.TextPosition = new(edit.Position.X, edit.Position.Y, 0);
                        dim.RecomputeDimensionBlock(true);
                        var measured = dim.TextPosition;
                        Need(!dim.UsingDefaultTextPosition && Near(new(measured.X, measured.Y), edit.Position),
                            "The resident DWG did not retain its requested manual text position.");
                        positions[handle] = edit.Position;
                    }
                job.CheckCancellation();
                job.BeginCommit();
                tx.Commit();
            }
            using (var read = db.TransactionManager.StartTransaction())
                foreach (var (handle, position) in positions)
                {
                    var target = targets[handle];
                    var actual = Read(target.Ref, db, read, CadWriteSpace.Resolve(db, read, "paper"), job.CheckCancellation);
                    Need(actual != null && actual.Witness == target.Witness,
                        "The native post-commit read did not preserve the projected diameter, its measurement, style or original view anchors.");
                    Need(!actual!.Dimension.IsTextPositionDefault && Near(actual.Position, position),
                        "The view dimension did not retain its new manual text position after commit.");
                }
            job.RecordCommit(receipt);
            return receipt;
        }
        catch (Exception error)
        {
            if (job.CommittedResult is { } result) return result;
            string cause = error is DomainException domain ? domain.Error.code : error is OperationCanceledException ? "CANCELLED" : "NATIVE_DIMENSION_EDIT_FAILED";
            return job.Error(started ? "WRITE_OUTCOME_UNKNOWN" : cause, started
                ? "Inspect the existing paper diameter, its view anchors and current label position before continuing." : error.Message,
                started ? "unknown" : "not_started", context, new { cause, message = error.Message, details = (error as DomainException)?.Error.details }) with
            { warnings = [WriteRecovery.Warning] };
        }
    }
}
