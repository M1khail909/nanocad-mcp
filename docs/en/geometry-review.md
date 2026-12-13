# Checking geometry against the intended result

These operations read the selected geometry. Include the current `bridge_instance_id`, `document_id` and `expected_revision` with each example. Use the drawing's units. Replace the example handles with current IDs in that drawing.

## Check the material shown on a section

Read `get_drawing_views` with the paper layout and a root section.

```json
{
  "layout_handle": "211",
  "section_material_check": { "view_handle": "55F" }
}
```

The bridge cuts the actual solid on each advancing leg and clips the result at the changes of plane. It compares those regions with the projected hatch boundaries. If the sheet has independent DWG hatches intended to complete this particular section, add their handles in `section_material_check.paper_hatch_handles`. Overlapping hatches count once. A hole in one hatch can be filled by a separate hatch.

* `material_area`, `missing_area` and `excess_area` use squared model units. A hatch in an opening or beyond the material counts as excess.
* Each leg has its original zero-based index and a paper X range. `regions` locates the differences as strips with paper XY vertices. Adjacent strips can belong to one defect.
* A line at a step with material immediately on both sides is a possible seam. Check `possible_seams` visually. The line might be an intended visible feature.

Use this on a healthy, automatically updated, axis-aligned root section of one local solid. The first implementation handles straight edges, parallel cut legs, and normal paper hatches with linear loops. A cropped, suppressed, curved or unverifiable section may return `unavailable`. A boundary check cannot establish hatch spacing, printed appearance or the absence of overlaid graphics. Inspect the actual view with `capture_view`. This read does not change the sheet.

## Measure a joint

Pass Model Space handles to `analyze_geometry` in traversal order. This example checks a smooth join between two curves followed by a deliberate corner. The final entity runs backwards in the drawing.

```json
{
  "mode": "curve_continuity",
  "handles": ["91", "96", "A2"],
  "reverse_handles": ["A2"],
  "gap_tolerance": 0.001,
  "angle_tolerance_degrees": 0.01,
  "curvature_tolerance": 0.00001,
  "expectations": [
    {"joint_index": 0, "expected": "G2"},
    {"joint_index": 1, "expected": "corner"}
  ]
}
```

Choose tolerances for the part. The numbers here only illustrate the fields. Without a gap or angle tolerance the bridge uses native point and direction precision. Omit expectations for measurements alone. Each lightweight polyline segment is one span. Lines, arcs, ellipses and splines contribute one span each. A closed curve is read alone with its seam. Use `closed: true` to include the final join of a chain.

G0 tests position. G1 also requires the same oriented tangent. G2 additionally compares the curvature vectors in inverse drawing units, so it requires an explicit `curvature_tolerance`. Opposite bends of equal radius can have different curvature vectors. A corner must connect and turn beyond the angular tolerance. Missing derivative data leaves the affected decision unresolved. The check concerns span ends and does not inspect internal spline knots or impose constraints.

## Locate added and removed material

Align two Model Space solids in the same WCS and select the reference first. This example includes a horizontal cut at Z = 5.

```json
{
  "mode": "solid_difference",
  "handles": ["53A", "552"],
  "workplane": { "origin": [0, 0, 5], "x_axis": [1, 0, 0], "y_axis": [0, 1, 0] }
}
```

The bridge subtracts independent temporary copies in both directions. `removed` is material present only in the reference. `added` is material present only in the second solid. Shifting a hole adds material at the old location and removes the same volume at the new location. Each direction has its own status, volume and WCS bounds. The optional section can help distinguish multiple changes inside one bounding box.

An empty difference means no remaining positive material in that direction. A failed native operation or an unresolved section is reported separately. A positive result in one direction establishes a change even when the other direction is unresolved. Equal material does not prove equal construction history, annotations or editability.
