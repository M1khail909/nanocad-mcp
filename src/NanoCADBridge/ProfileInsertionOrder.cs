using System.Text.Json;
using System.Text.Json.Nodes;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.Mc3D;
using NanoCAD.Contracts;

namespace NanoCADBridge;

// Shared proof of a paired, local change in assigned order. See the SDK
// 3DCore.h getOrderObjBefore declaration and the current owner checks below.
internal static class ProfileInsertionOrder
{
    static string Key(McObjectId id) => id.ToString();
    internal sealed record ProfileParent(string Feature, string Kind, string Profile, string Sketch);
    internal sealed record PairedOrder(string Current, string? Previous);
    static (HistoryItem? Feature, McObjectId Profile, string? Kind) ProfileParentFeature(McObjectId id)
    {
        var extrusion = id.GetObjectOfType<ExtrudeFeature>();
        if (extrusion != null) return (extrusion, extrusion.ProfileID, "extrusion");
        var sweep = id.GetObjectOfType<ExtrudeAlongPathFeature>();
        return sweep == null ? (null, McObjectId.Null, null) : (sweep, sweep.ProfileID, "sweep");
    }
    internal static ProfileParent[] RetainedProfileParents(Mc3dSolid body, McDocument owner, McObjectId[] contents, JsonElement before, Action cancel)
    {
        var nodes = before.GetProperty("nodes").EnumerateArray().ToDictionary(node => node.GetProperty("mc_id").GetString()!, StringComparer.OrdinalIgnoreCase);
        var result = new List<ProfileParent>();
        foreach (var id in contents)
        {
            cancel(); var (feature, profileId, kind) = ProfileParentFeature(id); if (feature == null) continue;
            if (!nodes.TryGetValue(Key(id), out var saved) || saved.GetProperty("parameters").ValueKind != JsonValueKind.Object ||
                saved.GetProperty("parameters").GetProperty("kind").GetString() != kind || saved.GetProperty("parameters").GetProperty("profile_id").GetString() != Key(profileId)) continue;
            var profile = profileId.GetObjectOfType<SketchProfile>(); if (profile == null || profile.ID != profileId) continue;
            var sketch = profile.ParentSketchID.GetObjectOfType<PlanarSketch>(); if (sketch == null || sketch.ID != profile.ParentSketchID) continue;
            var sd = feature.DbEntity.Document; var pd = profile.DbEntity.Document; var kd = sketch.DbEntity.Document;
            if (feature.ID != id || feature.HostSolidID != body.ID || profile.HostSolidID != body.ID || sketch.HostSolidID != body.ID ||
                sd == null || pd == null || kd == null || sd.ID != owner.ID || pd.ID != owner.ID || kd.ID != owner.ID ||
                !nodes.ContainsKey(Key(profile.ID)) || !nodes.ContainsKey(Key(sketch.ID))) continue;
            result.Add(new(Key(id), kind!, Key(profile.ID), Key(sketch.ID)));
        }
        return result.ToArray();
    }
    static bool OrderMirrors(JsonElement node, string? expected)
    {
        if (node.GetProperty("native_order_before_id").GetString() != expected) return false;
        return node.GetProperty("parameters").ValueKind != JsonValueKind.Object ||
            !node.GetProperty("parameters").TryGetProperty("native_order_before_id", out var mirror) || mirror.GetString() == expected;
    }
    internal static Dictionary<string, PairedOrder> VerifiedParentSketchOrders(Mc3dSolid body, string modelDocument,
        McObjectId[] contents, JsonElement before, ProfileParent[] parents, Dictionary<string, JsonElement> current, Action cancel)
    {
        var orders = new Dictionary<string, PairedOrder>(StringComparer.OrdinalIgnoreCase);
        // An insertion with SetOrderObjBefore may materialize the EXISTING
        // retained extrusion/sweep's own sketch into its assigned order chain.
        // SDK getOrderObjBefore exposes assigned edges, not all dependencies.
        // Admit only the paired oldPrev→ownSketch→sameOldFeature splice, retaining
        // every old relative ordering edge and the separately checked new
        // feature predecessor/terminal. No arbitrary predecessor is removed.
        if (parents.Length == 0) return orders;
        var previous = before.GetProperty("nodes").EnumerateArray().ToDictionary(node => node.GetProperty("mc_id").GetString()!, StringComparer.OrdinalIgnoreCase);
        foreach (var parent in parents)
        {
            cancel(); if (!previous.TryGetValue(parent.Feature, out var oldFeature) || !previous.TryGetValue(parent.Sketch, out var oldSketch) ||
                !current.TryGetValue(parent.Feature, out var newFeature) || !current.TryGetValue(parent.Sketch, out var newSketch)) continue;
            string? oldBefore = oldFeature.GetProperty("native_order_before_id").GetString();
            if (oldBefore == null || !previous.ContainsKey(oldBefore) || oldBefore == parent.Feature || oldBefore == parent.Sketch ||
                !OrderMirrors(oldFeature, oldBefore) || !OrderMirrors(oldSketch, null) ||
                !OrderMirrors(newFeature, parent.Sketch) || !OrderMirrors(newSketch, oldBefore)) continue;
            var identity = contents.Single(id => Key(id) == parent.Feature); var (feature, profileId, kind) = ProfileParentFeature(identity);
            if (feature == null || feature.ID != identity || feature.HostSolidID != body.ID || kind != parent.Kind || Key(profileId) != parent.Profile) continue;
            var profile = profileId.GetObjectOfType<SketchProfile>(); if (profile == null || Key(profile.ID) != parent.Profile || Key(profile.ParentSketchID) != parent.Sketch) continue;
            var sketch = profile.ParentSketchID.GetObjectOfType<PlanarSketch>(); if (sketch == null || Key(sketch.ID) != parent.Sketch) continue;
            var sd = feature.DbEntity.Document; var pd = profile.DbEntity.Document; var kd = sketch.DbEntity.Document;
            if (profile.HostSolidID != body.ID || sketch.HostSolidID != body.ID || sd == null || pd == null || kd == null ||
                Key(sd.ID) != modelDocument || Key(pd.ID) != modelDocument || Key(kd.ID) != modelDocument ||
                orders.ContainsKey(parent.Feature) || orders.ContainsKey(parent.Sketch)) continue;
            orders.Add(parent.Feature, new(parent.Sketch, oldBefore)); orders.Add(parent.Sketch, new(oldBefore, null));
        }
        return orders;
    }
    internal static JsonElement RetainedInsertionNode(JsonElement current, Dictionary<string, PairedOrder> orders)
    {
        string id = current.GetProperty("mc_id").GetString()!; if (!orders.TryGetValue(id, out var order) || !OrderMirrors(current, order.Current)) return current;
        var copy = JsonNode.Parse(current.GetRawText())!.AsObject(); copy["native_order_before_id"] = order.Previous;
        if (copy["parameters"] is JsonObject parameters && parameters.ContainsKey("native_order_before_id")) parameters["native_order_before_id"] = order.Previous;
        return Wire.Element(copy);
    }
}
