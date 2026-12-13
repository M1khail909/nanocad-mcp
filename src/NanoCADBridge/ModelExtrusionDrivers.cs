using System.Text.Json;
using Multicad;
using Multicad.DatabaseServices.Constraints;
using Multicad.DatabaseServices.DocumentVariables;
using Multicad.Mc3D;
using NanoCAD.Contracts;

namespace NanoCADBridge;

// The owner can retire its finite distance in through-all mode. Validate the
// old control while it still exists and witness the exact inventory change.
internal sealed record ModelExtrusionDrivers(McObjectId Profile, McObjectId Taper, McObjectId Distance,
    HashSet<McObjectId> Inventory, string? RetiringExpression)
{
    private static DomainException Missing() => new("MODEL_STATE_UNAVAILABLE",
        "Cannot establish the exact extrusion driver identities, values and owning network.");

    private static HashSet<McObjectId> Read(DocumentVariablesManager manager, ExtrudeFeature f, Action? cancel)
    {
        if (manager.DocumentId != f.DbEntity.Document.ID || manager.ConstraintsNetworkType != Constraint2dNetType.MCS)
            throw Missing();
        var ids = manager.GetAllVariables() ?? throw Missing();
        ModelInventoryBudget.Ids(ids, cancel);
        var actual = ids.ToHashSet();
        if (actual.Count != ids.Count || !actual.Contains(f.TaperAngleParamVarID) ||
            manager.GetVariableHostObjectId(f.TaperAngleParamVarID) != f.ID) throw Missing();
        return actual;
    }

    internal static ModelExtrusionDrivers Bind(ExtrudeFeature f, JsonElement edit, Mc3dSolid body, McObjectId[] contents,
        ModelViewFollowers.Snapshot views, Action? cancel)
    {
        var id = f.DistanceParamVarID;
        using var manager = f.DbEntity.Document.GetDocumentVariablesManager(Constraint2dNetType.MCS) ?? throw Missing();
        var ids = Read(manager, f, cancel);
        var mode = ModelExtrusionExtentEditor.Mode(edit);
        string? retiring = null;
        if (id.IsNull)
        {
            if (f.Extent != ExtrudeParamExtType.All || mode == ExtrudeParamExtType.ToFace) throw Missing();
        }
        else
        {
            if (!ids.Contains(id) || manager.GetVariableHostObjectId(id) != f.ID || id == f.TaperAngleParamVarID)
                throw Missing();
            if (mode == ExtrudeParamExtType.Dist)
                ModelNumericDriverEditor.ValidateChangeScope(f, id, edit.GetProperty("distance").GetDouble(), body, contents, views, cancel);
            else if (mode == ExtrudeParamExtType.All && f.Extent == ExtrudeParamExtType.Dist)
            {
                var info = manager.GetVariableInfo(id);
                if (info == null || manager.IsAngularValue(id) ||
                    id == f.Distance2ParamVarID || id == f.TaperAngle2ParamVarID ||
                    !manager.GetVariableValue(id, out var value)) throw Missing();
                var details = new { feature_id = f.ID.ToString(), variable_id = id.ToString() };
                if (!ModelExtentGuard.Literal(info.Expression, value, f.Distance))
                    throw new DomainException("PARAMETER_HAS_EXPRESSION", "Through-all can remove the finite depth. Preserve distance mode while its value is formula-driven or inconsistent.", false, details);
                // A formula sets the native Reference flag. Diagnose the expression
                // before rejecting non-ordinary driver types, even if its value matches.
                if (info.Type.ToString() != "Model3D")
                    throw new DomainException("MODEL_DRIVER_PROTECTED", "Through-all can remove a referenced or specialized depth. Preserve distance mode.", false, details);
                if (!ModelExtentGuard.OrdinaryDistance(info.Name, manager.GetVariableDescription(id)))
                    throw new DomainException("MODEL_DRIVER_PROTECTED", "Through-all can remove a named or annotated finite depth. Preserve distance mode to keep its metadata.", false, details);
                if (!ModelExtentGuard.Independent(manager.GetDependentOnVariables(id)?.Count,
                    manager.GetDependentOn2dConstraints(id)?.Count, manager.GetDependentOn3dObjects(id)?.All(x => x == f.ID)))
                    throw new DomainException("PARAMETER_HAS_DEPENDENTS", "Through-all can remove a finite depth with other or unknown consumers. Preserve distance mode.", false, details);
                retiring = info.Expression;
            }
        }
        ModelNumericDriverEditor.ValidateChangeScope(f, f.TaperAngleParamVarID,
            edit.GetProperty("taper_angle").GetDouble() * 180 / Math.PI, body, contents, views, cancel);
        return new(f.ProfileID, f.TaperAngleParamVarID, id, ids, retiring);
    }

    internal void Verify(ExtrudeFeature f, JsonElement edit, Action cancel)
    {
        if (f.ProfileID != Profile || f.TaperAngleParamVarID != Taper || !ModelExtrusionExtentEditor.Verify(f, edit))
            throw Missing();
        using var manager = f.DbEntity.Document.GetDocumentVariablesManager(Constraint2dNetType.MCS) ?? throw Missing();
        var actual = Read(manager, f, cancel);
        var id = f.DistanceParamVarID;
        if (id.IsNull)
        {
            if (f.Extent != ExtrudeParamExtType.All || (!Distance.IsNull && RetiringExpression == null) ||
                actual.Contains(Distance) || !actual.SetEquals(Inventory.Where(x => x != Distance))) throw Missing();
            return;
        }
        if (!actual.Contains(id) || manager.GetVariableHostObjectId(id) != f.ID ||
            !manager.GetVariableValue(id, out var value) || !double.IsFinite(value)) throw Missing();
        var info = manager.GetVariableInfo(id) ?? throw Missing();
        if (Distance.IsNull)
        {
            if (f.Extent != ExtrudeParamExtType.Dist || Inventory.Contains(id) ||
                !Inventory.SetEquals(actual.Where(x => x != id)) || info.Type.ToString() != "Model3D" ||
                !ModelExtentGuard.Literal(info.Expression, value, f.Distance)) throw Missing();
        }
        else if (id != Distance || !actual.SetEquals(Inventory) || (RetiringExpression != null &&
                 (info.Expression != RetiringExpression || !ModelExtentGuard.Literal(info.Expression, value, value)))) throw Missing();
        if (f.Extent == ExtrudeParamExtType.Dist && Math.Abs(value - edit.GetProperty("distance").GetDouble()) > 1e-7)
            throw Missing();
    }
}
