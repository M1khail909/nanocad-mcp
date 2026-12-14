# Capabilities and limits

[Home](../../README.md)

nanoCAD MCP connects an AI assistant to a running nanoCAD session. You describe the engineering result; the assistant reads the drawing, chooses supported native operations, makes changes and checks the result. The integration covers ordinary 2D drawings and individual 3D parts. It does not make every nanoCAD command available.

See [installation](installation.md) for requirements and connection instructions, and the [user guide](user-guide.md) for the working process.

## Editing in build 470

| Task | How to specify it | What to check |
| --- | --- | --- |
| Scale an editable part | Give the absolute scale factor. Name a fixed point if a datum must stay put. | In automatic mode nanoCAD can recalculate the center of the current bounds on each change. Verify the position as well as the size. |
| Revise a guided Loft | Identify the section to replace or specify a different centerline or rail. Keep the same mode, number of sections and order. | The selected profiles must belong to the part. Check the history, the retained guides and a section through the modified region. |
| Project curves onto a direct solid | Specify the source curves, direction, target body and a writable destination layer. | Both near and far faces may receive curves. Reversing the vector may give the same results. The output curves are independent. The operation leaves the source curves and solid intact. |
| Inspect a reopened path array | Ask for the stored item count, internal insertions and distinct insertion origins. | Exact matches of coordinates do not prove equal orientation or visibility. Reopening a file can add coincident insertions. The warning leaves them in place. |

Uniform scale is available for supported sketch-based extrusion and revolution histories in a named drawing. To change the scale, it must be the last feature. [Find the corresponding commands](command-navigation.md).

Through holes can retain a numeric depth that has no effect in the current mode. Use the hole mode and the material thickness to determine the actual cut. If a curved Loft section is shown as an outline, use section measurements to verify the material.

## Editing in build 469

[Command groups](command-navigation.md) separate direct modeling from retained features and sketch controls. The assistant can reuse a second profile on a shared sketch and revise a plane driving a mirror when the native history and ownership checks pass. A protected whole-drawing capture can be replaced by a current section or edge projection.

When changing the pitch or count of an associative path array, retain the existing path unless a new curve is intended. Check distinct positions and the number of underlying insertions separately after opening the DWG. Duplicate insertions can persist.

## Engineering review in build 468

Before an edit, [trace drivers, history and sketch constraints](model-change-review.md). For an existing solid, [recognize features](solid-recognition.md) and inspect the supporting measurements. Use [isolated projections and section scans](solid-inspection.md) to examine hidden material and local clearances. For handoff, [review the sheet](drawing-review.md) and read the rendered dimensions. These operations report evidence, coverage and unresolved observations. Confirm the changed part and its drawing after the edit.

## Geometry checks

Use `get_guidance` with topic `schema`, operation `analyze_geometry` and the selected variant. `minimum_wall` reports the shortest observed material chord with its endpoints. `passage_sections` distinguishes enclosed, blocked and side-open sections at sampled stations. Both depend on the chosen samples. `helix_deviation` compares a curve with its intended helix. For clearer solid shading use `capture_view` with `drawing_style=inspection`. Check exact edges with `inspect_solid_topology`.

Inspect profile consumers before editing shared sections. Review `get_drawing_views` dimension crossings for possible drafting conflicts. For path arrays compare the observed item positions with the requested pitch. The host can retain the previous placement. On the tested nanoCAD 26 host, treat `transform_faces`, `remove_faces`, `extrude_faces_along_path` and `imprint_solid` as host-limited. Successful validation alone does not establish execution.

## Part and drawing checks in the development build

For a path-array count increase after reopening a DWG, pass the current array token and count. Omit `path_handle` when retaining the path, even if its source identity is unavailable. Reassigning an arc during the same edit can leave the old geometry. Use the actual insert positions and the drawing to confirm the change. Overlapping inserts can persist and multiply after saving and reopening. The development bridge reports `NATIVE_ARRAY_RETAINED_OVERLAPS` for a verified increase with previously coincident inserts. It leaves those inserts in place.

Use [hole coordinates and dimension coverage](dimension-coverage.md) to check a selected set of hole positions against explicit datums, both on a projection and in ordinary 2D. Check the paper image separately for overlapping leaders, text or lines. A missing association does not rule out a dimension supplied by a note, symmetry or a table.

[Geometry review](geometry-review.md) describes how to check a straight or stepped section against a local solid, measure curve joints and locate added or removed material between two solids. [Bore inspection](bore-inspection.md) covers conical ends, local interruptions and sampled wall and floor thickness. [Dependent planes and Booleans](dependent-planes-and-booleans.md) covers native supports and feature history within a part.

## Sketch degrees of freedom

Part sketches and ordinary drawing geometry can report their remaining local degrees of freedom with driving dimensions held fixed. Preview a group of proposed constraints to see which conditions are independent, already implied or in conflict. Each decision identifies the affected proposal and its reason. A sliding direction can be protected explicitly. An additional geometric condition already implied by the current set is omitted. An overlapping driving dimension requires a decision about which dimension should control the geometry.

Use `inspect_sketch_constraints` for a part sketch and `inspect_constraints` for 2D drawing entities. Pass `proposed_constraints` to preview the changes. When `require_verified_constraints` is set, automatic selection stops before adding a constraint whose independence it cannot verify.

The calculation uses the actual selected geometry, its relations and the sketch plane. Where the native inventory, references or equations are incomplete, the affected count is unavailable. A fully constrained flag alone cannot supply a count. Sketch angles use radians and ordinary drawing angles use degrees.

## Drawing layout and part inspection

Use `inspect_solid_topology` with `bore_query` to measure cylindrical stages, conical entrances and bottoms, shoulders and side passages on a solid. Choose `bore_group_query` to compare selected profiles or check the material between channels and beyond blind bottoms on native sections. Both queries use current B-rep wall IDs and the solid's snapshot token. See [Bore profiles and material checks](bore-inspection.md) for selection, evidence and limits.

`sheet_placement` can check a single dimension label against the actual lines and circular arcs of an ordinary projection. Supply the view and label handles plus the clearance in paper units. An optional label position previews the translated text envelope. A projected diameter can be positioned when it is created. For an existing associated projected diameter with effective DIMTMOVE=2, `set_dimension_text_position` moves its text in paper coordinates and verifies the diameter measurement, both original anchors and its new position. In this movement mode the text can sit away from the arrows without a leader. Inspect the regenerated sheet for legibility.

For tracing a linked true-color PNG, a drawing-backed capture accepts `raster_pixels=external_png` on the tested nanoCAD 26 bitmap renderer. It reads the referenced external file and preserves native insertion placement, camera and vector graphics. The receipt identifies the file basis. Resident pixel edits, images inside external DWGs and unsupported image formats require separate observation.

`set_raster_image_clip` stores a closed native polygon, including the last corner supplied in drawing coordinates. An older drawing may already contain a triangle where a four-sided boundary was intended. To restore a lost corner, supply its known position when setting the boundary again.

When reading tool results programmatically, ask `get_guidance` for `topic=result_schema` and the operation name. For example, `operation=analyze_geometry` with `variant=curve_stations` describes each station's status and when it contains a point or tangent. For `inspect_solid_topology`, use `variant=brep.face_query` or `brep.edge_query` for the corresponding face or boundary search. The schema also describes response fields outside `data`, including optional `preparation` on supported reads.

To lay out holes, marks or transverse lines along an open Line, Arc or lightweight Polyline, use `analyze_geometry` with `mode=curve_stations`. Select the curve, supply its workplane, choose `station_from=start` or `end`, and pass the distances in drawing units. Each station returns a WCS point and a travel direction where defined. A corner reports the incoming and outgoing directions separately. Distances beyond the curve are identified individually. The results describe the current geometry. Objects placed using these coordinates can be repositioned by reading the stations again after an edit.

For a machined edge on a direct solid, identify its supporting face with `inspect_solid_topology.face_query` in the `brep` identity space. Pass its native face ID and snapshot token to `edge_query` using the same body and identity space. The boundary query distinguishes lines, full circles and circular arcs. Use the returned geometry to choose among similar rims. Request preparation for `chamfer_solid` or `fillet_solid` to obtain the corresponding native references. In an asymmetric chamfer the selected base face determines which side receives the base distance. Obtain fresh references after the solid changes.

For related orthographic projections, select the parent view in `get_drawing_views` and set `sheet_placement.include_aligned_group=true`. The preview considers paper boundaries, title-block graphics, the alignment side of each child, room for dimensions and the measured extents of attached annotations. Review the proposed origins and label conflicts before applying the group of view edits. An independent paper dimension stays at its paper coordinates.

`inspect_model_history` with `history_focus=issues` traces a failing feature through its observed inputs to an earlier failing sketch, profile or operation. It reports native messages and the sketch support when available. Missing links limit how far the failure can be traced.

For `analyze_geometry` in `cylindrical_fit` mode, select the outside cylindrical face of the shaft first and the inside cylindrical face of the bore second. The finite engagement length and signed radial clearance account for the actual limits of the two selected surfaces and their axis offset. With no axial overlap, the result reports the axial separation. This measurement covers complete round cylindrical bands with parallel axes.

## Following a selected object into an edit

For a drawing curve or a block insertion, request the `drawing_dependencies` section of `inspect_objects`. For curves it reads persistent native relationships, including associative Hatch loops and actively attached dimensions where the reciprocal source can be verified. An independent paper label has no such link. For a block it distinguishes the selected insertion from the shared definition. Moving the insertion and changing a definition member have different effects on its peers.

For an associative Hatch on existing curves, `analyze_geometry` with `mode="selected_contours"` and `consumer="hatch"` orders one outer boundary followed by its holes. Supply these native curve groups to create a Hatch or update the boundary of an existing one. An open, intersecting or nested selection receives an explanation. Updating a boundary preserves its source curves, so an old curve can still be inspected after it leaves the fill. A dimension on a retained curve keeps its native source. When a dimensioned curve would leave the fill, the edit identifies the affected dimension and snap roles before writing.

When replacing a dimensioned line, read the dimension's current association token and both measured-point roles. `update_dimension_association` can reattach the same dimension to the replacement geometry using explicit source handles and native snaps for both roles. A retained endpoint can keep its original source. Once the old line is free of dependants it can be removed. Further geometry edits update the retained dimension.

To inspect the effect of a part change on a paper layout, supply a Model solid's `source_body_handle` and the sheet's `layout_handle` to `get_drawing_views`. The response lists views that directly use the selected solid and dimensions with stored anchor slots on those views. With a multi-source view, identifying the particular feature used by a dimension requires a separate marker read. The result records any unreadable view selectors or dimension anchors.

For direct solid edits, use `inspect_solid_topology` with `face_query.identity_space="brep"`. Refine an analytic face by its geometry, cylinder role or shared boundary. Review every page and any unresolved surfaces before choosing. The selected face ID and body snapshot token refer to the direct solid. The measurement reference can be passed to `analyze_geometry`. Native feature-history selection retains its separate identity space.

For a guided direct Loft, supply the finite `guide_handles` and ordered section `handles` together to `loft_guide_contacts`. The result lists the native contact points for each guide and section at the same drawing revision. With at least two sections and exactly one point reported per pair, `loft_sources` provides the source fields for the direct Loft. Select the interpolation and inspect the resulting solid section. Coincident spans are not evaluated.

For a failed sketch with lost face support, select the actual sketch in `inspect_model_history` and supply a `support_recovery_preview` with the intended workplane. The preview reports the affected construction and, when eligible, returns the operation for `modify_entities`. The replacement plane is explicit. Frame references are preserved by default; explicitly selecting `use_target_datum` changes that policy. The write rechecks the identifiers and state. Inspect the rebuilt feature and its actual geometry before accepting the repair.

## Part names and model history

Naming a parametric body sets its top-level caption in the 3D History panel and retains it in the DWG. In nanoCAD 26, a nonparametric solid can show a new caption during the session but reverts to its generated caption on reopen, including when it was renamed in nanoCAD itself. The bridge reports BODY_NAME_PERSISTENCE_UNAVAILABLE before changing any body in a naming request that includes such a solid. The construction history item and its sketches and features keep their individual names. Drawings created with older versions can still be searched by their existing history item names and DWG group labels. Parts that share a name appear as separate search results.

For a selected face, you can list its boundary edges or trace it to the feature that created it when nanoCAD provides that link. Inspect the feature's parameters and dependencies to find what controls a dimension. Parametric fillets and chamfers accept individual edges. A concentric hole can follow its boss as the boss moves, and an existing Simple Fixed through hole can be updated after the part changes length.

### Following a parameter into a drawing

On a parametric part, `get_model_variables(variable_id=…)` returns the driver, its downstream variables and their recorded 3D consumers. `parameter_impact` identifies consumers in the selected part, downstream history, other native identities and unreadable inventories. Its `fixed_hole_supports` lists the stored target face and evaluated placement of each Fixed hole. A verified same-part creator connects that face to the history graph. Coverage describes how many of those support relationships the host could identify. An unresolved support can move during regeneration even when the observed history has no path to its hole. Use `get_drawing_views` with `source_body_handle` on the relevant layout to find views and dimensions attached to them. A dimension on that view may measure geometry independent of the driver. Supply `observe_dimension_handles` to `set_model_parameter` to compare its stored anchors and measured values across the edit.

A blind Fixed hole can follow the end face of a one-sided distance extrusion. When its distance changes, the writer checks the stored support key and its creator before and after the rebuild. It calculates the expected travel from the signed distance change and the original sketch plane, then verifies the hole center, support normal and retained parameters.

## Sections and drawing views

Use `section_material_intervals` with `segments` to measure several directed lines through one planar section of a solid. Each line has its own distances, material intervals, contacts and status, in request order. The original `segment` form remains available for one measurement.

A planar section shows the cut profile of a solid. A measurement line reports the intervals of material and void along the cut, including cuts whose boundary contains spline or elliptical segments. For a loaded point cloud, the assistant can compare points against a solid section and show which parts of the profile have scan coverage.

On a sheet, you can check whether a proposed view overlaps other views or annotations and find the dimensions attached to a particular projected edge or circle. A dimension attached to two projected hole centers follows their spacing. A dimension placed using paper coordinates needs a separate edit when its defining points move. Associative diameter labels can be repositioned with `DIMTMOVE` set to 2.

A stepped section can pass through holes on different centerlines and stays linked to the solid when the model changes. In nanoCAD 26 an offset leg can appear unhatched, and a visible line can cross continuous material at the step. Inspect each leg on the sheet. Where hatch is missing, add it inside the cut material and leave holes and voids clear. Recheck any added hatch after a model edit.

The assistant is instructed to inspect each changed DWG sheet after placing views, after adding dimensions and before delivery. Drawing captures can show the open drawing, including unsaved edits, or the last saved DWG. If the drawing renderer cannot capture the current sheet, the full nanoCAD window can show the current edits. Use `saved_drawing` to review a version already saved to disk. The drawing renderer can display an attached raster upside down. When tracing, use the original image and the attachment's pixel origin and axis vectors to locate points in drawing coordinates.

## Drawings

| Area | Available work |
|---|---|
| Find and inspect | Search by object type, text, location or selection; read geometry, properties, drawing structure and supported relationships. |
| Curves and contours | Create and edit Points, Lines, Circles, Arcs, Ellipses, Polylines and Splines within each operation's supported plane and ownership. Spatial Splines and 3D Polylines are available. Smooth Polylines can use actual tangent arcs and straight segments. |
| Drafting edits | Supported move, rotation, copying, mirroring, scaling, offset, trim, split, extension, fillet and chamfer operations. Availability depends on the object and its relationships. |
| Existing geometry snaps | Point and Line inputs, native trim, Circle/Arc centers and the point roles of all nine ordinary dimension kinds can use supported snaps to existing geometry. |
| Tangent circles | Construct an independent circle tangent to two existing curves at a specified radius or to three curves at a solved radius. Pick near the intended contact on each line, arc or circle. The result includes the actual contact points. |
| Repetition | Rectangular, circular and path drawing arrays; block grids; independent copies. Arrays and copies have different editing behavior. |
| Text and notes | Native TEXT/MTEXT, dimensions, leaders and multi-arrow MLeaders; supported formatting, alignment, placement and editing. |
| Tables and symbols | Native Tables with supported values, formulas and layout edits; static blocks and attributes; supported properties of existing dynamic block insertions; selected shared style edits. |
| Fills | Hatch and Region creation and editing, including supported holes and associative boundary links. |
| DWG presentation | Supported drawing views, sections, layouts and viewports; ordinary local raster and DWG references. The editable deliverable is a DWG. |

Existing-object edits aim to preserve useful source geometry, identities and supported dependencies. Objects with foreign ownership, opaque custom data or unsupported relationships can require a different route or be refused. Read access does not guarantee edit access.

For a hatched XY outline made from Lines and Arcs, submit the endpoint and arc changes together with `set_curve_geometry`. The bridge checks the proposed closed outline and holes before editing the resident curves, then checks the Hatch loops and supported dimension attachments against the edited geometry. A circular hole can retain its own boundary and associated diameter.

Snaps resolve observed points once; a retained dimension relationship requires
an actual association. Native projected radius, circular-arc length and arc-angle
dimensions can follow selected visible circular sources in ordinary auto-updating
1:1 Paper views of one local body. Arc length and angle require a finite circular
arc; radius can use a full circle or a finite arc. The existing projected aligned and diameter
routes keep their own supported contexts. Projected diameters account for view scale and follow changes to the model diameter. Angular dimensions can use two converging visible segments. A marker identifies the solid edge only when nanoCAD supplies a verifiable source reference. Native stored view-anchor reads are
available for all five assessed dimension cases; ordinary measurement data can
still be explicitly unavailable for a particular association.

Existing dynamic block properties can be inspected and edited individually
using their current native inventory. Assessed distance, visibility and Int16
flip changes updated the actual geometry and survived DWG reopening. Values
retain their native units and coordinate frame. Point2d, Point3d, Int32 and
wider lookup, attribute-effect and dependency combinations remain unassessed;
the hidden Origin property's meaning is not inferred.

Table reads expose cell types, units, formulas and evaluated values after row edits. Spatial search can filter objects by X, Y and Z in world coordinates. Nested block inspection can follow one placement path and report its accumulated transform.

## Reuse DWG components

Eligible saved local millimetre DWGs can supply supported static 2D content
from Model Space as a new independent block definition. Definition replacement
can update an existing eligible static block while retaining its definition
identity, origin, insertion placements, attribute definitions and insertion
attribute values.

These routes check supported entity data, symbol references and destination
metadata. They do not author or synchronise source Model Space attribute
definitions, create dynamic blocks or import arbitrary foreign/custom objects.
The assistant reads eligibility before writing and checks the actual result.

## Individual 3D parts

Direct modeling includes supported primitives, extrusion, revolution, Sweep, Loft, Boolean operations, splitting, fillets, chamfers, shells and selected face edits.

For inline extrusion and revolution profiles, `base_frame` supplies the WCS origin and two perpendicular unit axes. Extrusion uses local XY vertices and a signed height along X cross Y. Revolution uses radius/axial pairs about that normal. Its zero-angle ray is local +X, and both angles increase toward +Y. The original WCS `base_z` and `axis_origin` placements remain available.

For a guided Loft, `loft_guide_contacts` reports finite 3D intersection points between one guide and each ordered section. A guide that misses a section, or a section the kernel cannot inspect, is identified individually. Use a cut through the resulting solid to check the shape between the input sections.

The optional `normal_option` requests that the side wall leave a section in the direction of its plane normal. For smooth unguided Lofts through three circles and through mixed profiles, nanoCAD 26.0.7476 rejected `first`, `last`, `ends` and `all` during solid creation. The same sections formed solids with the default settings. In an axial cut through the circular control, the side wall inclined about 10° from the section normal at the first end and 18° at the last. The bridge preserves the requested condition when reporting a failure.

A face-supported sketch can drive a flat-bottom cylindrical cut from two distinct boundary edges aligned with the sketch axes. The assistant can select each edge directly for its axis offset. Independent changes to the two sides retained both edge offsets, the bore diameter and the blind depth.

A native Boolean cut can subtract one editable construction body from another. The feature keeps references to the target and tool. A retained driving circle on the tool can resize the resulting passage. The result history reports the actual Boolean operation and both operand IDs.

Parametric modeling can retain native sketches, geometric relations, dimensional controls, named variables, expressions, profiles and feature history. Supported features can be repeated with native rectangular or circular patterns and mirrored within one part. The assistant can change supported drivers and check the dependent geometry.

When changing a driver, `include_downstream_history` identifies the downstream history items reported by nanoCAD. On a parameter write, `observe_dimension_handles` records selected associated sheet dimensions before and after the rebuild. Use their retained anchors, view scale and measured values to check whether the drawing follows the edited part. A missing post-edit reading is reported separately from the parameter write.

A selected native control of an eligible fixed Simple Hole can use a named
User formula. The assessed diameter change retained the formula and dependency,
changed the physical bore and updated its linked projected diameter after
reopening the DWG. This does not establish automatic diameter/depth/seat
bindings or formula support for other Hole families.

Owned sketches can contain full Splines and analytic Ellipses. Native Smooth relations can preserve endpoint tangency between a Spline and an eligible adjacent curve. This is G1 tangency within the supported route; G2 curvature continuity is not promised.

Supported extrusion, revolution and Sweep operations can use existing native profiles. Loft can consume ordered existing profile selections while retaining their sketches and controls. The demonstrated controlled-Loft scope uses circular sections; arbitrary section shapes, constraint networks and later edits require their own eligibility and result checks.

Selected profile replacement, sketch support reassignment, feature suppression/restoration and feature deletion are available within their declared dependency scope. These operations do not provide automatic repair of arbitrary broken model history.

Eligible direct-solid geometry can be replaced from another existing solid
while retaining the target identity, supported data and documented view links.
The source stays independent. Native owning cleanup is part of this route;
it does not transplant an arbitrary parametric feature history.

A physical thread can be constructed from a real section, helical path and supported sweep/cut operations. A thread feature or annotation alone does not establish physical helical geometry or compliance with a thread standard.

Thread edits can inspect retained pitch and length drivers. For a chamfer, the selected edges are checked against their face. Loft inspection returns the available native section sources.

## Editable DWG documentation

Place projected views using first-angle or third-angle projection and select the alignment of a child view. For local references, inspect the saved path and resolved file after repointing. Raster calibration can use an independent third point to report the placement error in millimetres.

Native view preview can be read and explicitly switched between its bounding
frame and full view graphics. Selected ordinary views can be refreshed while
retaining their sources, placement and supported relationships.

Explicit ordinary view subtrees, supported Linear/Curved Break2d objects and
independent non-live Plane Sections can be retired through their native owners.
All associated views must be selected when retiring a Section. Model sources
and unrelated views remain. Once supported documentation dependencies have
been removed, an eligible standalone direct source can be erased through its
native owning body and verified owned data.

Views carrying local/outer cuts and their cut sketches are read-only through
MCP, including property, refresh, rename and deletion routes. Their metadata
and dependency protection remain available.

## Point clouds

For an already loaded cloud, the assistant can read metadata and actual points, inspect stored native features, take point sections, obtain statistics and make supported measurements. The drawing insertion can be translated and rotated without changing the source points. A separate editable drawing contour can be constructed from an appropriate section.

Cloud source points and storage remain read-only. The integration does not import or load missing sources, establish scan accuracy or turn a point section into a fitted surface automatically.

## Important current limits

- **Path arrays after reopening a DWG:** a count edit can store the requested number without regenerating the visible items. The integration may also be unable to identify the original path. Check the actual instances before relying on such an edit.
- **Spline Hatch boundaries:** each Spline loop must be one genuinely closed planar Spline in the world XY plane at Z = 0. Open-Spline chains and automatic projection are outside this route. Holes must meet its separation and containment requirements.
- **Parameters:** named Shell-thickness formulas are unavailable because native updates can lose the formula and dependency; supported literal Shell edits remain. Hole formulas have the selected-control scope described above. Depth, seat and other Hole families remain unassessed.
- **Dimensions:** annotation dimensions and driving sketch dimensions differ. Display of native driving annotations outside the sketch editor is not assured in every context. General parameter links to arbitrary text, table cells and properties are unavailable.
- **Blocks and rich content:** dynamic-block authoring and universal editing of Fields, rich text and external data links are unavailable. Existing dynamic-property editing has the assessed scope above. Basic Ray/Xline support does not include every curve-editing operation.
- **DWG libraries:** import and replacement support eligible static 2D source graphs, not arbitrary DWG contents or dynamic-block authoring. Unsupported ownership, Fields and foreign relationships remain guarded.
- **Modeling scope:** persistent assembly mates, general surface modeling, additional specialist modules, printing and PDF export are outside this integration. Placing parts together does not create an assembly mate.
- **Recovery:** some failures after native work starts can leave partial changes. Check the affected drawing state before continuing from an uncertain result.

## Verification

The assistant can combine geometry reads, driver values, dependency observations and actual drawing images. Stored values alone do not prove that a model rebuilt correctly. An image does not prove every hidden dimension and does not save a DWG.

Review the result against your dimensions, manufacturing requirements and intended use. Successful operations do not establish manufacturing readiness, safety or compliance with an engineering standard. For recovery and connection problems, see [troubleshooting](troubleshooting.md).
