# Bore profiles and material checks

[Capabilities and limitations](capabilities.md) · [User guide](user-guide.md)

Use `inspect_solid_topology` to examine one top-level Model Space solid in the current drawing. This read works with the solid's boundary representation (B-rep) and needs no feature history.

## Select the walls

1. Supply the current `bridge_instance_id`, `document_id`, `expected_revision` and solid `handle` on every call.
2. Request `face_query` with `identity_space="brep"` and `surface="cylinder"`. Narrow the candidates by direction, radius or distance to a datum. Omit `cylinder_role` when a transverse passage might interrupt the wall.
3. Review the axis, radius, unresolved entries and all relevant pages. Take each selected cylindrical wall's `native_id` and the body's `snapshot_token` from that result. Reacquire both after an edit. Model-history face IDs belong to a separate identity space.
4. Choose one focused query. Use `bore_query` with `face_id` and `snapshot_token` for one hole, or `bore_group_query` for comparisons and optional material checks.

The example shows the focused portion of a group request. Replace the illustrative IDs and token with the current values. The part in this example requires 7 drawing units of material. The additional point requests a transverse check at Z = 13 for parallel vertical channels.

```json
{
  "bore_group_query": {
    "face_ids": ["12", "18", "31"],
    "snapshot_token": "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
    "material_check": {
      "minimum_material": 7,
      "section_points": [[0, 0, 13]]
    }
  }
}
```

Omit `material_check` to compare profiles alone. To measure only the bottom and side passages of one bore, pass one wall in `face_ids` and omit `section_points`. Supply the nonnegative `minimum_material` from the part requirements. The tool has no default thickness requirement.

## Interpret a profile

Each `station` is a signed distance along the reported unit axis. Its WCS position is `axis_origin + axis_direction × station`. The native axis can point toward either end. Use `ends[].center_wcs` and the end kinds to find the entry and bottom.

- `stages` contains cylindrical diameters, spans and depths measured between complete circular rims. `shoulder_face_ids` identifies the connecting annular seats.
- `conical_sections` gives the diameters at both stations, axial depth and full included angle in degrees. A widening entrance is a `flared_opening`. A cone can also join two cylinders, end at a smaller opening, meet a flat floor or reach a verified `conical_bottom`. The supporting apex can lie beyond the trimmed face. Only a confirmed tip contributes the apex as an actual end.
- `cylindrical_depth` sums the measured cylindrical stages. `total_depth` spans both verified ends, including conical lengths. It is null for a partial profile. For example, a 14 mm cylindrical stage followed by a 4 mm conical bottom gives 18 mm total depth.
- `side_passages` identifies actual lateral intersections by shared B-rep edges. It includes the branch axis, the closest station on the main axis, and the far rim and termination when resolved. Check `profile_complete` before using the branch for comparison.
- `form` distinguishes `through`, `blind`, `enclosed` and `partial`. A cone alone cannot establish a thread, tooling choice or manufacturing method.

## Compare a group

`selections` maps each measured wall to a profile. Selecting two cylindrical stages of the same recognized bore counts that bore once. `groups` lists `member_face_ids` and the count in each group, including singletons.

The comparison permits WCS translation and compensates for opposite native axis signs. Every pair in a group must agree within the reported native point and vector tolerances. The comparison includes both ends, the order and dimensions of the cylindrical and conical spans, shoulders, and the positions, diameters, directions and limits of side passages. An Ø8 through hole, an Ø8 blind hole and an Ø8 hole with a lateral opening can have three distinct profiles. The native tolerances apply to geometric comparison. They do not specify manufacturing tolerances.

Unclassified boundaries, interrupted rims and incomplete branch limits can prevent a count. Read `unresolved` at both the group and profile levels. Counts cover only the selected, comparable bores.

## Check the material

The tool intersects the body with native section planes and classifies finite intervals on each measured line. Each `probe` gives the participating face IDs, axial stations, WCS endpoints, section normal and ordered `intervals` with their WCS limits. Distances start at `from_wcs`.

| Probe kind | Sample location | Meaning of `measured_material` |
|---|---|---|
| `web` | Between parallel channel axes at each shared stage midpoint, branch station and requested depth. For nonparallel channels, use the closest approach inside the finite spans or a connecting segment near an axis crossing. | Shortest contiguous material interval along the sampled segment. |
| `bottom` | From the final stage along the bore axis through the measured floor or tip and beyond the body. | First material interval starting at the verified bottom. |
| `side_passage` | From the main channel toward a verified transverse passage. | Zero when the complete segment is void. |

A `breakthrough` records a continuous void along the segment. `interrupted` indicates multiple material intervals separated by another void. Inspect the coordinates of each interval to locate that interruption. If two boundary curves report the same crossing within `point_tolerance`, the check retains the shorter material span. An ambiguous tangency stays unresolved.

A measured thickness equal to the requested threshold `meets_minimum`. A thinner interval is `below_minimum`. The threshold comparison is separate from the geometric condition, so even a zero threshold preserves the breakthrough indication.

Check `material_check.unmeasured` and every unresolved probe for missing depth coverage, unsupported boundaries or ambiguous contacts. A missing observation carries no thickness verdict. `all_samples_resolved` and `complete` concern the requested observations. Neither certifies a minimum throughout the body or between the measured planes.

For programmatic use, request `get_guidance` with `topic="result_schema"`, `operation="inspect_solid_topology"` and `variant="brep.bore_query"` or `variant="brep.bore_group_query"`.
