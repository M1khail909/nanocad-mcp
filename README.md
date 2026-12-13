# nanoCAD MCP

[Documentation](docs/en/index.md) · [Installation](docs/en/installation.md) · [Examples](docs/en/examples.md)

Connect an AI assistant to nanoCAD to create and edit drawings, build individual 3D parts, and examine loaded point clouds using ordinary language.

You describe the result, dimensions and constraints. The assistant reads the drawing, works with native nanoCAD objects through Model Context Protocol (MCP), and checks the result with geometry data and images.

## What you can do

- Create and edit 2D geometry, text, dimensions, leaders, tables, hatches and static blocks; adjust supported properties of existing dynamic blocks.
- Reuse eligible local DWG content as static blocks, and update shared definitions while retaining insertion placement and attribute values.
- Name parametric parts in 3D History and find them by name in the drawing. Search existing DWG group labels on direct solids.
- Build solids with extrusion, revolution, sweep, loft, Boolean operations and finishing tools.
- Use supported native sketches, constraints, parameters and dependent features to build editable individual parts.
- Prepare editable DWG documentation with dimensions linked to supported drawing views, and work with local drawing and raster references.
- Revise eligible documented solids while keeping supported view links, or explicitly retire supported documentation before removing its source.
- Measure and section loaded point clouds, and move or rotate their insertion without changing source points.

Each operation has its own requirements. Read [capabilities and limits](docs/en/capabilities.md) before relying on a workflow. Views carrying local/outer cuts and their cut sketches are read-only. Persistent assembly mates, printing and PDF export are outside this integration.

## Requirements

- 64-bit Windows and nanoCAD 26.0 with `nCad.exe` file version **26.0.7476.4950 or newer**, with the modules and licenses needed for your operations. Setup also checks the required API library versions.
- Codex or Claude Desktop with local MCP support, installed and signed in.
- A Windows account allowed to use nanoCAD and configure the chosen assistant.

The release includes the MCP server runtime. You do not need Python, a compiler or the nanoCAD SDK to use the packaged application. The integration runs locally; your AI client may send drawing information and images to its provider. Read [data and privacy](docs/en/privacy.md).

## What's new in build 468

Before changing a dimension, trace the features and drawing views it controls. After the edit, compare the solids, inspect a smooth 3D view or a section, and check dimensions on the sheet. The new guides cover [parametric changes](docs/en/model-change-review.md), [feature recognition](docs/en/solid-recognition.md), [wall thickness and clearance](docs/en/solid-inspection.md) and [drawing review](docs/en/drawing-review.md).

## Download

**[Download nanoCAD MCP 468 for Windows x64](https://github.com/NanocadMCP/nanocad-mcp/releases/download/468/NanoCAD-MCP-Setup-468.exe)** · [Release notes](RELEASE-NOTES.md#build-468) · [All releases](https://github.com/NanocadMCP/nanocad-mcp/releases)

| File | Use it for |
|---|---|
| [Windows installer](https://github.com/NanocadMCP/nanocad-mcp/releases/download/468/NanoCAD-MCP-Setup-468.exe) | Guided installation and setup for Codex, Claude Desktop or both |
| [Windows ZIP](https://github.com/NanocadMCP/nanocad-mcp/releases/download/468/nanocad-mcp-local-468.zip) | Manual installation with the bundled runtime |
| [Offline documentation](https://github.com/NanocadMCP/nanocad-mcp/releases/download/468/nanocad-mcp-docs-468.zip) | Read the guides and examples without installing the software |
| [Source code](https://github.com/NanocadMCP/nanocad-mcp/releases/download/468/nanocad-mcp-source-468.zip) | Build the project from the release sources |

Use the [SHA-256 checksums](https://github.com/NanocadMCP/nanocad-mcp/releases/download/468/SHA256SUMS-468.txt) to verify your download. The Windows installer is unsigned.

## Get started

1. Save your drawings and close nanoCAD.
2. Run the installer, check the nanoCAD folder, and select Codex, Claude Desktop, or both.
3. Reopen your assistant, then open nanoCAD and a drawing.
4. Ask: **“Show me the current nanoCAD drawing and report the connection versions without changing the drawing.”**
5. Give a small task with units and dimensions. Ask the assistant to check the result, then save the DWG to your chosen path.

For manual ZIP setup, updates and removal, read [installation](docs/en/installation.md). If the first check fails, use [troubleshooting](docs/en/troubleshooting.md).

Example first task:

> In a new drawing, use millimetres. Draw a 100 × 60 mm rectangular plate outline with four Ø8 mm holes, each centre 10 mm from its two nearest edges. Add readable overall and hole dimensions. Check the geometry and show the result. Save it as `plate.dwg` in the folder I specify.

## Documentation

| I want to… | Read |
|---|---|
| Install or connect manually | [Installation](docs/en/installation.md) |
| Learn how to give useful tasks | [User guide](docs/en/user-guide.md) |
| Find supported features and current limitations | [Capabilities](docs/en/capabilities.md) |
| Try example tasks | [Examples](docs/en/examples.md) |
| Resolve a connection or operation problem | [Troubleshooting](docs/en/troubleshooting.md) |
| Understand what data is processed | [Data and privacy](docs/en/privacy.md) |
| Build or change the project | [Development](docs/en/development.md) |
| Report a bug or contribute | [Contributing](CONTRIBUTING.md) |

## License

Original nanoCAD MCP code and documentation are licensed under the [MIT License](LICENSE).

Copyright (c) 2026 Andrey Juliovich Camejo Severinov.

Commercial use, modification and redistribution are permitted under MIT. This license imposes no restrictions on drawings, models or other results created using nanoCAD MCP. Third-party components, nanoCAD, its SDK and third-party sample files retain their own licenses; see [third-party notices](THIRD-PARTY-NOTICES.md).

This is an independent community project. The project license does not grant a nanoCAD license or an AI service subscription. The software is provided without warranty under MIT.
