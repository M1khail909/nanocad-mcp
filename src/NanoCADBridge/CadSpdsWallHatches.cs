using Multicad.Geometry;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

internal static partial class CadSpdsDimensions
{
    private static WallHatch? ReadWallHatch(EntityGeometry? geometry)
    {
        using var hatch = geometry?.HatchGeom;
        if (hatch == null) return null;
        double scale = hatch.PatternScale, angle = hatch.Angle;
        if (!double.IsFinite(scale) || !double.IsFinite(angle)) return null;
        string pattern = hatch.PatternName ?? "";
        var type = hatch.PattType;
        SpdsWallHatchSpec? settings = null;
        var objectType = hatch.ObjType;
        if (objectType == ObjectType.HatchObject)
        {
            double spacing = hatch.Spacing;
            settings = type switch
            {
                PatternType.PreDefined when pattern.Equals("SOLID", StringComparison.OrdinalIgnoreCase) => new("solid"),
                PatternType.PreDefined or PatternType.CustomDefined when scale > 0 && scale <= SpdsDimensions.Maximum &&
                    SpdsWallHatchSpec.ValidPatternName(pattern) => new(type == PatternType.PreDefined ? "predefined" : "custom", pattern, scale, angle),
                PatternType.UserDefined when spacing > 0 && spacing <= SpdsDimensions.Maximum => new("lines", angle: angle, spacing: spacing),
                _ => null
            };
        }
        return new(pattern, scale, angle, hatch.PatternDouble,
            objectType == ObjectType.HatchObject ? type.ToString() : objectType.ToString(), settings);
    }

    private static SpdsWallHatchSpec WallHatchSettings(WallHatch? hatch)
    {
        if (hatch == null) return new("none");
        return hatch.settings ?? throw new DomainException("SPDS_WALL_HATCH_TYPE_UNSUPPORTED",
            "The observed native hatch does not have a supported editable definition.", false, new { hatch.native_type });
    }

    private static void ValidateWallHatchPattern(Db.Database database, SpdsWallHatchSpec settings)
    {
        if (settings.type is not ("predefined" or "custom")) return;
        using var scratch = new Db.Hatch();
        scratch.SetDatabaseDefaults(database);
        var type = settings.type == "predefined" ? Db.HatchPatternType.PreDefined : Db.HatchPatternType.CustomDefined;
        try { scratch.SetHatchPattern(type, settings.pattern!); }
        catch (Teigha.Runtime.Exception error)
        {
            throw new DomainException("SPDS_WALL_HATCH_PATTERN_UNAVAILABLE",
                "The active nanoCAD pattern catalog could not resolve the requested type and name.",
                false, new { settings.type, settings.pattern, native_status = error.ErrorStatus.ToString() });
        }
        if (scratch.PatternType != type || !string.Equals(scratch.PatternName, settings.pattern, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("SPDS_WALL_HATCH_PATTERN_UNAVAILABLE", "The requested type and pattern did not resolve exactly.");
    }

    private static EntityGeometry? UpdatedWallHatch(EntityGeometry? source, SpdsWallHatchSpec settings)
    {
        if (settings.type == "none") return null;
        using var existing = source?.HatchGeom;
        if (existing == null)
        {
            using var native = new Hatch();
            ConfigureWallHatch(native, settings);
            return native;
        }
        var copy = (EntityGeometry)source!.Clone();
        try
        {
            using var native = copy.HatchGeom;
            ConfigureWallHatch(native, settings);
            return copy;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    private static void ConfigureWallHatch(Hatch hatch, SpdsWallHatchSpec settings)
    {
        if (settings.type == "lines")
        {
            hatch.PattType = PatternType.UserDefined;
            hatch.PatternName = "";
            hatch.Spacing = settings.spacing!.Value;
            hatch.Angle = settings.angle!.Value;
            return;
        }
        hatch.PattType = settings.type == "custom" ? PatternType.CustomDefined : PatternType.PreDefined;
        hatch.PatternName = settings.type == "solid" ? "SOLID" : settings.pattern!;
        if (settings.scale is double scale) hatch.PatternScale = scale;
        if (settings.angle is double angle) hatch.Angle = angle;
    }
}
