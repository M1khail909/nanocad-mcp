using Multicad.Architecture;
using NanoCAD.Contracts;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private sealed record WallComposition(Material[] Layers, double Thickness, MaterialLayer? Insertion);

    private static WallComposition PlanWallComposition(WallState wall, SpdsWallPropertyEdit edit, IMaterial? material)
    {
        var layers = wall.materials.ToList();
        int index = edit.LayerIndex!.Value;
        MaterialLayer? insertion = null;
        if (edit.Value is SpdsWallLayerAddition addition)
        {
            insertion = new MaterialLayer
            {
                Material = material!,
                Width = addition.Thickness,
                Hatch = material!.Hatch,
                Priority = material.Priority
            };
            layers.Insert(index, ObserveWallLayer(insertion));
        }
        else layers.RemoveAt(index);

        double thickness = layers.Sum(layer => layer.width);
        if (!(thickness > 0 && thickness <= SpdsDimensions.Maximum) || Near(thickness, wall.thickness))
            throw new DomainException("SPDS_WALL_LAYER_THICKNESS_RANGE", "The resulting wall must have a positive, observable thickness within the supported dimension range.");
        return new(layers.ToArray(), thickness, insertion);
    }

    private static QueryEnvelope ExpectedWallFootprint(WallState wall, QueryEnvelope verticalBounds)
    {
        var axis = wall.baseline;
        var along = AxisVector(axis).GetNormal();
        double offset = AxisReferenceOffset(wall), half = wall.thickness / 2;
        double low = -half - offset, high = half - offset;
        double x1 = -along.Y * low, x2 = -along.Y * high;
        double y1 = along.X * low, y2 = along.X * high;
        return new(
            Math.Min(axis[0], axis[3]) + Math.Min(x1, x2),
            Math.Min(axis[1], axis[4]) + Math.Min(y1, y2), verticalBounds.MinZ,
            Math.Max(axis[0], axis[3]) + Math.Max(x1, x2),
            Math.Max(axis[1], axis[4]) + Math.Max(y1, y2), verticalBounds.MaxZ);
    }

    private static bool WallFootprintsMatch(QueryEnvelope expected, QueryEnvelope actual) =>
        Near(expected.MinX, actual.MinX) && Near(expected.MinY, actual.MinY) && Near(expected.MinZ, actual.MinZ) &&
        Near(expected.MaxX, actual.MaxX) && Near(expected.MaxY, actual.MaxY) && Near(expected.MaxZ, actual.MaxZ);
}
