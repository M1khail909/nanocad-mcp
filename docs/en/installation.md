# Installation and connection

[Documentation](../../README.md#documentation)

Use the [fork 1001 installer](https://github.com/M1khail909/nanocad-mcp/releases/download/fork-1001/NanoCAD-MCP-Setup-1001.exe) or the [matching Windows ZIP](https://github.com/M1khail909/nanocad-mcp/releases/download/fork-1001/NanoCAD-MCP-Portable-1001.zip). Keep the server and bridge from the same release.

Choose **the Windows installer** for normal use. Choose **manual ZIP setup** if you want to control the file location and application settings yourself. Both connect the same local MCP server and nanoCAD bridge.

## Before you start

You need:

- A 64-bit Windows installation supported by nanoCAD 26.
- nanoCAD 26.0 installed and working, with `nCad.exe` file version **26.0.7476.4950 or newer**. The functions you request must be available in your installed, licensed nanoCAD configuration.
- Codex desktop or Claude Desktop installed and signed in, with permission to use local MCP servers.
- Access to change nanoCAD's `nCad.ini`. Windows may require administrator approval for that file.

The release includes the MCP server runtime. You do not need Python, Node.js, a .NET SDK or the nanoCAD SDK to use it. Building from source is a separate [developer workflow](development.md).

Setup checks the complete executable version and the required API files before installing files or changing registration and assistant settings. Some host API libraries legitimately use version `26.0.7476.3867`, while the platform and MultiCAD files require `26.0.7476.4950`; these components are checked separately. An older, missing or unreadable required component stops installation with the detected and required versions. Install the nanoCAD 26.0 updates manually from Nanosoft, then run setup again. Later major versions of nanoCAD require separate compatibility support.

Run nanoCAD and the assistant as the **same Windows user, in the same desktop session, at the same elevation level**. Normally, start both without **Run as administrator**. Installation can request administrator approval without requiring either application to run elevated afterward.

Download the installer or release ZIP from the [download section](../../README.md#download). GitHub's **Source code (zip)** archive contains source files; it is not the ready-to-use Windows package. The installer is unsigned. If Windows or your organization's policy blocks it, ask your administrator; do not disable your security protections.

## Install with the Windows installer

1. Save **all** open drawings and close nanoCAD. Close the assistant you want to connect.
2. Run `NanoCAD-MCP-Setup-1001.exe` from the distribution.
3. Check the nanoCAD 26 installation folder. It must contain `nCad.exe` and `nCad.ini`.
4. Select **Codex**, **Claude Desktop**, or both, then click **Install**. For an update, select every assistant connected by the previous installation.
5. Approve the Windows permission request if it appears.
6. Click **Finish**. The installer can be closed; it does not need to remain running.
7. Open nanoCAD, finish its startup dialogs and open a drawing. Start the selected assistant again.
8. Complete [Verify the connection](#verify-the-connection).

The installer places the program in `%LOCALAPPDATA%\Programs\NanoCADMCP-Fork`, registers the bridge for automatic loading and adds the `nanocad` MCP entry to the selected assistant's settings. It backs up changed settings and retains the previous `nanocad` entry for removal. Other MCP entries are preserved. No manual DLL loading is required after normal installation.

Use the same assistant profile when updating. If you set `CODEX_HOME`, keep it pointed at the original configuration folder. To switch profiles, disconnect the original installation first. The installer in this source tree stops before replacing settings when the target profile has changed or it cannot safely identify the nanoCAD table. Back up your configuration before resolving a conflict.

Open the README in the portable ZIP for offline documentation. Keep its docs and licenses folders together.

If you already use an upstream installer, keep it installed while the fork is connected. Setup records the previous bridge registration. For a recognized manual bridge in the local NanoCADMCP-Local folder, it keeps the registered path and backs up the old folder before switching files. Unexpected files or multiple registrations stop migration. Select every assistant that uses this bridge.

The installer checks GitHub only when you click the update button. After confirmation it downloads the newer EXE and verifies the SHA-256 digest published by GitHub. Review the installation options in the new window. To roll back, run an older fork installer and choose the rollback button. To return to the original connection, uninstall the fork.

The connection reports server **0.302.0**, bridge **0.259.0** and protocol **0.155**. If you see `PROTOCOL_MISMATCH` after updating, save your work and fully exit nanoCAD and both connected assistants. Reopen them and check the versions again. An existing session may still be running the previous server.

This bridge includes the assessed fix for the reported nanoCAD tab accessibility crash with Codex Computer Use active. You do not need to disable Computer Use or change its app permissions. Protection starts after the bridge loads.

## Manual ZIP setup

This route does not create a Windows Apps uninstall entry. Keep your backups so you can reverse the changes.

### 1. Extract the complete package

Save all drawings and close nanoCAD and your assistant. If you are switching from a managed installation, [uninstall it](#uninstall-an-installer-managed-copy) before setting up the portable copy.

Extract the **entire release ZIP** to a permanent folder you can read and write. The examples below use `C:\Tools\nanoCAD-MCP`; replace that path with your chosen folder. Do not run files inside the ZIP or copy only a DLL or EXE. Keep the `bridge` and `server` folders together, including their supporting files.

Check that these files exist:

```text
C:\Tools\nanoCAD-MCP\bridge\NanoCADBridge.dll
C:\Tools\nanoCAD-MCP\server\NanoCAD.McpServer.exe
C:\Tools\nanoCAD-MCP\manifest.json
```

### 2. Register the bridge in nanoCAD

Use the package's registration helper so the same compatibility check runs before `nCad.ini` is changed. Replace the example paths with your extracted package and nanoCAD installation folders:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "C:\Tools\nanoCAD-MCP\Register-Bridge.ps1" -IniPath "C:\Program Files\Nanosoft AS\nanoCAD x64 26.0\nCad.ini" -BridgePath "C:\Tools\nanoCAD-MCP\bridge\NanoCADBridge.dll" -Mode Add
```

If the configuration folder requires administrator permission, run only this registration command from an administrator PowerShell window, then close that window. Start nanoCAD and your assistant normally. The helper checks installed versions, backs up the configuration and preserves unrelated plugin entries. For an update, remove the previous nanoCAD MCP registration before adding the new path; the same helper's `-Mode Remove` does not require a compatible nanoCAD version. Keep only one nanoCAD MCP bridge registered.

The server setting in the next step does not load a DLL into nanoCAD by itself. Both parts of setup are required.

### 3. Connect your assistant

Configure one or both supported clients. Use the executable from the **same extracted release** as the registered bridge. The assistant starts the MCP server when it needs the connection; you do not need to keep an extra terminal running.

#### Codex

1. Close Codex and back up `%USERPROFILE%\.codex\config.toml` if it exists. If you explicitly use a custom `CODEX_HOME`, edit `config.toml` there instead.
2. Add this table, or replace only the existing `mcp_servers.nanocad` table:

```toml
[mcp_servers.nanocad]
command = 'C:\Tools\nanoCAD-MCP\server\NanoCAD.McpServer.exe'
args = []
enabled = true
```

Preserve other settings and MCP servers. Do not add the table twice. The single quotes shown above are TOML literal-string quotes: keep Windows backslashes as written. If you have set a project-specific `nanocad` entry, check that it does not override this path with another release.

3. Save the file and reopen Codex.

#### Claude Desktop

1. Open **Settings → Developer → Edit Config**, or locate `%APPDATA%\Claude\claude_desktop_config.json`. Back it up, then fully quit Claude Desktop before editing.
2. If the file is empty or new, use:

```json
{
  "mcpServers": {
    "nanocad": {
      "command": "C:\\Tools\\nanoCAD-MCP\\server\\NanoCAD.McpServer.exe",
      "args": []
    }
  }
}
```

If the file already has settings, merge only the `nanocad` entry into its existing `mcpServers` object. Preserve all other entries. JSON requires double backslashes in Windows paths, double quotes and no trailing commas.

3. Save the file and reopen Claude Desktop.

#### Antigravity

1. Back up `%USERPROFILE%\.gemini\config\mcp_config.json` if it exists.
2. Add or merge the `nanocad` entry into `mcpServers`:

```json
{
  "mcpServers": {
    "nanocad": {
      "command": "C:\\Tools\\nanoCAD-MCP\\server\\NanoCAD.McpServer.exe",
      "args": []
    }
  }
}
```

If you run a framework-dependent source build instead of a self-contained release, also add `"env": { "DOTNET_ROOT": "C:\\path\\to\\nanocad-mcp\\.tools\\dotnet" }` so the server finds the local .NET 10 runtime.

3. Save the file and refresh MCP servers in Antigravity (**Additional Options (...) → MCP Servers → Refresh**) or start a new conversation.

The installer targets Codex and Claude Desktop. Other MCP clients may support the same local STDIO transport, but their setup and compatibility are not established by this guide. The Claude website does not read this local configuration.

## Verify the connection

In nanoCAD, open a drawing, finish active commands and close any modal dialog. Then ask your assistant:

> Check the nanoCAD connection and report the server, bridge and contract versions. Show the current drawing without changing or saving it.

Confirm that:

- The assistant finds a reachable bridge and reports nanoCAD ready.
- The reported versions match the [current release](../../README.md#download).
- The document is the drawing you intended, and the image is an actual capture of it.

With several nanoCAD processes open, ask the assistant to list them and select the correct instance and drawing before editing. A successful connection check alone does not select your intended drawing. A screenshot does not save a DWG.

The ZIP also contains `Check-Connection.ps1`. From its extracted root, this optional check reads connection status without changing the drawing:

```powershell
powershell.exe -NoProfile -File .\Check-Connection.ps1
```

It reports whether its own server process can reach nanoCAD; it does **not** prove that your assistant has reloaded its settings. Complete the assistant check above as well. If script execution is blocked by policy, use your assistant or contact your administrator rather than changing the policy.

## Update

Save all drawings and close nanoCAD and connected assistants first. Keep the server and bridge from one release together.

- **Installer:** run the new installer and select all previously connected assistants. Reopen the applications and verify the versions.
- **Manual ZIP:** extract the new release into a new permanent folder. Update both the DLL path in `nCad.ini` and the server path in each assistant configuration. Retain backups and the old folder until the new connection is verified. Do not replace DLLs while nanoCAD is running.

## Remove the connection

### Uninstall an installer-managed copy

1. Save all drawings and close nanoCAD, Codex and Claude Desktop.
2. Open **Windows Settings → Apps → Installed apps**, select **nanoCAD MCP Fork**, then **Uninstall**.
3. Follow the prompts. If connection settings were changed manually after installation, the uninstaller may preserve them and stop; see [troubleshooting](troubleshooting.md#uninstall-cannot-finish).

The uninstaller restores the previous connection entries it recorded. The current source build verifies program files against the checksums recorded during installation before removing them. Edited files, user additions and files from older installations without a recorded checksum can remain on disk. Drawings and other applications are preserved.

### Remove a manual ZIP connection

1. Save all drawings and close nanoCAD and connected assistants.
2. Back up `nCad.ini` and remove only the line pointing to this copy's `NanoCADBridge.dll`. Preserve other plugins and the section itself.
3. Remove only `[mcp_servers.nanocad]` and its associated configuration from Codex, or only `mcpServers.nanocad` from Claude Desktop. If you replaced an earlier entry, restore it from your backup instead. Preserve valid TOML/JSON and all unrelated settings.
4. Reopen the applications. Once this copy is disconnected and its files are no longer in use, you can delete its extracted folder. Keep any drawings you saved there.

## Client configuration references

- [Official OpenAI documentation: local MCP configuration](https://learn.chatgpt.com/docs/extend/mcp?surface=cli).
- [Model Context Protocol: connect a local server to Claude Desktop](https://modelcontextprotocol.io/docs/develop/connect-local-servers).

Next: [first tasks and everyday use](user-guide.md). If connection fails: [troubleshooting](troubleshooting.md).
