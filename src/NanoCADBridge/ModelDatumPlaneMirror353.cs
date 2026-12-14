using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using static NanoCADBridge.ProfileInsertionOrder;
using Multicad;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using Db = Teigha.DatabaseServices;

namespace NanoCADBridge;

// Additive selection of an actual document-owned datum for the established
// native feature-mirror path. Existing body/GCS selection is unchanged.
internal static class ModelDatumPlaneMirror353
{
    internal sealed record Binding(ModelDatumPlaneState353.Part Part, ModelDatumPlaneState353.Snapshot Datum, ProfileParent[] Parents);
    internal static Binding Resolve(string id, string token, Mc3dSolid body, ModifyArguments args, DocumentState state, Db.Transaction tx, Action cancel, ModelViewFollowers.Snapshot? followers = null)
    {
        var owner = ModelProfileDiscovery348.OwnerDocument(body, state); var plane = ModelDatumPlaneState353.Resolve(id, owner, cancel);
        var datum = ModelDatumPlaneState353.Capture(plane, body, state, tx, cancel); ModelDatumPlaneState353.MirrorAffinity(datum, body);
        ModelDatumPlaneState353.Need(datum.Token.Equals(token, StringComparison.OrdinalIgnoreCase), "PRECONDITION_FAILED", "The native datum geometry/definition/actual host/source/consumer state changed; refresh datum_plane_ids.");
        var part = ModelDatumPlaneState353.CapturePart(body, args, state, tx, cancel, observeMirrorStorage: true);
        return new(part with { Views = followers ?? part.Views }, datum, RetainedProfileParents(body, owner, part.Contents, part.Parameters, cancel));
    }
    internal static void PreWrite(Binding before, ModifyArguments args, DocumentState state, Action cancel)
    {
        using var tx = state.Document.Database.TransactionManager.StartTransaction(); var datum = ModelDatumPlaneState353.Capture(before.Datum.Plane, before.Part.Body, state, tx, cancel);
        var current = ModelDatumPlaneState353.CapturePart(before.Part.Body, args, state, tx, cancel, observeMirrorStorage: true);
        ModelDatumPlaneState353.Need(before.Datum.Token == datum.Token && before.Part.Inventory.SetEquals(current.Inventory) &&
            ModelParameterSnapshot.Equivalent(before.Part.Parameters, current.Parameters) && before.Part.Metadata.GetRawText() == current.Metadata.GetRawText() && before.Part.Display.GetRawText() == current.Display.GetRawText(),
            "PRECONDITION_FAILED", "Native datum/part state changed immediately before the planned mirror insertion.");
    }
    static JsonElement Node(JsonElement value, bool drawing, Action cancel)
    {
        var node = JsonNode.Parse(value.GetRawText())!.AsObject();
        if (drawing)
        {
            string? previous = node["native_order_before_id"]?.GetValue<string>(); node.Remove("native_order_before_id");
            if (node["dependencies"] is JsonArray dependencies)
                for (int i = dependencies.Count - 1; i >= 0; i--) { cancel(); if (dependencies[i]!.GetValue<string>().Equals(previous, StringComparison.OrdinalIgnoreCase)) dependencies.RemoveAt(i); }
        }
        if (node["dependencies"] is JsonArray links) node["dependencies"] = JsonSerializer.SerializeToNode(links.Select(link => link!.GetValue<string>()).OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray(), Wire.Json);
        // Existing generated B-rep edge-marker policy: explicit profile, source,
        // plane, datum, driver IDs and the stored number of edges remain.
        if (node["parameters"] is JsonObject parameters && parameters["edge_ids"] is JsonArray edges) { parameters["edge_count"] = edges.Count; parameters.Remove("edge_ids"); }
        return Wire.Element(node);
    }
    static JsonElement CompareProfileToken(JsonElement old, JsonElement current, Dictionary<string, PairedOrder> order,
        ModelDatumPlaneState353.Part part, DocumentState state, Db.Transaction tx, Action cancel)
    {
        // A profile token hashes the whole profile, including its sketch's
        // assigned predecessor. Account for this one field only after proving
        // the exact order change. Never publish a reconstructed token.
        if (order.Count == 0 || !current.TryGetProperty("parameters", out var p) || p.ValueKind != JsonValueKind.Object ||
            !p.TryGetProperty("kind", out var kind) || !kind.ValueEquals("profile") ||
            !p.TryGetProperty("parent_sketch_id", out var parent) || parent.GetString() is not { } sketch ||
            !order.TryGetValue(sketch, out var change) || change.Previous != null ||
            !p.TryGetProperty("profile_editing", out var editing) || editing.ValueKind != JsonValueKind.Object ||
            !editing.TryGetProperty("profile_token", out var token) || token.ValueKind != JsonValueKind.String ||
            old.GetProperty("parameters").ValueKind != JsonValueKind.Object ||
            !old.GetProperty("parameters").TryGetProperty("profile_editing", out var prior) || prior.ValueKind != JsonValueKind.Object ||
            !prior.TryGetProperty("profile_token", out var previous) || previous.ValueKind != JsonValueKind.String ||
            previous.ValueEquals(token.GetString())) return current;
        var id = part.Contents.SingleOrDefault(value => current.GetProperty("mc_id").ValueEquals(value.ToString()));
        if (id.IsNull || id.GetObjectOfType<SketchProfile>() is not { } profile || profile.ID != id ||
            profile.ParentSketchID.ToString() != sketch || profile.HostSolidID != part.Body.ID) return current;
        var snapshot = ModelProfileRebindProfiles414.Capture(profile, part.Body, state, tx, cancel);
        if (!token.ValueEquals(snapshot.Token) || !snapshot.Stored.GetProperty("sketch_previous").ValueEquals(change.Current)) return current;
        var stored = JsonNode.Parse(snapshot.Stored.GetRawText())!.AsObject();
        stored["sketch_previous"] = McObjectId.Null.ToString();
        string original = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(stored, Wire.Json)));
        if (!previous.ValueEquals(original)) return current;
        var compared = JsonNode.Parse(current.GetRawText())!;
        compared["parameters"]!["profile_editing"]!["profile_token"] = original;
        return Wire.Element(compared);
    }
    static JsonElement Root(JsonElement metadata, string handle)
    {
        var node = JsonNode.Parse(metadata.GetRawText())!.AsObject();
        // Both observation formats identify the actual extension dictionary.
        // Keep the typed root owner, XData and reactor inventory intact.
        string? extension = (node["root"]?["extension_handle"] ?? node["extension"])?.GetValue<string>();
        if (node.ContainsKey("handle")) node["handle"] = "$CURRENT_BODY_REPRESENTATION";
        if (extension == null) return Wire.Element(node);
        // Only an actual owned dictionary's body-root back-reference can change
        // on native representation replacement. Arbitrary XData stays exact.
        if (node["owned"] is JsonArray owned)
            foreach (var value in owned)
                if (value?["common"] is JsonObject common && common["handle"]?.GetValue<string>() == extension && common["owner_handle"]?.GetValue<string>() == handle) common["owner_handle"] = "$CURRENT_BODY_REPRESENTATION";
        if (node["owned"] is JsonObject opaque && opaque["records"] is JsonArray records)
            foreach (var value in records)
                if (value is JsonObject record && record["handle"]?.GetValue<string>() == extension && record["owner"]?.GetValue<string>() == handle) record["owner"] = "$CURRENT_BODY_REPRESENTATION";
        return Wire.Element(node);
    }
    internal static ModelDatumPlaneRead353 Verify(Binding before, Mc3dSolid body, McObjectId feature, ModifyArguments args, DocumentState state, Db.Transaction tx, Action cancel)
    {
        var after = ModelDatumPlaneState353.CapturePart(body, args, state, tx, cancel, observeMirrorStorage: true); var datum = ModelDatumPlaneState353.Capture(before.Datum.Plane, body, state, tx, cancel);
        ModelDatumPlaneState353.VerifyMirror(before.Datum, datum, feature, cancel, after.Representation, state, tx);
        void Need(bool value, string message) => ModelDatumPlaneState353.Need(value, "MODEL_STATE_UNAVAILABLE", message);
        Need(before.Part.DrawingDocument == after.DrawingDocument && before.Part.OwnerDocument == after.OwnerDocument, "The retained mirror part's native document changed.");
        Need(body.LastPartItemID == (before.Part.Views.ViewIds.Length == 0 ? feature : before.Part.Views.LastHistoryItem) && feature.GetObjectOfType<HistoryItem>() is { } actualFeature &&
            actualFeature.HostSolidID == body.ID && actualFeature.Status.ToString() == "Ok" && !actualFeature.IsSuppressed && actualFeature.OrderObjBefore == before.Part.Views.LastModelItem,
            "The inserted mirror feature's actual health/host/predecessor/terminal changed.");
        var oldNodes = before.Part.Parameters.GetProperty("nodes").EnumerateArray().ToArray(); var nodes = after.Parameters.GetProperty("nodes").EnumerateArray().ToDictionary(node => node.GetProperty("mc_id").GetString()!, StringComparer.OrdinalIgnoreCase);
        var views = before.Part.Views.ViewIds.Select(id => id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var orders = VerifiedParentSketchOrders(body, before.Part.OwnerDocument, before.Part.Contents, before.Part.Parameters,
            before.Parents, nodes, cancel);
        foreach (var old in oldNodes)
        {
            cancel(); string id = old.GetProperty("mc_id").GetString()!; Need(nodes.TryGetValue(id, out var current), "An existing native history identity was lost during datum-based mirror insertion.");
            current = RetainedInsertionNode(current, orders);
            current = CompareProfileToken(old, current, orders, after, state, tx, cancel);
            Need(ModelParameterSnapshot.Equivalent(Node(old, views.Contains(id), cancel), Node(current, views.Contains(id), cancel)),
                "Native mirror insertion changed retained history parameters, order or explicit design links for " + id + ".");
        }
        Need(ModelParameterSnapshot.Equivalent(before.Part.Parameters.GetProperty("external_sources"), after.Parameters.GetProperty("external_sources")) &&
            ModelParameterSnapshot.Equivalent(before.Part.Parameters.GetProperty("native_source_ids"), after.Parameters.GetProperty("native_source_ids")), "Native mirror insertion changed retained source references/geometry.");
        var mirror = feature.GetObjectOfType<MirrorFeature>(); Need(mirror != null && mirror.HostSolidID == body.ID, "The native mirror feature identity/host is unavailable.");
        var allowed = (mirror!.GetAllDependent(false) ?? throw new DomainException("DEPENDENCY_INVENTORY_UNAVAILABLE", "Actual mirror consumers are unavailable.")).Select(id => id.ToString()).Append(feature.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < mirror.SourceItemsCount; i++) { cancel(); var id = mirror.GetSourceItemFeature(i); Need(!id.IsNull, "Native mirror source/subfeature inventory is unavailable."); allowed.Add(id.ToString()); }
        var variables = after.Parameters.GetProperty("variables").EnumerateArray().ToDictionary(value => value.GetProperty("mc_id").GetString()!, StringComparer.OrdinalIgnoreCase);
        foreach (var old in before.Part.Parameters.GetProperty("variables").EnumerateArray())
        {
            cancel(); string id = old.GetProperty("mc_id").GetString()!; Need(variables.TryGetValue(id, out var current), "Native mirror insertion lost an existing owning variable.");
            var a = JsonNode.Parse(old.GetRawText())!.AsObject(); var b = JsonNode.Parse(current.GetRawText())!.AsObject();
            var prior = a["downstream_objects"]!.AsArray().Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var actual = b["downstream_objects"]!.AsArray().Select(item => item!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Need(prior.IsSubsetOf(actual) && actual.Except(prior, StringComparer.OrdinalIgnoreCase).All(allowed.Contains), "Native mirror insertion lost or acquired an unrelated existing variable consumer.");
            a.Remove("downstream_objects"); b.Remove("downstream_objects"); Need(Wire.Element(a).GetRawText() == Wire.Element(b).GetRawText(), "Native mirror insertion changed an existing variable expression/value/name/owner/dependency.");
        }
        Need(before.Part.Display.GetRawText() == after.Display.GetRawText(), "Native mirror insertion changed retained body display.");
        var original = Root(before.Part.Metadata, before.Part.Representation.Handle.ToString());
        var updated = Root(after.Metadata, after.Representation.Handle.ToString());
        if (original.GetRawText() != updated.GetRawText())
        {
            // As for an inserted edge feature, require an exact reverse-owned
            // resident tree for the new feature. Keep unrelated metadata exact.
            var binding = ModelSketchConstraintMetadata379.Bind([feature], after.Representation, datum.Document,
                Multicad.DatabaseServices.McDocument.ActiveDocument, state, tx, cancel).Single();
            var proof = new ModelSketchBodyStorage364.Proof(binding.native_id, binding.owner_document_id,
                binding.raw_handle, binding.owner_path, binding.proved, binding.reason);
            string reason = binding.proved ? "typed_storage_unavailable" : binding.reason;
            if (!binding.proved || binding.raw_handle == null || !original.TryGetProperty("root", out _) ||
                !updated.TryGetProperty("root", out _) || !ModelSketchBodyStorage364.Retained(original, updated, [proof],
                    cancel, out reason, out _, newReactorTargets: [binding.raw_handle]))
                throw new DomainException("MODEL_STATE_UNAVAILABLE", "Mirror insertion changed retained body metadata. " + reason);
        }
        ModelViewFollowers.VerifyAfterInsertion(body, before.Part.Views, feature, cancel, refreshStandalone: true); return datum.Read;
    }
}
