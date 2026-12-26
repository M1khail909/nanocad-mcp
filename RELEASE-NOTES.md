# nanoCAD MCP release notes

[Documentation](docs/en/index.md)

## Fork 1001

First independent Windows x64 release based on upstream build 470. Fork package numbers are independent of the server, bridge and protocol versions.

- Install the bundled server and bridge for nanoCAD 26.0, Codex and Claude Desktop. Setup checks compatibility, backs up connection settings and can restore the previous bridge.
- Check for updates on request, confirm downloads and verify SHA-256 before launching setup. The Windows executable is unsigned.
- Use the compact catalog and SPDS wall endpoints, opening creation, eligible copy operations and dimension tools. Native support depends on the loaded module, object type and dependencies.
- See [installation and recovery](docs/en/installation.md) for migration and rollback.

## Build 470

- Add an editable uniform scale to a supported part. Choose a fixed point to keep a mounting datum in place. The automatic center can move when you change the factor.
- Replace sections of a guided Loft while retaining the existing guide, or change the centerline or a selected rail. The bridge checks section ownership, order and dependencies.
- Project curves onto a direct solid. The source geometry stays intact. A projection can produce curves on both sides, grouped by source.
- Inspect extrusion distances, circular pattern count and angle. Through holes identify inactive depth values. The bridge can recover a section of a reopened curved Loft by reversing the kernel normal while preserving the requested plane and coordinates.
- Check the stored count, internal insertions and distinct origins of a path array separately. Coincident insertions can still accumulate when you save and reopen a DWG. See [capabilities and limits](docs/en/capabilities.md#editing-in-build-470).
- Update the server and bridge together. This release uses server **0.302.0**, bridge **0.259.0** and protocol **0.155**. Save your drawings and close nanoCAD and your assistants before installing. The Windows installer is unsigned.

## Build 469

- Browse [32 command groups](docs/en/command-navigation.md) for the base platform and 3D module. Each group brings the related reads, creation commands and edits together. Existing tool names and write formats remain available.
- Preparing an edit now identifies the missing observations for more operations. Document management shows six distinct actions. Errors in incomplete edits point to the field and its exact command help.
- Reuse a different profile from the same sketch for a retained extrusion. Moving a supported datum plane keeps the mirror linked to its original feature. The bridge checks ownership and history before accepting native changes.
- A whole-drawing snapshot can disturb variables on a part with an extrusion and an unused profile from one sketch. The bridge blocks that clone before it starts. Use a direct section or edge projection for unsaved geometry.
- Fixed an item-count change on a reopened path array when the original path is retained. Check actual placements after editing. Coincident insertions can still accumulate after reopening a DWG.

## Build 468

- Trace a proposed change through variables, shared profiles, sketch constraints and dependent features. Check which views and dimensions it affects on a selected sheet. [Review a parametric part](docs/en/model-change-review.md)
- Inspect solids without feature history. Find likely features and examine the faces, edges and measurements behind each suggestion. [Recognize solid features](docs/en/solid-recognition.md)
- Compare two solids to locate added and removed material, even when the total volume stays the same. Sample wall thickness, gaps and passages, or check a winding against its intended helix. [Inspect solids](docs/en/solid-inspection.md)
- Review drawing links, missing dimensions, redundant chains and text crossings. [Review a drawing](docs/en/drawing-review.md)
- The assistant now prefers smooth shading for 3D shape review and uses separate sections for hidden geometry. Its engineering instructions cover planning, clarification and verification.
- Fixed incorrect failure reports when switching a cut to through-all, creating a pattern from a sketch-based cut and resizing the part through its parameters. The bridge checks for formulas and dependent controls before retiring a finite depth.
- Fixed path-array spacing updates in an open drawing. Verify instance positions after editing. A separate issue with item counts after reopening a DWG remains open.

Build 468 uses server **0.301.0**, bridge **0.258.1** and protocol **0.154**. Close nanoCAD and the connected assistants before updating. The Windows installer is unsigned.

## Build 466

- Added tangent-circle construction from existing lines, arcs and circles. Specify a radius for two source curves, or let MCP solve the radius from three. The result includes the contact point on each curve.
- Added associative stepped section views from an ordered cutting path. MCP returns the stored path and flags stepped views for a visual hatch check. nanoCAD 26 can leave cut material unhatched at an offset.
- Face-supported sketches can now dimension a circle center directly from two straight boundary edges aligned with the sketch axes. A flat-bottom cut made from that sketch follows changes to either edge and retains both offsets.
- Added parametric Boolean subtraction between editable bodies. The feature retains the target and cutting body, so edits to the cutter update the result.
- Added bore inspection for solids without feature history. Select a cylindrical wall to read connected stage diameters and depths, shoulders, openings, flat bottoms and intersecting cylindrical passages. Ends that cannot be identified are reported as unresolved.

## Build 465

- Existing associative dimensions can be reattached to replacement geometry by specifying the source and snap for each measured point. Subsequent edits to the replacement curve update the original dimension.
- Sheet tools can check a dimension label against projected lines and arcs at a proposed position. Text on an associated projected diameter can be moved in paper coordinates when the effective DIMTMOVE is 2.
- Direct extrusion and revolution accept inline profiles in an inclined local workplane. Extrusion supports signed heights, and a partial revolution can start at an angle relative to the local X axis.
- Parameter inspection identifies the parent face of a fixed hole. After a one-sided extrusion changes length, the parameter editor verifies that supported blind holes follow its end face and retain their geometry.
- Drawing captures can align a linked true-color PNG with DWG vectors using the referenced file on the supported nanoCAD 26 renderer. Polygonal raster clipping now retains the last corner after saving and reopening the DWG.

## Build 464

- Added distance-along-curve measurements for open lines, arcs and polylines. Results include station coordinates and local tangent directions.
- Added ordering of selected curves into an outer hatch boundary and its holes. Associative hatch edits retain dimension links on surviving curves and identify dimensions attached to a curve that would leave the fill.
- Added edge queries on direct solid faces for chamfers and fillets. Planar section measurements now accept several directed segments and report material, void and boundary intervals for each.
- Added parameter tracing through dependent variables and part features. Drawing views can be filtered by source body to identify views and their dimension anchors on a sheet.
- Added on-demand result schemas and mode-specific geometry help. Updated the instructions for saving an open DWG.

## Build 463

- Added dependency inspection for drawing curves and block insertions. Curves report associated hatch loops, dimension attachment points and restrictions on moving diameter labels. Block insertions report other references to the same definition.
- Added face selection for direct solid edits by surface geometry, cylinder role and shared edges. Face validation now rejects stale selections before an edit starts.
- Loft contact analysis now checks multiple guides against all ordered sections in one request. It returns the source handles for Loft creation when every guide meets each section at a single point.
- Added a preview for replacing a parametric sketch's support plane. It identifies affected profiles and features and shows which datum references the replacement would release.

## Build 462

- Added degrees-of-freedom analysis for part sketches and 2D drawing geometry. Constraint previews identify redundant or conflicting relations. Automatic constraint selection can preserve a sliding direction and skip redundant geometric constraints.
- Added group placement for aligned drawing views. The layout preview accounts for attached dimensions, the title block and reserved areas, and returns positions for the whole group at its current scale.
- Added rebuild diagnostics to part history. Errors are traced through feature dependencies to the first observed failure, with the native message and sketch support where available.
- Added shaft and bore measurements for finite cylindrical faces with parallel axes. Results include axial engagement, axis offset and minimum radial clearance. Axially separated faces report their end gap.

## Build 461

- Fixed write recovery when the bridge connection is interrupted. Oversized requests report that no write started. If a native command leaves writes isolated, new requests identify that command immediately.
- Improved paging for concurrent drawing queries, reduced PNG capture processing, and bounded routine log growth across application restarts.
- Fixed parametric body renaming in 3D History. The name is stored on the top-level part and survives reopening the DWG. Nonparametric bodies that lose their captions on reopen now return a specific error before any rename in the request.
- Added in-place contour edits for associative hatches bounded by lines and arcs. Connected dimensions and circular holes retain their original associations.
- Added guide-to-section contact checks for Loft and material interval measurements on sections with spline or elliptical edges. Loft errors now identify a rejected section normal setting.
- Added downstream feature history and before-and-after readings for associated sheet dimensions when a model parameter changes. Fixed vertical projected dimensions and verification of sketch elements constrained to a moving edge.

## Build 460

- Revised drawing review instructions to check view placement before dimensioning, inspect annotations at a readable scale, and review every changed DWG sheet before delivery.
- Updated capture guidance for unavailable or stale images. The assistant is instructed to flag sheets it could not inspect.

## Build 459

Fixed a regression in 458 that prevented move and edit operations on imported 3D solids with DWG group labels.

## Build 458

- Added persistent labels for imported ACIS solids. Labels are stored in DWG groups and are editable in Group Manager.
- Added individual edge selection for parametric fillets and chamfers.
- Added associative center-to-center dimensions for projected holes, including scaled views.
- Added capture of the current drawing or the last saved DWG, with framing by drawing coordinates. Fixed loading of relative raster references in current-drawing captures.

## Build 457

- Solids in the model tree can now be named and searched by name.
- Added planar solid sections, material thickness measurements along a line, and point-cloud comparison against a solid section.
- Face inspection now identifies the feature that created a face and exposes its parameters and dependencies when available.
- Added concentric hole placement on cylindrical bosses and corrected through-hole depth after part length changes.
- Sheet layout tools now check for overlap with views and annotations. New layouts can copy a title block with its attributes.
- Added dimension lookup by projected geometry and support for repositioning associative diameter labels with `DIMTMOVE=2`.
- Added gap detection for selected curves and pixel-to-drawing coordinates for raster attachments.

## Build 456

- Added first-angle and third-angle projection, child view alignment, and angular dimensions between two projected segments. Corrected diameter dimensions on scaled views.
- Added inspection of table cell formulas, units and calculated values. Row insertion now preserves references in supported formulas.
- Fixed false rejections of small drill cuts on large solids.
- Fixed a dimension text bug that prevented restoring the measured value after a long text override.
- Added inspection of loft profiles and thread pitch and length parameters.
- Added 3D bounds filtering for object searches, nested block transforms, editing of external DWG reference paths, and a third control point for checking raster calibration.

## Build 455

Fixed a nanoCAD crash when Codex Computer Use queried an empty tab control.

## Build 454

- Setup checks the full nanoCAD version and required API libraries before
  installing runtime files, registering the bridge or changing client settings.
  The minimum tested executable is `nCad.exe` version `26.0.7476.4950` in the
  nanoCAD 26.0 series; required libraries have individual version checks.

- Older, incomplete or unreadable installations receive the detected and
  required versions with instructions to update nanoCAD manually. Direct and
  elevated bridge registration use the same check. Removal remains available.

- This installer update retains the exact server, bridge and native runtime
  products from453. No CAD modeling behavior or runtime component version changes.

Use the matching installer, runtime ZIP, source/documentation archives and
`SHA256SUMS-454.txt` from
[release454](https://github.com/NanocadMCP/nanocad-mcp/releases/tag/454).

## Build 453

- Reuse eligible local millimetre DWG Model Space content as independent static
  block definitions. Replace an eligible shared definition while retaining its
  identity, insertion placements and existing attribute values. Supported
  metadata and native symbol references are checked through the actual clone
  and readback.

- Replace eligible direct-solid geometry while retaining the target identity,
  supported data and documentation links. The production route includes native
  owning cleanup; the source remains independent.

- Retire explicit ordinary view subtrees, supported Linear/Curved Break2d
  objects and independent non-live Plane Sections while retaining model
  sources and unrelated views. An eligible standalone direct source can then
  be removed through its native owner and verified owned data.

- Read and explicitly control native DrawingView preview mode, or request a
  selected-view refresh. Preview control was checked against actual graphics
  and a saved DWG. Existing sources, placement and supported links remain.

The accepted Simple Hole formula, existing dynamic-property, geometry-snap
and projected-dimension workflows from 452 remain. Their previous supported
contexts and unassessed combinations are unchanged.

Local/outer-cut functionality is excluded: views carrying these cuts and their
cut sketches are read-only, with dependency protection retained. Named
Shell-thickness formulas remain guarded because native updates can lose the
formula and dependency; supported literal Shell edits remain available.

This package uses server 0.282.0, bridge 0.238.0 and IPC protocol 0.144.
The installer is unsigned. Use the matching installer, ready-to-run ZIP,
source/documentation archives and `SHA256SUMS-453.txt` from
[release 453](https://github.com/NanocadMCP/nanocad-mcp/releases/tag/453).
Read [capabilities and limits](docs/en/capabilities.md) for eligibility and scope.

## Build 452

- Snaps to existing geometry now include Circle/Arc centers and the point roles
  of all nine ordinary dimension kinds. A snap resolves a point once;
  persistent dimension associations remain separate.

- Native projected radius, circular-arc length and arc-angle dimensions can
  follow their selected sources in ordinary auto-updating 1:1 Paper views of
  one local body.
  Stored native view-anchor observations were verified for five existing
  dimensions: one diameter, two radii, one arc length and one angle.

- Named User formulas can drive a selected native control of an eligible fixed
  Simple Hole. The assessed diameter change retained the formula and User
  dependency, changed the bore and updated its projected diameter after DWG
  reopening. Depth, seat and other Hole families remain unassessed.

- Existing dynamic blocks expose native property inventories and single-property
  editing. Distance, visibility and Int16 flip edits were checked against actual
  geometry and retained their saved values and geometry after reopening.
  Point2d, Point3d, Int32 and wider lookup/attribute/dependency combinations
  remain unassessed. Dynamic-block authoring is unavailable.

Named Shell-thickness formulas remain unavailable because native updates can
lose the formula and dependency. Supported literal Shell operations remain.
DWG-library import/redefinition writes are refused before mutation pending
native acceptance; their read-only preflight does not establish a working
import. The experimental native solid-replacement cleanup module is excluded;
the existing replacement route retains its provisional lifetime scope.

This package uses server 0.267.0, bridge 0.224.0 and IPC protocol 0.144.
The installer is unsigned. See [GitHub Release 452](https://github.com/NanocadMCP/nanocad-mcp/releases/tag/452)
for the installer, archives and SHA-256 checksums. Read
[capabilities and limits](docs/en/capabilities.md) for the supported contexts.

## Build 451

Write tools can check a proposed operation with `validate_only` and return
current object state with `return_state`. Geometry writes default to millimeters.
A revision qualified with its bridge and document can identify the only active
drawing without repeating both IDs.

Object queries can summarize type and layer counts and drawing bounds.
Point and Line creation and native trim accept snaps to existing geometry.
The MCP catalog exposes tool arguments directly and offers focused variant help.
WCS bounds can crop a visible orthographic Model view without moving the camera.

This package uses server 0.254.0, bridge 0.209.0 and IPC protocol 0.144.
The installer is unsigned. See [GitHub Release 451](https://github.com/NanocadMCP/nanocad-mcp/releases/tag/451)
for the installer, archives and SHA-256 checksums.

## Build 450

Aligned dimensions can follow a selected line of an ordinary unit-scale
drawing view in Model Space or on an active Paper sheet. The native reference
retains the selected line at shared corners. An A4 dimension updated from 12 to
18 mm after a change to the source extrusion. Paper view creation verifies its
resident view and source history after the nanoCAD command completes.

The fixed-center native Hole feature applies and verifies through extent.
This package uses server 0.253.0, bridge 0.208.0 and IPC protocol 0.144.

Tag `450` identifies the packaged source. Download the installer, ZIPs and
checksums from [GitHub Release 450](https://github.com/NanocadMCP/nanocad-mcp/releases/tag/450).

## Build 449

Server 0.252.0 publishes top-level input fields for `manage_document` and
`analyze_geometry` in the default MCP catalog. Clients that discover arguments
from those fields can call both tools. The bridge still checks each action or
mode against its exact input contract. This package uses bridge 0.207.0 and IPC
protocol 0.144.

Tag `449` identifies the source used to build the package. Download the EXE,
portable ZIP and checksums from [GitHub Release 449](https://github.com/NanocadMCP/nanocad-mcp/releases/tag/449).

## Build 448

Server 0.251.0 verifies the named pipe owner's Windows user SID directly, so
the Administrators group can be the elevated token's default owner. The
per-user pipe permissions and peer process, session and elevation checks
remain in force. Bridge 0.207.0 and IPC protocol 0.144 are carried forward.
The default tool catalog uses compact operation indexes for entity and
structure edits. Exact variants remain available through focused guidance.

Tag `448` identifies the source used to build the package. The EXE, portable ZIP
and checksums are available from [GitHub Release 448](https://github.com/NanocadMCP/nanocad-mcp/releases/tag/448).
The installer is unsigned. Installation on a clean Windows machine has not
been verified.

## Package 447

Tag `447` identifies the source of the preceding maintenance package.

## Package contents

| Component | Version |
|---|---|
| MCP server | 0.250.0 |
| nanoCAD bridge | 0.207.0 |
| IPC protocol | 0.144 |

The Windows x64 release contains a self-contained MCP server, the nanoCAD bridge and native helpers, the view-capture worker, installation and connection-check scripts, and English documentation. Original project code and documentation use [MIT](LICENSE); [third-party terms](THIRD-PARTY-NOTICES.md) remain separate.

Supported workflows include ordinary 2D drawing, direct and retained parametric modeling of individual parts, editable DWG documentation, local references and loaded point-cloud interpretation. Profile consumers include extrusion, revolution, sweep and loft within their documented requirements. Read [capabilities](docs/en/capabilities.md).

## Changes in 447

- The initial MCP tool list is smaller. The same tools and input rules are available; request the focused schema and operation help for the full details of a selected write.
- The server resolves exact published tool names. Input validation reports malformed geometry and invalid text as request errors.
- The developer workflow includes a Windows managed build and test job, structured test reports, and a way to rerun failed checks by name. See [development](docs/en/development.md).

The nanoCAD bridge and protocol versions are unchanged. The package carries forward the native modeling capabilities and limits documented for [release 446](https://github.com/NanocadMCP/nanocad-mcp/releases/tag/446). The shared validation library includes the request fixes; packaging does not add new native CAD acceptance.

Use the EXE for guided installation or the ready-to-run ZIP for manual setup. The installer is unsigned; installation on a clean computer has not been verified. Read [installation](docs/en/installation.md) for setup, updates and removal.
