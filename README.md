[![Test and publish](https://github.com/PereViader/UnityLeanMcp/actions/workflows/TestAndPublish.yml/badge.svg)](https://github.com/PereViader/UnityLeanMcp/actions/workflows/TestAndPublish.yml) ![Unity version 2021.3](https://img.shields.io/badge/Unity-2021.3-57b9d3.svg?style=flat&logo=unity) [![GitHub Release](https://img.shields.io/github/v/release/PereViader/UnityLeanMcp?include_prereleases)](https://github.com/PereViader/UnityLeanMcp/releases) [![openupm](https://img.shields.io/npm/v/com.pereviader.unityleanmcp?label=openupm&registry_uri=https://package.openupm.com)](https://openupm.com/packages/com.pereviader.unityleanmcp/)

# UnityLeanMcp

A fast, minimal **Model Context Protocol (MCP)** server that connects AI coding agents (**Antigravity, Claude Code, Cursor, VS Code, and Codex**) directly to your Unity Editor—without bloating the model's context window or breaking across domain reloads.

Instead of exposing dozens of single-purpose tools, UnityLeanMcp gives your agent **4 composable primitives**: compile/refresh, run C# directly inside the Editor, run EditMode/PlayMode tests, and inspect code coverage.

---

## Why UnityLeanMcp vs. Official Unity MCP?

Unity's official `unity mcp` CLI and larger community bridges expose wide catalogs of specialized tools for individual Editor actions. UnityLeanMcp takes a deliberately lean, code-first approach designed around how modern coding agents actually work:

| | **UnityLeanMcp** | **Official Unity MCP (`unity mcp`)** |
| :--- | :--- | :--- |
| **Tool surface & token cost** | **4 tools** (`unity_refresh`, `unity_eval`, `unity_test`, `unity_coverage`) + on-demand `unity://inspect/help` cheatsheet. Minimal prompt overhead on every turn. | Broad multi-tool catalog—more schema tokens loaded into every conversation. |
| **Expressiveness** | Full C# + `UnityEditor` API via `unity_eval` (with top-level `await` and token-bounded `Inspect.*` helpers). Complex scene queries, audits, or edits happen in a single round-trip. | Predefined per-action tools; multi-step queries or custom Editor APIs often require chaining many calls. |
| **Unity version support** | **Unity 2021.3 LTS through Unity 6+** (no Unity AI subscription or cloud dependency). | **Unity 6.0 LTS+** only. |
| **Auto-start & reload safety** | Automatically launches Unity if it isn't running, waits for busy work, and recovers cleanly across script recompilation and domain reloads. | Targets active Editor sessions. |
| **Multi-project & git worktree isolation** | Every MCP host is strictly bound to `--project <path>` and verifies project identity on every socket command. Antigravity gets a per-checkout hashed server key (`unity-lean-mcp_<hash>`) so parallel projects and git worktrees never collide. | Standard client-managed connections. |
| **Testing & code coverage** | First-class EditMode/PlayMode test runner with regex/category/failed-only filters and **in-memory line coverage** (`unity_coverage`), plus visual captures (`Inspect.Capture*`) without dirtying scenes. | General Editor automation focus. |

> **When to pick which:** If you are on Unity 6+ and prefer first-party declarative tools over C# evaluation, Unity's official CLI is a solid option. If you want minimal token overhead, Unity 2021.3+ support, rock-solid test/coverage loops, or parallel AI agents working across multiple projects and git worktrees, UnityLeanMcp is built for that.

---

## What Your Agent Can Do

### The 4 MCP Tools

| Tool | What it does |
| :--- | :--- |
| **`unity_refresh`** | Refreshes `AssetDatabase` and returns C# compiler errors, shader errors, import failures, and missing scripts. Fast when nothing changed; supports `clean: true` for a full recompile if the compiler cache is stale. |
| **`unity_eval`** | Runs C# top-level statements (including top-level `await` and `return <value>;`) inside the live Unity Editor. Automatically refreshes/compiles first (except during PlayMode, so runtime state is preserved). |
| **`unity_test`** | Runs EditMode or PlayMode tests with exact name, .NET regex, category, assembly, or `failedOnly` filters. Set `coverage: true` to record in-memory code coverage during the run. |
| **`unity_coverage`** | Queries line coverage and uncovered line spans for files or folders from the latest test run—without re-running tests. Supports `uncoveredOnly: true`. |

> **Auto-Start & Warm Editor:** If Unity is closed when your agent calls a tool, UnityLeanMcp launches the right Unity Editor automatically and keeps it warm for subsequent calls.

### Built-In `Inspect.*` Helpers

Every `unity_eval` snippet pre-imports `UnityLeanMcp.Inspect`—a set of recursion-safe, token-bounded (64 KiB cap), read-only helpers so your agent can inspect scenes, UI, prefabs, assets, console logs, and screenshots without writing boilerplate or accidentally leaking materials (`sharedMaterial` is used instead of `material`).

Your agent can load the full cheatsheet on demand via the **`unity://inspect/help`** MCP resource (without launching Unity).

```csharp
// Inspect the active scene hierarchy up to depth 3
return Inspect.Hierarchy(maxDepth: 3);

// Find objects by wildcard and inspect a component
return Inspect.Find("*Player*");

// Capture an off-screen PNG of a prefab without dirtying the scene
return Inspect.CaptureTarget(AssetDatabase.LoadAssetAtPath<GameObject>("Assets/Prefabs/Enemy.prefab"));
```

<details>
<summary><strong>Full <code>Inspect.*</code> helper reference</strong></summary>

| Category | Method | Description |
| :--- | :--- | :--- |
| **Scene & Hierarchy** | `Inspect.Hierarchy([root], [maxDepth], [maxItems], [includeUiDetails])` | Formatted hierarchy tree of loaded scenes, open Prefab Stage, a root `GameObject`/`Transform`, or a scene/prefab by name (with optional compact uGUI rect/canvas/text details). |
| | `Inspect.UIDocument([root], [maxDepth], [maxItems])` | Traverses UI Toolkit `UIDocument` instances or `VisualElement` trees with element types, classes, layout rects, and text. |
| | `Inspect.PrefabStage([maxDepth], [maxItems])` | Inspects the active Prefab Stage (asset path, mode, root, dirty state, auto-save status, and hierarchy). |
| | `Inspect.Find(namePattern, [includeInactive], [maxItems])` | Finds GameObjects across an active Prefab Stage and loaded scenes by substring or wildcard glob (e.g. `*Player*`). |
| | `Inspect.FindByComponent(typeName, [includeInactive], [maxItems])` | Finds GameObjects carrying a component matching a type name, full type name, base type, interface, or wildcard pattern. |
| | `Inspect.Audit([targetOrAssetPath], [maxPrefabs], [maxIssuesPerCategory], [cancellationToken])` | One-shot integrity audit for missing scripts, broken `ObjectReference`s, broken `UnityEvent` listeners, error shaders/materials, duplicate `AudioListener`/`EventSystem`, and missing `MainCamera` tag. |
| | `Inspect.SceneState()` | Summarizes loaded scenes, active scene, active Prefab Stage, root object count, and dirty state. |
| **Objects & Components** | `Inspect.GameObject(gameObject, [maxItems])` | Active state, tag, layer, components, and children (`RectTransform` and `Canvas` aware). |
| | `Inspect.Component(component, [maxItems])` | Serialized fields and properties without instantiating copies or mutating state. |
| | `Inspect.Object(target, [maxDepth], [maxItems])` | General reflection-based inspection of arbitrary C# objects or collections. |
| | `Inspect.PrefabOverrides(instance, [maxItems])` | Added/removed components and property deltas on a prefab instance relative to its source asset. |
| **Assets & Prefabs** | `Inspect.FindAsset(nameOrPath)` | Resolves asset details (type, GUID, main path) by name or relative path. |
| | `Inspect.FindAssets([filter], [type], [label], [maxItems])` | Searches project assets via `AssetDatabase` filters (`filter`, `t:type`, `l:label`). |
| | `Inspect.FindPrefabs([filter], [maxItems])` | Finds prefabs matching an optional filter. |
| | `Inspect.Dependencies(assetPath, [recursive], [maxItems])` | Enumerates asset dependencies with normalized paths and type annotations. |
| | `Inspect.Referencers(targetAssetPath, [searchFolder], [maxItems])` | Finds assets in a folder that reference or depend on a target asset. |
| **Visual Capture** | `await Inspect.CaptureGameView([outputPath], [superSize], [cancellationToken])` | Captures the composited Game View (cameras, `ScreenSpaceOverlay` Canvases, UI Toolkit `UIDocument`s) to PNG. |
| | `Inspect.CaptureCamera([outputPath], [width], [height], [camera])` | Captures a frame from a specified `Camera` or `Camera.main` to PNG. |
| | `Inspect.CaptureSceneView([outputPath], [width], [height])` | Captures the active Editor `SceneView` camera to PNG. |
| | `Inspect.CaptureTarget(target, [outputPath], [width], [height], [viewDirection])` | Captures an auto-framed off-screen PNG of a scene/Prefab Stage `GameObject` or uninstantiated prefab asset without modifying cameras or dirty state. |
| **Editor** | `Inspect.Console([severity], [filter], [maxItems], [includeStackTrace])` | Reads collapsed Unity Console entries (with counts, optional severity/regex filter, and stack traces) without clearing or mutating the Console. |
| | `Inspect.Selection([maxItems])` | Inspects currently selected GameObjects, assets, or active object. |
| | `Inspect.MainCamera()` | Properties of `Camera.main` (transform, clear flags, culling mask, FOV, clipping planes). |

</details>

---

## Quick Start

### 1. Requirements
- **.NET 10.0 Runtime or SDK** (`dotnet` on `PATH`)
- **Unity 2021.3 or higher**

### 2. Install the Unity Package

[Install from OpenUPM](https://openupm.com/packages/com.pereviader.unityleanmcp/#modal-manualinstallation):
```bash
openupm add com.pereviader.unityleanmcp
```

### 3. Generate MCP Client Configurations

You can install configs either from the Unity Editor or directly from the command line:

- **In Unity Editor:** select **Tools > UnityLeanMcp > Install MCP Configurations**
- **From the CLI (no Unity UI needed):** run from your repository root:
  ```bash
  dotnet <path-to-MCP~>/UnityLeanMcp.Mcp.dll install [--workspace <workspaceRoot>] [--project <unityProjectRoot>]
  ```
  `--workspace` defaults to the current working directory and `--project` defaults to the workspace root.

This creates or updates configurations for all supported clients:

| Client | Generated file | Notes |
| :--- | :--- | :--- |
| **Antigravity** | `.agents/plugins/unity-lean-mcp/mcp_config.json` (+ `plugin.json`) | Uses `${PLUGIN_ROOT}/../../..` and a per-checkout hashed server key (`unity-lean-mcp_<hash>`) so projects and git worktrees never collide. **Gitignore this folder.** |
| **VS Code** | `.vscode/mcp.json` | Uses `${workspaceFolder}`. Portable in Git. |
| **Claude Code** | `.mcp.json` | Uses `${CLAUDE_PROJECT_DIR:-.}`. Portable in Git. |
| **Cursor** | `.cursor/mcp.json` | Uses machine-specific absolute paths. **Gitignore this file.** |
| **Codex** | `.codex/config.toml` | Uses machine-specific absolute paths (`tool_timeout_sec = 1800`). **Gitignore this folder.** |

Recommended `.gitignore` entries:
```gitignore
.agents/plugins/unity-lean-mcp/
.cursor/mcp.json
.codex/
```

---

## Using UnityLeanMcp with Git Worktrees

Running parallel AI agents in separate git worktrees of the same Unity project is a first-class workflow. Let Git or your IDE/agent create the worktree, then run `UnityLeanMcp.Mcp.dll worktree hydrate` (separate from and composable with `install`) to seed `Library/` (including `Library/PackageCache/`) using filesystem **Copy-on-Write (CoW)** and hydrate **Git LFS** assets so the new worktree opens warm without a cold re-import or duplicate disk usage.

### Hydrate a worktree (`worktree hydrate`)

After creating a worktree via `git worktree add` or an IDE/agent worktree hook, run `worktree hydrate` from inside the new worktree (it auto-discovers an existing hydrated worktree in the same repo via `git worktree list`) or pass `--target` / `--source`:

```bash
# Unity project at the repository root (run from inside the new worktree)
git worktree add ../my-game-feature -b feature-branch
cd ../my-game-feature
dotnet <path-to-MCP~>/UnityLeanMcp.Mcp.dll worktree hydrate [--force] [--skip-lfs]
dotnet Packages/com.pereviader.unityleanmcp/MCP~/UnityLeanMcp.Mcp.dll install --workspace .

# Unity project in a subdirectory (e.g. src/MyUnityProject), targeting from source checkout
git worktree add ../my-repo-feature -b feature-branch
dotnet src/MyUnityProject/Packages/com.pereviader.unityleanmcp/MCP~/UnityLeanMcp.Mcp.dll worktree hydrate --target ../my-repo-feature --project src/MyUnityProject
dotnet ../my-repo-feature/src/MyUnityProject/Packages/com.pereviader.unityleanmcp/MCP~/UnityLeanMcp.Mcp.dll install --workspace ../my-repo-feature --project ../my-repo-feature/src/MyUnityProject
```

### Installed via OpenUPM (`Library/PackageCache`)

If `com.pereviader.unityleanmcp` is installed from OpenUPM rather than embedded under `Packages/`, its `MCP~` folder lives inside `Library/PackageCache/com.pereviader.unityleanmcp@<version>/MCP~/`. Run `worktree hydrate` using your existing checkout's `Library/PackageCache/com.pereviader.unityleanmcp@*/MCP~/UnityLeanMcp.Mcp.dll`, then run `install` using the newly seeded worktree's `Library/PackageCache/com.pereviader.unityleanmcp@*/MCP~/UnityLeanMcp.Mcp.dll`.

Because a newly created worktree does not have `Library/PackageCache/` yet, an IDE/agent post-create hook running inside the new worktree can locate the hydrated source worktree via `git worktree list --porcelain` and bootstrap in one step:

**Bash (macOS / Linux):**
```bash
set -euo pipefail
PROJECT_REL="." # Or subdirectory relative to repo root, e.g. "src/MyUnityProject"
TARGET_WT="$(git rev-parse --show-toplevel)"

SOURCE_DLL="$(
  git worktree list --porcelain | awk '/^worktree /{print substr($0,10)}' | while IFS= read -r wt; do
    [ "$wt" = "$TARGET_WT" ] && continue
    for dll in "$wt/$PROJECT_REL"/Library/PackageCache/com.pereviader.unityleanmcp@*/MCP~/UnityLeanMcp.Mcp.dll; do
      if [ -f "$dll" ]; then printf '%s\n' "$dll"; exit 0; fi
    done
  done
)"
[ -n "$SOURCE_DLL" ] || { echo "No hydrated source worktree with UnityLeanMcp found." >&2; exit 1; }

dotnet "$SOURCE_DLL" worktree hydrate "$TARGET_WT" --project "$PROJECT_REL"
TARGET_DLL="$(printf '%s\n' "$TARGET_WT/$PROJECT_REL"/Library/PackageCache/com.pereviader.unityleanmcp@*/MCP~/UnityLeanMcp.Mcp.dll | head -n 1)"
dotnet "$TARGET_DLL" install --workspace "$TARGET_WT" --project "$TARGET_WT/$PROJECT_REL"
```

**PowerShell (Windows):**
```powershell
$ErrorActionPreference = "Stop"
$ProjectRel = "." # Or subdirectory relative to repo root, e.g. "src/MyUnityProject"
$TargetWt = [IO.Path]::GetFullPath((git rev-parse --show-toplevel).Trim())

$SourceDll = git worktree list --porcelain |
  Where-Object { $_ -like "worktree *" } |
  ForEach-Object { [IO.Path]::GetFullPath($_.Substring(9)) } |
  Where-Object { $_ -ne $TargetWt } |
  ForEach-Object { Get-Item (Join-Path $_ "$ProjectRel/Library/PackageCache/com.pereviader.unityleanmcp@*/MCP~/UnityLeanMcp.Mcp.dll") -ErrorAction SilentlyContinue } |
  Select-Object -First 1 -ExpandProperty FullName
if (-not $SourceDll) { throw "No hydrated source worktree with UnityLeanMcp found." }

dotnet $SourceDll worktree hydrate $TargetWt --project $ProjectRel
$TargetProject = [IO.Path]::GetFullPath((Join-Path $TargetWt $ProjectRel))
$TargetDll = (Get-Item (Join-Path $TargetProject "Library/PackageCache/com.pereviader.unityleanmcp@*/MCP~/UnityLeanMcp.Mcp.dll") | Select-Object -First 1).FullName
dotnet $TargetDll install --workspace $TargetWt --project $TargetProject
```

### How `worktree hydrate` handles caches and Git LFS

- **Cross-platform CoW with safe fallback:** Uses `clonefile` on macOS (APFS), `FICLONE` reflinks on Linux (Btrfs/XFS/bcachefs), and `FSCTL_DUPLICATE_EXTENTS_TO_FILE` block cloning on Windows (ReFS/Dev Drive), falling back to a standard file copy on filesystems without CoW support. Mutable caches are never symlinked or hardlinked across worktrees.
- **Volatile state excluded:** Excludes `EditorInstance.json`, `UnityLeanMcp/`, `Temp/`, `Logs/`, `ArtifactDB-lock`, `SourceAssetDB-lock`, `UnityLockfile`, and `*.lock`/`*.lck`/`*.db-lock`/`*.pid`/`*.sock`/`*.socket` files so the new worktree never collides with the source checkout's Editor.
- **Transactional and lock-safe:** Stages into a temporary directory beside `Library/` and publishes atomically. `--force` replaces an existing target `Library/`, but hydration always refuses if the target worktree has a held Unity or MCP startup lockfile.
- **Local-cache-first Git LFS:** Detects LFS via `.lfsconfig` or `.gitattributes`/`info/attributes` (`filter=lfs`). Reuses `.git/lfs/objects` (seeding missing OIDs when `--source` is from a different repository), runs `git lfs checkout` first, and only falls back to `git lfs pull` if uncached pointers remain. Pass `--skip-lfs` to bypass LFS hydration.

Each worktree receives its own `--project <worktreeProjectRoot>` binding and its own Antigravity server key (`unity-lean-mcp_<hash>`) after running `install`, so Antigravity and other clients spawn an isolated MCP server and Unity Editor per worktree without cross-talk.

---

## Configuration & CI / Headless Options

Every MCP server launch requires an explicit Unity project root via `--project`/`-p` or `UNITY_LEAN_MCP_PROJECT_ROOT` (must contain both `Assets` and `ProjectSettings`). There is no parent-directory guessing or fallback to another running Editor.

| Option / Environment Variable | Default | Description |
| :--- | :--- | :--- |
| **`--project`**, **`-p <path>`** | Required* | Unity project root directory (also supports `--project=<path>` and `-p=<path>`). Takes precedence over `UNITY_LEAN_MCP_PROJECT_ROOT`. |
| **`UNITY_LEAN_MCP_PROJECT_ROOT`** | Required* | Environment variable fallback for the Unity project root directory. |
| **`UNITY_BATCHMODE`** | `false` | Set to `true`, `1`, or `yes` to auto-start Unity headlessly with `-batchmode -nographics` (ideal for CI/CD). Default auto-start is interactive GUI. |
| **`UNITY_PATH`** (or `UNITY_EDITOR`) | Auto-discovered | Custom Unity Editor executable or installation directory, overriding Unity Hub and `PATH` discovery. |
| **`UNITY_LEAN_MCP_POLL_INTERVAL_MS`** | `500` | Polling backoff cap in milliseconds for long-running Editor operations. |

### Manual MCP Client Configuration Example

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

---

## Development, Testing & Release

- **Architecture & contributor guides:** See [docs/README.md](docs/README.md).
- **Interactive MCP inspection:**
  ```bash
  npx @modelcontextprotocol/inspector dotnet src/UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/MCP~/UnityLeanMcp.Mcp.dll --project src/UnityLeanMcp.Unity3d
  ```
- **Release versioning:** `.env.shared` is the single source of truth for the package version (`major.minor.patch` or `major.minor.patch-preview.N`). Update only `.env.shared` and run `bash ./build.sh` from the repository root to publish `MCP~` into the local package and stamp `build/package.json` (`build/` is removed afterward unless `KEEP_BUILD_DIR=1` or `CI=true` is set).

---

## License

MIT License. See [LICENSE.md](LICENSE.md) for details.
