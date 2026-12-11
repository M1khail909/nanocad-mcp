using Multicad.Architecture;
using Multicad.Geometry;
using NanoCAD.Contracts;
using System.Runtime.InteropServices;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private static readonly string[] WallProperties = ["justification", "baseline_offset", "representation", "wall_type",
        "layer_material", "layer_position", "layer_priority", "components_are_reversed"];

    private static string? WallPropertyBlock(WallState wall, string parameter)
    {
        var blocked = WallBlockReason(wall, "length");
        if (blocked != null) return blocked;
        if (!Near(AxisVector(wall.baseline).Z, 0) || wall.justification is not ("Left" or "Center" or "Right" or "FromBaseLine"))
            return "SPDS_WALL_AXIS_SCOPE";
        if (parameter == "baseline_offset" && wall.justification != "FromBaseLine")
            return "SPDS_WALL_BASELINE_OFFSET_INACTIVE";
        if (parameter == "wall_type" && wall.wall_type is not ("Main" or "Internal"))
            return "SPDS_WALL_TYPE_SCOPE";
        if (SpdsWallProperties.IsLayerProperty(parameter))
        {
            if (WallBlockReason(wall, "layer_thickness") is { } layerBlock) return layerBlock;
            if (parameter is "layer_position" or "components_are_reversed" && wall.materials.Length < 2)
                return "SPDS_WALL_SINGLE_MATERIAL_LAYER";
        }
        return null;
    }

    private static object? WallProperty(WallState wall, SpdsWallPropertyEdit edit) => edit.Parameter switch
    {
        "justification" => wall.justification, "baseline_offset" => wall.baseline[7],
        "representation" => wall.representation, "wall_type" => wall.wall_type,
        "layer_material" => wall.materials[edit.LayerIndex!.Value].name,
        "layer_priority" => wall.materials[edit.LayerIndex!.Value].priority,
        "layer_position" => edit.LayerIndex!.Value,
        "components_are_reversed" => wall.reversed,
        _ => throw new InvalidOperationException("Unsupported native wall property.")
    };

    private static WallHatch? ReadWallHatch(EntityGeometry? geometry)
    {
        using var hatch = geometry?.HatchGeom;
        if (hatch == null) return null;
        double scale = hatch.PatternScale, angle = hatch.Angle;
        return double.IsFinite(scale) && double.IsFinite(angle)
            ? new(hatch.PatternName ?? "", scale, angle, hatch.PatternDouble) : null;
    }

    private static string[] WallMaterialChoices(Action cancel)
    {
        try
        {
            using var library = new MaterialLibrary();
            var names = library.GetMaterialNames().Where(name => !string.IsNullOrWhiteSpace(name) &&
                name.Length <= SpdsWallProperties.MaximumMaterialNameLength && !name.Any(char.IsControl))
                .Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            SerializedCapacity357.Check(names, Wire.PayloadBudget / 2, cancel);
            return names;
        }
        catch (Exception error) when (error is InvalidOperationException or ExternalException ||
            error is DomainException { Error.code: "RESPONSE_LIMIT_EXCEEDED" }) { return []; }
    }

    private static double AxisReferenceOffset(WallState wall) => wall.justification switch
    {
        "Left" => wall.thickness / 2,
        "Right" => -wall.thickness / 2,
        "FromBaseLine" => wall.baseline[7],
        _ => 0
    };

    private static IMaterial? PrepareWallProperty(Db.Transaction tr, Db.ObjectId model, McPTWall native, WallState wall,
        SpdsWallPropertyEdit edit, Action cancel)
    {
        if (WallPropertyBlock(wall, edit.Parameter) is { } blocked)
            throw new DomainException(blocked, "Editing this property requires an isolated, straight wall and an applicable axis mode.");
        if (edit.LayerIndex is int index && index >= wall.materials.Length ||
            edit.Parameter == "layer_position" && (int)edit.Value >= wall.materials.Length)
            throw new DomainException("SPDS_WALL_MATERIAL_LAYER_NOT_FOUND", "The source and destination must be indices in the current material list.");
        if (SpdsAxisLabels.Token(wall) != edit.ExpectedSpdsToken || !Equals(WallProperty(wall, edit), edit.ExpectedValue))
            throw new DomainException("PRECONDITION_FAILED", "The current wall property or its observed dependencies changed. Inspect it again.");
        if (Equals(edit.ExpectedValue, edit.Value)) return null;
        if (SpdsWallProperties.IsLayerProperty(edit.Parameter) && !Detached(wall.template_id) && !edit.AllowTemplateDetach)
            throw new DomainException("SPDS_TEMPLATE_DETACH_REQUIRES_CONSENT", "The native layer setter can detach the catalog template. Supply allow_template_detach=true only when that change is authorized.");
        RequireIsolatedWall(tr, model, native, wall, wall.length, cancel);
        if (edit.Parameter != "layer_material") return null;

        using var library = new MaterialLibrary();
        IMaterial selected = null!;
        var name = (string)edit.Value;
        if (!library.TryGetMaterial(name, ref selected) || selected?.Name != name)
            throw new DomainException("SPDS_WALL_MATERIAL_NOT_FOUND", "Choose an exact name from the current native wall material catalog.");
        return selected;
    }

    private static void SetWallProperty(McPTWall wall, SpdsWallPropertyEdit edit, IMaterial? material)
    {
        switch (edit.Parameter)
        {
            case "justification": wall.Justtify = Enum.Parse<McPTWall.WallJusttify>((string)edit.Value); break;
            case "baseline_offset": wall.BaseLineOffset = (double)edit.Value; break;
            case "representation": wall.Representation = Enum.Parse<WallRepresentation>((string)edit.Value); break;
            case "wall_type": wall.WallType = Enum.Parse<WallType>((string)edit.Value); break;
            case "components_are_reversed": wall.ComponentsAreReversed = (bool)edit.Value; break;
            case "layer_position":
            {
                var layers = wall.Materials;
                int index = edit.LayerIndex!.Value;
                var moved = (MaterialLayer)layers[index].Clone();
                layers.RemoveAt(index);
                layers.Insert((int)edit.Value, moved);
                break;
            }
            case "layer_material":
            case "layer_priority":
            {
                var layers = wall.Materials;
                int index = edit.LayerIndex!.Value;
                var layer = (MaterialLayer)layers[index].Clone();
                if (material != null)
                {
                    layer.Material = material;
                    layer.Hatch = material.Hatch;
                }
                else layer.Priority = (int)edit.Value;
                layers[index] = layer;
                break;
            }
            default: throw new InvalidOperationException("Unsupported native wall property.");
        }
    }

    private static SpdsWallPropertyChange VerifyWallProperty(WallState before, WallState after, SpdsWallPropertyEdit edit, bool changed,
        QueryEnvelope beforeBounds, QueryEnvelope? afterBounds, IMaterial? material)
    {
        var expected = before;
        if (changed)
        {
            expected = edit.Parameter switch
            {
                "justification" => before with { justification = (string)edit.Value },
                "baseline_offset" => before with { baseline = [.. before.baseline[..7], (double)edit.Value] },
                "representation" => before with { representation = (string)edit.Value },
                "wall_type" => before with { wall_type = (string)edit.Value },
                "components_are_reversed" => before with { reversed = (bool)edit.Value },
                "layer_material" or "layer_position" or "layer_priority" => before with { materials = ExpectedWallLayers(before, edit, material) },
                _ => throw new InvalidOperationException("Unsupported native wall property.")
            };
            if (SpdsWallProperties.IsLayerProperty(edit.Parameter) && Detached(after.template_id) &&
                (Detached(before.template_id) || edit.AllowTemplateDetach))
                expected = expected with { template_id = after.template_id };
            double distance = AxisReferenceOffset(expected) - AxisReferenceOffset(before);
            var along = AxisVector(before.baseline).GetNormal();
            double dx = -along.Y * distance, dy = along.X * distance;
            if (!Near(after.baseline[0], before.baseline[0] + dx) || !Near(after.baseline[1], before.baseline[1] + dy) ||
                !Near(after.baseline[3], before.baseline[3] + dx) || !Near(after.baseline[4], before.baseline[4] + dy))
                throw new DomainException("SPDS_WALL_AXIS_READBACK_MISMATCH", "The wall reference line did not retain the verified alignment.");
            expected = expected with { baseline = [after.baseline[0], after.baseline[1], before.baseline[2],
                after.baseline[3], after.baseline[4], before.baseline[5], before.baseline[6], expected.baseline[7]] };
        }
        bool footprintMatches = afterBounds is { } observed &&
            Near(beforeBounds.MinX, observed.MinX) && Near(beforeBounds.MinY, observed.MinY) && Near(beforeBounds.MinZ, observed.MinZ) &&
            Near(beforeBounds.MaxX, observed.MaxX) && Near(beforeBounds.MaxY, observed.MaxY) && Near(beforeBounds.MaxZ, observed.MaxZ);
        var token = SpdsAxisLabels.Token(after);
        if (!footprintMatches || token != SpdsAxisLabels.Token(expected))
        {
            var actual = Wire.Element(after);
            var fields = Wire.Element(expected).EnumerateObject().Where(field =>
                field.Value.GetRawText() != actual.GetProperty(field.Name).GetRawText()).Select(field => field.Name).ToArray();
            throw new DomainException("SPDS_WALL_PROPERTY_READBACK_MISMATCH", "The native wall property and retained wall footprint could not be verified.",
                false, new { changed_fields = fields, footprint_matches = footprintMatches });
        }
        return new(after.@ref, edit.Parameter, edit.ExpectedValue, edit.Parameter == "layer_position" ? edit.Value : WallProperty(after, edit)!, token)
        {
            layer_index = edit.LayerIndex,
            template_detached = !Detached(before.template_id) && Detached(after.template_id)
        };
    }

    private static Material[] ExpectedWallLayers(WallState before, SpdsWallPropertyEdit edit, IMaterial? material)
    {
        int index = edit.LayerIndex!.Value;
        var layers = before.materials.ToList();
        var observed = layers[index];
        if (edit.Parameter == "layer_position")
        {
            layers.RemoveAt(index);
            layers.Insert((int)edit.Value, observed);
        }
        else if (material != null)
            layers[index] = observed with { name = material.Name, hatch = ReadWallHatch(material.Hatch) };
        else
            layers[index] = observed with { priority = (int)edit.Value };
        return layers.ToArray();
    }
}
