using System.Text.Json;
using NanoCAD.Contracts;
using Teigha.DatabaseServices;

namespace NanoCADBridge;

// Hatch writes change boundary notification links without editing dimension geometry or its owning DimAssoc.
internal sealed class CadHatchSourceDimensions
{
    private sealed record Retained(ObjectId Dimension, CadDimensionAssociation385.Snapshot Before, JsonElement Connections);
    private readonly Dictionary<ObjectId, Retained> associations = [];

    internal bool Observe(DBObject reactor, Entity source, Transaction tr, ModelInventoryBudget budget, Action cancel, bool removesBoundary)
    {
        using var native = CadNativeDimAssocBinding434.TryBind(reactor);
        if (native == null) return false;
        if (!associations.TryGetValue(reactor.ObjectId, out var retained))
        {
            var id = native.Value.DimObjId;
            if (id.IsNull || !id.IsValid || id.IsErased || id.IsEffectivelyErased ||
                tr.GetObject(id, OpenMode.ForRead) is not Dimension dimension || dimension.OwnerId != source.OwnerId || dimension.Database != source.Database)
                throw new DomainException("UNSUPPORTED_DIMENSION_ASSOCIATION", "The boundary's dimension must be local to the same drawing space.");
            var state = CadDimensionAssociation385.Capture(dimension, source.Database, tr, cancel);
            if (!state.Active || state.Association != reactor.ObjectId)
                throw new DomainException("UNSUPPORTED_DIMENSION_ASSOCIATION", "The boundary's reactor is not the dimension's active native association.");
            var links = CadDimensionAssociation385.Connections(dimension, state.Association, state.Points, tr, cancel);
            CadDimensionAssociation385.VerifyConnections(links, "before_hatch_association");
            budget.Add(new { state.Dimension, state.AssociationData, state.Metadata, links });
            retained = new(id, state, Wire.Element(links));
            associations.Add(reactor.ObjectId, retained);
        }
        var roles = retained.Before.Points.Where(point => point.Source == source.ObjectId).Select(point => point.Role).ToArray();
        if (roles.Length == 0)
            throw new DomainException("UNSUPPORTED_DIMENSION_ASSOCIATION", "The dimension has no reciprocal snap to this boundary source.");
        if (removesBoundary)
            throw new DomainException("DIMENSION_SOURCE_LEAVES_HATCH", "Rebinding would leave a dimension attached to a curve outside the new Hatch boundary. Select its intended datum before replacing the boundary.", false,
                new { source_handle = source.Handle.ToString(), dimension_handle = retained.Dimension.Handle.ToString(), roles });
        return true;
    }

    internal void Verify(Transaction tr, Action cancel)
    {
        foreach (var retained in associations.Values)
        {
            cancel();
            var dimension = (Dimension)tr.GetObject(retained.Dimension, OpenMode.ForRead);
            var before = retained.Before;
            var after = CadDimensionAssociation385.Capture(dimension, dimension.Database, tr, cancel);
            var connections = CadDimensionAssociation385.Connections(dimension, after.Association, after.Points, tr, cancel);
            if (after.Association != before.Association || !BlockMoveGeometry.SameProperties(before.AssociationData, after.AssociationData) ||
                !BlockMoveGeometry.SameProperties(retained.Connections, Wire.Element(connections)))
                throw new DomainException("NATIVE_DIMENSION_ASSOCIATION_MISMATCH", "The Hatch edit changed a dimension's native association, snaps or notification links.");
            CadDimensionAssociation385.VerifyDefinition(before, after, false);
            CadDimensionAssociation385.Retained(before.Metadata, after.Metadata, after.Association, tr, dimension.Database, cancel, before.Containers);
        }
    }
}
