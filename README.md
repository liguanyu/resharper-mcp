# ReSharper MCP Server Fork

An MCP (Model Context Protocol) server that runs inside the ReSharper/Rider backend process, exposing code intelligence features to AI assistants via HTTP.

This fork uses a separate JetBrains plugin id (`com.j-light.resharper-mcp_fork`) and package name so Rider does not treat it as the Marketplace plugin or auto-update it to the upstream package.

Supports C#, F#, VB, and any language with a ReSharper PSI implementation.

## Fork additions

- **Configuration panel** — Rider exposes **Settings → Tools → MCP Server** for this fork.
- **Host and port settings** — configure the listener address, for example `127.0.0.1:23741` or `0.0.0.0:23333`. Defaults stay compatible with upstream: `127.0.0.1:23741`.
- **Server enable/disable** — disable MCP tool access without losing the local control endpoint, so it can be enabled again from Rider settings.
- **Per-tool switches** — each MCP tool can be enabled or disabled. Disabled tools are hidden from `tools/list`; direct calls return a disabled-tool error.
- **External edit refresh** — `refresh_files` asks the Rider frontend to refresh existing solution files from disk before PSI-backed tools run.
- **Windows build script** — `build-plugin.ps1` builds the backend, Rider frontend, and fork ZIP with JDK 21.

## Tools

| Tool | Description |
|------|-------------|
| `find_usages` | Find all references to a symbol |
| `get_symbol_info` | Detailed symbol info: kind, type, params, docs, base types, members |
| `find_implementations` | Find implementations of interfaces/abstract classes and overrides |
| `get_file_errors` | Get compile errors and unresolved references |
| `search_symbol` | Search symbols by name (substring match) across the solution |
| `go_to_definition` | Navigate to a symbol's declaration with source text |
| `get_solution_structure` | List projects, target frameworks, and project references |
| `browse_namespace` | Browse namespace hierarchy: child namespaces and types |
| `list_symbols_in_file` | List all declarations in a file |
| `list_solutions` | List all open solutions across Rider instances |
| `fix_usings` | Fix missing using directives in C# files |
| `format_file` | Format, clean up, or apply code style to a file |
| `flow` | Describe control flow of a method or type: execution steps, branches, loops, error paths, inlined call targets |
| `get_symbol_source` | Get the full declaration source code of a symbol (not just a snippet) |
| `get_call_hierarchy` | Build an incoming (callers) or outgoing (callees) call hierarchy tree for a method |
| `get_type_hierarchy` | Get the inheritance hierarchy of a type: supertypes (base/interfaces) or subtypes |
| `get_diagnostics` | Run daemon inspections on a file; reports severity, inspection id, message, location, and quick-fix availability |
| `list_quick_fixes` | List the ReSharper quick-fixes (bulb actions) available at a position |
| `complete_at` | Get code completion suggestions at a caret position |
| `refresh_files` | Refresh existing solution files from disk after external edits, before semantic tools |

Write tools (modify source — require a write lock):

| Tool | Description |
|------|-------------|
| `rename_symbol` | Semantic, solution-wide rename of a symbol and all its references (supports `dryRun`) |
| `generate_members` | Generate members on a type (constructors, overrides, equality members, etc.) |
| `apply_quick_fix` | Apply a ReSharper quick-fix (bulb action) at a position |

### Symbol resolution

Tools that operate on a symbol accept two modes:
- **By position** — `filePath` + `line` + `column` (1-based)
- **By name** — `symbolName` (e.g. `"MyClass"`, `"Namespace.MyClass"`, `"MyClass.MyMethod"`)

An optional `kind` filter (`"type"`, `"method"`, `"property"`, `"field"`, `"event"`) helps disambiguate. When multiple symbols match, tools return an ambiguity error listing all candidates with their qualified names, kinds, and locations.

### Batch mode

Most tools support batch mode — processing multiple inputs in a single call. This reduces round-trips when querying several symbols or files at once:

- **Symbol-based tools** (`find_usages`, `get_symbol_info`, `find_implementations`, `go_to_definition`) accept a `symbols` array of `{symbolName, kind, filePath, line, column}` objects.
- **File-based tools** (`get_file_errors`, `list_symbols_in_file`, `fix_usings`, `format_file`) accept a `filePaths` array of strings.
- **`search_symbol`** accepts a `queries` array of strings.
- **`browse_namespace`** accepts a `namespaceNames` array of strings.

Results are concatenated with `=== [N/total] label ===` separators. Shared options (e.g. `maxResults`, `kinds`, `mode`) apply to all items in the batch. Original single-input parameters remain for backward compatibility.

### Refresh after external edits

When an AI assistant modifies existing solution files outside Rider, call `refresh_files` before semantic tools:

```text
edit file -> refresh_files -> get_diagnostics / find_usages
```

`refresh_files` accepts optional `filePaths` and `waitMs` parameters. With no `filePaths`, it refreshes the current solution directory. It does not add newly-created files to Rider/ReSharper's project model; for new Unity/C# files, run the appropriate Unity/Rider project sync first. The backend waits up to `waitMs` for Rider frontend acknowledgement; timeout is reported as a non-fatal status because daemon analysis and indexing can still settle asynchronously.

## Installation

### Fork ZIP

Build or download the fork package and install it from Rider:

1. Open **Settings → Plugins**.
2. Click the gear menu.
3. Choose **Install Plugin from Disk...**.
4. Select `ReSharperMcp_fork.zip`.

The fork plugin appears as **MCP Server for Code Intelligence Fork**.

### From JetBrains Marketplace

The upstream Marketplace plugin uses a different plugin id. This fork is intentionally packaged separately so Rider does not auto-update it to the upstream plugin.

### From source

```bash
./install-rider.sh
# Restart Rider
```

The script builds the plugin and copies it to your local Rider plugin directory.

## Rider configuration

Open **Settings → Tools → MCP Server** to configure:

- **Enable MCP server** — controls whether MCP clients can initialize, list tools, or call tools.
- **Host** — listener address such as `127.0.0.1` or `0.0.0.0`.
- **Port** — listener port, default `23741`.
- **Exposed tools** — checkbox list for enabling or disabling individual tools.

Settings are stored in `%APPDATA%\ReSharperMcp\settings.json`. Listener host and port changes are applied without restarting Rider when possible. If applying a new endpoint fails, the existing listener remains active.

## MCP client configuration

Add to your MCP client config (e.g. Claude Code `settings.json`):

```json
{
  "mcpServers": {
    "resharper": {
      "type": "http",
      "url": "http://127.0.0.1:23741/"
    }
  }
}
```

The server starts automatically when you open a solution in Rider.

Use **Settings → Tools → MCP Server** to change the host or port. `RESHARPER_MCP_PORT` is still supported only as a fallback when no settings file exists.

## Building

```bash
# Build the .NET backend
dotnet build src/ReSharperMcp/ReSharperMcp.csproj -c Release

# Build a distributable fork plugin ZIP on Unix-like systems
./build-plugin.sh
```

On Windows:

```powershell
.\build-plugin.ps1
```

The Windows script uses JDK 21 by default, prefers `C:\Program Files\Java\jdk-21.0.10`, and creates `ReSharperMcp_fork.zip`.

## Architecture

- Runs as a ReSharper `SolutionComponent` (activated when a solution opens, stopped when it closes)
- Hosts an HTTP server on the configured host and port, defaulting to `127.0.0.1:23741`, implementing MCP over JSON-RPC 2.0
- Uses ReSharper's PSI (Program Structure Interface) APIs for code analysis
- Two-part Rider plugin: minimal JVM JAR (plugin descriptor) + .NET backend DLL
- Targets `net472` (required by the ReSharper host process)
