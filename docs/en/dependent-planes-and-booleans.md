# Dependent work planes and editable Boolean features

[Capabilities and limitations](capabilities.md) · [User guide](user-guide.md)

Work in a named drawing with Model Space active and millimeter units. Each example is a single operation in `modify_entities`. Supply the current bridge, document, revision and a fresh operation ID in the enclosing request. Replace all sample handles, native IDs and tokens with values from the current drawing.

## Locate a slot from the midplane or maintain a setback

Read the part's `last_item_id` with `inspect_model_history`. Then call `inspect_solid_topology` with the same handle and `include_native_model_faces=true`. Use `model_face_id` values and the `face_token` from that part's `native_model_faces` inventory. Check the reported planes and normals before selecting faces.

For a reference halfway across a part, select two distinct parallel planar faces of that part. Opposing normals are allowed. This operation creates the native middle plane.

```json
{
  "operation": "create_model_datum_plane",
  "handles": ["A8"],
  "name": "Slot reference",
  "expected_last_item_id": "{EA83B708-D106-4D64-A238-A2A1D53D88FB}",
  "definition": {
    "kind": "middle_plane",
    "face_token": "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
    "face_id": "{59C98789-A1FB-46C6-8477-0134D8F5A3C8}",
    "second_face_id": "{7BCD30E7-98A6-4305-827D-CCC3ACDEE2BB}"
  }
}
```

For a setback, use a different name and replace `definition` with the following object. A negative distance moves against the selected face's measured normal. With a right face at X = 40 and a normal pointing along positive X, this places the plane at X = 35.

```json
{
  "kind": "face_offset",
  "face_token": "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF",
  "face_id": "{7BCD30E7-98A6-4305-827D-CCC3ACDEE2BB}",
  "offset": -5
}
```

Read `model_datum_planes[0].datum` and keep its `plane_id`. Check `last_item_id` before the next write. A face-bound plane can itself become the terminal item of the part. Query `inspect_model_history` with `datum_plane_ids` to refresh the following values.

- `parallel_relationship` reports the actual source body and faces. `signed_offset` and, for a middle plane, `signed_face_separation` are measured along the first face normal. The native scalar driver can use a different reference frame.
- `plane_wcs` reports the physical plane and its current axes. Use points on this plane for `create_model_sketch`. Set `support.kind` to `workplane`, `support.plane_id` to the returned ID and `support.expected_datum_token` to the current `datum_token`. For `add_model_mirror`, use `definition.datum_plane_id` and `definition.expected_datum_token`.

Use `create_model_profile_on_sketch` and `add_model_extrusion_from_profile` with `part_operation="cut"`. A one-sided cut puts one wall on the reference plane. To extend 4 mm toward negative X, choose `distance=4` and `direction="positive"` when the sketch normal points toward negative X. Choose `direction="negative"` for the opposite normal.

A centered recess needs equal depths on both sides of the sketch. Pass the cut ID in `extrusion_extent_ids` to `inspect_model_history`. Use its current `extent_token` and linked profile and sketch IDs in `set_model_extrusion_extent`. In the housing example, this `definition` produced a 4 mm slot spanning 2 mm on each side of the plane.

```json
{"extent":"distance","direction":"symmetric","native_distance":4,"taper_angle":0}
```

### Check a width change

In the checked housing, the left face stayed at X = 0 as `set_model_parameter` moved the right face from X = 40 to X = 52. The two slots were cut at separate Y positions. Both retained their original planes, sketches, profiles and extrusion features.

| Reference | Slot walls at width 40 | Slot walls at width 52 |
| --- | --- | --- |
| Middle of the parallel faces | X = 18 and 22 | X = 24 and 28 |
| Setback of 5 mm from the right face | X = 33 and 37 | X = 45 and 49 |

For the setback, `signed_offset` stayed at −5 mm even though `native_parameter` read 0. Use the physical separation and source IDs to verify the relation. Read the complete variable inventory before an edit. After the change, inspect the plane, sketch support and cut. Use `analyze_geometry` with `mode="section_material_intervals"` through each recess and below its floor. A lost reference requires a new inspection. A nearby face does not establish continuity of the original reference.

## Inspect the result without disturbing its drivers

In a named DWG, `capture_view` with `source="current_drawing"` can disturb model variable references while cloning a part with a sketch on a middle plane. The bridge checks for this relationship before cloning and returns `DRAWING_CLONE_UNSAFE` with the body handle, sketch ID and plane ID. Use the live window source for unsaved work. Use `saved_drawing` when the file on disk contains the intended state. The saved source retains the current camera.

Check `get_model_variables` for `selected_metadata_complete` and `unavailable_variable_ids`. A partial result describes the available variables within the query. Refresh the full inventory before an edit that requires complete driver information.

## Combine two existing construction bodies

Choose two distinct, independently editable bodies. Use the first handle for the target and the second for the tool. Read each terminal history ID immediately before combining them. The operation consumes the inputs as native Boolean operands. Use the returned result handle for subsequent work.

| Operation | Intended material | Receipt |
| --- | --- | --- |
| `add_model_boolean_join` | Union of the bodies | `model_boolean_features` |
| `add_model_boolean_intersect` | Common solid volume | `model_boolean_features` |
| `add_model_boolean_cut` | First body minus second body | `model_boolean_cuts` |

```json
{
  "operation": "add_model_boolean_intersect",
  "handles": ["AC", "F4"],
  "expected_last_item_id": "{0C842795-5984-4559-B6B2-46F1280489E1}",
  "expected_tool_last_item_id": "{00CC361B-079C-4B4B-959D-C1E6198D33F2}"
}
```

Contact alone supplies no common solid volume. An empty intersection is rejected when identified before insertion. For a join, check connectivity and any separate material regions. The native kernel determines whether it can form a result. Existing operands with linked sheet views require a separate workflow that preserves the view sources.

The tested Join accepted two blocks with a shared face and produced continuous material through that face. It also accepted blocks separated by 15 mm. In the second case the same Join feature retained two distinct regions with the full gap. When the part must be continuous, inspect the intended connection with `analyze_geometry` in `section_material_intervals` mode. A successful Join alone does not establish connectivity.

Use `result.handle` and `feature_id` from the receipt in `inspect_model_history`. Set `history_focus` to that feature ID and `include_downstream_history=true`. In the Boolean node's `parameters`, compare `operation`, `first_body_id`, `other_body_ids` and `operand_histories` with the original construction. Each available input history reports its current host Boolean, terminal and native item IDs. The first body can own the Boolean feature itself. In that case the top-level body has a null `host_boolean_feature_id` and the separate tool points back to the feature. Recheck these links after editing the driving geometry. Inspect sections at the relevant heights to confirm the material change.

For example, the checked plate extended from X = 0 to X = 50. A cylinder centered at X = 48, Y = 14 overlapped the right edge. Changing the original circle radius from 4 to 6 with `set_drawing_radius` moved the outer edge of the union from X = 52 to 54. In a separate intersection the common material expanded from X = 44–50 to X = 42–50. Sections through Y = 14 at Z = 3 and 9 confirmed both changes. Each result retained both input histories.

Use `capture_view` to review the complete feature group. Native Undo and rollback are not guaranteed. A started failure can leave partial construction. If the outcome is unknown, inspect the recorded operation and the actual drawing before further edits.
