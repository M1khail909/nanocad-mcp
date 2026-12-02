using System.Text.Json;

namespace NanoCAD.Contracts;

public static class ModelVariablesValidation
{
    public static Arguments Parse(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Any(p => p.Name is not ("bridge_instance_id" or "document_id" or "expected_revision" or "handle" or "feature_id" or "variable_id")))
            throw new DomainException("INVALID_ARGUMENT", "Use a body handle and optionally one feature_id or variable_id with the current drawing context.");
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in input.EnumerateObject())
            if (!values.TryAdd(p.Name, p.Value)) throw new DomainException("INVALID_ARGUMENT", "Duplicate argument: " + p.Name);
        if (!values.Remove("handle", out var handle) || handle.ValueKind != JsonValueKind.String)
            throw new DomainException("INVALID_ARGUMENT", "A Mc3dSolid body handle is required.");
        values.Add("handles", Wire.Element(new[] { handle.GetString() }));
        string? Focus(string field)
        {
            if (!values.Remove(field, out var focus)) return null;
            if (focus.ValueKind != JsonValueKind.String || !Guid.TryParseExact(focus.GetString(), "B", out var id) || id == Guid.Empty)
                throw new DomainException("INVALID_ARGUMENT", field + " requires a current native ID in braces.");
            return id.ToString("B").ToUpperInvariant();
        }
        var featureId = Focus("feature_id");
        var variableId = Focus("variable_id");
        if (featureId != null && variableId != null)
            throw new DomainException("INVALID_ARGUMENT", "Choose one feature_id or variable_id.");
        var args = Validation.Parse("inspect_objects", Wire.Element(values));
        if (args.BridgeId == null || args.ExpectedRevision == null)
            throw new DomainException("INVALID_ARGUMENT", "Model variables requires explicit bridge/document/revision.");
        return args with { VariableFeatureId = featureId, ImpactVariableId = variableId };
    }
}
