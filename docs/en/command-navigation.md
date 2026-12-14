# Finding an edit

[Documentation](index.md) · [Capabilities](capabilities.md)

Tell the assistant what should change, what should remain editable and which objects must stay in place. You do not need to name an MCP tool. For example, “Round only the four vertical outside edges of the plate. Leave the openings and both flat faces unchanged.”

A direct solid and a feature in a part can look identical. The assistant should inspect the intended object first. On an independent solid the target may be a set of current boundary edges. On a part it may be an existing feature or a dimension in a sketch.

## How the assistant finds the command

`get_guidance` with `topic="commands"` lists sections and groups. Select a group directly to see the relevant readers and actions. A section limits the results to that area. Omit it to see all applicable tools in the group.

| Intended change | Group | What matters |
| --- | --- | --- |
| Round edges of a direct solid | `solid_finishing` | Select current boundary edges in the B-rep and use the same topology snapshot. |
| Add a retained fillet to a part | `part_finishing` | Inspect the model history and native model edges. |
| Change the profile driving an extrusion | `part_profiles` | Match the extrusion and its current input. Read the replacement profile's parent sketch and token together. |
| Change an internal sketch dimension | `part_sketches` | Inspect the constraint and its dimensional control. Preserve formulas and driven relationships. |
| Change the pitch of an associative drawing array | `drawing_arrays` | Keep the path unchanged. Verify actual positions of the elements. |
| Change an existing sheet viewport boundary | `layouts_viewports` | Match the viewport and closed boundary on the intended sheet. |
| Edit a formula in a table | `table_cells` | Identify the anchor cell and check its evaluated value. |

A focused group request uses the same read-only guidance tool as the full index.

```json
{"topic":"commands","group":"part_profiles"}
```

After selecting the tool and variant, request the exact item and its observation hints.

```json
{"topic":"operation","operation":"modify_entities","variant":"set_model_extrusion_profile"}
```

Use `topic="schema"` with the same tool and variant for all request fields. A read that accepts `prepare_for` can supply the values it observed. The assistant still chooses the intended target, replacement and new values. Refresh the relevant reads if the drawing changes.

Use `topic="result_schema"` for output fields. On `inspect_solid_topology`, a selector such as `brep.edge_query` applies to the result. For the input schema omit the selector and use the appropriate identity space in the query.

## Existing integrations

All existing write tools and selectors remain available. The tool-wide operation index for creation and editing is now shorter. Request `topic="manual"` with the tool name in `operation` for the full operating notes. The section routes and flat lists of variants remain available for clients that already use them. A listed route can still have geometry or host limitations. Check the exact operation before relying on it.
