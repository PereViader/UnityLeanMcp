# Processes and transport

Read when changing Editor discovery/startup, process identity, filesystem IPC, sockets, or MCP stdio. For result ownership and publication ordering, use [operation lifecycle](operation-lifecycle.md).

## Decisions

### Process discovery and startup

Probe the project-bound socket before process heuristics. `UnityProcessManager` owns startup/shutdown orchestration; the identity store owns sidecar persistence and validated process acquisition; path resolution remains separate.

- Serialize auto-start across hosts with a persistent startup lock file held open through readiness. Recheck ownership after acquiring it. Never unlink the held file.
- Publish process identity atomically to a single `Temp/unity_lean_mcp_process.json` file. Validate PID, start time, executable, and project root; a PID alone is unsafe after reuse.
- Delete any stale `Temp/unity_lean_mcp_port.txt` before launching Unity so startup polling never stalls on a dead port from a crashed process.
- Liveness-only checks (`IsUnityRunning()`) short-circuit as soon as `Temp/UnityLockfile` is held, skipping process enumeration and OS command-line inspection when no PID is requested.
- A held Unity project lock blocks conflicting startup even when its owner cannot be identified. It does not authorize terminating a process. Never delete Unity's own lockfile.
- Validate executable candidates by installed Editor layout and executable permissions, not filename alone. Configured directories, Hub installs, and PATH candidates use the same validation. Return path and diagnostic together in an immutable result.
- Default auto-start is interactive. `UNITY_BATCHMODE=true`, `1`, or `yes` explicitly selects `-batchmode -nographics`; do not infer this from CI/display variables.
- Put startup output in `Temp/unity_background_log.txt`. Redirect child Unity `stdin`/`stdout`/`stderr` (closing `stdin` immediately and decoding `stdout`/`stderr` as UTF-8) so Editor output cannot corrupt MCP stdio traffic; continuously drain both streams into bounded tails and include them in early-exit diagnostics when the Unity log is empty. Scan new log content from the captured launch offset while monitoring a process this host started; do not use historical startup logs as current compilation evidence when attaching to a running Editor. Compilation failure reports diagnostics and leaves the Editor open.
- Internal stop operations protect GUI sessions unless explicitly forced. The public MCP catalog has no stop tool.
- Dispose process handles acquired internally. Injected process providers retain ownership of their supplied handles.

### Project-bound socket protocol

Each loopback TCP connection carries one line command and one response. Every command uses `PROJECT <base64 normalized project root> <command>`; the server validates the project on that same connection before dispatch. A discovered port or bare `PONG` is not project identity. Protocol project comparison is case-insensitive on Windows and ordinal on Unix.

Payload encoding must preserve backslashes, quotes, and line-control characters. Status decoding is centralized in `ProtocolCodec`; diagnostic formatters receive decoded content. Test requests use structured JSON, not CLI argument aliases.

## Learned pitfalls

### Atomic publication and contention

Windows readers without delete sharing can block destination replacement. Both `IOException` and `UnauthorizedAccessException` can represent transient contention, but neither always does; permissions and invalid paths can produce persistent failures. Keep failures visible and preserve pending terminal ownership rather than reporting false completion.

Operation-scoped names prevent collisions between different operations. They do not guarantee a destination is absent on retry. The Editor publisher uses native move-overwrite because the newer `File.Move(..., overwrite)` overload is unavailable on its Unity 2021.3 API surface. Best-effort shared-history writes must not delay authoritative result delivery.

Renaming a loaded DLL before publishing can work on Windows when its open handles allow delete sharing. It is conditional, not a universal way to replace locked files. Likewise, atomic rename does not imply a power-loss durability guarantee.

### Locks are not ownership

A Unity lockfile can be empty, stale, or unattributable. A detected held project lock blocks startup but cannot identify a process to kill. On Linux, `fcntl` record locks and `flock` locks are distinct; a successful .NET exclusive-open probe does not necessarily prove Unity's lock is absent. Never delete Unity's lockfile based on that probe.

An MCP startup claim must retain the same inode for its whole lifetime. Unlinking an open lock on POSIX allows another caller to create and lock a different inode while the original caller still holds its lock. Acquiring that startup lock retries only OS lock-contention `IOException` error codes (`ERROR_SHARING_VIOLATION`/`ERROR_LOCK_VIOLATION` on Windows; `EAGAIN`/`EWOULDBLOCK` errno `11` on Linux and `35` on macOS) and fails fast on `UnauthorizedAccessException` and other I/O errors (unlike `FileIoRetryHelper.IsFileLocked`, which conservatively treats `UnauthorizedAccessException` as locked to avoid deleting Unity's lockfile).

### Path identity

- `Path.GetFullPath` does not resolve symlinks. Process executable verification and project ownership checks resolve the full symlink chain of `/proc/{pid}/cwd` and path components to match canonical targets across symlinked directories. Path comparisons use symlink-resolving equality.
- Linux `/proc/{pid}/cmdline` is NUL-separated. Argument parsing accepts project evidence only from explicit `-projectPath` arguments, whether delimited by `\0` or spaces/quotes; a project path in a log argument or other token does not establish ownership. Resolve relative paths only against an inspected target process working directory. If that directory cannot be verified, the argument is insufficient evidence; never fall back to the MCP host's directory.
- Diagnostic URI generation normalizes package dependencies (`Packages/...`), WSL mount paths (`/mnt/c/...`), and Windows UNC shares (`//server/share` or `\\server\share`). Package and project-relative paths resolve against `projectRoot` when provided, preserving authority and producing valid `file://` URIs with `#L<line>` anchors across Windows and POSIX host shells.
- macOS commonly uses case-insensitive volumes but also supports case-sensitive ones. Do not infer universal filesystem equality from the OS. Host path comparisons (including `FileUnityProcessIdentityStore.PathsEqual`) delegate to `RealPathResolver`, matching project protocol validation by using ordinal comparison on Unix and case-insensitive comparison on Windows. Real-path resolution canonicalizes existing on-disk segment casing when the underlying volume resolves paths case-insensitively, so existing projects on case-insensitive macOS volumes normalize to one canonical token without weakening ordinal checks for non-existent or case-sensitive Unix paths. Tests should expose this distinction rather than claim one policy fits every volume.
- `Path.IsPathRooted` uses the host OS's syntax. Diagnostic URI conversion must recognize Windows drive paths even when running on Unix.
- Windows quoted arguments need correct trailing-backslash handling; blindly appending a closing quote can swallow following arguments. Preserve filesystem roots when normalizing paths.

### Process discovery pitfalls

A native executable named `Unity` may be a CLI, not the Editor. Validate the installed Editor layout without executing candidates. macOS Editor assemblies can live under `Contents/Managed` or `Contents/Resources/Scripting/Managed`; both supported layouts retain the app-bundle and executable checks. `UNITY_PATH` may name an installation directory rather than its executable.

A PID can be reused. The identity store also checks start time, executable, and project root. Linux start-time readings can differ in precision; the current tolerance is an identity comparison allowance, not an operation timeout or proof against every PID-reuse scenario. Restricted process inspection may require `/proc` executable or command-line evidence and can still be unavailable.

macOS `KERN_PROCARGS2` is `[argc][exec_path\0][padding][argv...][env...]`. Skip the executable path and padding, then read all `argc` arguments; otherwise the final project-path argument can be lost.

Dispose internally acquired `Process` objects, including candidates from discovery arrays. Capture PID values before disposal; querying a disposed wrapper can throw. Do not dispose process objects owned by injected providers.

### Transport details

A port can be reused by another project after an Editor crash. Project validation must accompany every command on its own connection, not just a previous probe. Open a new connection for each command; the server closes it after the response. When `ProjectCommandEnvelope.TryDecode` fails, the server replies `PROJECT_MISMATCH`; the host transport treats `PROJECT_MISMATCH` as a transport miss (`null`), invalidates its cached port, re-reads `PortFile`, and retries once immediately if `PortFile` points to a new port.

The Editor binds an ephemeral `127.0.0.1:0` listener synchronously on the main thread during bootstrap, publishes `Temp/unity_lean_mcp_port.txt` immediately (retrying on the server loop only if the initial write hits transient contention), and always deletes `PortFile` on `StopServer()`, including before domain reload. There is no sticky port across reload and no `SO_REUSEADDR` listener option. During startup and reload readiness waiting, the host watches `PortFile` via `ResultFileWatcherPool` to wake immediately when the new endpoint appears.

The host bounds loopback TCP `ConnectAsync` to a short connect timeout (300 ms) separate from the command read timeout (10 s / 30 s) so a closed or silently hijacked port never incurs Windows's ~2 s `WSAECONNREFUSED` SYN-retry stall or blocks for the full command timeout.

Escape backslashes before interpreting line escapes or Windows paths can become control characters. Decode status prefixes centrally, including colon-delimited forms; fixed substring lengths and whitespace-first parsing can drop or retain payload characters. Match status tokens/prefixes rather than searching diagnostic text for words such as `busy`.

### Historical startup logs

A previous launch's compiler errors can abort attachment to a healthy Editor if the whole background log is scanned. Record the launch offset and read only new content while monitoring a process started by this host. If the file is shorter than that offset, read from the beginning because it was truncated. Startup progress milestone scanning follows the same rule: read incrementally from the launch offset only when monitoring a host-started process, resetting to the beginning on truncation, and never scan the log when attaching to an already-running Editor. This protects the launch window; it is separate from the refresh-window Console diagnostic rules.

### MCP stdio and encoding

In server mode, stdout carries MCP protocol traffic; route diagnostic logging to stderr. Configure UTF-8 explicitly for the host console and redirected child streams rather than relying on platform defaults. Editor IPC writers use UTF-8 without a BOM so prefix-based readers do not encounter an invisible leading character.

Redirected stderr must be drained continuously: a full pipe can stall the child while the parent waits for a protocol reply. Keep only a bounded tail and include it with process-exit/EOF diagnostics. Discarding all stderr loses the actual startup error; retaining everything creates unbounded memory growth.

Externally killing an IDE-owned stdio server destroys that session's pipes. Some hosts do not recreate the child automatically; restart through the host's MCP controls or reload its session after rebuilding. Replacing the DLL does not update the process already running it. The historical Antigravity failure does not establish a universal respawn policy or client timeout.

## Code and history

[UnityProcessManager](../src/UnityLeanMcp.Mcp/Process/UnityProcessManager.cs), [Program](../src/UnityLeanMcp.Mcp/Program.cs), [McpTestClient](../src/UnityLeanMcp.Mcp.Tests/TestInfrastructure/McpTestClient.cs).

History anchors (inspect with `git show <commit>`): `a536956` (startup log offsets), `208924c` (UTF-8 streams), `879774d` (bounded stderr diagnostics), `6401631` (stdio child termination).
