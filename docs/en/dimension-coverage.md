# Hole coordinates and dimension coverage

## Create a coordinate

Use `create_entities` in the active paper space. Select an ordinary, automatically updated projection of one local solid. Read its current `get_drawing_views` geometry first. A straight edge uses the row's `index`. A visible full circle uses its integer `view_marker`. Keep the same expected revision for the write.

```json
{
  "type": "Dimension", "kind": "projected_aligned", "view_handle": "A7",
  "direction": "horizontal", "axes": "view",
  "line_index": 4, "endpoint": "start", "circle_center_marker": 19,
  "dimline_point": [70, 30]
}
```

Choose `horizontal` or `vertical` in explicit `view` or `sheet` axes. A datum edge must be perpendicular to that direction. Choose its actual `start` or `end`. For a center pair, replace all three selection fields with `"circle_center_markers": [19, 26]`. Omitting both direction and axes on a pair still measures aligned distance. Place the dimension line in sheet XY, offset from both picks.

The bridge checks the original native point references, drawing owner, resident extension points, direction and physical nominal. On a 1:2 view the denominator is 2. Two points 15 and 20 sheet units apart along X and Y give coordinates 30 and 40 and aligned distance 50. Unverified creation after native insertion can leave an unknown outcome. Inspect the actual objects before any further write.

## Read coverage

Use a separate `get_drawing_views` request with the layout, `geometry_view_handle`, revision and these options.

```json
{
  "dimension_coverage": {
    "axes": "view", "x_datum_line_index": 4, "y_datum_line_index": 1,
    "circle_markers": [19, 26],
    "depths": [{"circle_marker": 19, "view_handle": "C3", "line_index": 6}]
  }
}
```

For ordinary WCS XY geometry, use `inspect_objects` with the selected circle and line handles in one space. Include all source handles in `handles`. Use `sections: []` for a compact read.

```json
{
  "handles": ["4A", "4B", "50", "51", "52"], "sections": [],
  "dimension_coverage": {
    "x_datum_handle": "4A", "y_datum_handle": "4B", "circle_handles": ["50", "51"],
    "depths": [{"circle_handle": "50", "line_handle": "52"}]
  }
}
```

X uses a vertical edge and Y a horizontal edge. Depth is optional per hole. A mapping declares which measured line represents a hole's depth. For projections choose a line on another view of the same body on this sheet, including a supported straight section. The bridge checks both ends of that line. It cannot infer a hole's depth from a plan circle. Set `require_depth: true` to require depth for every selected position. Unmapped required depths stay `not_confirmed`.

- `positions` lists signed coordinates, diameter, requested depth and a direct or chained witness per axis. Follow `from` to the previous center or datum. Projected source keys use `view_handle:marker` and ordinary keys use entity handles.
- `dimensions` supplies actual refs, evaluated points, association state, nominal, scale, units, physical length and stored text. `displayed_text` comes from the stored dimension block when available. A numeric DWG literal matching a linked native nominal confirms only its current value. Other overrides remain open for review. Check rendered legibility separately.
- Supply `dimension_handles` to restrict the candidate set or inspect a known detached dimension. By default the reader finds relevant stored projection links or follows selected ordinary curve reactors. Unclassified objects cannot establish a hole identity through visual coincidence.
- `confirmed_count` covers all selected circles. Read pages with `start_index` and `page_size`. Continue from `next_index` at the same revision until `page_complete`. Positions precede dimension evidence.

Only verified links between the selected sources count. `not_confirmed` leaves open the possibility of valid coverage through symmetry, a table, a note, an unselected intermediate center or an unreadable association.
