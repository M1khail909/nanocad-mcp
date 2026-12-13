using System.Text.Json;

namespace NanoCAD.Contracts;

public sealed record DrawingReviewRequest(int StartIndex, int PageSize)
{
    public static DrawingReviewRequest Parse(JsonElement input)
    {
        static DomainException Invalid() => InputError.Create("$.drawing_review", "Use an object with optional nonnegative start_index and positive page_size.");
        if (input.ValueKind != JsonValueKind.Object) throw Invalid();
        int start = 0, size = 100;
        var seen = new HashSet<string>();
        foreach (var p in input.EnumerateObject())
        {
            if (!seen.Add(p.Name) || p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt32(out var n)) throw Invalid();
            if (p.Name == "start_index" && n >= 0) start = n;
            else if (p.Name == "page_size" && n > 0) size = n;
            else throw Invalid();
        }
        return new(start, size);
    }
}

public sealed record DrawingReviewView(string Handle, bool Visible, string Status, bool Suppressed, bool AutoUpdate,
    int? Sources, bool Section, bool Hatches, bool? CutKnown, bool LocalCuts, bool Breaks, bool HiddenLines);

public sealed record DrawingReviewDimension(string Handle, bool Visible, string Association, string? View = null,
    string? Issue = null, string? ExactLink = null, double? Nominal = null, double? Projected = null,
    string? NominalComparison = null, string? FactorComparison = null, string? DisplayCheck = null);

public sealed record DrawingReviewFinding(string code, string? view_handle, string? dimension_handle,
    string? related_dimension_handle, string? evidence, double? nominal_length, double? projected_length, string action);

public static class DrawingReview
{
    // A projection link requires actual local view identity. Independent dimensions
    // and unsupported types cannot establish or disprove a projection relationship.
    public static object Read(IReadOnlyList<DrawingReviewView> views, IReadOnlyList<DrawingReviewDimension> dimensions,
        DrawingReviewRequest request, int room, Action cancel)
    {
        var findings = new List<DrawingReviewFinding>();
        var known = views.Select(v => v.Handle).ToHashSet();
        var linked = new HashSet<string>();
        var first = new Dictionary<string, DrawingReviewDimension>();
        int verifiedLinks = 0;
        foreach (var d in dimensions)
        {
            cancel();
            void Add(string code, string action, string? evidence = null, string? related = null) =>
                findings.Add(new(code, d.View, d.Handle, related, evidence, d.Nominal, d.Projected, action));
            if (!d.Visible) Add("dimension_hidden", "Check entity visibility and the dimension layer before relying on this annotation.");
            if (d.Association != "linked" || d.View == null || !known.Contains(d.View))
            {
                string reason = d.Association == "linked" ? "view_not_on_layout" : d.Issue ?? d.Association;
                Add(d.Association switch
                {
                    "inactive" or "inconsistent" => "dimension_link_inactive",
                    "independent" => "no_stored_projection_link",
                    _ => "dimension_link_unverified"
                }, "Inspect the dimension and its intended view. Confirm whether independent annotation is intentional.", reason);
                continue;
            }
            verifiedLinks++;
            if (d.Visible) linked.Add(d.View);
            if (d.NominalComparison == "mismatch")
                Add("projected_value_conflict", "Compare the stored nominal length with the physical projection and source geometry.");
            else if (d.NominalComparison != "match")
                Add("projected_value_unverified", "Check the native measurement and view scale.", d.Issue);
            if (d.FactorComparison == "mismatch")
                Add("measurement_scale_differs", "Check the dimension factor against the view scale.");
            else if (d.FactorComparison != "match")
                Add("measurement_scale_unverified", "Inspect the native measurement factor and projection scale.");
            if (d.DisplayCheck == "requires_review")
                Add("dimension_text_unverified", "Check displayed text, units, overrides and rounding against the native value.");
            // ExactLink contains the view, source, kind, measurement direction
            // and stored marker parameters. Equal positions alone never qualify.
            if (d.ExactLink == null) continue;
            if (!first.TryGetValue(d.ExactLink, out var other))
            {
                first.Add(d.ExactLink, d);
                continue;
            }
            bool conflict = d.NominalComparison == "mismatch" || other.NominalComparison == "mismatch";
            Add(conflict ? "repeated_link_value_conflict" : "repeated_dimension_link",
                "Compare both dimensions on these stored anchors. Confirm reference intent before changing either.",
                "same_native_anchors_and_measurement_kind", other.Handle);
        }
        foreach (var v in views)
        {
            cancel();
            void Add(string code, string action, string? evidence = null) =>
                findings.Add(new(code, v.Handle, null, null, evidence, null, null, action));
            if (v.Suppressed || !v.Visible) Add("view_hidden", "Check suppression, entity visibility and the view layer.");
            if (v.Status != "Ok" || !v.AutoUpdate)
                Add("view_update_review", "Check current view geometry against the source before dimensioning.", v.Status);
            if (v.Sources is null or 0)
                Add("view_source_unverified", "Inspect the top-level inventory and source_identity_view_handle before inferring source coverage.",
                    v.Sources == 0 ? "empty_top_level_inventory" : "inventory_unavailable");
            if (!linked.Contains(v.Handle))
                Add("no_visible_verified_dimension_link",
                    "Check whether this view needs dimensions or is covered elsewhere. Use dimension_coverage with the intended datums.");
            if (v.Section || v.LocalCuts)
                Add(!v.Hatches ? "section_hatches_hidden" : "inspect_section",
                    "Inspect the cut, voids and material in capture_view. Use section_material_check for supported section geometry.",
                    v.CutKnown == false ? "cut_details_unavailable" : v.LocalCuts ? "local_cut" : "section");
            if (v.Breaks || v.HiddenLines)
                Add("inspect_visibility", "Inspect edge visibility and extension lines in capture_view before placing dimensions.",
                    v.Breaks ? "view_breaks" : "hidden_lines_enabled");
        }
        if (views.Count == 0)
            findings.Add(new("no_drawing_views", null, null, null, "no_native_drawing_views", null, null,
                "Check the selected layout. Use inspect_objects for ordinary 2D geometry."));
        if (request.StartIndex > findings.Count)
            throw new DomainException("INVALID_ARGUMENT", "Drawing review start_index exceeds the findings inventory.");
        int next = request.StartIndex;
        long used = 1536;
        var page = new List<DrawingReviewFinding>();
        while (next < findings.Count && page.Count < request.PageSize)
        {
            cancel();
            used += JsonSerializer.SerializeToUtf8Bytes(findings[next], Wire.Json).Length + 1;
            if (used > room)
            {
                if (page.Count == 0) throw new DomainException("RESPONSE_LIMIT_EXCEEDED", "One drawing review finding exceeds the available response budget.");
                break;
            }
            page.Add(findings[next++]);
        }
        return new
        {
            scope = "Stored top-level paper views and dimensions. Visibility uses native flags and layers. Verified links require a local single-source view. Review findings are inspection leads. No standards, tolerances, feature completeness, viewport clipping, rendered readability or regeneration are certified.",
            view_count = views.Count,
            dimension_count = dimensions.Count,
            verified_link_count = verifiedLinks,
            finding_count = findings.Count,
            start_index = request.StartIndex,
            next_index = next == findings.Count ? (int?)null : next,
            page_complete = next == findings.Count,
            findings = page
        };
    }
}
