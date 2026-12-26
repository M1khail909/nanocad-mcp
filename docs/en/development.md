# Build and develop nanoCAD MCP

[Documentation](index.md)

This guide is for developers working from a source checkout. To use a packaged release, follow [Installation](installation.md); an SDK or compiler is not required for normal use.

## Architecture

The assistant launches `NanoCAD.McpServer.exe` as a local process and exchanges MCP messages over standard input and output. The server finds the nanoCAD bridge through local discovery files and communicates with it through Windows named pipes. The bridge runs inside nanoCAD and calls the native drawing and modeling APIs. It schedules drawing work on the host's permitted execution context.

| Source directory | Responsibility |
|---|---|
| `src/NanoCAD.McpServer` | MCP tools, input schemas, validation, agent guidance and presentation |
| `src/NanoCAD.Contracts` | Shared request, response and operation contracts |
| `src/NanoCAD.Ipc` | Local discovery, framing, queues and communication security |
| `src/NanoCADBridge` | Managed nanoCAD integration and native operations |
| `src/NanoCAD.NativeParameters` | Native parameter access and SDK compatibility declarations |
| `src/NanoCAD.NativeModelHistory` | Native feature-history and body-property adapters |
| `src/NanoCAD.NativeAccessibility` | Native MFC tab accessibility compatibility guard |
| `src/NanoCAD.VisualWorker` | Capture of the nanoCAD window for visual verification |
| `deployment` | Windows setup, connection and removal scripts, and installer launcher |
| `tests/NanoCAD.Tests` | Managed tests, including schema and contract checks |

The public tool list groups many operations into a small set of tools. For operation details, use the running server's `nanocad.get_guidance` tool with a topic of `operation` or `schema`. Obtain the current schemas before writing an integration. Handles, native identities and revision tokens are observations of a particular drawing state; do not treat them as permanent identifiers across arbitrary edits or drawings.

Runtime component versions are declared together in `src/NanoCAD.Contracts/ComponentVersions.cs`. The server, bridge and wire protocol have independent versions; changing one does not require advancing the others. Run `python scripts/check-component-versions.py` to check that the public runtime constants still reference this single source.

The in-process bridge targets `net6.0-windows` to match the nanoCAD 26 managed host. The vendor SDK's `samples/Mgd/HelloHost/HelloHost.csproj` and `samples/Mgd/HelloMultiCAD/HelloMultiCAD.csproj` use the same target; the installed `bin/hostmgd.runtimeconfig.json` and `bin/hostdbmgd.runtimeconfig.json` declare .NET 6. This host compatibility requirement is why the bridge and its shared .NET 6 dependencies suppress the SDK end-of-support build warning. That suppression does not extend .NET 6 support. Retargeting only the plugin to a newer runtime is not a supported host upgrade; reassess the target with a compatible vendor host and SDK. The separate MCP server and managed test runner target .NET 10.

## Prerequisites

For a full build on Windows x64, install:

1. The .NET SDK version specified by `global.json` (currently `10.0.400`, with patch roll-forward allowed).
2. Visual Studio or Build Tools with the MSVC x64/x86 C++ tools and matching x64 MFC/ATL development components. The build scripts locate them with `vswhere.exe` in the standard Visual Studio Installer directory. The accessibility guard uses shared release MFC/CRT (`/MD`), including for a Debug build. To use a separate authorized MFC development directory, pass `-MfcDirectory` to `scripts/build-native-accessibility.ps1`, or `-p:MfcDirectory=...` to the bridge MSBuild invocation. Do not distribute those headers or import libraries with the project source.
3. Windows SDK `10.0.26100.0`, which the visual-worker build script explicitly selects.
4. nanoCAD 26 and the modules needed by the features you will test. Managed references are read from the installed nanoCAD `bin` directory.
5. An authorized copy of nanoCAD SDK `NCadSDK_260_EN_7355.4942.259`, extracted to a directory of that name at the checkout root. The native build scripts use this exact directory and verify selected SDK headers.
6. Network access to download the .NET SDK and restore NuGet packages, unless those dependencies are already available locally.

Obtain nanoCAD and its SDK from their vendor under the applicable terms. They are not included in this source checkout. Generated SDK compatibility files also remain vendor-derived material; generate them locally from your authorized SDK rather than treating them as MIT-licensed project code.

The accessibility helper is built with the bridge using these MFC/ATL inputs. It does not replace nanoCAD or the installed MFC runtime; its assessed scope is the reported tab accessibility read failure.

## Full build

Run the following commands in PowerShell from the checkout root:

```powershell
.\scripts\bootstrap.ps1
.\scripts\build.ps1 -Configuration Release -NanoCadManagedDir 'C:\Program Files\Nanosoft AS\nanoCAD x64 26.0\bin'
```

Replace the nanoCAD path if your installation is elsewhere (for example, `C:\Program Files\Nanosoft\nanoCAD x64 26.0\bin` instead of `Nanosoft AS`). `bootstrap.ps1` downloads the SDK pinned by `global.json` into `.tools/dotnet` and verifies its archive against Microsoft's published SHA-512 value. If that SDK is already in `.tools/dotnet`, the build can use it directly.

For managed-only bridge work (such as SPDS features using installed `bin_nPlat\mapimgd.dll`) on a machine without the C++ `NCadSDK_260` headers, extract the three unchanged native helper DLLs from the matching local release package (`bridge/`) and pass `-PrebuiltNativeHelpersDir` to `scripts\build.ps1` (or `-p:PrebuiltNativeHelpersDir=...` to MSBuild) when supported by your branch; MSBuild verifies the released SHA-256 hashes before copying them.

The build compiles the managed solution and native helpers, builds the visual worker, and writes runtime outputs under `artifacts/server` and `artifacts/bridge`. These are developer outputs: the server publish performed by this script is not a complete self-contained installer package. The build does not load a bridge into nanoCAD, change the assistant connection, or establish that CAD operations work.

Before trying your own bridge, save every open drawing and close nanoCAD. Keep the working release separate. A native test needs a complete matching bridge/helper set and a server with its dependencies; the framework-dependent server also needs a suitable local .NET runtime. Use the registration and client-configuration steps in [manual ZIP setup](installation.md#manual-zip-setup) as a reference, adjusting paths for the developer outputs. The release ZIP's manifest and self-contained-runtime claims do not apply to loose build outputs. Do not replace DLLs while nanoCAD has them loaded.

## Server-only build and managed tests

Work on MCP contracts and guidance can start without the nanoCAD SDK or a running CAD session. With the pinned .NET SDK available, run:

```powershell
.\.tools\dotnet\dotnet.exe build .\src\NanoCAD.McpServer\NanoCAD.McpServer.csproj -c Release
.\.tools\dotnet\dotnet.exe run --project .\tests\NanoCAD.Tests\NanoCAD.Tests.csproj -c Release -- --suite managed --junit artifacts/managed-tests.xml
```

The test project is an executable test runner, so use `dotnet run` rather than assuming `dotnet test` will discover its checks. `--suite managed` runs every SDK-independent check, including Windows IPC and real MCP stdio, and reports six host/compiled-bridge metadata checks as explicit skips. The default `--suite all` also requires an existing locally built bridge and its reviewed host metadata; it still executes no CAD operations. `--filter` selects test-name substrings and may be repeated. `--rerun-failed <results.json>` selects exact failed names from a previous report. Every run writes its complete JSON results under `artifacts/tests`; `--junit` additionally writes a CI-readable XML report. An unmatched selection fails rather than reporting an empty successful run.

The managed GitHub Actions job restores and builds only the test project's contracts, IPC and server dependency graph. It does not build the bridge or require the vendor SDK. NuGet auditing remains enabled in CI; an explicitly offline local check can disable it for that invocation only and must disclose that limitation.

The repository's `.editorconfig` defines whitespace for new and edited code. `scripts/check-format.ps1` checks changed C# files relative to the PR/push base; `-Fix` applies the same whitespace formatting locally. It uses folder workspaces so checking bridge source does not require loading vendor assemblies. Existing untouched files establish the baseline rather than triggering an unrelated repository-wide reformat.

`NanoCADBridge.Acceptance.targets` contains the bridge's explicitly enabled acceptance probes and fixtures. Default builds include none of them. Existing MSBuild flags such as `-p:StateImportProbe=true` retain their meaning; keep these diagnostic builds separate from distributable outputs.

The managed test project links five internal bridge helper source files so it can exercise the same algorithms without loading nanoCAD assemblies. One helper also uses Windows GDI. This deliberate source sharing keeps those internal types in the production bridge assembly and adds no runtime DLL to the installation. Extracting them into a separate assembly would require an explicit deployment and visibility change; it is not a prerequisite for SDK-independent managed checks.

For native integration changes, test the engineering result in a deliberately selected drawing, including dependent geometry and a real MCP image. A saved drawing, a correct API response and an image answer different verification questions. Use a copy when the task is to test or experiment. Avoid replaying writes whose final outcome is unknown; first establish the actual drawing state.

## Working on the integration

- Prefer an applicable specialized operation over a simulated sequence of unrelated drawing operations.
- Read the matching nanoCAD SDK declaration and example before relying on native behavior. Similar method names in different API families do not establish equivalent behavior.
- Keep server diagnostics on standard error. Standard output carries MCP messages.
- Preserve ownership, dependency and revision checks. A broader schema must not silently bypass native safeguards.
- Update the English user documentation when observable behavior changes. Describe capabilities and concrete limits without exposing internal test chronology to users.

## Source and release boundaries

The project's original code and documentation use the [MIT License](../../LICENSE). Third-party components and vendor-derived SDK material retain their own terms; see [Third-party notices](../../THIRD-PARTY-NOTICES.md). Keep SDK distributions, generated SDK header slices, local configuration, credentials, test drawings, build outputs and diagnostic archives out of public source commits.

A source build can differ from the distributed binaries because of dependency resolution and toolchain versions. Do not claim byte-for-byte reproduction unless you have verified it. A release should contain a complete matching server/bridge/helper set, required runtime files, current guidance, this documentation and license notices. Verify its manifest and packaged MCP publication independently of the source build.

See [Contributing](contributing.md) for change proposals and [Privacy](privacy.md) before sharing diagnostic data.

## MCP catalog budget

The startup test counts the UTF-8 bytes of the default `tools/list` reply. It warns at 230,400 bytes and fails above 256,000 bytes. This is a project regression check. It does not truncate responses or set the drawing size limit.

By default, identical numeric limits on coordinate arrays in closed creation variants are shared via anchored `patternProperties`. Names, element types and array sizes remain visible. Set `NANOCAD_MCP_CATALOG_MODE=legacy` in the server environment and restart it to restore the previous inline coordinate bounds. The existing `NANOCAD_MCP_RESPONSE_MODE=structured` profile retains its full input and output contracts independently. Use `get_guidance` with `topic=schema` for the detailed contract of one variant.

## Publish a fork release

Use the same main commit on the CAD workstation and on GitHub. Start at fork build 1001 and increment the number for each release. Update the download links and release notes before packaging.

1. Build the Release bridge with the licensed local nanoCAD 26 SDK and its three tested native helpers. Publish NanoCAD.McpServer for win-x64 with the self-contained runtime. Include NanoCAD.VisualWorker.exe. Disable debug symbols and map local source paths. Keep only distributable files in the server and bridge folders under artifacts/runtime.
2. Run the managed suite, installer tests in both PowerShell versions, agent contracts and a connection check on the workstation. Review the files for private data and host SDK libraries.
3. Run `./scripts/build-release.ps1 -Build 1001 -Runtime artifacts/runtime` in PowerShell **7** on Windows. The script creates an EXE, portable ZIP and checksums under artifacts/fork-1001. It extracts the EXE into a fresh folder, verifies every file and checks the installation plan without applying changes.
4. To publish locally, attach those three files to a draft tagged `fork-1001` targeting the full main commit SHA. Verify the GitHub asset digests before publishing.
5. For automated packaging instead, create the same draft with release notes and only `runtime.zip` containing the two tested folders at its root. Use `Compress-Archive -Path artifacts/runtime/server,artifacts/runtime/bridge -DestinationPath artifacts/runtime.zip` and `Get-FileHash artifacts/runtime.zip`. Run **Publish tested nanoCAD fork** on main with the build number and SHA-256. The workflow checks the draft, packages and tests the installer, verifies all uploads, removes the temporary runtime from the draft and publishes the release. A failed run leaves the draft for review. Hosted runners do not require a nanoCAD license.

Download the published assets, verify their checksums and test the connection from a new client session.
