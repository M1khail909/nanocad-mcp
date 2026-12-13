# Recognizing features on an existing solid

Use `nanocad.inspect_solid_topology` with `recognition_query` to inspect a single top-level Model Space Solid3d, including an imported solid without editable history. The reader follows actual face loops and shared edges. It makes no changes and does not reconstruct an operation tree.

The example below shows the query field only. Send it alongside the current bridge, document, revision and handle. Use the output variant `brep.recognition_query` for the focused result schema.

```json
{
  "recognition_query": {
    "category": "pockets",
    "page_size": 15
  }
}
```

Start with `{}` to browse all categories. To continue, supply the returned `next_index` as `start_index`, the same `snapshot_token` and the same filters at the same revision. Add `face_id` and the token to limit findings to one current B-rep face. A model face GUID is a different identity. Reacquire IDs and tokens after any change.

## Interpreting the evidence

Each item gives its native `face_ids` and `edge_ids`, WCS points and directions, measurements, confidence and the basis for the conclusion. Lengths use drawing units and areas use squared drawing units. The `coverage` counts refer to the whole observed solid. The `complete` flag closes the current page sequence. Unsupported surfaces, trims and unresolved section probes can still limit recognition.

| Category | Evidence and interpretation |
| --- | --- |
| `pockets` | A planar floor and a translated inner rim share all measured side faces. Supported closed profiles are rectangles and obrounds. Check for cuts through the side walls. |
| `slots` | An obround requires equal semicircular ends and two parallel rails. A floor and a rim suggest a blind slot. Two opposed rims suggest a through opening. Opposing steps can also identify a straight channel whose ends need inspection. |
| `ribs`, `steps` | A raised profile or two opposing ledges can indicate a rib. A step reports measured rail length and elevation between co-directed supports. |
| `axes` | Infinite cylinder supports and coincident axis pairs use native point and vector tolerances. Distinguish a bore from a pin with material evidence. |
| `repetitions` | Compare cylindrical bands with two complete circular ends, equal radii and spans, parallel axes and coplanar centers. Reports include uniform rows and circles when spacing checks pass. The first point is the group center. The adjoining geometry can differ. |
| `symmetry` | A proposed plane must reflect every band center in the reported group onto a unique member. The reader tests two directions at most per group. Other parts of the solid may be asymmetric. |
| `datums` | Planar supports are ranked by integrated trim area. Annular lands get a separate radial width. Confirm machining and assembly references before using a candidate. A plane origin may lie inside a hole. |
| `adjacency` | One shared native edge, planar normal angles, transverse cylindrical rims and analytic tangent generators. Tangency is evaluated only on supported straight generators. |
| `walls` | Opposed planar interiors and overlapping coaxial bands supply local probes. A wall thickness requires a native section with material along the whole chord and void beyond both ends. Only `section_verified` findings have a thickness. |
| `quality` | Reports edges and areas at native numerical tolerance, unusual edge incidence including possible seams, optional size limits and unavailable measurements. A warning alone does not establish an invalid solid. |

## Local requirements

Set `minimum_edge_length` and `minimum_face_area` in `quality` or `all`. Set `minimum_wall` in `walls` or `all`. Supply positive thresholds from the actual requirements. With no thresholds the reader makes no manufacturing acceptance decision.

Planar areas come from complete native line, arc and circle trims with the inner loops subtracted. Full cylindrical band areas use the measured radius and axial extent. Partial cylinders and unsupported surfaces remain unmeasured. An isolated point, support separation or an unresolved section cannot establish a wall thickness. Use `analyze_geometry` with `minimum_wall` to choose additional sample sections. Use [bore inspection](bore-inspection.md) to trace stage depths, side passages, material and candidate repeated bore profiles.

## Implementation references

The geometry reader uses the nanoCAD 26 SDK .NET declarations for `Brep`, `Face.Loops`, `BoundaryLoop.Edges`, `Face.IsOrientToSurface`, `Solid3d.CopyEdge`, `ExternalBoundedSurface.BaseSurface` and `Solid3d.GetSection`. The current installed managed library exposes these members. Support extraction uses the same ownership checks as the direct measurement reader. Derived areas and feature labels are computed by the bridge. The operation never depends on native face area, database face copies or a guessed relation between B-rep and model IDs.
