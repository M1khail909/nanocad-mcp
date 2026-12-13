using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoCAD.Contracts;

// DXF1005 handles and DXF1001 applications use actual native correspondence.
// Same-looking DXF1000 text is literal data, never a cross-database alias.
public static class LibraryBlockMetadataReferences
{
    // Only the caller's verified database-local role IDs may enter this
    // separate table. In particular these pairs are never IdMapping rows.
    public static IReadOnlyDictionary<string, string> BuiltInMaterialPairs(
        (string ByLayer, string ByBlock, string Global) source,
        (string ByLayer, string ByBlock, string Global) target)
    {
        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Pair(string from, string to)
        {
            string destination = Validation.NormalizeHandle(to);
            if (!pairs.TryAdd(Validation.NormalizeHandle(from), destination) || !destinations.Add(destination))
                throw new DomainException("NATIVE_BLOCK_LIBRARY_MISMATCH", "The native database material roles are not distinct.");
        }
        Pair(source.ByLayer, target.ByLayer);
        Pair(source.ByBlock, target.ByBlock);
        Pair(source.Global, target.Global);
        return pairs;
    }

    public static string MapCloneMember(string member, string sourceHandle, bool metadata,
        IReadOnlyDictionary<string, string> ids, IReadOnlyDictionary<string, string>? builtInMaterials = null)
    {
        bool mapped = ids.TryGetValue(sourceHandle, out var target);
        if (!metadata && member == "material" && builtInMaterials != null && builtInMaterials.TryGetValue(sourceHandle, out var role))
        {
            if (mapped && !string.Equals(target, role, StringComparison.OrdinalIgnoreCase))
                throw new DomainException("NATIVE_BLOCK_LIBRARY_MISMATCH", "A native clone mapping conflicts with the actual database material role.",
                    false, new { member, source_handle = sourceHandle, mapped_handle = target, role_handle = role });
            return role;
        }
        if (mapped) return target!;
        throw new DomainException("NATIVE_BLOCK_LIBRARY_MISMATCH", "The native clone omitted a referenced source identifier mapping.", false,
            new { member, source_handle = sourceHandle, metadata });
    }

    // Native map rows outside the consumed graph cannot authorize later ID,
    // handle or application-name translations. Classification stays with the
    // native owner/table checks; this only removes the proved auxiliary pair.
    public static void ExcludeAuxiliaryCorrespondence<TKey>(IDictionary<TKey, TKey> identifiers,
        IDictionary<string, string> handles, IDictionary<string, string> applications,
        TKey sourceId, string sourceHandle, string? sourceApplication = null) where TKey : notnull
    {
        string handle = Validation.NormalizeHandle(sourceHandle);
        identifiers.Remove(sourceId); handles.Remove(handle);
        if (sourceApplication != null) applications.Remove(sourceApplication);
    }
    public static JsonElement MapApplicationReference(JsonElement record, IReadOnlyDictionary<string, string> applications)
    {
        if (record.ValueKind != JsonValueKind.Object || !record.TryGetProperty("code", out var code) ||
            code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out int group) || group != 1001 ||
            !record.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String) return record.Clone();
        string source = value.GetString()!;
        if (!applications.TryGetValue(source, out var target))
            throw new DomainException("NATIVE_BLOCK_LIBRARY_MISMATCH", "A native XData application mapping is unavailable.", false,
                new { code = 1001, source_application = source });
        var result = JsonNode.Parse(record.GetRawText())!.AsObject(); result["value"] = target;
        return Wire.Element(result);
    }
    public static string? HandleReference(JsonElement record)
    {
        if (record.ValueKind != JsonValueKind.Object || !record.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.Number || !code.TryGetInt32(out int group) || group != 1005) return null;
        string? text = null;
        if (record.TryGetProperty("value", out var value))
        {
            if (value.ValueKind == JsonValueKind.String) text = value.GetString();
            else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("native_type", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "Handle" &&
                value.TryGetProperty("handle", out var handle) && handle.ValueKind == JsonValueKind.String) text = handle.GetString();
        }
        if (text == null || text.Length is 0 or > 16 || text.Any(character => !Uri.IsHexDigit(character)) || !ulong.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong bits))
            throw new DomainException("UNSUPPORTED_BLOCK_LIBRARY", "DXF1005 requires the actual hexadecimal native string/Handle representation.", false, new { code = 1005 });
        return bits.ToString("X", CultureInfo.InvariantCulture);
    }
    public static JsonElement MapHandleReference(JsonElement record, IReadOnlyDictionary<string, string>? mapping = null)
    {
        string? source = HandleReference(record); if (source == null) return record.Clone();
        string target = source;
        if (source != "0" && mapping != null && !mapping.TryGetValue(source, out target!))
            throw new DomainException("NATIVE_BLOCK_LIBRARY_MISMATCH", "A DXF1005 source handle has no actual native clone correspondence.", false, new { code = 1005, source_handle = source });
        var result = JsonNode.Parse(record.GetRawText())!.AsObject();
        if (result["value"] is JsonObject native) native["handle"] = target; else result["value"] = target;
        return Wire.Element(result);
    }
}
