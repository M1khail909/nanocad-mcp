using NanoCAD.Contracts;
using NanoCAD.McpServer;
using NanoCADBridge;

internal static partial class ReadPreparation433Tests
{
    static async Task CheckGuidedLofts(Func<string, Func<Task>, Task> test)
    {
        const string owner = "{99999999-9999-4999-8999-999999999999}";
        const string first = "{66666666-6666-4666-8666-666666666666}";
        const string last = "{77777777-7777-4777-8777-777777777777}";
        const string unused = "{88888888-8888-4888-8888-888888888888}";
        var path = new GuidedLoftState.Curve("axis", 1, 0, 0);
        var before = new GuidedLoftState(Document, owner, Variable, "WithCenterLine", "Cut", false, "Free", "Free", true,
            first, [new(0, first, Sketch, owner, Document), new(1, last, unused, owner, Document)], path, []);
        var c = new GuidedLoftState.Curve("side", 2, 0, 0);
        var b = new GuidedLoftState.Curve("edge", 3, 0, 1);
        var rails = before with { Mode = "WithRails", Path = null, Rails = [[path, b], [c]] };

        await test("Guided loft: section slot stability and binding identity", () =>
        {
            void Rejected(string code, Action action)
            {
                try { action(); throw new Exception("Unsafe guided loft request accepted"); }
                catch (DomainException e) { Check(e.Error.code == code, e.Error.code); }
            }
            string? token = before.Token(), current = rails.Token();
            Check(token != null && current != null && current != token, "Guided modes are ambiguous.");
            before.CheckRequest(token, "cut", [first, unused], true, null);
            rails.CheckRequest(current, "cut", [unused, last], false, 1);
            rails.CheckRequest(current, "cut", [first, unused], false, null);
            Check(rails.Inputs().SequenceEqual(new[] { first, last, "axis", "edge", "side" }), "Missing native loft sources.");
            Rejected("INVALID_ARGUMENT", () => before.CheckRequest(token, "cut", [unused, unused], false, null));
            Rejected("PRECONDITION_FAILED", () => before.CheckRequest(current, "cut", [first, last], false, null));
            Rejected("PRECONDITION_FAILED", () => before.CheckRequest(null, "cut", [first, last], false, null));
            Rejected("INVALID_ARGUMENT", () => before.CheckRequest(token, "cut", [last, first], false, null));
            Rejected("INVALID_ARGUMENT", () => before.CheckRequest(token, "join", [first, last], false, null));
            Rejected("INVALID_ARGUMENT", () => before.CheckRequest(token, "cut", [first, unused, last], false, null));
            Rejected("INVALID_ARGUMENT", () => rails.CheckRequest(current, "cut", [first, last], false, 2));
            Rejected("INVALID_ARGUMENT", () => rails.CheckRequest(current, "cut", [first, last], true, null));
            Rejected("INVALID_ARGUMENT", () => before.CheckRequest(token, "cut", [first, last], false, 0));
            foreach (var missing in new[] { before with { Path = null }, rails with { Rails = [] },
                rails with { Rails = [[path], null] }, rails with { Rails = [[null]] }, rails with { Rails = [[]] } })
                Check(!missing.BindingsComplete && missing.Token() == null, "Incomplete path or rail was editable.");
            foreach (var changed in new[] { rails with { Rails = [[path], [b, c]] }, rails with { Rails = [[b, path], [c]] },
                rails with { Rails = [[path, b with { Data = 2 }], [c]] }, rails with { Rails = [[path, b], [c with { Marker = 9 }]] },
                rails with { Rails = [[path with { ParameterBits = 1 }, b], [c]] }, rails with { Feature = unused },
                rails with { Closed = true }, rails with { Active = false }, rails with { First = "Tangent" } })
                Check(changed.Token() != current, "The token failed to track loft state.");
            return Task.CompletedTask;
        });

        await test("Guided loft: parser and preparation distinguish retained and replaced inputs", () =>
        {
            string[] profile_ids = [first, last];
            const string part_operation = "cut";
            string expected_loft_token = rails.Token()!;
            System.Text.Json.JsonElement Request(object definition) => WriteInput("modify_entities",
                Element(new
                {
                    operation = "set_model_loft",
                    handles = new[] { "A1" },
                    expected_last_item_id = Sketch,
                    feature_id = Variable,
                    definition
                }));
            void Validate(object definition) => ToolService.ValidateInput("modify_entities", Request(definition));
            Validate(new { profile_ids, part_operation });
            Validate(new { profile_ids, part_operation, expected_loft_token });
            Validate(new { profile_ids, part_operation, expected_loft_token = before.Token(), path_handle = "A7" });
            Validate(new { profile_ids, part_operation, expected_loft_token, guide_index = 1, guide_curve_handles = new[] { "A7", "B3" } });
            var changed = ModifyValidation.Parse(Request(new
            {
                profile_ids,
                part_operation,
                expected_loft_token,
                guide_index = 1,
                guide_curve_handles = new[] { "00a7", "B3" }
            })).Operations.Single();
            Check(EditReferences.All(changed).SequenceEqual(new[] { "A1", "A7", "B3" }), "Guide reference inventory lost a curve.");
            Invalid(() => Validate(new { profile_ids, part_operation, expected_loft_token, path_handle = "00a1" }));
            Invalid(() => Validate(new { profile_ids, part_operation, expected_loft_token, guide_index = 0, guide_curve_handles = new[] { "A1" } }));
            Invalid(() => Validate(new { profile_ids, part_operation, path_handle = "A7" }));
            Invalid(() => Validate(new { profile_ids, part_operation, expected_loft_token = "stale" }));
            Invalid(() => Validate(new { profile_ids, part_operation, expected_loft_token, guide_index = 1 }));
            Invalid(() => Validate(new { profile_ids, part_operation, expected_loft_token, guide_curve_handles = new[] { "A7" } }));
            Invalid(() => Validate(new { profile_ids, part_operation, expected_loft_token, guide_index = -1, guide_curve_handles = new[] { "A7" } }));
            Invalid(() => Validate(new { profile_ids, part_operation, expected_loft_token, guide_index = 0, guide_curve_handles = Array.Empty<string>() }));
            Invalid(() => Validate(new { profile_ids, part_operation, expected_loft_token, guide_index = 0, guide_curve_handles = new[] { "A7", "a7" } }));
            Invalid(() => Validate(new { profile_ids, part_operation, expected_loft_token, path_handle = "A9", guide_index = 0, guide_curve_handles = new[] { "A7" } }));
            var selected = Select("inspect_model_history", "modify_entities", "set_model_loft");
            var source = Result.Ok("read", new
            {
                items = new[] { new { @ref = Ref(), mc_id = owner, last_item_id = Sketch,
                nodes = new[] { new { mc_id = Variable, host_solid_id = owner, parameters = new { kind = "loft",
                    loft_type = rails.Mode, section_profile_ids = profile_ids, loft_token = expected_loft_token,
                    guide_ids = new[] { new[] { first, last }, new[] { unused } }, guide_bindings_complete = true } } } } }
            }, Context());
            var prep = ReadPreparation433.Build("inspect_model_history", selected, source);
            CheckSources(prep, source, selected);
            Check(Binding(prep, "definition/expected_loft_token")?["value"]?.GetValue<string>() == expected_loft_token,
                "Guided binding was lost.");
            Check(Binding(prep, "definition/profile_ids") == null && Binding(prep, "definition/guide_index") == null,
                "Preparation chose new design inputs.");
            return Task.CompletedTask;
        });
    }
}
