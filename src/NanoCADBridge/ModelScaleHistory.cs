using Multicad;
using Multicad.DatabaseServices;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using System.Text.Json;
using Db = Teigha.DatabaseServices;
using G = Multicad.Geometry;

namespace NanoCADBridge;

internal static class ModelScaleHistory
{
    internal sealed record State(double Factor, Point3 Center, McObjectId Anchor, McObjectId Variable)
    {
        internal string Mode => Anchor.IsNull ? "bounds_center" : "fixed";
        internal string? AnchorId => Anchor.IsNull ? null : Anchor.ToString();
        internal double[] Coordinates => [Center.X, Center.Y, Center.Z];
        internal ModelPlacement Placement => ModelPlacement.UniformScale(Factor, Anchor.IsNull ? null : Center);
    }

    internal static State Read(AssocScaleFeature feature)
    {
        var pivot = feature.BasePoint;
        var anchor = feature.BasePointParam?.ID ?? McObjectId.Null;
        var factor = feature.AssocScale;
        if (!double.IsFinite(factor) || factor < ModelScaleEdit.Minimum ||
            !double.IsFinite(pivot.X) || !double.IsFinite(pivot.Y) || !double.IsFinite(pivot.Z))
            throw new DomainException("MODEL_STATE_UNAVAILABLE", "The scale or its resolved center is invalid.");
        if (!anchor.IsNull)
        {
            var point = anchor.GetObjectOfType<WorkPoint>();
            if (point == null || point.ID != anchor || point.DefinitionType != WPTDefinitionType.Fixed ||
                !SamePoint(point.Position, pivot))
                throw new DomainException("OUT_OF_SCOPE", "The scale pivot is not a verified fixed WorkPoint.");
        }
        return new(factor, new(pivot.X, pivot.Y, pivot.Z), anchor, feature.ScaleParamVarID);
    }

    internal static bool SamePoint(G.Point3d x, G.Point3d y) =>
        Math.Abs(x.X - y.X) < 1e-7 && Math.Abs(x.Y - y.Y) < 1e-7 && Math.Abs(x.Z - y.Z) < 1e-7;

    internal static object Parameters(AssocScaleFeature feature)
    {
        var state = Read(feature);
        return new
        {
            kind = "associative_scale",
            factor = state.Factor,
            center = state.Coordinates,
            center_mode = state.Mode,
            anchor_object_id = state.AnchorId,
            variable_id = state.Variable.IsNull ? null : state.Variable.ToString()
        };
    }

    internal static void CheckExpected(ModelScaleEdit edit, State current)
    {
        if (current.Variable.IsNull || current.Factor != edit.ExpectedPlacement!.Vector.X ||
            !string.Equals(current.AnchorId, edit.ExpectedAnchorId, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("PRECONDITION_FAILED", "Read the current scale factor, variable and anchor_object_id in inspect_model_history.");
    }

    internal static Point3 CheckRepresentable(ModelScaleEdit edit, JsonElement solid, State? previous)
    {
        if (!edit.CanRepresentVolume(solid.GetProperty("volume").GetDouble()))
            throw new DomainException("INVALID_GEOMETRY", "The requested scale would exceed the numeric range of the native solid.");
        var bounds = solid.GetProperty("bounds");
        static Point3 Point(JsonElement p) => new(p[0].GetDouble(), p[1].GetDouble(), p[2].GetDouble());
        return edit.CheckedCenter(Point(bounds.GetProperty("min")), Point(bounds.GetProperty("max")), previous?.Center);
    }

    internal static void VerifyControl(JsonElement after, McObjectId featureId, State current)
    {
        var control = ModelParameterSnapshot.Variable(after, current.Variable.ToString());
        if (control.GetProperty("host_object_id").GetString() != featureId.ToString() ||
            control.GetProperty("control_kind").GetString() != "scale_factor" ||
            control.GetProperty("value_unit").GetString() != "dimensionless" ||
            !ModelParameterSnapshot.Near(control.GetProperty("value").GetDouble(), current.Factor))
            throw new DomainException("MODEL_STATE_UNAVAILABLE", "Scale variable ownership or factor readback differs from the feature.");
    }

    internal static void VerifyFormerPoint(DocumentState state, Db.Transaction tx, ProjectedHistorySources.Source before, McObjectId id)
    {
        var point = id.GetObjectOfType<WorkPoint>();
        var entityId = ModelPlacementHistory.SourceId(state, tx, id);
        if (point == null || point.ID != id || point.DefinitionType != WPTDefinitionType.Fixed ||
            entityId.Handle.ToString() != before.handle || ((Db.Entity)tx.GetObject(entityId, Db.OpenMode.ForRead)).Layer != before.layer ||
            !SamePoint(point.Position, new(before.geometry[0], before.geometry[1], before.geometry[2])))
            throw new DomainException("OBJECT_IDENTITY_MISMATCH", "The old scale anchor could not be verified after the change.");
    }

}
