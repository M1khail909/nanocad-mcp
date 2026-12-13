# Review a parametric part before an edit

[Capabilities and limitations](capabilities.md) · [Dependent work planes and editable Boolean features](dependent-planes-and-booleans.md)

Suppose a change to a bracket's thickness could move a mounting hole. Start with the current part handle and its stored history. If the change starts at a named variable, use `get_model_variables` with the part's `handle` and the current `variable_id`. The `parameter_impact.driver_review` object lists the variables and objects reported for that driver, other consumers reached through variables, native constraint bindings and any missing inventories. Counts cover observed, distinct IDs. The variable count includes the driver. The downstream history count excludes the initial feature consumers.

Select one of the part's native feature IDs, a sketch, a profile or the support in question. Use `inspect_model_history` with `include_change_review`. Replace all example IDs, handles and the revision with current values. Omit `review_layout_handle` if only the part is of interest.

```json
{
  "bridge_instance_id": "8893e643-b2dd-4aa0-b952-4afabfa2399c",
  "document_id": "c2a6f635-cf23-44dc-8361-ac89c09507c2",
  "expected_revision": "8",
  "handles": ["1D3"],
  "history_focus": "{7D454AA3-A8E9-4F02-B28E-D813A81D4F2F}",
  "include_change_review": true,
  "review_layout_handle": "238"
}
```

The result is under `items[0].dependency_trace.change_review`. This read includes downstream history. A separate `history_focus` of `issues` diagnoses existing rebuild errors.

| Question | Evidence to inspect |
| --- | --- |
| Which consumers should I check? | `impact.direct_ids` contains consumers with a witnessed direct link. `impact.transitive_ids` contains consumers reached through intermediate IDs. Follow `shortest_observed_paths` by `previous_id` and check `links` for each edge's source. |
| Which other inputs are involved? | `impact.input_only_ids` includes upstream sketches and supports, including other inputs to affected consumers. An input's other users need not be downstream of the selected edit. |
| Where might a link be fragile? | Check `distance_unknown_ids`, external IDs, inventory differences, `returns_to_selection`, `gaps`, suppression and end-of-part state. A native recursive list can establish a dependency without identifying any intermediate feature. A missing creator for a stored face leaves motion unresolved. |
| Can a profile affect several features? | `profiles` gives the stored backlink alongside distinct observed uses by local extrusions, revolutions, sweeps and lofts. Review `shared_profile_ids` before editing a contour. A backlink can identify just one user. |
| How constrained is each sketch? | `sketches` gives its role, support, available geometry counts, constraint types, dimension and variable IDs and equation-based mobility. Examine `relation_findings` for implied, partly implied or conflicting relations and their witnesses. Unknown degrees of freedom carry no conclusion about rigidity. Deliberate motion and shared geometry can be valid design choices. |
| Which annotations merit inspection? | `drawing` matches the body to views and dimensions with stored local view anchors on the selected paper layout. Check `drawing_state` and the unclassified entries. A dimension attached to a view can measure a different feature. Other layouts remain outside this read. |

This review reads the current revision without changing the part, solving a sketch or regenerating a view. A later cut can intersect different material when thickness changes even if its sketch has no observed link to the thickness driver. Missing paths never establish physical independence. After changing thickness, check the actual hole position, retained support, edited dimensions and the relevant drawing view.

## Keep the intended depth and spacing

A blind cut has a finite depth. Switching a single-sided cut to through-all can remove its depth variable. Check the control, formula, description and consumers first. Keep a driven depth in distance mode if the design depends on it. A through-all reach may change with the size of the stock. When you restore a blind cut, read the current depth ID and measure the floor on a section.

For a pattern driven by a sketch, check the seed profile and its parent before changing the part. Measure actual centers and the remaining material at the outer edge after regeneration. On a path array use the occurrence transforms to check the intervals. If you reopen the drawing, count the displayed instances again.
