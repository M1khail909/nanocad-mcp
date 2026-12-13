using System.Text.Json;

namespace NanoCAD.Contracts;

public static class SolidTopologyValidation
{
    public static Arguments Parse(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) throw new DomainException("INVALID_ARGUMENT", "Expected object.");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        ModelFaceQuery? faceQuery = null;
        ModelEdgeQuery? edgeQuery = null;
        BoreQuery? boreQuery = null;
        BoreGroupQuery? boreGroup = null;
        SolidRecognitionQuery? recognition = null;
        bool includeNativeFaces = false, seenNativeFaces = false, includeNativeEdges = false, seenNativeEdges = false;
        foreach (var p in input.EnumerateObject())
        {
            if (p.Name == "recognition_query")
            {
                if (recognition != null) throw new DomainException("INVALID_ARGUMENT", "Duplicate recognition_query.");
                recognition = SolidRecognitionQuery.Parse(p.Value);
                continue;
            }
            if (p.Name == "bore_group_query")
            {
                if (boreGroup != null) throw new DomainException("INVALID_ARGUMENT", "Duplicate bore_group_query.");
                boreGroup = BoreGroupQuery.Parse(p.Value);
                continue;
            }
            if (p.Name == "bore_query")
            {
                if (boreQuery != null) throw new DomainException("INVALID_ARGUMENT", "Duplicate bore_query.");
                boreQuery = BoreQuery.Parse(p.Value);
                continue;
            }
            if (p.Name == "edge_query")
            {
                if (edgeQuery != null) throw new DomainException("INVALID_ARGUMENT", "Duplicate edge_query.");
                edgeQuery = ModelEdgeQuery.Parse(p.Value);
                continue;
            }
            if (p.Name == "face_query")
            {
                if (faceQuery != null) throw new DomainException("INVALID_ARGUMENT", "Duplicate face_query.");
                faceQuery = ModelFaceQuery.Parse(p.Value);
                continue;
            }
            if (p.Name == "include_native_model_edges")
            {
                if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || seenNativeEdges)
                    throw new DomainException("INVALID_ARGUMENT", "include_native_model_edges must be boolean and unique.");
                includeNativeEdges = p.Value.GetBoolean(); seenNativeEdges = true; continue;
            }
            if (p.Name == "include_native_model_faces")
            {
                if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || seenNativeFaces)
                    throw new DomainException("INVALID_ARGUMENT", "include_native_model_faces must be boolean and unique.");
                includeNativeFaces = p.Value.GetBoolean(); seenNativeFaces = true;
                continue;
            }
            if (p.Name is not ("bridge_instance_id" or "document_id" or "expected_revision" or "handle") || !values.TryAdd(p.Name, p.Value))
                throw new DomainException("INVALID_ARGUMENT", "Unknown or duplicate topology argument: " + p.Name);
        }
        if (!values.Remove("handle", out var handle) || handle.ValueKind != JsonValueKind.String)
            throw new DomainException("INVALID_ARGUMENT", "A native Solid3d handle is required.");
        values.Add("handles", Wire.Element(new[] { handle.GetString() }));
        var args = Validation.Parse("inspect_objects", Wire.Element(values));
        if (args.BridgeId == null || args.DocumentId == null || args.ExpectedRevision == null)
            throw new DomainException("INVALID_ARGUMENT", "Topology inspection requires explicit bridge/document/revision.");
        int focused = (boreQuery != null ? 1 : 0) + (boreGroup != null ? 1 : 0)
            + (faceQuery != null ? 1 : 0) + (edgeQuery != null ? 1 : 0) + (recognition != null ? 1 : 0);
        if (focused > 1 || focused == 1 && (includeNativeFaces || includeNativeEdges))
            throw new DomainException("INVALID_ARGUMENT", "Choose one focused topology query or a full native inventory.");
        return args with
        {
            IncludeNativeModelFaces = includeNativeFaces,
            IncludeNativeModelEdges = includeNativeEdges,
            FaceQuery = faceQuery,
            EdgeQuery = edgeQuery,
            BoreQuery = boreQuery,
            BoreGroupQuery = boreGroup,
            RecognitionQuery = recognition
        };
    }
}

public sealed record SolidRecognitionQuery(string Category = "all", string? FaceId = null, string? SnapshotToken = null,
    int StartIndex = 0, int PageSize = 30, double? MinimumEdgeLength = null, double? MinimumFaceArea = null, double? MinimumWall = null)
{
    public static readonly IReadOnlyList<string> Categories = Array.AsReadOnly(new[] {
        "all", "pockets", "slots", "ribs", "steps", "axes", "repetitions", "symmetry", "datums", "walls", "adjacency", "quality" });
    public static SolidRecognitionQuery Parse(JsonElement value)
    {
        static DomainException Invalid(string field) => new("INVALID_ARGUMENT", "recognition_query requires a valid " + field + ".");
        if (value.ValueKind != JsonValueKind.Object) throw Invalid("object");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string category = "all"; string? face = null, token = null;
        int start = 0, size = 30; double? edge = null, area = null, wall = null;
        foreach (var p in value.EnumerateObject())
        {
            if (!seen.Add(p.Name)) throw Invalid("unique " + p.Name);
            var item = p.Value;
            double Positive() => item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double t) && double.IsFinite(t) && t > 0
                ? t : throw Invalid("finite positive " + p.Name);
            switch (p.Name)
            {
                case "category" when item.ValueKind == JsonValueKind.String && Categories.Contains(item.GetString()!): category = item.GetString()!; break;
                case "face_id" when item.ValueKind == JsonValueKind.String:
                    face = item.GetString()!;
                    if (!long.TryParse(face, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                        out long id) || id <= 0 || face != id.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        throw Invalid("current canonical B-rep face_id");
                    break;
                case "snapshot_token" when item.ValueKind == JsonValueKind.String:
                    token = item.GetString()!;
                    if (token.Length != 64 || token.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F'))) throw Invalid("snapshot_token");
                    break;
                case "start_index" when item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out start) && start >= 0: break;
                case "page_size" when item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out size) && size > 0: break;
                case "minimum_edge_length": edge = Positive(); break;
                case "minimum_face_area": area = Positive(); break;
                case "minimum_wall": wall = Positive(); break;
                default: throw Invalid("field " + p.Name);
            }
        }
        if ((face != null || start > 0) && token == null) throw Invalid("snapshot_token for face selection or subsequent pages");
        if ((edge != null || area != null) && category is not ("all" or "quality") ||
            wall != null && category is not ("all" or "walls")) throw Invalid("category applicable to each supplied threshold");
        return new(category, face, token, start, size, edge, area, wall);
    }
}

public sealed record BoreQuery(string FaceId, string SnapshotToken)
{
    public static BoreQuery Parse(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var fields = value.EnumerateObject().ToArray();
            if (fields.Length == 2 && value.TryGetProperty("face_id", out var face) && face.ValueKind == JsonValueKind.String
                && value.TryGetProperty("snapshot_token", out var token) && token.ValueKind == JsonValueKind.String)
            {
                string id = face.GetString()!, snapshot = token.GetString()!;
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                if (long.TryParse(id, System.Globalization.NumberStyles.None, culture, out var number) && number > 0 && id == number.ToString(culture)
                    && snapshot.Length == 64 && snapshot.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F'))
                    return new(id, snapshot);
            }
        }
        throw new DomainException("INVALID_ARGUMENT", "bore_query requires the current canonical B-rep face_id and its body snapshot_token.");
    }
}

public sealed record ModelEdgeQuery(string BoundaryOfFaceId, string? Curve, int StartIndex, int PageSize)
{
    public bool DirectBrep { get; init; }
    public string? SnapshotToken { get; init; }

    public static ModelEdgeQuery Parse(JsonElement value)
    {
        static DomainException Invalid(string message) => new("INVALID_ARGUMENT", "edge_query: " + message);
        if (value.ValueKind != JsonValueKind.Object) throw Invalid("Expected an object.");
        string? face = null, curve = null, token = null;
        bool direct = false;
        int start = 0, size = 30;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            var item = property.Value;
            if (!seen.Add(property.Name)) throw Invalid("Duplicate " + property.Name + ".");
            switch (property.Name)
            {
                case "boundary_of_face_id" when item.ValueKind == JsonValueKind.String:
                    face = item.GetString();
                    break;
                case "identity_space" when item.ValueKind == JsonValueKind.String && item.GetString() is "model" or "brep":
                    direct = item.GetString() == "brep";
                    break;
                case "snapshot_token" when item.ValueKind == JsonValueKind.String:
                    token = item.GetString();
                    break;
                case "curve" when item.ValueKind == JsonValueKind.String && item.GetString() is "line" or "circle" or "circular_arc":
                    curve = item.GetString();
                    break;
                case "start_index" when item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out start) && start >= 0:
                case "page_size" when item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out size) && size > 0:
                    break;
                default:
                    throw Invalid("Unknown property or invalid value for " + property.Name + ".");
            }
        }
        if (direct)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            if (!long.TryParse(face, System.Globalization.NumberStyles.None, culture, out var id) || id <= 0 || face != id.ToString(culture))
                throw Invalid("A brep boundary requires the current canonical native face ID.");
            if (token == null || token.Length != 64 || token.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
                throw Invalid("Use the snapshot_token from the same body's B-rep face selection.");
            return new(face!, curve, start, size) { DirectBrep = true, SnapshotToken = token };
        }
        if (token != null || !Guid.TryParse(face, out var modelFace) || modelFace == Guid.Empty)
            throw Invalid("A model boundary requires a current model_face_id. snapshot_token is for brep queries.");
        return new(modelFace.ToString("B").ToUpperInvariant(), curve, start, size);
    }
}
