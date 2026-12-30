# Operation lifecycle

Read when changing admission, polling, cancellation, domain reload, server bootstrap, or compiler diagnostics. See the [architecture overview](README.md) for system boundaries.

## Decisions

### Admission and retries

The MCP client assigns a fresh `operationId` to each mutating operation. `UnityCommandGate` serializes mutations in the project Editor, across all MCP hosts; there is no additional tool-level semaphore queue.

- The main thread stores ownership in native `SessionState`, then publishes a managed snapshot for socket workers. Workers never read `SessionState` or a disk ownership journal.
- Matching kind/ID requests are retries. Handlers check both active ownership and an existing correlated result before executing side effects.
- Foreign ownership returns `BUSY`. Clients wait with progress notifications and retry admission; cancellation of a waiter must not cancel the foreign owner.
- A lost acknowledgement does not prove admission: domain reload can discard queued work. Retry the same ID rather than polling an operation that may never have started.
- Main-thread admission also checks compilation and manually started Test Runner jobs. Unknown Test Runner activity blocks admission until it can be determined.
- PlayMode exit returns a retryable busy response. Do not retain a deferred command delegate across the transition; the caller resubmits after exit and ownership is checked again.

### Terminal publication

For an admitted operation:

1. Persist ownership before starting work or publishing running state.
2. Execute the backing operation, keeping resources associated with its ID.
3. Persist the exact serialized terminal payload in `SessionState` before any retry or reload boundary (test publication persists before coverage completion and publication; synchronous main-thread eval/refresh attempts atomic publication directly and persists to `SessionState` before returning to the Editor loop if publication fails).
4. Atomically publish the correlated result. If publication fails, retain ownership and retry on paced Editor updates, including after domain reload.
5. Clean up running state and release ownership only after successful publication, then perform the best-effort shared-history write after releasing the gate.

Backing-work completion and result delivery are separate phases. For coverage-enabled tests, freezing the report, restoring the profiler setting, and settling any resulting compilation are part of backing-work completion and precede result publication. Restore temporary profiler settings when the backing test finishes, even if result publication must retry. A `finally` block must not release an admitted operation whose terminal result has not been published. See [tests and coverage](evaluation-tests-coverage.md#tests-and-coverage) for the coverage transaction and snapshot rules.

`SessionState` survives domain reload, not Editor process exit. Atomic file visibility is not a guarantee of recovery from process crashes or power loss. Reload recovery restores pending publication before deciding whether interrupted work can resume, and treats any orphaned `Interrupted` ownership record without a pending payload as needing interrupted result publication. Eval cannot survive managed reload; tests require a known runner state before recovery can declare interruption, keep monitoring active runs until `IsRunActive()` returns `false` or a completion callback publishes, and clear stale test-run progress files when no test operation owns the gate. Lifecycle handlers own command-specific cancellation, reload, and quitting behavior.

### Result files and polling

Runtime IPC, diagnostics, and logs belong under the Unity project's `Temp/` directory. Do not rely on directory cleanup at a particular Editor lifecycle event.

- Refresh and recompile share `unity_refresh_<operationId>.json`; eval and tests use `unity_eval_<operationId>.json` and `unity_test_<operationId>.json`.
- Correlated files are authoritative for operation completion. The poller normally deletes them after consumption; this bounds their retry/deduplication lifetime and is not indefinite exactly-once delivery. Disk files in `Temp/` are strictly reserved for terminal outcomes and static completion history.
- Per-test progress (`UpdateTestRunProgress`) stays in memory (`s_CachedRunSnapshot`) without disk writes or filter-array recloning, while `TestRunningFile` (`unity_test_running.txt`) persists run-level status (`TryUpdateRunningState`) for reload recovery (non-coverage launches write `Running` directly before acknowledgement instead of `Queued` followed immediately by `Running`). `s_CachedRunSnapshot` stores copy-on-write state and lazily serializes compact JSON on `POLL_TESTS` worker threads via the Unity-independent managed writer (cached per snapshot), so neither per-test callbacks nor worker polls invoke `JsonUtility` or race main-thread progress updates.
- Static `unity_refresh_result.json` and `unity_test_results.json` are best-effort history, including failed-test reruns. They cannot prove that a new operation completed and are preserved by default.
- Writers stage content in the destination directory and publish with move-overwrite. Editor code uses the native platform helper for Unity's API surface. Unique operation IDs avoid cross-operation collisions, but retries may encounter an existing destination.
- Shared-history publication makes one best-effort attempt after the correlated result is published. History contention must not block operation completion.
- Polling checks the correlated result before active state and rechecks before declaring unexpected idle. Active ownership is progress evidence, not terminal outcomes; `RunTestsHandler.ReadRunningState` checks `UnityCommandGate` ownership on disk cache misses so stale on-disk running state cannot report `RUNNING` once the gate is idle. `OperationPoller` checks for an already-published result before acquiring a waiter, shares one lazily-created best-effort `FileSystemWatcher` per watched directory across operations (covering atomic renames and invalidated on watcher errors or Editor exit), and waits briefly on an active watcher before issuing the first `POLL_*` round-trip so fast operations settle without socket polling. Adaptive delay backoff (`10ms -> 25ms -> 50ms -> 100ms -> 250ms`, capped at the configured interval) remains the authoritative fallback when watching is unavailable or errors. `BUSY` admission retries (returning immediately on `BUSY -> READY`, using a capped pacing delay when the first probe is already non-busy, and keeping short `BUSY test` cleanup drain polls at 10 ms before ramping) and transient reload reconnect retries reuse the same adaptive backoff; startup socket readiness polling uses adaptive backoff capped at 250 ms.
- Bare `POLL_REFRESH` probes availability, returning `"COMPILING"` while a refresh/recompile owns the gate or compilation is active, `"BUSY <kind> <opId>"` while another operation owns the gate, `"BUSY test"` while MCP-owned post-run Test Runner cleanup is draining, `"PLAYMODE"` when the Editor is in PlayMode, `"BUSY playmode"` while transitioning in or out of PlayMode, `"COMPILATION_ERROR"` when `EditorUtility.scriptCompilationFailed` is set, and otherwise `"READY"` when idle. Correlated `POLL_REFRESH <opId>`, `POLL_EVAL <opId>`, and `POLL_TESTS <opId>` never parse terminal result JSON on worker threads and never synthesize `INTERRUPTION` while the gate is still owned: they return `"DONE"` when the correlated result file exists, `"COMPILING"` / `"RUNNING"` (or `"RUNNING <progressJson>"` for tests from in-memory `s_CachedRunSnapshot`) while owned, `"BUSY <kind> <opId>"` for a foreign owner, and `"IDLE"` after rechecking result-file existence. Neither generic `READY` nor a foreign compilation outcome substitutes for a requested refresh's result.
- Use successful project-bound socket replies as liveness evidence; inspect processes when communication fails. Internal status requires an explicit ready response, not merely an earlier successful `PING`.

### Cancellation

`CANCEL_OPERATION <operationId>` targets only the requested operation. Dispatch must also handle cancellation between command send and initial acknowledgement, using an uncancelled token for the out-of-band cancellation request before propagating caller cancellation. Retain cancellation responsibility across ambiguous acknowledgement retries; transfer it to the poller after dispatch. The handler settles the backing work before returning `CANCELLED`. Retry transport failures until a specific cancellation response, matching terminal result, or Editor exit establishes the outcome.

Cancellation intent and admission share the gate lock. Workers record managed intent without calling Unity APIs; the main-thread dispatcher rejects cancelled requests before changing Editor state, and the gate rechecks before admission. Retain cancelled IDs for the rest of the managed domain so delayed dispatches and same-ID retries cannot execute after `NO_OPERATION` or a foreign-owner mismatch. Reload discards those queued delegates along with the managed cancellation set.

For tests, the main thread updates gate/run status and calls `TestRunnerApi`; at the reload boundary it suspends worker acceptance and persists all accepted intent so recovery can resume cancellation. Requests arriving after that boundary retry in the next domain. Acceptance does not mean completion: return `CANCELLING` while backing work still owns the gate. The host may then propagate caller cancellation without waiting for backing work to finish or claiming it has stopped. Preserve active ownership until `RunFinished` or a known inactive runner state; an indefinitely cancelling runner remains busy. Persist job identity in `SessionState` before work that can reload.

### Main-thread and worker boundaries

Unity-dependent initialization and execution run on the main thread. Asset-import worker processes must skip server bootstrap and Test Runner callback registration so they cannot compete with the project Editor for endpoint metadata. Socket acceptance, framing, early rejection, and polling use managed data on worker threads.

- Bootstrap explicitly initializes paths, compilation tracking, dispatch, Roslyn services, handlers, formatters, gate recovery, test callbacks, and lifecycle callbacks (including reconciling cached PlayMode transition flags on Editor updates) before opening the listener. Static initialization must not accidentally invoke main-thread-only APIs from a worker. Pending-result retries isolate unexpected coverage-completion errors so they do not abort bootstrap.
- Worker polling uses immutable-by-convention snapshots and a Unity-independent JSON reader. Worker and teardown diagnostics use the managed file logger so they do not depend on engine services during unload.
- Handler metadata (`ExecutionTarget`, `IsMutating`, `RequiresCompilationSettled`) controls dispatch and early busy rejection.
- Public command registration can precede bootstrap. Add built-in defaults without overwriting external registrations or constructing Unity-dependent handlers on a registration caller's thread.
- Lifecycle handlers return domain results; dispatchers own wire framing. Refresh and recompile share their common lifecycle implementation.
- Resource cancellation and disposal occur outside synchronization locks, after checking the owning operation ID.
- `EditorWakeUpScheduler` wakes unfocused Editors via internal `[ThreadSafe]` `EditorApplication.SignalTick()` (falling back to `EditorApplication.QueuePlayerLoopUpdate()`): immediately on main-thread dispatch, with a 16 ms managed timer while work, pending publication retries, or post-`RunFinished` Test Runner cleanup remain active, and chaining ticks from `EditorApplication.update` only for frame-bound stepping work (queued dispatch, active Test Runner/cleanup, ready pending retries, and post-compile refresh settlement—not out-of-process compilation, pending coverage completion/restoration, throttled retry-pacing windows, or idle async evals). It runs no timer while idle, re-arms after reload recovery when active work persists, and shuts down on `beforeAssemblyReload` and `EditorApplication.quitting`.

During reload or shutdown, signal waiting dispatchers, close the listener under lifecycle synchronization, join the listener thread, then remove endpoint metadata (`PortFile` is always removed, including across domain reload). Binding `127.0.0.1:0` synchronously on the main thread during bootstrap avoids racing listener creation against `beforeAssemblyReload`; if the initial synchronous `PortFile` write hits transient contention, the server thread retries until successful or stopped. Signal and close client sockets without joining workers from the Unity main thread. `EXIT` replies `EXITING`, stops the server, and requests Editor exit via `EditorApplication.Exit(0)` without publishing terminal operation results; abrupt termination cannot guarantee terminal publication. Signal the requesting worker's dispatch completion before calling `EditorApplication.Exit(0)` because `Exit` enters Mono domain unload synchronously without returning and would deadlock against a worker blocked in `finally`.

### Compilation and diagnostics

Eval and test execution each cross a correlated normal `AssetDatabase.Refresh` barrier before consuming compiled user code, except when eval runs while PlayMode is active: eval sends `REFRESH <opId> SKIP_PLAYMODE`, which returns `"PLAYMODE"` in steady-state PlayMode without exiting PlayMode (and `"BUSY playmode"` during transitions or `"BUSY <kind> <opId>"` when another operation owns the gate), so concurrent evals never terminate an active PlayMode session and warm EditMode evals avoid a separate `POLL_REFRESH` round-trip. Normal refresh stays incremental; `unity_refresh(clean: true)` requests `RequestScriptCompilationOptions.CleanBuildCache`.

Compilation settlement tracks pending requests, compilation, and asset updates across idle Editor ticks. These ticks are a settlement heuristic, not a deadline or proof of a universal Unity scheduling bound. A clean refresh reporting zero asset changes and no compilation settles immediately on its execution tick, and post-reload recovery where compilation already completed with no new project or compilation activity settles on the first idle tick, while operations triggering compilation or script changes settle across consecutive idle update ticks before terminal publication. Trigger exceptions publish failure and must not later become observer success. Socket acknowledgement failure cannot prevent admitted compilation work from starting; requested ownership alone is not evidence that compilation executed. A reload that restores a compilation request which never reached execution publishes an interrupted result.

Compiler diagnostics describe current assembly state. Capture and persist the per-assembly map in `SessionState` at each assembly compilation callback whenever that map changes, including removal of diagnostics when that assembly compiles cleanly. Restore it before observing compilation settlement after reload, and retain it across no-op refreshes until replaced by callbacks for that assembly. Non-C# errors emitted during an active import or refresh window—including shader compilation errors, missing MonoBehaviour script references, asset import failures, and asset postprocessor exceptions—are captured at error level and persist across domain reload in `SessionState` before reload occurs; unchanged assets not re-imported during a refresh do not re-emit them. Source locations are normalized to forward-slash project-relative paths and extracted from diagnostic messages, shader error lines, quoted asset paths, or exception stack traces. Preserve the developer's Console and exclude historical gameplay logs. Embed the merged diagnostic snapshot in the correlated refresh result before releasing ownership; clients never enrich it from subsequently shared diagnostics.

## Learned pitfalls

### Reload is not restart

Managed domain reload discards static state, callbacks, dynamic eval assemblies, and transport workers. `SessionState` survives that reload but resets when the Editor process exits. Persist recovery state before triggering reload, and do not depend on a later callback in the unloading domain. Unknown Test Runner state during bootstrap is not evidence that a run ended.

Test Runner rebuilds its nonserialized active-run registry in its own load initializer. Even a successful `IsRunActive() == false` query during another load initializer can precede that restoration. Defer test recovery and resumed cancellation to Editor updates after load initialization, then retry unknown activity and recognize known inactivity as interruption.

`beforeAssemblyReload` leaves little execution lifetime. Listener publication can race teardown: a worker may assign its listener after cleanup observed `null`. Synchronize that handoff and remove endpoint metadata only after listener shutdown. Do not join main-thread-dependent client workers from Unity's main thread.

### Initialization order and thread affinity

The CLR runs a static constructor on the thread that first touches its type; `[InitializeOnLoad]` ordering across assemblies must not be assumed. If that constructor calls `SessionState` or `Application.dataPath` on a worker and throws, the type remains poisoned for the managed domain. Keep managed-only static initialization, and explicitly initialize Unity services and cached paths on the main thread before starting workers.

Registry access can happen before bootstrap. Preserve early custom registrations when adding built-ins. A load-time test must not join a worker that may itself need Unity's main thread for type loading.

Most Unity object APIs require the main thread, but a blanket prohibition on all Unity utility APIs is inaccurate: Unity explicitly permits background-thread `JsonUtility` use with appropriate object synchronization. Querying `EditorApplication.isPlaying` or `EditorApplication.isCompiling` directly from worker threads throws an exception; cache state updates (such as `playModeStateChanged`) into thread-safe fields for worker inspection (e.g. availability probes). This project's worker codec and file logger remain Unity-independent to avoid engine lifecycle dependencies during reload and shutdown. [Unity JSON serialization documentation](https://docs.unity.com/en-us/engine/6000.0/manual/scripting/compilation-and-code-reload/script-serialization/json-serialization).

### Refresh observations are asynchronous

A `READY` probe can precede Unity noticing an external edit. `isCompiling == false` can also occur before or between compilation phases. Use the correlated refresh barrier and pending-request tracking, not a single idle observation or a presumed millisecond scheduling bound. Current settlement counts consecutive idle updates; update cadence varies.

Capture compiler messages in `assemblyCompilationFinished` so they can survive reload. No-op refreshes and cache-hit rebuilds (e.g. reverted source edits satisfied by the Bee build cache) emit no assembly compilation callbacks; clearing the entire compiler map at admission loses still-current warnings, but retaining failed-assembly diagnostics when `!EditorUtility.scriptCompilationFailed` traps resolved errors. Prune stale assembly error diagnostics upon domain reload and settled refresh operations whenever Unity reports clean compilation (`!EditorUtility.scriptCompilationFailed`), while preserving warnings on valid assemblies. Conversely, old gameplay Console errors must not contaminate the current import window. Capture non-C# error severity during the operation, not by matching words such as `AssetPostprocessor` in historical logs.

### Completion and cancellation races

- A queued command can disappear before admission during reload. A lost socket acknowledgement is ambiguous; same-ID retries must check active state and completed files before side effects.
- A result write can fail after backing work completes. Preserve the exact payload and ownership for paced retries. Orphaned pending payloads without a valid matching ownership record must be discarded during bootstrap.
- A caller can cancel before initial acknowledgement, before the poller's cancellation hook exists. Handle cancellation in dispatch as well as polling.
- Test cancellation must call `TestRunnerApi` on the main thread. `CancelTestRun` may leave a run indefinitely `Cancelling`; only a completion callback or a known inactive state establishes completion. Both `Eval` and `Test` registration honor cancellation intent recorded in `UnityCommandGate` between `TryBegin` and execution-engine/runner registration.
- An Editor-update delegate waiting for PlayMode exit can vanish on reload or outlive a cancelled caller. Retry admission after exit instead of retaining the command. Observe both `isPlaying` and `isPlayingOrWillChangePlaymode`, and reconcile cached PlayMode transition flags on updates so cancelled transitions cannot stay stuck in `BUSY playmode`.
- Test Framework reload locking can defer script changes during a run. Merely editing a script in a test does not establish that the test exercised mid-run domain reload.

### Snapshot publication

Persist native ownership before publishing the worker snapshot; erase native ownership before clearing that snapshot. Workers may briefly observe the preceding snapshot during a transition, so polling must recheck terminal evidence before declaring idle. Do not describe the two writes as an atomic transaction across threads or consult retired disk journals to reconcile them.

## Code and history

[UnityCommandGate](../src/UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/Editor/Server/UnityCommandGate.cs), [UnityLeanMcpCompilationTracker](../src/UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/Editor/Compilation/UnityLeanMcpCompilationTracker.cs), [RefreshErrorLogCapture](../src/UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/Editor/Compilation/RefreshErrorLogCapture.cs), [UnityLeanMcpServer](../src/UnityLeanMcp.Unity3d/Packages/com.pereviader.unityleanmcp/Editor/Server/UnityLeanMcpServer.cs), [OperationPoller](../src/UnityLeanMcp.Mcp/Protocol/OperationPoller.cs).

History anchors (inspect with `git show <commit>`): `75f3116` (asset-import worker exclusion), `c585b64` (SessionState gate), `c0a105d` (retry pacing and removal of host semaphore).
