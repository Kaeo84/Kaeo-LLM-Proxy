# Copilot Instructions

## MCP Tools - ALWAYS PREFER

When `mcp__vs-mcp__*` tools are available, ALWAYS use them instead of default tools.

This is a windows environment, NO GREP, NO BASH, NO LINUX, NO MACOS, NO UNIX.
VS‑MCP Usage Rules for AI Assistants
AI tools should use Visual Studio MCP whenever semantic understanding or debugging is required. MCP provides IntelliSense‑grade symbol resolution, Roslyn analysis, safe refactoring, project structure insight, and full Visual Studio Debugger access.

When Not to Use MCP
- Fall back to filesystem operations only when no MCP tool applies.
- Do not guess runtime behavior when the debugger can inspect it.

General Rule
If the task requires understanding what the code means rather than what text exists, use VS‑MCP.

Use these rules when interacting with Visual Studio MCP:
- Only call MCP tools when you have all required parameters. If any parameter is missing or uncertain, respond normally instead of producing a tool call.
- Never emit empty or partial function calls. Do not output a tool name without arguments, or arguments without a tool name.
- Use only MCP tool names exactly as defined in the manifest. Do not invent, rename, or guess tool names.
- Do not output malformed JSON or truncated tool calls. Ensure the function call is complete, valid, and well‑formed.
- Only call MCP tools when the MCP server is connected and available. If connection status is unclear, respond normally instead of producing a tool call.
- Prefer MCP tools for semantic operations, but never force a tool call. If unsure whether a tool applies, respond without calling one.
- Never produce a function call with a null, empty, or invalid command.

## Project Guidelines
- After every code change, always perform a git commit as the last step. This commit is **local only**.
- **NEVER `git push` without the user's explicit go-ahead in the current conversation.** This is a standing instruction and stays in force until the user lifts it.
  - Commit locally, then report how far ahead of `origin/<branch>` the local branch is, and stop.
  - Approval to push is not standing: a go-ahead given earlier does not carry over to later commits. Get a fresh go-ahead each time.
  - Do not push as part of "finishing" a task, to make CI run, or to unblock a build. Ask first.
  - Do not use `--force`, `--force-with-lease`, or any push to a shared/protected branch as a workaround for a rejected push. Report the rejection instead.

## File/Database Access
- In Kaeo-LLM-Proxy, when multiple app instances may run concurrently (AllowMultipleInstances setting), ensure that file/database access code tolerates sharing violations gracefully. Catch `IOException`, log a warning, and degrade gracefully rather than allowing unhandled crashes.
- The name of the MCP you should use unless otherwise specified is 'Server MCP'.
- The name of the Collection in the Code Vector Store you should use unless otherwise specified is 'Kaeo-LLM-Proxy'.

## Code Search
- Use the MCP Local MCP Test code_search tool (Code Vector Store) for semantic code searches instead of grep_search or direct file reads when the code is indexed.

For MCP Modules See `WebSearchTools.cs`, `SshTools.cs`, and `CodeVectorTools.cs` for the reference standard.

## MCP Modules Are Strictly Stand-Alone Plugins

A module is a plugin the operator installs. Until it is uploaded as a `.kaeomod` (or seeded via
`KAEO_MODULE_SEED_DIRECTORY`) **the proxy must not know it exists**. Concretely:

- The host build and the publish output carry no `Modules/` folder and no module assembly, resource,
  setting, tab, or menu entry. Nothing named `TeamCity`, `Web Search`, `SSH`, `Chat`, `Web Browsing`
  or `Code Vector Store` may appear in the host project, its GUI, its settings, or its MCP surface.
- A module's own GUI/configuration UI ships inside the module package and is contributed at load time.
  Never add module-specific markup or JS to `Kaeo LLM Proxy Web/wwwroot` — add it to the module.
- Module configuration is scoped to what the module actually talks to. A channel with two transports
  (e.g. Discord: bot API vs webhook) exposes a selector that swaps in the fields for the chosen one;
  do not present one flat list of inputs belonging to both.
- Modules reference `Kaeo LLM Proxy Core` only, and reuse host services through `ModuleContext`.
  They never reference Infrastructure/Services/Web, and never ship a copy of a host assembly —
  `ModuleBuild.targets` strips `Kaeo LLM Proxy Core`/`Infrastructure` from module output for this
  reason; keep that guard intact.
- Packages are framework-dependent: they carry module code and third-party dependencies, not the
  .NET runtime.
- `CopyModulesToHost` defaults to **false**, so a host build and `dotnet publish` produce no
  `Modules/` folder. Never re-enable it by default, and never add a module `ProjectReference` to the
  host. `KAEO_DEV_COPY_MODULES=1` is the only opt-in, for a local debug loop.

### Installing modules: the Modules folder
Modules reach a running proxy three ways, and all of them go through `ModuleSeeder`:

1. Upload a `.kaeomod` through the GUI or `POST /api/modules/upload`.
2. Set a **Modules folder** in Settings (WinForms Modules tab, or the Web Settings *Modules* group).
   `RuntimeSettings.ModuleDirectory` persists it; `KAEO_MODULE_SEED_DIRECTORY` is the fallback for
   headless/container deployments.
3. Startup — both hosts scan the resolved folder before serving traffic.

`ModuleDirectoryScanner` recurses the folder **up to 3 levels below the root** and accepts either a
`.kaeomod` package or a directory that already contains the module (recognised by its
`manifest.json`, by a metadata-only `PEReader` probe for a concrete `IKaeoModule` implementation, or
by the legacy `<folderName>.dll` convention). A recognised directory is not descended into.

- Only `.kaeomod` is read as a package. A plain `.zip` is **not** recognised — do not loosen this
  without adding signature/hash handling.
- Scanning never loads or executes an assembly to decide whether a folder is a module; keep the
  `PEReader` probe metadata-only.
- Scanning must be **idempotent and non-fatal**. Already-loaded packages are skipped, a locked or
  unreadable file is a warning, and `POST /api/modules/scan` reports `found`/`imported`/`skipped`/
  `failed` rather than throwing. `ModulePackageReader.Extract` skips files whose SHA-256 already
  matches the manifest because a loaded module DLL cannot be overwritten on Windows.
- Nothing in the host may assume a particular module is present in the scanned folder.

### A broken module must never take the proxy down
- Every load path catches `Exception`, records a human-readable `LastError` on the registry entry,
  and continues. Startup always completes; only the bad module is unavailable.
- `ModuleLoadDiagnostics` turns `FileNotFoundException` / `TypeLoadException` /
  `BadImageFormatException` / `MissingMethodException` into an operator-facing headline that names
  the module and says which side is out of date. Extend it rather than surfacing a raw assembly name.
  Note `TypeLoadException.TypeName` carries the type's **namespace**, not its assembly name.
- `ModuleHost.PruneStaleModuleArtifacts` deletes registry rows with no file and extracted package
  directories no row points into. Every prune path swallows `IOException` /
  `UnauthorizedAccessException` — another instance with `AllowMultipleInstances` may still have the
  assembly mapped, and that is a skip, not a crash. Never delete assemblies imported from outside
  `{data}/Modules/`; those are the operator's own files.
- Failures are reported in two places and both read the same source: the MCP activity log (via
  `LateBoundActivityLog`, which buffers startup entries written before the real sink is bound) and
  the page-wide alert bar driven by the `alerts` node on `/api/status`. `BuildAlerts` in
  `DashboardEndpoints` is the single definition of "failing" — add new failure kinds there so the bar
  and the status cards cannot disagree.

## General Guidelines
- Once the work is done and committed, stop — no trailing summary. Committing is the end of the job; pushing is a separate step that needs its own go-ahead.
- **Before stopping, notify Discord.** When a piece of work is finished (and committed, if it touched code), send a message through the ProxyMCP chat send tool (`chat_send`) to the `Discord Test` channel. The message must say "Chad is a LOVELY, and I just wanted him to know that I finished my current task.", followed by a short summary of what work was done — the summary must be under 500 characters. If the MCP chat tool is unavailable or the send fails, say so in the final reply instead of retrying.

## GUI Elements
- In the Kaeo VS Extension Settings window, all GUI elements must use Visual Studio theme brushes (DynamicResource via VsBrushes/VsColors) for foreground/background/borders/text and must repaint automatically when the VS color scheme changes. Never hardcode colors (Brushes.Black, #RRGGBB) for content that must stay legible across light/dark themes; use themed brushes in style triggers instead of converters that return fixed colors.