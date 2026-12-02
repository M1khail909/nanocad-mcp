using System.Text.Json;
using System.Text.Json.Nodes;
using Multicad;
using Multicad.Mc3D;
using NanoCAD.Contracts;
using Teigha.Geometry;

namespace NanoCADBridge;

// Prove the motion of a blind Fixed hole carried on the translating end
// plane of a one-sided distance extrusion. Coordinates qualify measured
// motion only after the stored face, its key and its native creator resolve.
internal static class ModelFixedHoleMotion
{
    internal sealed record ProfileSupport(McObjectId Profile, McObjectId Sketch, SketchPlaneSpec Plane);
    internal sealed record Witness(ModelFixedHoleImpact.Support Support, ProfileSupport Profile,
        Vector3d Travel, double NewDistance);

    private static Dictionary<string, JsonElement> Parameters(JsonElement snapshot) =>
        snapshot.GetProperty("nodes").EnumerateArray().ToDictionary(n => n.GetProperty("mc_id").GetString()!,
            n => n.GetProperty("parameters"), StringComparer.OrdinalIgnoreCase);

    private static ProfileSupport? ProfilePlane(Mc3dSolid body, string creator, HashSet<McObjectId> members)
    {
        try
        {
            var id = new McObjectId(Guid.Parse(creator));
            var extrusion = id.GetObjectOfType<ExtrudeFeature>();
            if (extrusion == null || extrusion.ID != id || extrusion.HostSolidID != body.ID) return null;
            var profileId = extrusion.ProfileID;
            if (!members.Contains(profileId) || profileId.GetObjectOfType<SketchProfile>() is not { } profile ||
                profile.ID != profileId || profile.HostSolidID != body.ID) return null;
            var sketchId = profile.ParentSketchID;
            if (!members.Contains(sketchId) || sketchId.GetObjectOfType<PlanarSketch>() is not { } sketch ||
                sketch.ID != sketchId || sketch.HostSolidID != body.ID) return null;
            return new(profileId, sketchId, ModelSketchSupportState396.Frame(sketch));
        }
        catch (Exception e) when (ModelVariableImpact.MissingNativeRead(e) || e is DomainException { Error.code: "SKETCH_FRAME_UNAVAILABLE" })
        { return null; }
    }
    private static Vector3d Vector(double[] point) => new(point[0], point[1], point[2]);
    private static Vector3d Vector(Point3 point) => new(point.X, point.Y, point.Z);
    private static bool SamePlane(SketchPlaneSpec a, SketchPlaneSpec b) =>
        (Vector(a.Origin) - Vector(b.Origin)).Length <= 1e-7 && (Vector(a.XAxis) - Vector(b.XAxis)).Length <= 1e-8 &&
        (Vector(a.YAxis) - Vector(b.YAxis)).Length <= 1e-8;
    private static bool BlindFixed(JsonElement p) => p.ValueKind == JsonValueKind.Object &&
        p.TryGetProperty("kind", out var kind) && kind.GetString() == "hole" &&
        p.TryGetProperty("through", out var through) && through.ValueKind == JsonValueKind.False &&
        p.TryGetProperty("placement", out var placement) && placement.ValueKind == JsonValueKind.Object &&
        placement.TryGetProperty("placement_type", out var type) && type.GetString() == "Fixed";

    internal static List<Witness> Before(ModelParameterBody body, IReadOnlyDictionary<string, double> distances, Action cancel)
    {
        var result = new List<Witness>();
        if (distances.Count == 0) return result;
        var parameters = Parameters(body.Before);
        var blind = parameters.Where(p => BlindFixed(p.Value)).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (blind.Count == 0) return result;
        var members = ModelInventoryBudget.History(body.Body, cancel).ToHashSet();
        foreach (var hole in new ModelFixedHoleImpact(body.Body.ID, members, cancel).Supports)
        {
            cancel();
            if (hole.support_creator_feature_id is not { } creator || hole.support_ref_key == null ||
                hole.center is not { Length: 3 } center || hole.support_normal_wcs is not { Length: 3 } normal ||
                !distances.TryGetValue(creator, out double next) || !blind.Contains(hole.hole_feature_id) ||
                !parameters.TryGetValue(creator, out var extrusion) || extrusion.ValueKind != JsonValueKind.Object ||
                extrusion.GetProperty("kind").GetString() != "extrusion" || extrusion.GetProperty("extent").GetString() != "Dist" ||
                extrusion.GetProperty("direction").GetString() is not ("Positive" or "Negative") ||
                ProfilePlane(body.Body, creator, members) is not { } profile ||
                extrusion.GetProperty("profile_id").GetString() != profile.Profile.ToString()) continue;
            var axis = Vector(DrawingWorkplane.Normal(profile.Plane));
            var origin = Vector(profile.Plane.Origin);
            var direction = extrusion.GetProperty("direction").GetString() == "Negative" ? -axis : axis;
            double distance = extrusion.GetProperty("distance").GetDouble();
            if (!double.IsFinite(distance) || distance <= 0 || next <= 0 || Math.Abs(Vector(normal).Length - 1) > 1e-8 ||
                Math.Abs(Math.Abs(Vector(normal).DotProduct(direction)) - 1) > 1e-8 ||
                Math.Abs((Vector(center) - origin).DotProduct(direction) - distance) > 1e-7) continue;
            result.Add(new(hole, profile, direction * (next - distance), next));
        }
        return result;
    }

    internal static JsonElement Expected(Mc3dSolid body, JsonElement expected, JsonElement after,
        IReadOnlyList<Witness> witnesses, Action cancel)
    {
        var members = ModelInventoryBudget.History(body, cancel).ToHashSet();
        var current = new ModelFixedHoleImpact(body.ID, members, cancel)
            .Supports.ToDictionary(h => h.hole_feature_id, StringComparer.OrdinalIgnoreCase);
        var parameters = Parameters(after);
        var root = JsonNode.Parse(expected.GetRawText())!.AsObject();
        var nodes = root["nodes"]!.AsArray().ToDictionary(n => n!["mc_id"]!.GetValue<string>(), StringComparer.OrdinalIgnoreCase);
        foreach (var witness in witnesses)
        {
            cancel();
            var old = witness.Support;
            string id = old.hole_feature_id;
            var predicted = Vector(old.center!) + witness.Travel;
            if (!current.TryGetValue(id, out var hole) || hole.support_ref_key != old.support_ref_key ||
                hole.support_face_id != old.support_face_id || hole.support_creator_feature_id != old.support_creator_feature_id ||
                hole.center is not { Length: 3 } center || hole.support_normal_wcs is not { Length: 3 } normal ||
                (Vector(normal) - Vector(old.support_normal_wcs!)).Length > 1e-7 ||
                ProfilePlane(body, old.support_creator_feature_id!, members) is not { } profile ||
                witness.Profile.Profile != profile.Profile || witness.Profile.Sketch != profile.Sketch || !SamePlane(witness.Profile.Plane, profile.Plane) ||
                !parameters.TryGetValue(old.support_creator_feature_id!, out var extrusion) ||
                extrusion.ValueKind != JsonValueKind.Object || extrusion.GetProperty("profile_id").GetString() != profile.Profile.ToString() ||
                !ModelParameterSnapshot.Near(extrusion.GetProperty("distance").GetDouble(), witness.NewDistance) ||
                (Vector(center) - predicted).Length > 1e-7)
                throw new DomainException("MODEL_STATE_UNAVAILABLE",
                    "The Fixed hole lost its verified extrusion support or failed to follow its expected axial travel.", false,
                    new { feature_id = id, support_face_id = old.support_face_id, support_creator_feature_id = old.support_creator_feature_id });
            // Only this proven center may change. The regular guard still
            // compares the hole's other design parameters and dependencies.
            nodes[id]!["parameters"]!["placement"]!["center"] = JsonSerializer.SerializeToNode(new[] { predicted.X, predicted.Y, predicted.Z });
        }
        return Wire.Element(root);
    }
}
