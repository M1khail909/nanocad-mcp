using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SolidProjectionEdit(string[] Targets, string TopologyToken,
    SolidImprintCurve393[] SourceCurves, Point3 Direction, string Layer)
    : EditSpec("project_curves_to_solid", Targets);

public sealed record SolidProjectionSource(EntityRef source, string curve_token, EntityRef[] projected);
public sealed record SolidProjectionChange(int operation_index, EntityRef target, double[] direction,
    string layer, SolidProjectionSource[] sources);

public static partial class ModifyValidation
{
    private static EditSpec ParseSolidProjection(JsonElement item, string path, string[] handles)
    {
        Shape(item, path, "operation", "handles", "topology_token", "source_curves", "direction", "layer");
        var (topology, sources) = ReadSolidCurveInputs(item, path, handles);
        var vector = PointCoordinates408.Parse(Required(item, "direction", path), path + ".direction");
        var direction = ConstructionCurves443.NormalizeDirection(vector, path + ".direction");
        var layer = Text(item, "layer", path, 255);
        if (layer != "0" && !StructureWriteValidation.IsOrdinaryLayerName(layer))
            throw Invalid(path + ".layer", "Choose layer 0 or a local drawing layer.");
        return new SolidProjectionEdit(handles, topology, sources, direction, layer);
    }
}
