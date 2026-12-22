[![Test and publish](https://github.com/PereViader/UnityLeanMcp/actions/workflows/TestAndPublish.yml/badge.svg)](https://github.com/PereViader/UnityLeanMcp/actions/workflows/TestAndPublish.yml) ![Unity version 2021.3](https://img.shields.io/badge/Unity-2021.3-57b9d3.svg?style=flat&logo=unity) [![GitHub Release](https://img.shields.io/github/v/release/PereViader/UnityLeanMcp?include_prereleases)](https://github.com/PereViader/UnityLeanMcp/releases) [![openupm](https://img.shields.io/npm/v/com.pereviader.unityleanmcp?label=openupm&registry_uri=https://package.openupm.com)](https://openupm.com/packages/com.pereviader.unityleanmcp/)

# UnityLeanMcp

A lean, native **Model Context Protocol (MCP)** server that connects AI coding agents (Antigravity, Claude Code, Cursor, VS Code, Codex) directly to the Unity Editor without polluting the context window.

By communicating with a running Unity Editor via loopback TCP sockets and exposing standard JSON-RPC stdio MCP tools, UnityLeanMcp enables sub-second compilation feedback, instant test execution, and dynamic C# evaluation without shell quoting issues, slow batchmode restarts, or heavy token overhead.

---

## MCP Tools

UnityLeanMcp provides 4 focused, token-optimized MCP tools:

| Tool | Description |
| :--- | :--- |
| **`unity_refresh`** | Refreshes AssetDatabase and returns compiler and asset import diagnostics (including shader errors, import failures, and missing scripts). C# compiler errors persist across no-op refreshes. Normal refreshes are fast when unchanged; set `clean: true` only when a more expensive full script recompilation is needed to recover from a stale or corrupted compiler cache. |
| **`unity_eval`** | Evaluates C# top-level statements in-memory against the active Unity Editor with top-level `await` and `return <value>;`. Pre-imports `System`, `System.Collections.Generic`, `System.Linq`, `UnityEngine`, `UnityEditor`, and `UnityLeanMcp` (`Inspect.*` helpers; read the `unity://inspect/help` MCP resource for the cheatsheet). |
| **`unity_test`** | Runs EditMode/PlayMode tests with failure diagnostics. Supports `coverage: true` to record in-memory code coverage without disk snapshots. |
| **`unity_coverage`** | Queries in-memory code coverage for specified files or directories (recursively evaluating all contained C# scripts) from the latest test run without re-running tests. Reports line coverage percentages sorted from lowest to highest coverage, lists uncovered line spans for each file, and supports `uncoveredOnly: true` to omit 100%-covered and 0-point files while preserving scope aggregate totals. |

> **Auto-Start & Warm Instance**: If Unity is not running when an operation is requested, UnityLeanMcp automatically starts the Unity Editor in normal interactive mode first and keeps it running for subsequent commands.

### MCP Resources

| URI | Description |
| :--- | :--- |
| **`unity://inspect/help`** | Read-only cheatsheet of all built-in `Inspect.*` helper signatures, served directly by the MCP host without launching Unity or triggering compilation. |

### `Inspect` Helpers (`unity_eval`)

Top-level statements evaluated with `unity_eval` automatically import `UnityLeanMcp.Inspect`. These helpers provide token-bounded, recursion-safe scene and object introspection designed for AI agents without polluting the context window. Output is capped at 64 KiB (65,536 characters) and avoids mutating getters (such as `Renderer.material`, using safe `sharedMaterial` instead to avoid scene leaks):

| Category | Method | Description |
| :--- | :--- | :--- |
| **Scene & Hierarchy** | `Inspect.Hierarchy([root], [maxDepth], [maxItems], [includeUiDetails])` | Formatted hierarchy tree of active/loaded scenes, open Prefab Stage, a root `GameObject`/`Transform`, or a scene/prefab by name (supports `includeUiDetails: true` for compact uGUI rect, canvas, text, and raycast tokens). |
| | `Inspect.UIDocument([root], [maxDepth], [maxItems])` | Traverses UI Toolkit `UIDocument` instances or `VisualElement` trees with element types, classes, layout rects, and text content. |
| | `Inspect.PrefabStage([maxDepth], [maxItems])` | Inspects active Prefab Stage (asset path, mode, root GameObject, dirty state, auto-save status, and contents hierarchy). |
| | `Inspect.Find(namePattern, [includeInactive], [maxItems])` | Finds GameObjects across an active Prefab Stage and loaded scenes by substring or wildcard glob pattern (e.g. `*Player*`). |
| | `Inspect.FindByComponent(typeName, [includeInactive], [maxItems])` | Finds GameObjects carrying a component matching a type name, full type name, base type, interface, or wildcard pattern across an active Prefab Stage and loaded scenes. |
| | `Inspect.Audit([targetOrAssetPath], [maxPrefabs], [maxIssuesPerCategory], [cancellationToken])` / `Inspect.Audit(root, [maxIssuesPerCategory], [cancellationToken])` | Performs a one-shot integrity audit across an active Prefab Stage and loaded scenes, a `GameObject` subtree, a loaded scene, a prefab asset path, or a folder of prefabs (detecting missing scripts, broken `ObjectReference`s, broken `UnityEvent` listeners, error shaders, error materials, duplicate `AudioListener`/`EventSystem`, and missing `MainCamera` tag). Costly operation—run on the smallest appropriate subset. |
| | `Inspect.SceneState()` | Summarizes loaded scenes, active scene, active Prefab Stage (if open), root object count, and dirty state. |
| **Objects & Components** | `Inspect.GameObject(gameObject, [maxItems])` | Detailed inspection of active state, tag, layer, components, and children (`RectTransform` and `Canvas` aware). |
| | `Inspect.Component(component, [maxItems])` | Serialized fields and properties without instantiating copies or mutating state. |
| | `Inspect.Object(target, [maxDepth], [maxItems])` | General reflection-based inspection of arbitrary C# objects or collections. |
| | `Inspect.PrefabOverrides(instance, [maxItems])` | Lists added/removed components and property deltas on a prefab instance relative to the source asset. |
| **Assets & Prefabs** | `Inspect.FindAsset(nameOrPath)` | Resolves asset details (type, GUID, main path) by name or relative path. |
| | `Inspect.FindAssets([filter], [type], [label], [maxItems])` | Searches project assets via AssetDatabase filters (`filter`, `t:type`, `l:label`). |
| | `Inspect.FindPrefabs([filter], [maxItems])` | Finds prefabs in the project matching an optional filter. |
| | `Inspect.Dependencies(assetPath, [recursive], [maxItems])` | Enumerates asset dependencies with normalized paths, type annotations, and truncation limits. |
| | `Inspect.Referencers(targetAssetPath, [searchFolder], [maxItems])` | Queries project assets in a folder that reference or depend on the target asset. |
| **Visual Capture** | `await Inspect.CaptureGameView([outputPath], [superSize], [cancellationToken])` | Captures what the player sees in the Game View (all composited cameras, `ScreenSpaceOverlay` Canvases, and UI Toolkit `UIDocument`s) to a PNG. |
| | `Inspect.CaptureCamera([outputPath], [width], [height], [camera])` | Captures a frame from the specified `Camera` or `Camera.main` to a PNG. |
| | `Inspect.CaptureSceneView([outputPath], [width], [height])` | Captures the active Editor `SceneView` camera to a PNG. |
| | `Inspect.CaptureTarget(target, [outputPath], [width], [height], [viewDirection])` | Captures an auto-framed off-screen PNG of a scene/Prefab Stage `GameObject` or uninstantiated prefab asset without modifying scene cameras or dirty state. |
| **Editor** | `Inspect.Console([severity], [filter], [maxItems], [includeStackTrace])` | Reads and formats Unity Console entries (collapsed with occurrence counts, optional severity/regex filter and stack traces) without mutating Console state. |
| | `Inspect.Selection([maxItems])` | Inspects currently selected GameObjects, assets, or active object in the Editor. |
| | `Inspect.MainCamera()` | Properties of `Camera.main` (transform, clear flags, culling mask, FOV, clipping planes). |

Call these directly inside `unity_eval`:

```csharp
// Inspect scene hierarchy up to depth 3
return Inspect.Hierarchy(maxDepth: 3);

// Inspect the currently active Prefab Stage
return Inspect.PrefabStage();

// Find GameObjects by wildcard pattern
return Inspect.Find("*Player*");
```

---

## Installation & Setup

### 1. Requirements
- **.NET 10.0 Runtime or SDK** (`dotnet`).
- **Unity**: Version 2021.3 or higher.

### 2. Install the Package

[Install from OpenUPM](https://openupm.com/packages/com.pereviader.unityleanmcp/#modal-manualinstallation):
```bash
openupm add com.pereviader.unityleanmcp
```

### 3. Install MCP Configurations

In the Unity Editor menu, select:
**Tools > UnityLeanMcp > Install MCP Configurations**

This automatically creates or updates the configuration files for:
- **Antigravity**: `.agents/plugins/unity-lean-mcp/mcp_config.json` (uses `${PLUGIN_ROOT}/../../..` in `args`, no `cwd`, portable in version control)
- **VS Code**: `.vscode/mcp.json` (uses `${workspaceFolder}`, portable in version control)
- **Cursor**: `.cursor/mcp.json` (absolute `cwd`, gitignored)
- **Claude Code**: `.mcp.json` (uses `${CLAUDE_PROJECT_DIR:-.}` in `args`, no `cwd`, portable in version control)
- **Codex**: `.codex/config.toml` (absolute `cwd`, sets `tool_timeout_sec = 1800`, gitignored)

All clients execute `dotnet` against the package's `MCP~/UnityLeanMcp.Mcp.dll`: Claude Code and Antigravity pass the anchored DLL path directly in `args` (without `cwd`), while VS Code, Cursor, and Codex set `cwd` to `MCP~/` and pass `args: ["UnityLeanMcp.Mcp.dll"]`.

### Manual MCP Server Configuration

If configuring manually, add the following to your MCP client configuration (adjusting `cwd` as needed):

```json
{
  "mcpServers": {
    "unity-lean-mcp": {
      "command": "dotnet",
      "args": [
        "UnityLeanMcp.Mcp.dll",
        "--project",
        "C:/Path/To/Your/Project"
      ],
      "cwd": "C:/Path/To/Your/Project/Packages/com.pereviader.unityleanmcp/MCP~/"
    }
  }
}
```

Every MCP server launch must explicitly target a Unity project via `--project` (or `-p`) or `UNITY_LEAN_MCP_PROJECT_ROOT`. Use **Tools > UnityLeanMcp > Install MCP Configurations** in Unity to configure all installed IDEs and agent clients automatically.

### Environment Variables & CLI Options

UnityLeanMcp can be configured via command-line options and environment variables for CI/CD pipelines, Docker containers, or non-standard project layouts:

| Variable / Option | Default | Description |
| :--- | :--- | :--- |
| **`--project`**, **`-p <path>`** | Required* | CLI option specifying the path to the Unity project root directory (also supports `--project=<path>` and `-p=<path>`). |
| **`UNITY_LEAN_MCP_PROJECT_ROOT`** | Required* | Environment variable specifying the Unity project root directory. Precedence is `--project` > `UNITY_LEAN_MCP_PROJECT_ROOT`. |
| **`UNITY_BATCHMODE`** | `false` | When set to `true`, `1`, or `yes`, auto-started Unity instances launch headlessly with `-batchmode -nographics` (ideal for headless CI/CD). Default auto-start is interactive GUI. |
| **`UNITY_PATH`** (or `UNITY_EDITOR`) | Discovered | Path to a custom Unity Editor executable or its installation directory, overriding automatic Unity Hub and `PATH` detection. |
| **`UNITY_LEAN_MCP_POLL_INTERVAL_MS`** | `500` | Polling backoff cap in milliseconds for long-running Editor operations. |

\*One of `--project`/`-p` or `UNITY_LEAN_MCP_PROJECT_ROOT` must be provided, and it must point to an existing Unity project directory containing both `Assets` and `ProjectSettings`. There is no automatic parent-directory discovery or fallback; if missing or invalid, the MCP server fails to start and reports the error on `stderr`.

Example MCP client configuration with custom environment variables and CLI options:

```json
{
  "mcpServers": {
    "unity-lean-mcp": {
      "command": "dotnet",
      "args": [
        "UnityLeanMcp.Mcp.dll",
        "--project",
        "/path/to/unity/project"
      ],
      "cwd": "/path/to/unity/project/Packages/com.pereviader.unityleanmcp/MCP~/",
      "env": {
        "UNITY_BATCHMODE": "true",
        "UNITY_PATH": "/opt/unity/Editor/Unity"
      }
    }
  }
}
```

### Release Versioning

`.env.shared` is the single source of truth for the Unity package release version. To prepare a release, update only its `VERSION` value using the existing scheme: `major.minor.patch` for releases or `major.minor.patch-preview.N` for previews. Do not edit the `version` field in the package manifest separately.

Run `bash ./build.sh` from the repository root. At build time, the version from `.env.shared` is placed on `package.json`.

---

## Testing & MCP Inspection

The MCP server communicates over standard input/output using JSON-RPC. To inspect, test, and interact with the tools interactively, you can use the official MCP Inspector:

```bash
npx @modelcontextprotocol/inspector dotnet src/UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/MCP~/UnityLeanMcp.Mcp.dll --project src/UnityLeanMcp.Unity3d
```

---

## License

MIT License. See [LICENSE.md](LICENSE.md) for details.
