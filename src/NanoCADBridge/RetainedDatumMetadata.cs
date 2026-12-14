using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoCADBridge;

internal static class RetainedDatumMetadata
{
    // The caller first proves the inserted native mirror's resident handle and
    // owner chain. Compare every other property, record and link exactly.
    internal static bool Matches(JsonElement before, JsonElement after, string? newMirrorHandle)
    {
        if (before.GetRawText() == after.GetRawText()) return true;
        if (string.IsNullOrEmpty(newMirrorHandle) ||
            !before.TryGetProperty("metadata", out var metadata) ||
            !metadata.TryGetProperty("reactors", out var retained) || retained.ValueKind != JsonValueKind.Array ||
            retained.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.String || value.ValueEquals(newMirrorHandle)))
            return false;
        var current = JsonNode.Parse(after.GetRawText())!;
        if (current["metadata"]?["reactors"] is not JsonArray links || links.Count != retained.GetArrayLength() + 1)
            return false;
        var added = links.FirstOrDefault(link => link is JsonValue id && id.TryGetValue<string>(out var handle) && handle == newMirrorHandle);
        if (added == null || !links.Remove(added)) return false;
        return current.ToJsonString() == JsonNode.Parse(before.GetRawText())!.ToJsonString();
    }
}
