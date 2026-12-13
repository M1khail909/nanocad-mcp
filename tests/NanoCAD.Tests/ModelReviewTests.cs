using System.Text.Json.Nodes;
using NanoCAD.Contracts;
using NanoCAD.McpServer;
using Review = NanoCAD.Contracts.ModelChangeReview;

internal static class ModelReviewTests
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
    static void Check() { }
    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("Pre-change review is explicit, scoped to one part and accepts one optional sheet", () =>
        {
            string focus = Guid.NewGuid().ToString("B");
            var request = new JsonObject
            {
                ["bridge_instance_id"] = Guid.NewGuid().ToString("D"),
                ["document_id"] = Guid.NewGuid().ToString("D"),
                ["expected_revision"] = "1",
                ["handles"] = new JsonArray("1C"),
                ["history_focus"] = focus
            };
            Arguments Parse() => Validation.Parse("inspect_model_history", Wire.Element(request));
            void Reject(string key, JsonNode? value)
            {
                var before = request[key]?.DeepClone();
                request[key] = value;
                try { Parse(); }
                catch (DomainException e) when (e.Error.code is "INVALID_ARGUMENT" or "INVALID_HANDLE") { return; }
                finally { request.Remove(key); if (before != null) request[key] = before; }
                throw new Exception("Accepted invalid review selector " + key);
            }
            Require(!Parse().IncludeChangeReview, "Ordinary reads must not request a review.");
            Reject("review_layout_handle", "3A");
            Reject("include_change_review", "true");
            request["include_change_review"] = true;
            Reject("history_focus", "issues");
            Reject("handles", new JsonArray("1C", "33"));
            Reject("include_downstream_history", false);
            Reject("review_layout_handle", "0x03");
            request["review_layout_handle"] = "0b1";
            var parsed = Parse();
            Require(parsed.IncludeChangeReview && parsed.IncludeDownstreamHistory && parsed.HistoryFocus == focus.ToUpperInvariant()
                && parsed.ReviewLayoutHandle == "B1", "Lost mandatory downstream scope or physical layout identity.");
            Require(ModelHistorySchema.Input().GetProperty("properties").TryGetProperty("include_change_review", out _), "Review not discoverable.");
            Require(OutputSchemas.For("inspect_model_history").GetRawText().Contains("shortest_observed_paths") &&
                OutputSchemas.For("get_model_variables").GetRawText().Contains("driver_review"), "Review absent from output schemas.");
            return Task.CompletedTask;
        });
        await test("History separates downstream paths, collateral inputs, direct SDK links and unordered native descendants", () =>
        {
            Review.Link[] links = [
                new("sketch", "profile", "profile_parent_sketch"), new("profile", "pad", "forming_feature_profile"),
                new("pad", "drill", "fixed_hole_support_creator"), new("support", "drill", "get_depends_on"),
                new("foreign", "support", "get_depends_on"), new("support", "other", "get_depends_on"),
                new("only_native", "end", "get_depends_on"), new("drill", "sketch", "get_depends_on")];
            var result = Review.Analyze("sketch", ["sketch", "profile", "pad", "drill", "support", "other", "only_native", "end", "direct"],
                links, ["profile", "direct", "outside"], ["profile", "pad", "drill", "only_native", "direct", "outside"], Check);
            Require(result.direct_ids.SequenceEqual(["direct", "profile"]) && result.direct_native_only_ids.SequenceEqual(["direct"]),
                "Direct or reverse-only consumers lost.");
            Require(result.transitive_ids.SequenceEqual(["drill", "pad"]) &&
                result.shortest_observed_paths.Single(p => p.id == "drill").links == 3, "Feature path not backed by individual links.");
            Require(result.distance_unknown_ids.SequenceEqual(["end", "only_native"]) && result.recursive_inventory_only_ids.SequenceEqual(["only_native"]),
                "Unordered inventory was treated as a direct edge.");
            Require(result.input_only_ids.SequenceEqual(["support"]) && result.external_input_ids.SequenceEqual(["foreign"]) &&
                result.external_consumer_ids.SequenceEqual(["outside"]) && result.returns_to_selection &&
                result.links.All(link => link.consumer_id != "other"), "Sibling, external identity or feedback incorrectly classified.");
            return Task.CompletedTask;
        });
        await test("Missing native inventories are not disagreements or evidence of missing links", () =>
        {
            var trace = Review.Analyze("p", ["p", "s", "a"], [new("p", "s", "sketch_planar_entity"), new("s", "a", "profile_parent_sketch")], null, null, Check);
            Require(trace.direct_ids.SequenceEqual(["s"]) && trace.transitive_ids.SequenceEqual(["a"]) &&
                trace.absent_from_recursive_inventory_ids.Length == 0 && trace.direct_forward_only_ids.Length == 0, "False disagreement.");
            var explicitEmpty = Review.Analyze("p", ["p", "s"], [new("p", "s", "sketch_planar_entity")], [], [], Check);
            Require(explicitEmpty.direct_forward_only_ids.SequenceEqual(["s"]) && explicitEmpty.absent_from_recursive_inventory_ids.SequenceEqual(["s"]),
                "Contradictory observation lost.");
            try { Review.Analyze("p", ["p"], [], [], [], () => throw new OperationCanceledException()); }
            catch (OperationCanceledException) { return Task.CompletedTask; }
            throw new Exception("Review swallowed cancellation.");
        });
        await test("Profile reuse counts forming features and distinguishes a missing backlink from an incomplete scan", () =>
        {
            var shared = Review.ProfileUse("p", "s", "sweep", ["loft", "loft", "sweep"], true);
            Require(shared.observed_shared && shared.consumer_ids.Length == 2 && shared.backlink_state == "matches_observed_use", "Sharing collapsed to one backlink.");
            Require(!Review.ProfileUse("p", "s", "a", ["A", "a"], true).observed_shared &&
                Review.ProfileUse("p", "s", "x", ["a"], false).backlink_state == "unverified" &&
                Review.ProfileUse("p", "s", "x", ["a"], true).backlink_state == "outside_observed_uses", "Unseen backlink graded as confirmed.");
            return Task.CompletedTask;
        });
        await test("Driver paths preserve branches, shared consumers and uncertain constraint coverage", () =>
        {
            Review.DriverNode[] rows = [new("d", ["width","step"], ["pad"], []), new("width", ["gap"], ["pad","hole"], ["c"]),
                new("step", ["gap"], ["hole"], null), new("gap", ["gap"], ["cut"], ["c"])];
            var report = Review.DriverImpact("d", rows, 5, true, Check);
            Require(report.indirect_variable_ids.SequenceEqual(["gap"]) && report.indirect_object_ids.SequenceEqual(["cut", "hole"]) &&
                report.observed_object_count == 3 && report.observed_constraint_count == 1 && report.constraint_bindings.Length == 2,
                "Multiple paths were counted as different targets.");
            Require(report.self_reference_ids.SequenceEqual(["gap"]) && !report.returns_to_driver && !report.available_inventories &&
                report.unavailable_constraint_inventories.SequenceEqual(["step"]), "Evidence of a gap or loop was lost.");
            return Task.CompletedTask;
        });
        await test("Sketch quality explains residual freedom and identifies a real implied relation only with complete evidence", () =>
        {
            var horizontal = new SketchConstraintSpec("horizontal", "line", null, null, null, null);
            var plan = SketchMobility.Plan([new("line", "line", new(0, 0), new(4, 0))], [new("a", horizontal), new("b", horizontal)]);
            var observed = Review.Summarize(true, plan);
            Require(observed.Freedom == 3 && observed.Findings?.Any(f => f.classification == "implied" &&
                f.witnesses.Contains("a") && f.constraint_id == "b") == true, "Implied relation or actual remaining DOF lost.");
            var partial = Review.Summarize(false, plan);
            Require(partial.Freedom == null && partial.Findings == null && partial.State == "unavailable", "Partial inventory certified mobility.");
            return Task.CompletedTask;
        });
    }
}
