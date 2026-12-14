using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCAD.Contracts;

namespace NanoCADBridge;

internal static class RetainedHistoryChecks
{
    internal sealed record ResidentSketch(string Sketch, string Body, string Document, string Owner, string Handle, string Space, string Type);

    // An independently resident sketch can acquire its first association
    // manager on adding a dimensional relation. Match the exact same raw
    // sketch on both sides, never an arbitrary member of the drawing.
    internal static bool NewSketchManager(ResidentSketch witness, JsonObject prior, JsonObject current,
        string managerScope, Action cancel, out string reason)
    {
        reason = "sketch_root_identity";
        if (prior["root"] is not JsonObject a || current["root"] is not JsonObject b ||
            a["type"]?.GetValue<string>() != witness.Type || b["type"]?.GetValue<string>() != witness.Type ||
            a["owner_handle"]?.GetValue<string>() != witness.Space || b["owner_handle"]?.GetValue<string>() != witness.Space) return false;
        reason = "sketch_first_extension";
        if (prior["owned"] is not JsonArray { Count: 0 } || !a.ContainsKey("extension_handle") || a["extension_handle"] != null ||
            b["extension_handle"]?.GetValue<string>() is not string extension || extension == witness.Handle ||
            current["owned"] is not JsonArray records || records.Count < 2) return false;
        var managers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        JsonArray? members = null;
        foreach (var record in records)
        {
            cancel();
            reason = "new_sketch_record_identity_or_application_data";
            if (record is not JsonObject item || item["common"] is not JsonObject common ||
                common["handle"]?.GetValue<string>() is not string id || id == witness.Handle ||
                common["xdata"] != null || common["extension_handle"] != null ||
                common["reactors"] is not JsonArray reactors) return false;
            var type = common["runtime_type"]?.GetValue<string>();
            var owner = common["owner_handle"]?.GetValue<string>();
            if (id == extension)
            {
                reason = "sketch_dictionary_identity_or_reactors";
                if (reactors.Count != 0 || members != null || owner != witness.Handle || type != "Teigha.DatabaseServices.DBDictionary" ||
                    item.Count != 3 || !item.ContainsKey("dictionary_hard_owned") || item["entries"] is not JsonArray entries) return false;
                members = entries;
                continue;
            }
            reason = "sketch_manager_identity_or_classification";
            if (owner != extension || type != "Teigha.DatabaseServices.AssocManager" || !managers.Add(id) ||
                item.Count != 2 || item["assoc_manager_observation"] is not JsonObject observed ||
                observed["adapter"]?.GetValue<string>() != "resident_assoc_manager_anchor356" ||
                observed["private_state_complete"]?.GetValue<bool>() != false ||
                observed["observation_scope"]?.GetValue<string>() != managerScope) return false;
            // A first radial dimension can register both the owning dictionary
            // and the exact resident sketch on its new manager. Require every
            // nonempty set to include the dictionary and prove its reverse
            // entry below. The sketch alone cannot establish ownership.
            reason = "sketch_manager_foreign_or_duplicate_reactor";
            if (reactors.Count != 0)
            {
                var links = reactors.Select(link => link?.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
                if (links.Count != reactors.Count || !links.Remove(extension) ||
                    (links.Count > 0 && !links.SetEquals(new[] { witness.Handle }))) return false;
            }
        }
        reason = "sketch_manager_entry_count";
        if (members == null || members.Count != managers.Count) return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in members)
        {
            cancel();
            reason = "sketch_manager_reverse_dictionary_entry";
            if (entry?["owned"]?.GetValue<bool>() != true || entry["owner_handle"]?.GetValue<string>() != extension ||
                entry["runtime_type"]?.GetValue<string>() != "Teigha.DatabaseServices.AssocManager" ||
                entry["name"]?.GetValue<string>() is not string name || !names.Add(name) ||
                entry["handle"]?.GetValue<string>() is not string id || !managers.Remove(id)) return false;
        }
        var root = JsonNode.Parse(b.ToJsonString())!.AsObject();
        root["extension_handle"] = null;
        if (managers.Count != 0) return false;
        if (root.ToJsonString() != a.ToJsonString())
        {
            var field = a.Select(p => p.Key).Concat(root.Select(p => p.Key)).FirstOrDefault(key =>
                a.ContainsKey(key) != root.ContainsKey(key) || a[key]?.ToJsonString() != root[key]?.ToJsonString());
            reason = "sketch_retained_root_" + (field ?? "record_order");
            return false;
        }
        reason = "verified_first_local_manager";
        return true;
    }

    // An outside-editor descriptor can still hold an older numeric literal
    // after an already-verified variable edit. Do not reconcile a formula,
    // another host or an unverified measurement with the owner's value.
    internal static bool RefreshRadius(JsonObject row, JsonElement variable, string sketch, string member,
        double radius, double? parameter, Func<double, double, bool> near)
    {
        static bool Literal(string? text, double value) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture,
            out double scalar) && double.IsFinite(scalar) && scalar > 0 && scalar == value;
        string? Field(string key) => variable.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (row["type"]?.GetValue<string>() != "DimRadial" || row["geometrical"]?.GetValue<bool>() != false ||
            row["dimensional"]?.GetValue<bool>() != true || row["dimension"] != null || row["second"] != null ||
            row["third"] != null || row["first"] is not JsonObject first || first["subentity_id"] != null ||
            first["object_id"]?.GetValue<string>() != member || row["id"]?.GetValue<string>() is not string relation ||
            row["variable"]?.GetValue<string>() is not string id || Field("mc_id") != id || Field("constraint_id") != relation ||
            Field("type") != "Dim2DConstraint" || Field("control_kind") != "radius" || Field("owner_kind") != "sketch_dimension" ||
            Field("sketch_id") != sketch || Field("host_object_id") != sketch || Field("name") != row["name"]?.GetValue<string>() ||
            !variable.GetProperty("value_available").GetBoolean() || variable.GetProperty("value").ValueKind != JsonValueKind.Number ||
            row["value"] is not JsonValue old || !old.TryGetValue<double>(out double descriptor) ||
            !Literal(row["expression"]?.GetValue<string>(), descriptor)) return false;
        double actual = variable.GetProperty("value").GetDouble();
        if (!Literal(Field("expression"), actual) || !near(actual, radius) || parameter.HasValue && !near(actual, parameter.Value)) return false;
        if (actual == descriptor) return false;
        row["value"] = actual;
        row["expression"] = Field("expression");
        return true;
    }

    internal static object Fingerprint(IEnumerable<(long Handle, bool Anchor)> objects, bool expectNewAnchor)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> bytes = stackalloc byte[8];
        long count = 0;
        bool skipped = false;
        foreach (var item in objects)
        {
            if (item.Anchor)
            {
                if (skipped || !expectNewAnchor)
                    throw new DomainException("OBJECT_IDENTITY_MISMATCH", "Unexpected or duplicate rotation anchor representation.");
                skipped = true;
                continue;
            }
            BinaryPrimitives.WriteInt64LittleEndian(bytes, item.Handle);
            hash.AppendData(bytes);
            count++;
        }
        if (expectNewAnchor && !skipped) throw new DomainException("OBJECT_IDENTITY_MISMATCH", "Missing rotation anchor representation.");
        return new { count, sha256 = Convert.ToHexString(hash.GetHashAndReset()) };
    }

    // A center subentity can be regenerated in the editor. The caller
    // supplies the exact corresponding bound whole-circle member ID.
    // Preserve the actual selector in the local transfer receipt.
    internal static bool FixedCenter(JsonObject row, string member)
    {
        if (row["type"]?.GetValue<string>() != "GeomFix" || row["geometrical"]?.GetValue<bool>() != true ||
            row["dimensional"]?.GetValue<bool>() != false || row["second"] != null || row["third"] != null ||
            row["variable"] != null || row["dimension"] != null || row["first"] is not JsonObject first ||
            first["subentity_type"]?.GetValue<string>() != "Center" ||
            !string.Equals(first["object_id"]?.GetValue<string>(), member, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(first["subentity_id"]?.GetValue<string>(), out var id) || id == Guid.Empty ||
            first["point"] is not JsonArray point || point.Count != 3) return false;
        return point.All(value => value is JsonValue number && number.TryGetValue<double>(out var v) && double.IsFinite(v));
    }

    // Each invocation receives one side only. Retirements are removed from
    // the old inventory and acquisitions from the new one. Keep multiplicity
    // and reject an unrelated edge, even on the same sketch or profile.
    internal static JsonElement ProfileNode(JsonElement source, string sketch, string profile,
        IReadOnlySet<string> changed, Action cancel)
    {
        var node = JsonNode.Parse(source.GetRawText())!.AsObject();
        string id = node["mc_id"]!.GetValue<string>();
        bool selected = id.Equals(sketch, StringComparison.OrdinalIgnoreCase) || id.Equals(profile, StringComparison.OrdinalIgnoreCase);
        void Keep(JsonObject owner, string field, bool allow)
        {
            if (owner[field] is not JsonArray edges) return;
            var kept = new List<string>();
            var skipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var edge in edges)
            {
                cancel();
                string key = edge!.GetValue<string>();
                if (!allow || !changed.Contains(key) || !skipped.Add(key)) kept.Add(key);
            }
            kept.Sort(StringComparer.OrdinalIgnoreCase);
            owner[field] = JsonSerializer.SerializeToNode(kept, Wire.Json);
        }
        // 3DCore.h GetDependsOn reports either actual objects or their
        // subentity owners. Both inventories must agree independently.
        Keep(node, "dependencies", selected);
        Keep(node, "stable_dependencies", selected);
        if (node["parameters"] is JsonObject parameters)
        {
            if (parameters["edge_ids"] is JsonArray edges)
            {
                parameters["edge_count"] = edges.Count;
                parameters.Remove("edge_ids");
            }
            if (parameters["kind"]?.GetValue<string>() == "projected_source")
                Keep(parameters, "projection_ids", true);
        }
        return Wire.Element(node);
    }

    internal enum SectionOperation { Base, Replace, Append, Remove }
    internal sealed record SectionEdit<T>(SectionOperation Operation, int Index, T Profile);

    // Follow explicit predecessor assignments only. A branch through any
    // of the three edges makes this local repair ambiguous.
    internal static bool SingleLoftOrder<T>(IReadOnlyDictionary<T, T> previous,
        T extrusion, T releasedSketch, T retainedSketch, T loft) where T : notnull
    {
        T[] chain = [extrusion, releasedSketch, retainedSketch, loft];
        if (chain.Distinct().Count() != chain.Length || !previous.ContainsKey(extrusion)) return false;
        var same = EqualityComparer<T>.Default;
        for (int i = 1; i < chain.Length; i++)
            if (!previous.TryGetValue(chain[i], out var before) || !same.Equals(before, chain[i - 1]) ||
                previous.Values.Count(v => same.Equals(v, before)) != 1) return false;
        return true;
    }

    // SectionsCount includes the base. SetSection on an unchanged section
    // may return false, even after an earlier removal already succeeded.
    // Compute all edits against the verified inventory before any mutation.
    internal static SectionEdit<T>[] PlanSections<T>(T[] current, T[] desired, Action cancel) where T : notnull
    {
        var comparer = EqualityComparer<T>.Default;
        if (current.Length < 2 || desired.Length < 2 || current.Distinct().Count() != current.Length ||
            desired.Distinct().Count() != desired.Length)
            throw new DomainException("PROFILE_OWNERSHIP_MISMATCH", "A regular loft needs complete distinct ordered section identities.");
        var work = current.ToList();
        var edits = new List<SectionEdit<T>>();
        void Remove(int index)
        {
            edits.Add(new(SectionOperation.Remove, index, work[index]));
            work.RemoveAt(index);
        }
        for (int i = 0; i < desired.Length; i++)
        {
            cancel();
            var next = desired[i];
            if (i < work.Count && comparer.Equals(work[i], next)) continue;
            int present = work.IndexOf(next, i);
            if (present >= 0)
            {
                // Keep the matched surviving section in place on pure removals.
                if (i > 0 && !desired.Contains(work[i]))
                {
                    Remove(i);
                    i--;
                    continue;
                }
                // Never submit a duplicate profile during a permutation.
                Remove(present);
            }
            if (i == work.Count)
            {
                edits.Add(new(SectionOperation.Append, i, next));
                work.Add(next);
            }
            else
            {
                edits.Add(new(i == 0 ? SectionOperation.Base : SectionOperation.Replace, i, next));
                work[i] = next;
            }
        }
        while (work.Count > desired.Length) { cancel(); Remove(work.Count - 1); }
        return edits.ToArray();
    }
}
