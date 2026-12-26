using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record SpdsOpeningCopyEdit(string Source, string Target, string SourceToken, string TargetToken,
    double Dx, double Dy, double? WindowAngleDegrees = null)
    : EditSpec(SpdsOpeningCopy.Operation, [Source, Target]);

public static class SpdsOpeningCopy
{
    public const string Operation = "copy_spds_opening";

    internal static SpdsOpeningCopyEdit Parse(JsonElement input, string path, string[] handles)
    {
        if (handles.Length != 2) throw InputError.Create(path + ".handles", "Select the source opening followed by the destination wall.");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
            { "operation", "handles", "expected_spds_token", "expected_wall_token", "displacement", "window_angle_degrees" };
        foreach (var field in input.EnumerateObject())
            if (!allowed.Remove(field.Name)) throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");

        string Token(string key) => input.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String &&
            item.GetString() is { Length: 64 } token && token.All(Uri.IsHexDigit)
            ? token.ToUpperInvariant() : throw InputError.Create(path + "." + key, "Use the current SPDS inspection token.");

        if (!input.TryGetProperty("displacement", out var d) || d.ValueKind != JsonValueKind.Array || d.GetArrayLength() != 2 ||
            d.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double n) ||
                !double.IsFinite(n) || Math.Abs(n) > SpdsDimensions.Maximum) || (d[0].GetDouble() == 0 && d[1].GetDouble() == 0))
            throw InputError.Create(path + ".displacement", "Supply a nonzero WCS XY displacement in millimeters.");
        double? angle = null;
        if (input.TryGetProperty("window_angle_degrees", out var value))
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double degrees) ||
                !double.IsFinite(degrees) || degrees is < 0 or >= 360)
                throw InputError.Create(path + ".window_angle_degrees", "Use an absolute angle in degrees from 0 inclusive to 360 exclusive.");
            angle = degrees;
        }
        return new(handles[0], handles[1], Token("expected_spds_token"), Token("expected_wall_token"),
            d[0].GetDouble(), d[1].GetDouble(), angle);
    }

    // A native opening starts at either jamb. Its local X direction follows
    // the wall axis or its reverse, independently of the visible leaf or frame.
    public static (double Start, double End)? JambInterval(double station, double axisX, double axisY,
        double degrees, double width)
    {
        if (!double.IsFinite(station) || !double.IsFinite(width) || width <= 0 || !double.IsFinite(degrees) ||
            !double.IsFinite(axisX) || !double.IsFinite(axisY) || Math.Abs(axisX * axisX + axisY * axisY - 1) > 1e-8)
            return null;
        double radians = degrees * (Math.PI / 180);
        double u = Math.Cos(radians), v = Math.Sin(radians);
        if (Math.Abs(u * axisY - v * axisX) > 1e-8) return null;
        return u * axisX + v * axisY > 0 ? (station, station + width) : (station - width, station);
    }

    public static void CheckOverlap(double start, double end, double low, double high, string neighbor)
    {
        if (start < high - 1e-8 && end > low + 1e-8)
            throw new DomainException("SPDS_OPENING_STATION_OVERLAP", "The proposed cut overlaps another opening on the wall.",
                false, new { neighboring_handle = neighbor });
    }

    // The WCS envelope of a rotated rectangle projects too far along a diagonal wall.
    // Compute the occupied interval from the two jambs, and the envelope separately.
    public static (double Start, double End, QueryEnvelope Bounds) WindowFootprint(
        double x, double y, double station, double axisX, double axisY, double degrees, double width, double depth,
        double quarterLength = 0, double quarterWidth = 0)
    {
        double radians = degrees * Math.PI / 180;
        double u = Math.Cos(radians), v = Math.Sin(radians);
        var interval = JambInterval(station, axisX, axisY, degrees, width) ??
            throw new DomainException("SPDS_COPY_ALIGNMENT", "The window angle must follow the straight destination wall.");
        double cx = x + u * width / 2, cy = y + v * width / 2;
        double halfX = (Math.Abs(u) * width + Math.Abs(v) * depth) / 2;
        double halfY = (Math.Abs(v) * width + Math.Abs(u) * depth) / 2;
        // A rebated window removes both outer corners on the +normal side.
        // The extreme is the nearer of the two remaining step vertices.
        double trimX = Math.Min(Math.Abs(u) * quarterLength, Math.Abs(v) * quarterWidth);
        double trimY = Math.Min(Math.Abs(v) * quarterLength, Math.Abs(u) * quarterWidth);
        return (interval.Start, interval.End, new(
            cx - halfX + (v > 0 ? trimX : 0), cy - halfY + (u < 0 ? trimY : 0), 0,
            cx + halfX - (v < 0 ? trimX : 0), cy + halfY - (u > 0 ? trimY : 0), 0));
    }
}
