using System.Security.Cryptography;
using System.Text.Json;
using NanoCAD.Contracts;

namespace NanoCADBridge;

// Values copied out of the native wrappers before mutation. Order and chain
// boundaries matter. A set of source IDs alone cannot describe a loft.
internal sealed record GuidedLoftState(string Document, string Body, string Feature, string Mode,
    string Operation, bool Closed, string First, string Last, bool Active, string? BaseProfile,
    GuidedLoftState.Section[] Sections, GuidedLoftState.Curve? Path, GuidedLoftState.Curve?[]?[] Rails)
{
    internal sealed record Section(int index, string? profile_id, string? sketch_id, string? host_solid_id, string? document_id);
    internal sealed record Curve(string Id, int Marker, long ParameterBits, long Data);

    internal bool SectionsComplete => Sections.Length >= 2 && Sections[0].profile_id == BaseProfile &&
        Sections.All(s => s.profile_id != null);
    internal bool BindingsComplete => Mode switch
    {
        "WithCenterLine" => Path != null && Rails.Length == 0,
        "WithRails" => Rails.Length > 0 && Rails.All(r => r is { Length: > 0 } && r.All(c => c != null)),
        "Regular" => Rails.Length == 0,
        _ => false
    };

    internal IEnumerable<string> Inputs()
    {
        foreach (var section in Sections) yield return section.profile_id!;
        if (Path != null) yield return Path.Id;
        foreach (var rail in Rails)
            foreach (var reference in rail!) yield return reference!.Id;
    }

    internal string? Token()
    {
        if (Mode is not ("WithCenterLine" or "WithRails") || !Active || Closed ||
            First != "Free" || Last != "Free" || Operation is not ("Join" or "Cut") ||
            !SectionsComplete || !BindingsComplete || string.IsNullOrEmpty(Body) || string.IsNullOrEmpty(Document) ||
            Sections.Any(s => s.sketch_id == null || s.host_solid_id != Body || s.document_id != Document) ||
            Sections.Select(s => s.profile_id).Distinct().Count() != Sections.Length) return null;
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, Wire.Json)));
    }

    internal void CheckRequest(string? token, string operation, string[] desired, bool pathChange, int? rail)
    {
        if (Token() is not { } current || !current.Equals(token, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("PRECONDITION_FAILED", "Refresh the open free-ended guided loft and supply parameters.loft_token as expected_loft_token.");
        if (!Operation.Equals(operation, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("INVALID_ARGUMENT", "Keep the current join or cut operation when editing a guided loft.");
        var positions = Sections.ToDictionary(s => s.profile_id!, s => s.index);
        if (desired.Length != Sections.Length || desired.Distinct().Count() != desired.Length ||
            desired.Where((id, index) => positions.TryGetValue(id, out var pos) && pos != index).Any())
            throw new DomainException("INVALID_ARGUMENT", "Substitute guided loft sections in their current slots. Keep the count and order of retained profiles.");
        if (pathChange && Mode != "WithCenterLine" ||
            rail.HasValue && (Mode != "WithRails" || rail.Value < 0 || rail.Value >= Rails.Length))
            throw new DomainException("INVALID_ARGUMENT", "Choose path_handle for WithCenterLine or an existing zero-based guide_index for WithRails.");
    }
}
