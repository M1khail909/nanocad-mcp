using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCAD.Contracts;
using NanoCADBridge;
using static NanoCADBridge.RetainedHistoryChecks;

internal static class RetainedHistoryChecksTests
{
    static void Check(bool ok)
    {
        if (!ok) throw new Exception("Retained native history invariant failed.");
    }
    static void Reject(Action action)
    {
        try { action(); }
        catch (DomainException) { return; }
        throw new Exception("An inconsistent identity inventory was accepted.");
    }

    internal static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("placement snapshots retain ordered active handle fingerprints and skip one exact new pivot only", () =>
        {
            static string Digest(IEnumerable<(long, bool)> ids, bool anchor = false) => Wire.Element(Fingerprint(ids, anchor)).GetRawText();
            var model = new (long, bool)[] { (0x101, false), (0x202, false), (0x303, false), (-1, false) };
            string expected = Digest(model);
            var fingerprint = JsonDocument.Parse(expected).RootElement;
            Check(fingerprint.ValueKind == JsonValueKind.Object && fingerprint.GetProperty("count").GetInt64() == 4);
            Check(fingerprint.GetProperty("sha256").GetString() == Convert.ToHexString(SHA256.HashData(
                Convert.FromHexString("010100000000000002020000000000000303000000000000FFFFFFFFFFFFFFFF"))));
            for (int index = 0; index <= model.Length; index++)
            {
                var current = model.ToList();
                current.Insert(index, (99, true));
                Check(expected == Digest(current, true));
                Check(expected != Digest(current.Append((100, false)), true));
                Check(expected != Digest(current.Where(t => t.Item1 != 0x101), true));
                Check(expected != Digest(current.AsEnumerable().Reverse(), true));
                Reject(() => Digest(current.Append((99, true)), true));
                Reject(() => Digest(current));
            }
            Reject(() => Digest(model, true));
            return Task.CompletedTask;
        });

        await test("guided loft sketch order requires an unbranched chain of recorded predecessors", () =>
        {
            var previous = new Dictionary<string, string>
            {
                ["extrusion"] = "base",
                ["released"] = "extrusion",
                ["kept"] = "released",
                ["loft"] = "kept"
            };
            bool Supported() => SingleLoftOrder(previous, "extrusion", "released", "kept", "loft");
            Check(Supported());
            Check(!SingleLoftOrder(previous, "extrusion", "kept", "released", "loft"));
            Check(!SingleLoftOrder(previous, "extrusion", "released", "released", "loft"));
            foreach (string node in new[] { "extrusion", "released", "kept" })
            {
                previous["other"] = node;
                Check(!Supported());
            }
            previous.Remove("other");
            previous["loft"] = "unrelated";
            Check(!Supported());
            previous["loft"] = "kept";
            previous.Remove("extrusion");
            Check(!Supported());
            return Task.CompletedTask;
        });

        await test("loft section changes avoid duplicate setters and retain the base on outlet retirement", () =>
        {
            string[] before = ["inlet", "reference", "outlet"];
            var edits = PlanSections(before, before[..2], () => { });
            Check(edits is [{ Operation: SectionOperation.Remove, Index: 2, Profile: "outlet" }]);
            Check(PlanSections(before, before, () => { }).Length == 0);
            Check(PlanSections(before, [before[0], before[2]], () => { }) is [{ Operation: SectionOperation.Remove, Index: 1 }]);
            Reject(() => PlanSections(before, [before[0]], () => { }));
            Reject(() => PlanSections(before, [before[0], before[0]], () => { }));
            foreach (var a in before.Append("new"))
                foreach (var b in before.Append("new").Where(value => value != a))
                    foreach (var c in before.Append("new").Where(value => value != a && value != b))
                        foreach (var desired in new[] { new[] { a, b }, [a, b, c], new[] { a, b, c, "extension" } })
                        {
                            var active = before.ToList();
                            foreach (var step in PlanSections(before, desired, () => { }))
                            {
                                if (step.Operation == SectionOperation.Remove)
                                {
                                    Check(step.Index > 0 && active[step.Index] == step.Profile);
                                    active.RemoveAt(step.Index);
                                }
                                else
                                {
                                    Check(!active.Contains(step.Profile));
                                    if (step.Operation == SectionOperation.Append)
                                    {
                                        Check(step.Index == active.Count);
                                        active.Add(step.Profile);
                                    }
                                    else
                                    {
                                        Check((step.Operation == SectionOperation.Base) == (step.Index == 0));
                                        active[step.Index] = step.Profile;
                                    }
                                }
                            }
                            Check(active.SequenceEqual(desired));
                        }
            return Task.CompletedTask;
        });

        await test("profile projection delta checks stable and direct dependencies independently in the requested direction", () =>
        {
            string Node(string id, string[] direct, string[] stable, params string[] changes)
            {
                var value = Wire.Element(new { mc_id = id, dependencies = direct, stable_dependencies = stable, native_order_before_id = "anchor" });
                return ProfileNode(value, "sketch", "profile", changes.ToHashSet(), () => { }).GetRawText();
            }
            foreach (var id in new[] { "sketch", "profile" })
            {
                var baseline = Node(id, ["a", "b"], ["source"]);
                Check(Node(id, ["b", "projection", "a"], ["new", "source"], "projection", "new") == baseline);
                Check(Node(id, ["projection", "a"], ["new", "source"], "projection", "new") != baseline);
                Check(Node(id, ["projection", "b", "a"], ["new"], "projection", "new") != baseline);
                Check(Node(id, ["a", "b"], ["source", "new", "new"], "new") != baseline);
                Check(Node(id, ["a", "b"], ["source", "foreign"], "new") != baseline);
                Check(Node(id, ["a", "old", "b"], ["source"], "old") == baseline);
                Check(Node(id, ["a", "old", "b"], ["source"], "new") != baseline);
            }
            Check(Node("peer", ["a"], ["b", "new"], "new") != Node("peer", ["a"], ["b"]));
            return Task.CompletedTask;
        });

        await test("region additions admit only exact native projection identities and retain an unrelated drawing member", () =>
        {
            static JsonElement Rows(params (string Handle, string? Projection)[] ids) =>
                Wire.Element(ids.Select(pair => new { handle = pair.Handle, native_projection_id = pair.Projection }));
            var old = Rows(("body", null), ("source", null));
            bool Retained(JsonElement current, string body = "body") =>
                ModelProfileDrawingMembership360.Retained(old, current, "body", body,
                    new HashSet<string>(), new HashSet<string> { "new" }, () => { }, out _);
            Check(Retained(Rows(("source", null), ("ab", "new"), ("body", null))));
            Check(Retained(Rows(("source", null), ("ab", "new"), ("replacement", null)), "replacement"));
            Check(!Retained(Rows(("source", null), ("ab", "foreign"), ("body", null))));
            Check(!Retained(Rows(("source", null), ("ab", null), ("body", null))));
            Check(!Retained(Rows(("ab", "new"), ("body", null))));
            Check(!Retained(Rows(("body", null), ("source", null), ("replacement", null)), "replacement"));
            return Task.CompletedTask;
        });

        await test("oversized sketch receipts preserve failed proof and changed path before the hash fallback", () =>
        {
            var details = new
            {
                native_item_correspondence = new string('A', 10000),
                verification_details = new
                {
                    component_count = 1,
                    changed_leaf_count = 1,
                    components = new[] { new { name = "display", retained = false } },
                    changed_leaves = new[] { new { path = "/body_display/transparency" } }
                }
            };
            var error = Wire.Element(ModelRepresentationDiagnostics377.Error("MODEL_DEPENDENCY_CHANGED", "verify", "display", "body", null, null, details));
            var nested = error.GetProperty("nested_details");
            Check(JsonSerializer.SerializeToUtf8Bytes(error, Wire.Json).Length <= 8192);
            Check(nested.GetProperty("nested_details_sha256").GetString() == Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(details, Wire.Json))));
            var actual = nested.GetProperty("verification_details");
            Check(!actual.GetProperty("components")[0].GetProperty("retained").GetBoolean());
            Check(actual.GetProperty("changed_leaves")[0].GetProperty("path").GetString() == "/body_display/transparency");
            return Task.CompletedTask;
        });

        await test("a resident sketch can gain a first local manager without changing its root data or admitting foreign links", () =>
        {
            const string dictionary = "Teigha.DatabaseServices.DBDictionary";
            const string manager = "Teigha.DatabaseServices.AssocManager";
            const string scope = "observed";
            var sketch = new ResidentSketch("sketch", "part", "drawing", "owner", "53A", "1F", "Teigha.DatabaseServices.ImpCurve");
            object Root(string? extension) => new
            {
                type = sketch.Type,
                owner_handle = "1F",
                extension_handle = extension,
                xdata = new[] { 42L },
                HasFields = false,
                reactors = new[] { "existing" }
            };
            static object Common(string id, string owner, string type) => new
            {
                handle = id,
                owner_handle = owner,
                runtime_type = type,
                xdata = (string?)null,
                extension_handle = (string?)null,
                reactors = Array.Empty<string>()
            };
            var prior = JsonSerializer.SerializeToNode(new { root = Root(null), owned = Array.Empty<object>() })!.AsObject();
            var current = JsonSerializer.SerializeToNode(new
            {
                root = Root("564"),
                owned = new object[] {
                new { common = Common("564", "53A", dictionary), dictionary_hard_owned = true,
                    entries = new[] { new { name = "entry", handle = "565", owner_handle = "564", runtime_type = manager, owned = true } } },
                new { common = Common("565", "564", manager),
                    assoc_manager_observation = new { adapter = "resident_assoc_manager_anchor356", private_state_complete = false, observation_scope = scope } }
            }
            })!.AsObject();
            bool Allowed(JsonObject value) => NewSketchManager(sketch, prior, value, scope, () => { }, out _);
            Check(Allowed(current));
            current["owned"]![1]!["common"]!["reactors"]!.AsArray().Add("564");
            Check(Allowed(current));
            var local = JsonNode.Parse(current.ToJsonString())!.AsObject();
            var pair = local["owned"]![1]!["common"]!["reactors"]!.AsArray();
            pair.Insert(0, "53A");
            Check(Allowed(local));
            pair.Add("53A");
            Check(!Allowed(local));
            pair.RemoveAt(2);
            pair[0] = "53B";
            Check(!Allowed(local));
            pair[0] = "53A";
            pair.RemoveAt(1);
            Check(!Allowed(local));
            var foreign = JsonNode.Parse(current.ToJsonString())!.AsObject();
            foreign["owned"]![1]!["common"]!["reactors"]![0] = "other";
            Check(!NewSketchManager(sketch, prior, foreign, scope, () => { }, out var reason) && reason == "sketch_manager_foreign_or_duplicate_reactor");
            foreign = JsonNode.Parse(current.ToJsonString())!.AsObject();
            foreign["root"]!["reactors"]!.AsArray().Clear();
            Check(!NewSketchManager(sketch, prior, foreign, scope, () => { }, out reason) && reason == "sketch_retained_root_reactors");
            Check(!NewSketchManager(sketch with { Handle = "foreign" }, prior, current, scope, () => { }, out _));
            Check(!NewSketchManager(sketch with { Space = "other" }, prior, current, scope, () => { }, out _));
            Check(!NewSketchManager(sketch, current, current, scope, () => { }, out _));
            foreach (var mutate in new Action<JsonObject>[] {
                x => x["root"]!["xdata"]![0] = 43L, x => x["root"]!["HasFields"] = true,
                x => x["root"]!["reactors"]!.AsArray().Clear(),
                x => x["owned"]![1]!["common"]!["xdata"] = "new",
                x => x["owned"]![1]!["common"]!["reactors"]!.AsArray().Add("other"),
                x => x["owned"]![1]!["common"]!["reactors"]!.AsArray().Add("564"),
                x => x["owned"]![1]!["common"]!["reactors"]![0] = "other",
                x => x["owned"]![0]!["common"]!["reactors"]!.AsArray().Add("53A"),
                x => x["owned"]![1]!["common"]!["owner_handle"] = "other",
                x => x["owned"]![1]!["common"]!["runtime_type"] = "Teigha.DatabaseServices.Xrecord",
                x => x["owned"]![1]!["assoc_manager_observation"]!["adapter"] = "unknown",
                x => x["owned"]![0]!["entries"]![0]!["owned"] = false,
                x => x["owned"]![0]!["entries"]![0]!["handle"] = "other",
                x => x["owned"]![0]!["entries"]!.AsArray().Clear(),
                x => x["owned"]!.AsArray().Add(JsonNode.Parse(x["owned"]![1]!.ToJsonString()))
            })
            {
                var invalid = JsonNode.Parse(current.ToJsonString())!.AsObject();
                mutate(invalid);
                Check(!Allowed(invalid));
            }
            return Task.CompletedTask;
        });

        await test("a stale radial descriptor reconciles only with its exact owner literal and physical radius", () =>
        {
            static JsonObject Relation() => JsonSerializer.SerializeToNode(new
            {
                id = "c",
                variable = "v",
                name = "rad2",
                type = "DimRadial",
                geometrical = false,
                dimensional = true,
                first = new { object_id = "member" },
                expression = "8",
                value = 8d
            })!.AsObject();
            var owner = Wire.Element(new
            {
                mc_id = "v",
                constraint_id = "c",
                owner_kind = "sketch_dimension",
                control_kind = "radius",
                type = "Dim2DConstraint",
                sketch_id = "s",
                host_object_id = "s",
                name = "rad2",
                expression = "10",
                value = 10d,
                value_available = true
            });
            bool Refresh(JsonObject relation, double radius = 10, double? parameter = null, JsonElement? variable = null) =>
                RefreshRadius(relation, variable ?? owner, "s", "member", radius, parameter, (a, b) => a == b);
            var retained = Relation();
            Check(Refresh(retained) && retained["value"]!.GetValue<double>() == 10 && retained["expression"]!.GetValue<string>() == "10");
            Check(!Refresh(Relation(), 8) && !Refresh(Relation(), parameter: 8));
            foreach (string key in new[] { "expression", "mc_id", "constraint_id", "type", "name", "host_object_id", "sketch_id", "owner_kind" })
            {
                var changed = JsonNode.Parse(owner.GetRawText())!.AsObject();
                changed[key] = "other";
                Check(!Refresh(Relation(), variable: Wire.Element(changed)));
            }
            foreach (var mutate in new Action<JsonObject>[] { row => row["dimension"] = "other", row => row["expression"] = "pitch*2",
                row => row["first"]!["object_id"] = "foreign", row => row["first"]!["subentity_id"] = "endpoint",
                row => row["second"] = new JsonObject(), row => row["variable"] = "foreign" })
            {
                var changed = Relation();
                mutate(changed);
                Check(!Refresh(changed));
            }
            return Task.CompletedTask;
        });

        await test("reorder accounts for proven paired reactor links in every snapshot and retains foreign records", () =>
        {
            var before = new Dictionary<string, string?> { ["stock"] = null, ["bevel"] = "stock", ["roll"] = "bevel" };
            var after = new Dictionary<string, string?> { ["stock"] = null, ["roll"] = "stock", ["bevel"] = "roll" };
            string[] features = ["stock", "bevel", "roll"];
            var raw = new Dictionary<string, string> { ["stock"] = "AA", ["bevel"] = "BB", ["roll"] = "CC", ["body"] = "DD" };
            var records = features.Append("body").ToArray();
            (JsonElement Body, JsonElement Design) Capture(Dictionary<string, string?> order, string terminal)
            {
                string[] Targets(string id) => order.Where(pair => pair.Value == id).Select(pair => pair.Key)
                    .Concat(id == terminal ? ["body"] : Array.Empty<string>()).ToArray();
                string[] Active(string id) => Targets(id).Select(target => raw[target]).Append("33").ToArray();
                object Entries() => new
                {
                    common = new { handle = "11", runtime_type = "Teigha.DatabaseServices.DBDictionary" },
                    entries = (terminal == "roll" ? features : new[] { "stock", "roll", "bevel" }).Select(id =>
                        new { handle = raw[id], owner_handle = "11", name = id, runtime_type = "native", owned = true }).ToArray()
                };
                object[] Owned() => features.Select(id => (object)new
                {
                    common = new { handle = raw[id], runtime_type = "native", owner_handle = "11", reactors = Active(id) },
                    data = new { value = 42 }
                }).Append(Entries()).ToArray();
                var construction = records.Select(id => new
                {
                    id,
                    metadata = new
                    {
                        scope = "exact_resident_DWG_owned_metadata",
                        resident_identity = new { native_id = id, native_owner_document_id = "owner", raw_handle = raw[id], raw_owner_handle = "11", runtime_type = "native" },
                        metadata = new { root = new { reactors = Active(id), xdata = 42 }, owned = id == "body" ? Owned() : [] },
                        reactor_observation = new
                        {
                            native_reactor_ids = Targets(id),
                            drawing_reactors = Targets(id).Select(t => new { handle = raw[t], owner_handle = "11", native_target_id = t, runtime_type = "native" }).ToArray()
                        }
                    }
                }).ToArray();
                return (Wire.Element(new { root = new { xdata = 42 }, owned = Owned() }),
                    Wire.Element(new { body = "body", last = terminal, construction, variables_owner = "owner" }));
            }
            var prior = Capture(before, "roll");
            var next = Capture(after, "bevel");
            bool Same(Action<JsonObject, JsonObject>? mutate = null)
            {
                var body = JsonNode.Parse(next.Body.GetRawText())!.AsObject();
                var design = JsonNode.Parse(next.Design.GetRawText())!.AsObject();
                mutate?.Invoke(body, design);
                var delta = ModelOrderReactors.Compare(prior.Body, Wire.Element(body), prior.Design, Wire.Element(design),
                    before, after, features.ToHashSet(), () => { });
                var current = JsonNode.Parse(delta.Design.GetRawText())!.AsObject();
                current["last"] = "roll";
                return delta.Changed && delta.OldBody.GetRawText() == delta.Body.GetRawText() &&
                    delta.OldDesign.GetRawText() == Wire.Element(current).GetRawText();
            }
            Check(Same());
            Check(!Same((body, _) => body["root"]!["xdata"] = 43));
            Check(!Same((body, _) => body["owned"]![0]!["data"]!["value"] = 43));
            Check(!Same((body, _) => body["owned"]![0]!["common"]!["reactors"]!.AsArray().Add("CC")));
            Check(!Same((body, _) => body["owned"]![0]!["common"]!["reactors"]!.AsArray().RemoveAt(1)));
            Check(!Same((body, _) => body["owned"]![3]!["entries"]![1]!["name"] = "unrelated"));
            Check(!Same((body, _) => body["owned"]![3]!["entries"]![1]!["owned"] = false));
            Check(!Same((body, _) => body["owned"]![3]!["entries"]![1]!["handle"] = "BB"));
            Check(!Same((body, _) =>
            {
                var entries = body["owned"]![3]!["entries"]!.AsArray();
                var first = entries[0];
                entries.RemoveAt(0);
                entries.Add(first);
            }));
            Check(!Same((_, design) => design["construction"]![0]!["metadata"]!["resident_identity"]!["raw_handle"] = "AB"));
            Check(!Same((_, design) => design["construction"]![0]!["metadata"]!["reactor_observation"]!["drawing_reactors"]![0]!["owner_handle"] = "FF"));
            Check(!Same((_, design) => design["construction"]![0]!["metadata"]!["reactor_observation"]!["native_reactor_ids"]!.AsArray().Add("foreign")));
            return Task.CompletedTask;
        });

        await test("editor transfer accepts a witnessed circle center only when the whole native role is retained", () =>
        {
            var id = Guid.NewGuid().ToString("B");
            JsonObject Fix() => JsonSerializer.SerializeToNode(new
            {
                type = "GeomFix",
                geometrical = true,
                dimensional = false,
                first = new { object_id = id, subentity_type = "Center", subentity_id = Guid.NewGuid().ToString("B"), point = new[] { 0d, 0d, 0d } }
            })!.AsObject();
            Check(FixedCenter(Fix(), id) && !FixedCenter(Fix(), "other"));
            foreach (var mutate in new Action<JsonObject>[]
            {
                row => row["type"] = "DimRadial", row => row["second"] = new JsonObject(),
                row => row["first"]!["subentity_type"] = "Start", row => row["first"]!["subentity_id"] = null,
                row => row["first"]!["point"] = null, row => row["geometrical"] = false,
                row => row["dimensional"] = true, row => row["variable"] = "unrelated"
            })
            {
                var row = Fix();
                mutate(row);
                Check(!FixedCenter(row, id));
            }
            return Task.CompletedTask;
        });
    }
}
