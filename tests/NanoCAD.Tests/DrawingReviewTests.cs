using System.Text.Json;
using System.Text.Json.Nodes;
using NanoCAD.Contracts;
using NanoCAD.McpServer;

internal static class DrawingReviewTests
{
    static void Check(bool condition, string reason)
    {
        if (!condition) throw new Exception(reason);
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (DomainException) { return; }
        throw new Exception("Invalid review input was accepted.");
    }

    static JsonObject Input() => new()
    {
        ["bridge_instance_id"] = "11111111-1111-4111-8111-111111111111",
        ["document_id"] = "22222222-2222-4222-8222-222222222222",
        ["expected_revision"] = "5",
        ["layout_handle"] = "1A",
        ["drawing_review"] = new JsonObject()
    };

    static void Poll() { }

    public static async Task Run(Func<string, Func<Task>, Task> test)
    {
        await test("Drawing review is a scoped read with exclusive selection and bounded response pages", () =>
        {
            var request = Input();
            Arguments Parse() => Validation.Parse("get_drawing_views", Wire.Element(request));
            Check(Parse().DrawingReview is { StartIndex: 0, PageSize: 100 }, "Missing read defaults.");
            request["drawing_review"] = new JsonObject { ["start_index"] = 2, ["page_size"] = 1 };
            Check(Parse().DrawingReview is { StartIndex: 2, PageSize: 1 }, "Pagination was dropped.");
            request["geometry_view_handle"] = "1F";
            Reject(() => Parse());
            request.Remove("geometry_view_handle");
            foreach (var key in new[] { "page_size", "start_index", "unknown" })
            {
                request["drawing_review"] = new JsonObject { [key] = -1 };
                Reject(() => Parse());
            }
            request.Remove("drawing_review");
            Check(Parse().DrawingReview == null, "Default layout reads must stay unchanged.");
            var tool = ToolCatalog.Tools.Single(t => t.Name == "nanocad.get_drawing_views");
            Check(tool.InputSchema.GetProperty("properties").TryGetProperty("drawing_review", out _) &&
                tool.OutputSchema!.Value.GetRawText().Contains("\"drawing_review\""), "Missing published drawing review schema.");
            return Task.CompletedTask;
        });

        await test("Drawing review separates projection evidence from independent notes and hidden dimensions", () =>
        {
            var view = new DrawingReviewView("A", true, "Ok", false, true, 1, false, false, null, false, false, false);
            var link = new DrawingReviewDimension("10", true, "linked", "A", ExactLink: "native-link",
                Nominal: 42, Projected: 42, NominalComparison: "match", FactorComparison: "match",
                DisplayCheck: "measurement_template");
            JsonElement Read(params DrawingReviewDimension[] dims) =>
                Wire.Element(DrawingReview.Read([view], dims, new(0, 100), 12000, Poll));
            var clean = Read(link, link with { Handle = "11", ExactLink = "different-marker" });
            Check(clean.GetProperty("finding_count").GetInt32() == 0, "Equal values on different anchors were called duplicates.");
            var notes = Read(link with { Visible = false }, new("19", true, "independent"), new("1C", true, "inactive"),
                link with { Handle = "21", View = "OTHER" });
            var codes = notes.GetProperty("findings").EnumerateArray().Select(f => f.GetProperty("code").GetString()).ToHashSet();
            Check(notes.GetProperty("verified_link_count").GetInt32() == 1 && codes.SetEquals([
                "dimension_hidden", "no_stored_projection_link", "dimension_link_inactive",
                "dimension_link_unverified", "no_visible_verified_dimension_link"]), "Independent or foreign dimensions counted for a view.");
            var repeated = Read(link, link with { Handle = "12" });
            var row = repeated.GetProperty("findings")[0];
            Check(row.GetProperty("code").GetString() == "repeated_dimension_link" &&
                row.GetProperty("related_dimension_handle").GetString() == "10", "Missing duplicate link evidence.");
            return Task.CompletedTask;
        });

        await test("Drawing review keeps conflict values, section limitations and exact handles across pages", () =>
        {
            DrawingReviewView[] views = [new("AA", false, "Invalid", false, false, null, true, false, false, true, true, false)];
            DrawingReviewDimension[] dims = [
                new("11", true, "linked", "AA", null, "K", 20, 20, "match", "match", "measurement_template"),
                new("12", true, "linked", "AA", null, "K", 10, 20, "mismatch", "mismatch", "requires_review")];
            JsonElement Page(int start, int size, int room = 30000) =>
                Wire.Element(DrawingReview.Read(views, dims, new(start, size), room, Poll));
            var all = Page(0, 100).GetProperty("findings").EnumerateArray().ToArray();
            var bad = all.Single(r => r.GetProperty("code").GetString() == "projected_value_conflict");
            Check(bad.GetProperty("nominal_length").GetDouble() == 10 && bad.GetProperty("projected_length").GetDouble() == 20 &&
                bad.GetProperty("dimension_handle").GetString() == "12", "Conflict lost the actual values.");
            foreach (var code in new[] { "measurement_scale_differs", "repeated_link_value_conflict", "section_hatches_hidden",
                "view_hidden", "dimension_text_unverified", "view_source_unverified", "view_update_review", "inspect_visibility" })
                Check(all.Any(f => f.GetProperty("code").GetString() == code), "Missing finding " + code);
            var paged = new List<string>();
            int next = 0;
            while (true)
            {
                var page = Page(next, 2, 2300);
                paged.AddRange(page.GetProperty("findings").EnumerateArray().Select(r => r.GetRawText()));
                if (page.GetProperty("page_complete").GetBoolean()) break;
                next = page.GetProperty("next_index").GetInt32();
            }
            Check(paged.SequenceEqual(all.Select(f => f.GetRawText())), "Findings duplicated or skipped across pages.");
            Reject(() => Page(all.Length + 1, 1));
            Reject(() => Page(0, 1, 500));
            try { DrawingReview.Read(views, dims, new(0, 1), 4000, () => throw new OperationCanceledException()); }
            catch (OperationCanceledException) { return Task.CompletedTask; }
            throw new Exception("Cancellation was ignored.");
        });

        await test("Coverage distinguishes missing coordinates, detached chains and repeated or closing dimensions", () =>
        {
            var selected = new JsonObject
            {
                ["x_datum_handle"] = "A",
                ["y_datum_handle"] = "B",
                ["circle_handles"] = new JsonArray("10", "20"),
                ["include_review"] = true
            };
            DimensionCoverageRequest Parse() => DimensionCoverageRequest.Parse(Wire.Element(selected), ["A", "B", "10", "20"]);
            Check(Parse().IncludeReview, "Ordinary coverage diagnostics were dropped.");
            selected["include_review"] = 1;
            Reject(() => Parse());
            selected.Remove("include_review");
            Check(!Parse().IncludeReview, "Diagnostics were forced on ordinary reads.");
            var x = new DimensionNetwork(); var y = new DimensionNetwork();
            x.Connect("10", "20", "AA");
            var unanchored = DimensionCoverageReview.Position("10", x, y, false, false, true, true, false, false);
            Check(unanchored.missing_roles.SequenceEqual(["x", "y", "depth"]) &&
                unanchored.disconnected_axes.SequenceEqual(["x"]), "Missing or disconnected roles were misclassified.");
            var links = new DimensionCoverageReview();
            DimensionLinkReview Observe(string handle, string a, string b, string axis = "x", string? issue = null) =>
                links.Observe(handle, axis, [a, b], "verified", issue);
            Observe("11", "A", "10", issue: "dimension_hidden");
            Check(Observe("12", "10", "A").duplicate_of == null, "Invalid link became an accepted dimension.");
            Observe("13", "10", "20");
            Check(Observe("14", "20", "10").duplicate_of == "13", "Reversed sources escaped duplicate detection.");
            Check(!Observe("15", "20", "A", "y").closes_coordinate_loop, "Distinct axes were conflated.");
            Check(Observe("16", "20", "A").closes_coordinate_loop, "Redundant coordinate loop was missed.");
            var valid = DimensionCoverageReview.Position("20", x, y, true, true, true, false, false, false);
            Check(valid.actions.Length == 0 && valid.missing_roles.Length == 0, "An optional depth was required.");
            return Task.CompletedTask;
        });
    }
}
