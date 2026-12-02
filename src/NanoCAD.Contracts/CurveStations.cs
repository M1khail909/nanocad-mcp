using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record CurveStations(string From, double[] Distances)
{
    public const string Mode = "curve_stations";

    internal static GeometryAnalysisArguments Parse(JsonElement input)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        var readFields = new Dictionary<string, JsonElement>();
        double[]? distances = null;
        string? from = null;
        SketchPlaneSpec? frame = null;
        foreach (var field in input.EnumerateObject())
        {
            if (!fields.Add(field.Name)) throw Invalid("Duplicate argument: " + field.Name);
            switch (field.Name)
            {
                case "bridge_instance_id":
                case "document_id":
                case "expected_revision":
                case "handles":
                    readFields.Add(field.Name, field.Value);
                    break;
                case "mode": break;
                case "workplane": frame = DrawingWorkplane.Parse(field.Value); break;
                case "station_from":
                    if (field.Value.ValueKind != JsonValueKind.String || field.Value.GetString() is not ("start" or "end"))
                        throw Invalid("station_from must be start or end.");
                    from = field.Value.GetString();
                    break;
                case "distances":
                    if (field.Value.ValueKind != JsonValueKind.Array || field.Value.GetArrayLength() == 0)
                        throw Invalid("Supply at least one distance along the selected curve.");
                    distances = field.Value.EnumerateArray().Select(item =>
                        item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var number) && double.IsFinite(number)
                            ? number : throw Invalid("Distances must be finite drawing-unit numbers.")).ToArray();
                    break;
                default: throw Invalid("Unknown curve_stations argument: " + field.Name);
            }
        }
        var read = Validation.Parse("inspect_objects", Wire.Element(readFields));
        if (read.BridgeId == null || read.DocumentId == null || read.ExpectedRevision == null ||
            read.Handles is not { Length: 1 } || frame == null || from == null || distances == null)
            throw Invalid("Supply the bridge, document, revision, one source handle, workplane, station_from and distances.");
        return new(read, Mode, null, frame) { Stations = new(from, distances) };
    }

    private static DomainException Invalid(string message) => new("INVALID_ARGUMENT", message);
}
