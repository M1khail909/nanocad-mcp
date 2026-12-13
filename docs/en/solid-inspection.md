# Inspect solids in a part

[Capabilities](capabilities.md) · [Recognize features](solid-recognition.md) · [Geometry review](geometry-review.md)

Choose the datums, section plane, units and acceptance criteria before measuring. Resolve the current Model Space solid handles with the current bridge, drawing and revision. Reacquire them after editing. The fragments below illustrate tool fields. Add the current session fields and replace the example handles and coordinates with those of the actual drawing.

## Choose a 3D view

For a smooth view of the current part in Model, frame it with `set_view` and request `capture_view` with `source=current_drawing` and `drawing_style=inspection`. Leave out `solid_view` for this view. The detached render can hide facet lines on round faces even when the editor uses `shaded_edges`. It leaves the solid and editor display unchanged. Omit `drawing_style` to check original colors or a paper layout.

For solid volume, centroid and bounds, request `inspect_objects` with `sections=["geometry"]`. Use the curve metrics mode for curves. After a rebuild, a capture may report `CAPTURE_CONTEXT_CHANGED`. Refresh the document, revision and camera before retrying the image. Preserve the completed edit.

## Look through an isolated section

Use `capture_view` to inspect the current drawing without changing the editor camera. The following section uses local X along world X and local Y along world Z.

```json
{
  "source": "current_drawing",
  "drawing_style": "inspection",
  "solid_view": {
    "mode": "section",
    "handles": ["1D3"],
    "context_handles": ["1D4"],
    "workplane": {
      "origin": [0, 20, 0],
      "x_axis": [1, 0, 0],
      "y_axis": [0, 0, 1]
    },
    "window": [[-5, -5], [65, 45]]
  }
}
```

Select top-level Model Space `Solid3d` objects. Omit `context_handles` to see just the foreground. The optional `window` uses two increasing local XY corners. Omit it to fit the foreground. Supply a WCS `origin` and `normal` instead of `workplane` if the orientation within the plane is unimportant. Specify both unit axes when matching a scan or a cropped detail.

In `edges` mode the projection includes hidden edges. A curved surface may have a visible silhouette without a corresponding B-rep edge. In `section` mode inspect the section status and fill before interpreting material. An open boundary or unavailable cut cannot demonstrate a void. Review the ordinary shaded view separately for appearance, orientation and context.

## Measure a wall or a gap

Use `analyze_geometry` with the same plane and local window. Extend the window across the wall into empty space at both ends. One solid requests wall measurements. Two distinct solids request directional gap and overlap measurements.

```json
{
  "mode": "section_scan",
  "handles": ["1D3", "1D4"],
  "workplane": {
    "origin": [0, 20, 0],
    "x_axis": [1, 0, 0],
    "y_axis": [0, 0, 1]
  },
  "window": [[-5, -5], [65, 45]],
  "scan_step": 1,
  "start_index": 0,
  "page_size": 64
}
```

`scan_step` sets the maximum pitch. The tool distributes vertical centerlines evenly, followed by horizontal centerlines. For each page, inspect `page_minimum`, its world points and the individual line statuses. Continue with `next_index` as `start_index` at the same revision and with the same geometry. Compare the minima across pages. A missed line, tangent or clipped interval can leave a measurement unresolved.

Supply `required_minimum` only for a specified requirement. Read `threshold_status` with its coverage. A measured failure is useful even on a partial page. A sampled pass covers only the tested lines. Refine the spacing near small values and check other section planes or orientations. Use `minimum_wall` for selected probes.

For a passage along a retained guide, `passage_sections` accepts `max_station_spacing` to insert additional stations. Check blocked and side-open stations separately. Use `helix_deviation` to compare a retained winding curve against its intended cylindrical helix. Neither operation establishes clearance over an unmeasured interval.

## Locate changed material

In `solid_difference`, supply the reference first and the revised solid second in the same world coordinate system. A placement change also affects the comparison. Review `removed` and `added` independently, even when both solids have equal volume. Supply a `workplane` to section each nonempty difference.

Set `include_components` to `true` to inspect disconnected regions. The bridge separates detached copies of the differences. Where available, `component_review.regions` gives volumes and world bounds for the regions of that side. Use those bounds to choose the next section. A bounding box encloses the change and can include void. If separation is unavailable, the overall difference can still be useful. An unavailable result is inconclusive.
