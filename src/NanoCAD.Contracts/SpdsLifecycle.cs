using System.Text.Json;

namespace NanoCAD.Contracts;

public abstract record SpdsNativeEdit(string Name, string[] Targets) : EditSpec(Name, Targets);
public sealed record SpdsNewWall(Point2 Start, Point2 End, double Thickness, double Height, string Material)
    : SpdsNativeEdit(SpdsLifecycle.CreateWall, []);
public sealed record SpdsEndpoints(string Handle, string Token, Point2 Start, Point2 End)
    : SpdsNativeEdit(SpdsLifecycle.Endpoints, [Handle]);
public sealed record SpdsNewOpening(string Handle, string Token, string Kind, double Start, double Width, double Height, double Sill)
    : SpdsNativeEdit(SpdsLifecycle.CreateOpening, [Handle]);
public sealed record SpdsErase(string Handle, string Token)
    : SpdsNativeEdit(SpdsLifecycle.Erase, [Handle]);

public sealed record SpdsNoteEdit(string Handle, string Token, string Parameter, string? Text, Point2? Shift)
    : SpdsNativeEdit(SpdsLifecycle.Note, [Handle]);

public static class SpdsLifecycle
{
    public const string CreateWall = "create_spds_wall";
    public const string Endpoints = "set_spds_wall_endpoints";
    public const string CreateOpening = "create_spds_opening";
    public const string Note = "edit_spds_note";
    public const string Erase = "erase_spds_object";

    internal static SpdsNativeEdit Parse(JsonElement input, string path, string[] handles, string operation)
    {
        if (handles.Length != (operation == CreateWall ? 0 : 1))
            throw InputError.Create(path + ".handles", "Use [] for a new wall, otherwise select one native object.");
        var keys = new HashSet<string>(StringComparer.Ordinal) { "operation", "handles" };
        JsonElement Field(string key)
        {
            keys.Add(key);
            return input.TryGetProperty(key, out var item) ? item : throw InputError.Create(path + "." + key, "Missing field.");
        }
        double Scalar(JsonElement number, string key, double min = -SpdsDimensions.Maximum)
        {
            if (number.ValueKind != JsonValueKind.Number || !number.TryGetDouble(out double n) ||
                !double.IsFinite(n) || n < min || n > SpdsDimensions.Maximum)
                throw InputError.Create(path + "." + key, "Expected finite millimeters in the supported range.");
            return n;
        }
        double Size(string key) => Scalar(Field(key), key, 1e-6);
        Point2 Point(string key)
        {
            var point = Field(key);
            if (point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2)
                throw InputError.Create(path + "." + key, "Supply a WCS XY pair.");
            return new(Scalar(point[0], key), Scalar(point[1], key));
        }
        string Text(string key)
        {
            var item = Field(key);
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } text ||
                text.Length > SpdsWallProperties.MaximumMaterialNameLength || text.Any(char.IsControl) || text.Trim() != text)
                throw InputError.Create(path + "." + key, "Expected nonempty plain text.");
            return text;
        }
        var token = operation == CreateWall ? "" : Text("expected_spds_token").ToUpperInvariant();
        if (operation != CreateWall && (token.Length != 64 || !token.All(Uri.IsHexDigit)))
            throw InputError.Create(path + ".expected_spds_token", "Inspect the native object again.");
        SpdsNativeEdit result;
        if (operation == Erase) result = new SpdsErase(handles[0], token);
        else if (operation == Note)
        {
            string parameter = Text("parameter");
            if (parameter == "displacement")
            {
                var shift = Point("value");
                if (shift.X == 0 && shift.Y == 0) throw InputError.Create(path + ".value", "Supply a nonzero translation.");
                result = new SpdsNoteEdit(handles[0], token, parameter, null, shift);
            }
            else
            {
                if (parameter is not ("knot" or "sheet" or "note" or "first_line" or "second_line"))
                    throw InputError.Create(path + ".parameter", "Choose an inspected note field.");
                result = new SpdsNoteEdit(handles[0], token, parameter, Text("value"), null);
            }
        }
        else if (operation == CreateOpening)
        {
            string kind = Text("opening_kind");
            if (kind is not ("window" or "door" or "passage"))
                throw InputError.Create(path + ".opening_kind", "Use window, door or passage.");
            result = new SpdsNewOpening(handles[0], token, kind, Scalar(Field("start_station"), "start_station", 0),
                Size("width"), Size("height"), kind == "window" ? Scalar(Field("sill_height"), "sill_height", 0) : 0);
        }
        else
        {
            var start = Point("start");
            var end = Point("end");
            double length = Math.Sqrt(Math.Pow(end.X - start.X, 2) + Math.Pow(end.Y - start.Y, 2));
            if (length is < 1e-6 or > SpdsDimensions.Maximum)
                throw InputError.Create(path + ".end", "Use distinct endpoints within the supported length range.");
            result = operation == CreateWall
                ? new SpdsNewWall(start, end, Size("thickness"), Size("height"), Text("material"))
                : new SpdsEndpoints(handles[0], token, start, end);
        }
        foreach (var field in input.EnumerateObject())
            if (!keys.Remove(field.Name)) throw InputError.Create(path + "." + field.Name, "Unknown or duplicate field.");
        return result;
    }
}
