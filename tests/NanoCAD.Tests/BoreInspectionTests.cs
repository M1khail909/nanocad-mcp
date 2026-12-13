using System.Text.Json;
using NanoCAD.Contracts;
using NanoCAD.McpServer;
using NanoCADBridge;

internal static class BoreInspectionTests
{
    private const double Tol = 1e-6;
    private const double Angular = 1e-9;

    private static BoreProfile Plain(string id, double x, bool reverse = false, double diameter = 8)
    {
        var low = reverse ? 20 : 0;
        var high = 20 - low;
        return new(id, [x, 0, low], [0, 0, reverse ? -1 : 1], [new(id, diameter, 0, 20, 20)], [], [],
            [new("opening", 0, "low", [], [x, 0, low]), new("opening", 20, "high", [], [x, 0, high])],
            [], [], 20, 20, "through", true);
    }

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("bore groups require canonical current wall IDs and explicit material requirements", () =>
        {
            string token = new('A', 64);
            var args = new Dictionary<string, object>
            {
                ["bridge_instance_id"] = Guid.NewGuid().ToString("D"),
                ["document_id"] = Guid.NewGuid().ToString("D"),
                ["expected_revision"] = "14",
                ["handle"] = "A",
                ["bore_group_query"] = new
                {
                    face_ids = new[] { "22", "11" },
                    snapshot_token = token,
                    material_check = new { minimum_material = 4.5, section_points = new[] { new[] { 4, -5, 6 } } }
                }
            };
            var parsed = SolidTopologyValidation.Parse(Wire.Element(args)).BoreGroupQuery!;
            if (!parsed.FaceIds.SequenceEqual(["22", "11"]) || parsed.SnapshotToken != token ||
                parsed.MaterialCheck is not { MinimumMaterial: 4.5, SectionPoints: [{ X: 4, Y: -5, Z: 6 }] })
                throw new Exception("The body, selection or section specification changed.");
            void Reject()
            {
                try { SolidTopologyValidation.Parse(Wire.Element(args)); }
                catch (DomainException error) when (error.Error.code == "INVALID_ARGUMENT") { return; }
                throw new Exception("An invalid group was accepted.");
            }
            args["bore_query"] = new { face_id = "11", snapshot_token = token };
            Reject();
            args.Remove("bore_query");
            args["include_native_model_edges"] = true;
            Reject();
            args.Remove("include_native_model_edges");
            foreach (var ids in new[] { Array.Empty<string>(), ["11", "11"], ["01"], [Guid.NewGuid().ToString("D")] })
            {
                args["bore_group_query"] = new { face_ids = ids, snapshot_token = token };
                Reject();
            }
            string[] walls = ["11"];
            args["bore_group_query"] = new { face_ids = walls, snapshot_token = token.ToLowerInvariant() };
            Reject();
            foreach (var check in new object[] { new { }, new { minimum_material = -1 },
                new { minimum_material = 1, section_points = Array.Empty<double[]>() },
                new { minimum_material = 1, section_points = new[] { new[] { 1, 2 } } },
                new { minimum_material = 1, automatic = true },
                JsonDocument.Parse("""{"minimum_material":0,"minimum_material":1}""").RootElement })
            {
                args["bore_group_query"] = new { face_ids = walls, snapshot_token = token, material_check = check };
                Reject();
            }
            args["bore_group_query"] = new { face_ids = walls, snapshot_token = token };
            if (SolidTopologyValidation.Parse(Wire.Element(args)).BoreGroupQuery?.MaterialCheck != null)
                throw new Exception("An unrequested material threshold was inferred.");
            return Task.CompletedTask;
        });
        await test("focused topology schemas publish the group, conical limits and section evidence", () =>
        {
            var tool = ToolCatalog.Tools.Single(t => t.Name == "nanocad.inspect_solid_topology");
            string output = OutputSchemas.FocusedResult("inspect_solid_topology", "brep.bore_group_query")!.Value.GetRawText();
            if (!tool.InputSchema.GetRawText().Contains("bore_group_query") ||
                !output.Contains("member_face_ids") || !output.Contains("included_angle_degrees") ||
                !output.Contains("measured_material") || !output.Contains("section_normal") ||
                !output.Contains("all_samples_resolved") || !output.Contains("unmeasured"))
                throw new Exception("The group contract lacks material or profile evidence.");
            return Task.CompletedTask;
        });
        await test("finite taper trims preserve cylindrical length and distinguish the apex and the included angle", () =>
        {
            if (!BoreCone.Fits(21, 4, 17, Math.PI / 4, Tol) || !BoreCone.Fits(24, 7, 17, Math.PI / 4, Tol) ||
                BoreCone.Fits(24, 6, 17, Math.PI / 4, Tol) || !BoreCone.Fits(6, 0, 6, Math.PI / 4, Tol) ||
                BoreTraversal.Form(["conical_bottom", "opening"], false) != "blind")
                throw new Exception("A circular trim was compared with the wrong support.");
            var cone = new BoreCone("tip", "conical_bottom", 0, 4, 0, 8, 4, 90, [0, 0, 0]);
            var plain = Plain("1", 0);
            var tip = plain with
            {
                form = "blind",
                ends = [plain.ends[0] with { kind = "conical_bottom" }, plain.ends[1]],
                conical_sections = [cone],
                stages = [new("1", 8, 4, 20, 16)],
                cylindrical_depth = 16
            };
            if (!tip.Comparable(Tol) || tip.total_depth != 20 || tip.cylindrical_depth != 16 || tip.Matches(plain, Tol, Angular) ||
                tip.Matches(tip with { conical_sections = [cone with { included_angle_degrees = 118 }] }, Tol, Angular) ||
                (tip with { conical_sections = [cone with { end_station = 3 }] }).Comparable(Tol) ||
                (tip with { conical_sections = [cone with { end_station = 5 }] }).Comparable(Tol))
                throw new Exception("Conical depth, tilt or an uncovered axial band was lost.");
            var reverse = Plain("2", 20, true);
            var copy = reverse with
            {
                form = "blind",
                ends = [reverse.ends[0], reverse.ends[1] with { kind = "conical_bottom" }],
                conical_sections = [new("tip2", "conical_bottom", 16, 20, 8, 0, 4, 90, [20, 0, 0])],
                stages = [new("2", 8, 0, 16, 16)],
                cylindrical_depth = 16
            };
            if (!tip.Matches(copy, Tol, Angular)) throw new Exception("The native axis sign changed an equivalent profile.");
            return Task.CompletedTask;
        });
        await test("a point-sized one-owner apex rim and a split section crossing preserve the observed native limits", () =>
        {
            const double point = 1e-10;
            if (!BoreCone.IsApexEdge(point, 0, 0, 0, true, point)
                || BoreCone.IsApexEdge(point, 0, 0, 0, false, point)
                || BoreCone.IsApexEdge(point, 0, 0, .1, true, point)
                || BoreCone.IsApexEdge(.001, 0, 0, 0, true, point))
                throw new Exception("A shared or finite trim cannot collapse to a tip.");
            static BoreInterval I(string kind, double a, double b) => new(kind, a, b, b - a, [a, 0, 0], [b, 0, 0]);
            double left = 3.9999999999999973, right = Math.BitIncrement(16);
            var actual = BoreInterval.ResolveCrossings([I("void", 0, left), I("undetermined", left, 4),
                I("material", 4, 16), I("undetermined", 16, right), I("void", right, 20)], point);
            if (actual.Length != 3 || actual[0].end_wcs[0] != 4 || actual[^1].start_wcs[0] != 16 ||
                BoreMaterialResult.Evaluate("web", actual, 12, point) is not { measured_material: 12, condition: "continuous" })
                throw new Exception("Coincident boundary hits changed a verified material span.");
            var tangent = BoreInterval.ResolveCrossings([I("void", 0, left), I("undetermined", left, 4), I("void", 4, 8)], point);
            var gap = BoreInterval.ResolveCrossings([I("void", 0, 2), I("undetermined", 2, 4), I("material", 4, 8)], point);
            if (tangent.Length != 3 || gap.Length != 3 || tangent[1].classification != "undetermined" ||
                gap[1].classification != "undetermined")
                throw new Exception("An ambiguous contact was presented as a crossing.");
            return Task.CompletedTask;
        });
        await test("translated bores compare the complete side passage and never chain through an intermediate tolerance", () =>
        {
            var first = Plain("1", 0);
            var other = Plain("2", 10);
            var side = new BoreBranch("1", "branch", ["edge"], 4, [0, 0, 7], [0, 1, 0], 7, [0, 0, 7],
                [0, -30, 7], "opening", true);
            var branch = first with { side_passages = [side] };
            var copy = side with
            {
                stage_face_id = "2",
                axis_origin = [10, 0, 7],
                axis_anchor_wcs = [10, 0, 7],
                rim_center_wcs = [10, -30, 7]
            };
            if (branch.Matches(other, Tol, Angular) || !branch.Matches(other with { side_passages = [copy] }, Tol, Angular))
                throw new Exception("An equivalent branch did not translate or a blind neighbor was merged.");
            foreach (var different in new[] { copy with { station = 8 }, copy with { rim_center_wcs = [10, 30, 7] },
                copy with { diameter = 3 }, copy with { rim_kind = "flat_bottom" }, copy with { profile_complete = false } })
                if (branch.Matches(other with { side_passages = [different] }, Tol, Angular))
                    throw new Exception("A different side passage was counted as equal.");
            var counts = BoreProfile.Groups([first, Plain("2", 20, diameter: 8 + .75 * Tol),
                Plain("3", 40, diameter: 8 + 1.5 * Tol), Plain("4", 60) with { complete = false },
                Plain("5", 80) with { side_passages = [copy with { profile_complete = false }] }], Tol, Angular, () => { });
            if (counts.Length != 2 || !counts[0].SequenceEqual(["1", "2"]) || !counts[1].SequenceEqual(["3"]))
                throw new Exception("Incomplete or mutually out-of-tolerance profiles affected the grouping.");
            return Task.CompletedTask;
        });
        await test("section intervals distinguish an intact web, interrupted material, a side breakthrough and a blind floor", () =>
        {
            static BoreInterval I(string state, double a, double b) => new(state, a, b, b - a, [a, 0, 0], [b, 0, 0]);
            var wall = new[] { I("void", 0, 4), I("material", 4, 16), I("void", 16, 20) };
            var pocket = new[] { I("void", 0, 4), I("material", 4, 10), I("void", 10, 12),
                I("material", 12, 16), I("void", 16, 20) };
            if (BoreMaterialResult.Evaluate("web", wall, 12, Tol) is not
                { condition: "continuous", measured_material: 12, threshold_status: "meets_minimum", breakthrough: false } ||
                BoreMaterialResult.Evaluate("web", pocket, 7, Tol) is not
                { condition: "interrupted", measured_material: 4, threshold_status: "below_minimum" } ||
                BoreMaterialResult.Evaluate("bottom", pocket, 7, Tol, 4) is not
                { measured_material: 6, threshold_status: "below_minimum" } ||
                BoreMaterialResult.Evaluate("side_passage", [I("void", 0, 20)], 7, Tol) is not
                { measured_material: 0, condition: "breakthrough", breakthrough: true })
                throw new Exception("A section result inferred a nominal distance or the wrong material interval.");
            foreach (var unclear in new[] { BoreMaterialResult.Evaluate("bottom", wall, 7, Tol, 5),
                BoreMaterialResult.Evaluate("web", [I("void", 0, 1), I("void", 1, 3)], 7, Tol),
                BoreMaterialResult.Evaluate("web", [I("boundary", 0, 4)], 7, Tol),
                BoreMaterialResult.Evaluate("side_passage", wall, 7, Tol),
                BoreMaterialResult.Evaluate("web", [I("void", 0, 1), I("material", 2, 3), I("void", 3, 4)], 7, Tol) })
                if (unclear.threshold_status != "unresolved" || unclear.measured_material != null || unclear.breakthrough != null)
                    throw new Exception("An unresolved section was reported as a thickness verdict.");
            return Task.CompletedTask;
        });
    }
}
