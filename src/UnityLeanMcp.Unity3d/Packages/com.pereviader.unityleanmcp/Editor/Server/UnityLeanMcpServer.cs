using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace UnityLeanMcp
{
    // Static type initialization must remain managed-only. Unity invokes the
    // explicit bootstrap method on the Editor main thread; an external
    // assembly may otherwise be the first caller of this public API.
    public static class UnityLeanMcpServer
    {
        private const int AnyAvailablePort = PortFileStore.AnyAvailablePort;
        internal const string ActivePortSessionKey = PortFileStore.ActivePortSessionKey;
        private static volatile int s_PreferredPort = AnyAvailablePort;

        private static TcpListener _tcpListener;
        private static Thread _serverThread;
        private static readonly object s_ServerLifecycleLock = new object();
        private static volatile bool _isRunning;
        private static volatile bool _shutdownRequested;
        private static volatile bool _isReloading;
        private static readonly ManualResetEvent s_ShutdownEvent = new ManualResetEvent(false);
        private static readonly UTF8Encoding s_Utf8NoBom = new UTF8Encoding(false);
        private static readonly ConcurrentDictionary<object, byte> s_PendingDispatchWaiters = new ConcurrentDictionary<object, byte>();
        private static readonly ConcurrentDictionary<TcpClient, byte> s_ActiveClients = new ConcurrentDictionary<TcpClient, byte>();

        public static bool IsRunning => _isRunning;
        public static bool IsPlayModeActive
        {
            get => PlayModeStateTracker.IsPlayModeActive;
            internal set => PlayModeStateTracker.IsPlayModeActive = value;
        }
        public static bool IsPlayModeChanging
        {
            get => PlayModeStateTracker.IsPlayModeChanging;
            internal set => PlayModeStateTracker.IsPlayModeChanging = value;
        }

        private static int s_BootstrapState;

        public static void RegisterHandler(string command, ICommandHandler handler) =>
            CommandHandlerRegistry.Register(command, handler);

        public static bool UnregisterHandler(string command) =>
            CommandHandlerRegistry.Unregister(command);

        public static bool TryGetHandler(string command, out ICommandHandler handler) =>
            CommandHandlerRegistry.TryGet(command, out handler);

        [InitializeOnLoadMethod]
        private static void BootstrapOnMainThread()
        {
            // This hook is Unity's main-thread initialization boundary. Do not
            // move any of the calls below into a static constructor or static
            // field initializer: background references to the public registry
            // are valid before this method runs.
            if (Interlocked.CompareExchange(ref s_BootstrapState, 1, 0) != 0)
            {
                return;
            }

            try
            {
                if (CommandHelper.IsAssetImportWorkerProcess())
                {
                    Volatile.Write(ref s_BootstrapState, 2);
                    return;
                }

                UnityLeanMcpPaths.EnsureInitialized();
                UnityLeanMcpCompilationTracker.EnsureInitialized();
                UnityLeanMcpDispatcher.EnsureInitialized();
                RoslynCompilerHelper.EnsureInitialized();
                CommandHandlerRegistry.EnsureDefaultHandlers();
                UnityCommandGate.InitializeMainThread();
                EditorWakeUpScheduler.EnsureInitialized();

                s_PreferredPort = PortFileStore.LoadPreferredPort();

                // Register callbacks for tests
                RunTestsHandler.RegisterCallbacks();

                // Register lifecycle callbacks before opening the socket. No
                // external connection can be accepted until every dependency
                // and recovery hook is ready.
                PlayModeStateTracker.Subscribe();
                AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
                AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
                EditorApplication.quitting -= OnEditorQuitting;
                EditorApplication.quitting += OnEditorQuitting;

                // Start server only after all main-thread services and
                // callbacks have been initialized.
                StartServer();
                Volatile.Write(ref s_BootstrapState, 2);
            }
            catch
            {
                // Allow Unity's next initialization pass or a controlled test
                // retry to attempt bootstrap again if a dependency fails.
                Volatile.Write(ref s_BootstrapState, 0);
                throw;
            }
        }

        private static void StartServer()
        {
            lock (s_ServerLifecycleLock)
            {
                if (_isRunning)
                    return;

                _isRunning = true;
                _shutdownRequested = false;
                _isReloading = false;
                s_ShutdownEvent.Reset();
                _serverThread = new Thread(ServerLoop)
                {
                    IsBackground = true,
                    Name = "UnityLeanMcpServerThread"
                };
                _serverThread.Start();
            }
        }

        private static void OnBeforeAssemblyReload()
        {
            _isReloading = true;
            UnityCommandGate.SuspendCancellationForReload();
            PlayModeStateTracker.UnsubscribeAndReset();
            var operation = UnityCommandGate.ReadSnapshot();
            if (operation != null &&
                operation.Status != OperationStatus.Requested &&
                operation.Status != OperationStatus.Cancelling &&
                operation.Status != OperationStatus.Interrupted)
            {
                UnityCommandGate.Update(operation.OperationId, OperationStatus.Reloading);
            }
            UnityLeanMcpCompilationTracker.WriteActiveErrorsToFile();
            RunTestsHandler.MarkTransportInterruption(OperationStatus.Reloading);
            RunTestsHandler.StopTestRunnerCleanupDrain();
            EditorWakeUpScheduler.Shutdown();
            StopServer();
        }

        private static void OnEditorQuitting()
        {
            PlayModeStateTracker.UnsubscribeAndReset();
            RunTestsHandler.StopTestRunnerCleanupDrain();
            EditorWakeUpScheduler.Shutdown();
            StopServer();
        }

        internal static void ReconcilePlayModeState() => PlayModeStateTracker.Reconcile();

        internal static void StopServer()
        {
            Thread serverThread;
            TcpListener listener;
            lock (s_ServerLifecycleLock)
            {
                _shutdownRequested = true;
                _isRunning = false;
                s_ShutdownEvent.Set();
                serverThread = _serverThread;
                listener = _tcpListener;
            }

            SignalPendingDispatchWaiters();

            EditorWakeUpScheduler.Shutdown();
            UnityLeanMcpDispatcher.Clear();

            try
            {
                ServerThreadShutdown.StopListenerAndWait(
                    serverThread,
                    () => listener?.Stop());
            }
            finally
            {
                foreach (var client in s_ActiveClients.Keys)
                {
                    try { client.Close(); } catch { }
                }
            }

            lock (s_ServerLifecycleLock)
            {
                if (ReferenceEquals(_tcpListener, listener))
                    _tcpListener = null;

                if (ReferenceEquals(_serverThread, serverThread) &&
                    (serverThread == null || !serverThread.IsAlive))
                {
                    _serverThread = null;
                }
            }

            // This runs only after the server thread has exited, preventing
            // a racing startup path from recreating the endpoint metadata.
            if (!_isReloading)
            {
                DeletePortFile();
                s_PreferredPort = AnyAvailablePort;
                PortFileStore.ClearPreferredPort();
            }

            WorkerDiagnosticsLogger.Info(UnityLeanMcpPaths.LogFile, "Socket server stopped.");
        }

        private static void ServerLoop()
        {
            TcpListener listener = null;
            try
            {
                int previousPreferredPort = s_PreferredPort;
                int stickyPort = previousPreferredPort > AnyAvailablePort ? previousPreferredPort : PortFileStore.Read();
                if (IsShuttingDown())
                {
                    return;
                }

                listener = CreateStartedListener(stickyPort);
                lock (s_ServerLifecycleLock)
                {
                    if (IsShuttingDown())
                    {
                        return;
                    }

                    _tcpListener = listener;
                }

                int port = ((IPEndPoint) listener.LocalEndpoint).Port;
                s_PreferredPort = port;
                if (port != previousPreferredPort)
                {
                    UnityLeanMcpDispatcher.Enqueue(() => PortFileStore.SavePreferredPort(port));
                }

                while (!IsShuttingDown() && !PortFileStore.Write(port))
                {
                    if (s_ShutdownEvent.WaitOne(100))
                    {
                        break;
                    }
                }
                if (IsShuttingDown()) return;
                WorkerDiagnosticsLogger.Info(
                    UnityLeanMcpPaths.LogFile,
                    $"Socket server started on 127.0.0.1:{port}");

                while(_isRunning)
                {
                    TcpClient client = null;
                    try
                    {
                        client = listener.AcceptTcpClient();
                    }
                    catch(SocketException)
                    {
                        // listener stopped
                        break;
                    }
                    catch(ObjectDisposedException)
                    {
                        break;
                    }
                    catch(ThreadAbortException) when (IsShuttingDown())
                    {
                        throw;
                    }
                    catch(Exception e)
                    {
                        if (IsShuttingDown())
                        {
                            break;
                        }
                        LogUnexpectedException("accept client", e);
                        s_ShutdownEvent.WaitOne(50);
                        continue;
                    }

                    try
                    {
                        s_ActiveClients.TryAdd(client, 0);
                        if (IsShuttingDown())
                        {
                            try { client.Close(); } catch { }
                            s_ActiveClients.TryRemove(client, out _);
                            break;
                        }

                        if (!ThreadPool.QueueUserWorkItem(state => ProcessClient((TcpClient)state), client))
                        {
                            try { client.Close(); } catch { }
                            s_ActiveClients.TryRemove(client, out _);
                        }
                    }
                    catch(ThreadAbortException) when (IsShuttingDown())
                    {
                        try { client?.Close(); } catch { }
                        if (client != null) s_ActiveClients.TryRemove(client, out _);
                        throw;
                    }
                    catch(Exception e)
                    {
                        try { client?.Close(); } catch { }
                        if (client != null) s_ActiveClients.TryRemove(client, out _);
                        if (!IsShuttingDown())
                        {
                            LogUnexpectedException("queue client", e);
                            s_ShutdownEvent.WaitOne(50);
                        }
                    }
                }
            }
            catch(ThreadAbortException) when (IsShuttingDown())
            {
                // Unity aborts managed threads while reloading its scripting domain.
                // This is a transport interruption, not a command failure.
            }
            catch(Exception e)
            {
                if(!IsShuttingDown())
                {
                    LogUnexpectedException("server loop", e);
                }
            }
            finally
            {
                try
                {
                    listener?.Stop();
                }
                catch (Exception e)
                {
                    WorkerDiagnosticsLogger.Warning(
                        UnityLeanMcpPaths.LogFile,
                        $"Failed to stop socket listener: {e}");
                }

                lock (s_ServerLifecycleLock)
                {
                    if (ReferenceEquals(_tcpListener, listener))
                        _tcpListener = null;

                    if (ReferenceEquals(_serverThread, Thread.CurrentThread))
                        _serverThread = null;

                    _isRunning = false;
                }

                if (!_isReloading && !_shutdownRequested)
                {
                    DeletePortFile();
                }

                s_ShutdownEvent.Set();
                SignalPendingDispatchWaiters();
            }
        }

        private static TcpListener CreateStartedListener(int preferredPort)
        {
            if(preferredPort > AnyAvailablePort)
            {
                try
                {
                    return CreateStartedListenerForPort(preferredPort);
                }
                catch(SocketException e)
                {
                    WorkerDiagnosticsLogger.Warning(
                        UnityLeanMcpPaths.LogFile,
                        $"Sticky port {preferredPort} is unavailable ({e.SocketErrorCode}); selecting a new port.");
                }
            }

            return CreateStartedListenerForPort(AnyAvailablePort);
        }

        private static TcpListener CreateStartedListenerForPort(int port)
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            try
            {
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                }
                listener.Start();
                return listener;
            }
            catch
            {
                listener.Stop();
                throw;
            }
        }

        internal static bool ShouldExecuteDispatchedCommand(bool shutdownRequested, bool isReloading)
        {
            return !shutdownRequested && !isReloading;
        }

        private static void ExecuteMainThreadCommand(ICommandHandler handler, string payload, StreamWriter writer)
        {
            ExecuteDispatchedCommand(handler, payload, writer, _shutdownRequested, _isReloading);
        }

        internal static void ExecuteDispatchedCommand(
            ICommandHandler handler,
            string payload,
            StreamWriter writer,
            bool shutdownRequested,
            bool isReloading)
        {
            if (!ShouldExecuteDispatchedCommand(shutdownRequested, isReloading))
            {
                return;
            }

            if (handler.IsMutating && UnityCommandGate.IsCancellationRequested(CommandHelper.ExtractOperationId(payload)) &&
                !UnityCommandGate.IsOwnedBy(CommandHelper.ExtractOperationId(payload), handler.OperationKind))
            {
                writer.WriteLine("INTERRUPTION Operation was cancelled before admission.");
                return;
            }

            if (handler.ExecutionTarget == CommandExecutionTarget.EditModeOnly)
            {
                // Worker preflight can become stale while waiting in the dispatcher.
                // In particular, never stop PlayMode belonging to an active test run.
                var active = UnityCommandGate.ReadSnapshot();
                if (active != null)
                {
                    string expectedKind = handler.OperationKind;
                    if (active.OperationId == CommandHelper.ExtractOperationId(payload) &&
                        (expectedKind == null || string.Equals(active.Kind, expectedKind, StringComparison.OrdinalIgnoreCase)))
                    {
                        handler.Handle(payload, writer);
                        return;
                    }

                    writer.WriteLine($"BUSY {active.Kind} {active.OperationId}");
                    return;
                }

                bool isPlayingOrChanging = EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode;
                if ((isPlayingOrChanging || !handler.IsMutating) &&
                    (!RunTestsHandler.TryGetTestRunnerActiveState(out bool testRunActive) || testRunActive))
                {
                    writer.WriteLine("BUSY test");
                    return;
                }

                if (isPlayingOrChanging)
                {
                    // This command has not been accepted. Do not retain an action across
                    // exit: its domain may disappear, or the caller may cancel meanwhile.
                    // A live caller reissues the same ID after the transition settles.
                    writer.WriteLine("BUSY playmode");
                    writer.Flush();
                    IsPlayModeActive = false;
                    IsPlayModeChanging = true;
                    EditorApplication.isPlaying = false;
                    ReconcilePlayModeState();
                    return;
                }
            }

            handler.Handle(payload, writer);
        }

        private static void ProcessClient(TcpClient client)
        {
            s_ActiveClients.TryAdd(client, 0);
            try
            {
                if (IsShuttingDown())
                {
                    return;
                }

                client.NoDelay = true;
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using NetworkStream stream = client.GetStream();
                using StreamReader reader = new(stream, Encoding.UTF8);
                // Reuse a cached UTF8Encoding(false) to disable emitting a UTF-8 Byte Order Mark (BOM)
                // without allocating a new encoding instance per connection.
                using StreamWriter writer = new(stream, s_Utf8NoBom);
                writer.AutoFlush = true;

                try
                {
                    string line = reader.ReadLine();
                    if(string.IsNullOrEmpty(line))
                    {
                        writer.WriteLine("ERROR: Empty command");
                        return;
                    }

                    if (!ProjectCommandEnvelope.TryDecode(line, UnityLeanMcpPaths.ProjectRoot, out line))
                    {
                        writer.WriteLine("ERROR: Unity project identity mismatch or missing project envelope");
                        return;
                    }

                    line = line.Trim();
                    string[] parts = line.Split(new[] { ' ' }, 2);
                    string command = parts[0];
                    string payload = parts.Length > 1 ? parts[1].Trim() : "";

                    if (!TryGetHandler(command, out var handler))
                    {
                        writer.WriteLine($"ERROR: Unknown command: {command}");
                        return;
                    }

                    // Reject operations early on the worker thread if another operation is active,
                    // or if Unity is compiling. This prevents main thread deadlock and dispatcher queue pollution
                    // when an operation (e.g. eval) is executing synchronously on the main thread.
                    if (!CommandHelper.TryPreflightWorkerCommand(
                        handler,
                        payload,
                        handler.OperationKind,
                        handler.IsExitCommand,
                        writer))
                    {
                        return;
                    }

                    // Worker thread execution target (e.g. PING, POLL_REFRESH)
                    if (handler.ExecutionTarget == CommandExecutionTarget.WorkerThread)
                    {
                        handler.Handle(payload, writer);
                    }
                    else
                    {
                        object completionLock = new object();
                        bool isFinished = false;
                        bool isDisposed = false;
                        bool isExecuting = false;
                        Exception dispatchException = null;

                        s_PendingDispatchWaiters.TryAdd(completionLock, 0);
                        try
                        {
                            if (IsShuttingDown())
                            {
                                return;
                            }

                            UnityLeanMcpDispatcher.Enqueue(() =>
                            {
                                bool started = false;
                                try
                                {
                                    lock (completionLock)
                                    {
                                        if (isDisposed || IsShuttingDown())
                                        {
                                            return;
                                        }

                                        isExecuting = true;
                                        started = true;
                                    }

                                    ExecuteMainThreadCommand(handler, payload, writer);
                                }
                                catch (Exception ex)
                                {
                                    dispatchException = ex;
                                }
                                finally
                                {
                                    lock (completionLock)
                                    {
                                        isFinished = true;
                                        Monitor.PulseAll(completionLock);
                                    }
                                }

                                // EditorApplication.Exit runs Mono domain unload synchronously on the
                                // main thread and does not return. Call it only after signaling
                                // completion so the requesting worker thread is never left blocked
                                // inside its finally block where Mono cannot abort it.
                                if (started && handler.IsExitCommand)
                                {
                                    EditorApplication.Exit(0);
                                }
                            });

                            lock (completionLock)
                            {
                                while (!isFinished && !IsShuttingDown())
                                {
                                    Monitor.Wait(completionLock);
                                }
                            }

                            if (IsShuttingDown())
                            {
                                return;
                            }
                            if (dispatchException != null)
                            {
                                throw dispatchException;
                            }
                        }
                        finally
                        {
                            s_PendingDispatchWaiters.TryRemove(completionLock, out _);
                            lock (completionLock)
                            {
                                isDisposed = true;
                                while (isExecuting && !isFinished)
                                {
                                    Monitor.Wait(completionLock);
                                }
                            }
                        }
                    }
                }
                catch(ThreadAbortException) when (IsShuttingDown())
                {
                    // Do not turn Unity's reload/shutdown thread abort into a
                    // protocol-level ERROR response.
                }
                catch (Exception e)
                {
                    if (!IsShuttingDown())
                    {
                        LogUnexpectedException("client request", e);
                        try { writer.WriteLine($"ERROR: {ProtocolCodec.EscapeLine(e.Message)}"); } catch { }
                    }
                }
            }
            catch(ThreadAbortException) when (IsShuttingDown())
            {
                // See the inner handler: reload aborts are expected transport
                // interruptions and must not be sent to the client.
            }
            catch (Exception e)
            {
                if (!IsShuttingDown())
                {
                    LogUnexpectedException("client connection", e);
                }
            }
            finally
            {
                try { client.Close(); } catch { }
                s_ActiveClients.TryRemove(client, out _);
            }
        }

        private static bool IsShuttingDown()
        {
            return _shutdownRequested || _isReloading || !_isRunning;
        }

        private static void SignalPendingDispatchWaiters()
        {
            foreach (object waiterLock in s_PendingDispatchWaiters.Keys)
            {
                lock (waiterLock)
                {
                    Monitor.PulseAll(waiterLock);
                }
            }
        }

        private static void LogUnexpectedException(string context, Exception exception)
        {
            WorkerDiagnosticsLogger.Error(
                UnityLeanMcpPaths.LogFile,
                $"Unexpected {context} exception. " +
                $"Type={exception.GetType().FullName}, " +
                $"Thread={Thread.CurrentThread.Name ?? "unnamed"}, " +
                $"Reloading={_isReloading}, Exception={exception}");
        }

        internal static void DeletePortFile() => PortFileStore.Delete();
    }
}
