using System.Text.Json;
using System.Text.Json.Nodes;
using Multicad;
using Multicad.DatabaseServices;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using static NanoCADBridge.ModelDatumPlaneState353;

namespace NanoCADBridge;

// A face-bound WorkPlane can remain document construction until a feature
// acquires it. Its face bindings are authoritative in either ownership state.
internal static class ModelParallelDatumGuard
{
    internal sealed record Witness(ModelParameterBody Body, McObjectId Id, McObjectId Host, McObjectId Driver,
        ModelParallelDatumRelation Relation, Dictionary<string, SketchPlaneSpec> Sketches);

    internal static Dictionary<McObjectId, Witness> Before(ModelParameterBody[] bodies, Action cancel)
    {
        var owner = bodies[0].Body.DbEntity.Document;
        var selected = bodies.ToDictionary(b => b.Body.ID);
        var result = new Dictionary<McObjectId, Witness>();
        foreach (var id in ModelProfileDiscovery348.Ids<WorkPlane>(owner, cancel))
        {
            cancel();
            var plane = id.GetObjectOfType<WorkPlane>();
            if (plane == null || plane.IsSuppressed || plane.IsBeyondEndOfPart ||
                !selected.TryGetValue(ModelParallelDatumState.SourceBody(plane), out var body)) continue;
            var relation = ModelParallelDatumState.Relation(plane, body.Body, cancel);
            if (relation == null) continue;
            Need(plane.ID == id && plane.DbEntity.Document?.ID == owner.ID && plane.Status.ToString() == "Ok" &&
                (plane.HostSolidID.IsNull || plane.HostSolidID == body.Body.ID && ModelInventoryBudget.History(body.Body, cancel).Contains(id)),
                "DATUM_HOST_MISMATCH", "A face-based datum lacks healthy native ownership in this part.");
            ModelDatumDependents411.RequireConsumerScope(plane, body.Body, owner, cancel);
            result.Add(id, new(body, id, plane.HostSolidID, plane.ParamVarID, relation, Sketches(plane, body, cancel)));
        }
        return result;
    }

    private static Dictionary<string, SketchPlaneSpec> Sketches(WorkPlane plane, ModelParameterBody body, Action cancel)
    {
        var result = new Dictionary<string, SketchPlaneSpec>(StringComparer.OrdinalIgnoreCase);
        using var position = plane.Position;
        var origin = position.Origin;
        var x = position.DirU;
        var y = position.DirV;
        var support = new SketchPlaneSpec(new(origin.X, origin.Y, origin.Z), new(x.X, x.Y, x.Z), new(y.X, y.Y, y.Z));
        var dependencies = plane.GetDependent();
        Need(dependencies != null, "DEPENDENCY_INVENTORY_UNAVAILABLE", "The dependent plane consumer inventory is unavailable.");
        foreach (var id in ModelInventoryBudget.History(body.Body, cancel).Concat(dependencies).Distinct())
        {
            cancel();
            var sketch = id.GetObjectOfType<PlanarSketch>();
            if (sketch == null || sketch.PlanarEntityID != plane.ID || sketch.IsSuppressed) continue;
            Need(sketch.ID == id && sketch.DbEntity.Document?.ID == plane.DbEntity.Document.ID &&
                (sketch.HostSolidID.IsNull || sketch.HostSolidID == body.Body.ID) && sketch.Status.ToString() == "Ok" && !sketch.IsBeyondEndOfPart,
                "SKETCH_OWNERSHIP_MISMATCH", "The dependent sketch no longer belongs to this part or its document.");
            var frame = ModelSketchSupportState396.Frame(sketch);
            Need(ModelSketchSupportState396.SamePhysical(frame, support), "SKETCH_FRAME_UNAVAILABLE",
                "The supported sketch does not lie on the actual dependent plane.");
            result.Add(Key(id), frame);
        }
        return result;
    }

    private static JsonElement LocalContour(JsonElement contour, SketchPlaneSpec frame, Action cancel)
    {
        var local = JsonNode.Parse(ModelDatumDependents411.Local(contour, frame, cancel).GetRawText())!.AsObject();
        if (local["frame"] is JsonObject stored && stored["origin_wcs"] is JsonArray origin)
        {
            // Profile observations also carry the sketch's WCS frame. Express
            // this point in the same local frame as the boundary coordinates.
            origin[0] = origin[0]!.GetValue<double>() - frame.Origin.X;
            origin[1] = origin[1]!.GetValue<double>() - frame.Origin.Y;
            origin[2] = origin[2]!.GetValue<double>() - frame.Origin.Z;
        }
        return Wire.Element(local);
    }

    internal static JsonElement Verify(Witness before, JsonElement expected, JsonElement after,
        IReadOnlyDictionary<string, double> values, Action cancel)
    {
        var owner = before.Body.Body.DbEntity.Document;
        var plane = Resolve(Key(before.Id), owner, cancel);
        var current = ModelParallelDatumState.Relation(plane, before.Body.Body, cancel);
        Need(current != null && current.kind == before.Relation.kind && current.face_id == before.Relation.face_id &&
            current.second_face_id == before.Relation.second_face_id && plane.ParamVarID == before.Driver &&
            plane.HostSolidID == before.Host && plane.Status.ToString() == "Ok" && !plane.IsSuppressed && !plane.IsBeyondEndOfPart,
            "DATUM_DEFINITION_CHANGED", "A rebuilt plane lost its native face binding, owner, driver, mode or health.");
        if (current.kind == "face_offset")
        {
            double distance = before.Relation.signed_offset;
            if (!before.Driver.IsNull && values.TryGetValue(Key(before.Driver), out double target))
                distance += target - ModelParameterSnapshot.Variable(before.Body.Before, Key(before.Driver)).GetProperty("value").GetDouble();
            ModelParallelDatumGeometry.VerifyDistance(current.signed_offset, distance);
        }
        ModelDatumDependents411.RequireConsumerScope(plane, before.Body.Body, owner, cancel);
        var frames = Sketches(plane, before.Body, cancel);
        Need(frames.Count == before.Sketches.Count && before.Sketches.Keys.All(frames.ContainsKey),
            "SUPPORT_DEPENDENCY_CHANGED", "The rebuilt datum's native sketch support identities changed.");
        if (frames.Count == 0) return expected;

        // Keep the original profile and every reference. A translated contour
        // may acquire a fresh token only after its local boundary matches.
        var original = JsonNode.Parse(expected.GetRawText())!.AsObject();
        var observed = after.GetProperty("nodes").EnumerateArray().ToDictionary(row => row.GetProperty("mc_id").GetString()!);
        foreach (var node in original["nodes"]!.AsArray())
        {
            cancel();
            if (node!["parameters"] is not JsonObject p || p["kind"]?.GetValue<string>() != "profile" ||
                p["parent_sketch_id"]?.GetValue<string>() is not string sketch || !frames.TryGetValue(sketch, out var frame) ||
                !observed.TryGetValue(node["mc_id"]!.GetValue<string>(), out var item)) continue;
            var actual = item.GetProperty("parameters");
            if (p["contour_geometry"] is not JsonObject contour || contour["geometry_details_complete"]?.GetValue<bool>() != true ||
                !actual.TryGetProperty("contour_geometry", out var changed) || !actual.TryGetProperty("plane", out var position) ||
                p["plane"] is not JsonObject initial) continue;
            var prior = before.Sketches[sketch];
            if (!ModelParameterSnapshot.Equivalent(LocalContour(Wire.Element(contour), prior, cancel),
                LocalContour(changed, frame, cancel))) continue;
            // A pure change of plane position keeps both original axes.
            if (prior.XAxis != frame.XAxis || prior.YAxis != frame.YAxis) continue;
            var coordinates = position.GetProperty("origin_wcs");
            var shift = new[] { frame.Origin.X - prior.Origin.X, frame.Origin.Y - prior.Origin.Y, frame.Origin.Z - prior.Origin.Z };
            Need(Enumerable.Range(0, 3).All(i => ModelParameterSnapshot.Near(
                initial["origin_wcs"]![i]!.GetValue<double>() + shift[i], coordinates[i].GetDouble())),
                "SKETCH_FRAME_UNAVAILABLE", "A profile did not follow the translation of its native sketch.");
            initial["origin_wcs"] = JsonNode.Parse(coordinates.GetRawText());
            p["contour_geometry"] = JsonNode.Parse(changed.GetRawText());
            if (p["profile_editing"] is JsonObject edit && edit["profile_token"] != null &&
                actual.GetProperty("profile_editing").TryGetProperty("profile_token", out var token))
                edit["profile_token"] = token.GetString();
        }
        return Wire.Element(original);
    }
}
