using Multicad.Architecture;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private static readonly string[] WallProperties = ["justification", "baseline_offset", "representation", "wall_type"];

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
        return null;
    }

    private static object WallProperty(WallState wall, string parameter) => parameter switch
    {
        "justification" => wall.justification, "baseline_offset" => wall.baseline[7],
        "representation" => wall.representation, "wall_type" => wall.wall_type,
        _ => throw new InvalidOperationException("Unsupported native wall property.")
    };

    private static double AxisReferenceOffset(WallState wall) => wall.justification switch
    {
        "Left" => wall.thickness / 2,
        "Right" => -wall.thickness / 2,
        "FromBaseLine" => wall.baseline[7],
        _ => 0
    };

    private static void PrepareWallProperty(Db.Transaction tr, Db.ObjectId model, McPTWall native, WallState wall,
        SpdsWallPropertyEdit edit, Action cancel)
    {
        if (WallPropertyBlock(wall, edit.Parameter) is { } blocked)
            throw new DomainException(blocked, "Editing this property requires an isolated, straight wall and an applicable axis mode.");
        if (SpdsAxisLabels.Token(wall) != edit.ExpectedSpdsToken || !Equals(WallProperty(wall, edit.Parameter), edit.ExpectedValue))
            throw new DomainException("PRECONDITION_FAILED", "The current wall property or its observed dependencies changed. Inspect it again.");
        if (!Equals(edit.ExpectedValue, edit.Value)) RequireIsolatedWall(tr, model, native, wall, wall.length, cancel);
    }

    private static void SetWallProperty(McPTWall wall, SpdsWallPropertyEdit edit)
    {
        switch (edit.Parameter)
        {
            case "justification": wall.Justtify = Enum.Parse<McPTWall.WallJusttify>((string)edit.Value); break;
            case "baseline_offset": wall.BaseLineOffset = (double)edit.Value; break;
            case "representation": wall.Representation = Enum.Parse<WallRepresentation>((string)edit.Value); break;
            case "wall_type": wall.WallType = Enum.Parse<WallType>((string)edit.Value); break;
            default: throw new InvalidOperationException("Unsupported native wall property.");
        }
    }

    private static SpdsWallPropertyChange VerifyWallProperty(WallState before, WallState after, SpdsWallPropertyEdit edit, bool changed,
        QueryEnvelope beforeBounds, QueryEnvelope? afterBounds)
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
                _ => throw new InvalidOperationException("Unsupported native wall property.")
            };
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
        return new(after.@ref, edit.Parameter, edit.ExpectedValue, WallProperty(after, edit.Parameter), token);
    }
}
