# Reviewing a production drawing

Use `get_drawing_views` on one paper layout with the current bridge, document and revision. Add `"drawing_review": {}` to that request separately from other view selections. The read does not regenerate views. A summary gives the total views, dimensions, verified projection links and findings. Each finding identifies the affected sheet objects, evidence and a suggested inspection. Follow `next_index` using `drawing_review.start_index` at the same revision. Set `page_size` to request a shorter page.

A visible linked dimension can document another view's feature. A view with no visible verified links is a prompt to check intent. Independent annotations, unsupported measurements and multi-source views remain unverified. Compare the reported nominal length and projected physical length before editing a conflicting value. Repeated links require matching native view and source identities, measurement kind, stored markers, parameters and anchor data. Check whether a repeated dimension deliberately provides reference information.

Inspect the rendered sheet with `capture_view`. Visibility flags cover entity and layer state, suppression, hatches, hidden lines and view breaks. They cannot prove that labels fit, a viewport shows the feature, or a cut passes through the intended detail. Use `dimension_crossings` for selected dimension text and `section_material_check` for supported sections.

## Checking a hole scheme

In [dimension coverage](dimension-coverage.md), add `"include_review": true` inside `dimension_coverage` on either the selected projection or ordinary 2D objects. Each position returns `review.missing_roles`, `disconnected_axes` and `actions`. A disconnected axis has verified links between selected centers but no path to its chosen datum. A missing depth can mean no depth line was specified. Identify the correct line in a suitable view or section.

Each dimension reports a possible `duplicate_of`, whether it `closes_coordinate_loop`, and any suggested review action. Only counted, verified dimensions participate. The closing link depends on inspection order. A redundant chain can be deliberate. A hidden, detached or conflicting dimension retains its evidence and cannot satisfy a missing role. Include explicit `dimension_handles` when checking detached annotations.

This is a review of the selected geometry and stored relationships. It cannot infer unspecified manufacturing requirements, shared notes, symmetry, tolerances or compliance with a drafting standard.

## SDK scope

The local nanoCAD 26 MultiCAD.NET reference documents `DrawingView.GetTop3dEntitiesInView` as a top-level source inventory and `ShowHatches`, `ShowHiddenLines` and `EnableAutoUpdate` as flags. The implementation uses these properties and native stored anchors. It compares the natural value in `McDimension.Value` separately from text. Numeric agreement uses the existing measurement consistency check and assigns no design tolerance.
