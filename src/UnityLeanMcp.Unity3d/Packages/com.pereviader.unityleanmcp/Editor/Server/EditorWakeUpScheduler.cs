using System;
using System.Reflection;
using System.Threading;
using UnityEditor;

namespace UnityLeanMcp
{
    /// <summary>
    /// Wakes an unfocused Unity Editor while MCP work is actively pending or
    /// draining, using internal thread-safe <c>EditorApplication.SignalTick()</c>
    /// when available and falling back to <see cref="EditorApplication.QueuePlayerLoopUpdate"/>.
    /// Runs zero timers while idle and stops cleanly on domain reload and shutdown.
    /// </summary>
    internal static class EditorWakeUpScheduler
    {
        internal const int DefaultPulseIntervalMs = 16;

        private static readonly object s_Lock = new object();
        private static readonly Action s_NativeSignalTick = ResolveSignalTick();

        private static Timer s_Timer;
        private static bool s_TimerActive;
        private static volatile bool s_Stopped;
        private static volatile bool s_DrainingTestRunnerCleanup;

        internal static int PulseIntervalMs { get; set; } = DefaultPulseIntervalMs;
        internal static Action TickActionOverride { get; set; }
        internal static bool IsTestRunnerCleanupDraining => s_DrainingTestRunnerCleanup;

        internal static bool IsPulseActive
        {
            get
            {
                lock (s_Lock)
                {
                    return s_TimerActive;
                }
            }
        }

        private static Action ResolveSignalTick()
        {
            try
            {
                MethodInfo method = typeof(EditorApplication).GetMethod(
                    "SignalTick",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null);
                if (method == null)
                {
                    return null;
                }

                return (Action)Delegate.CreateDelegate(typeof(Action), method);
            }
            catch
            {
                return null;
            }
        }

        internal static void EnsureInitialized()
        {
            lock (s_Lock)
            {
                s_Stopped = false;
                s_DrainingTestRunnerCleanup = false;
            }

            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;
            NotifyActivityChanged();
        }

        internal static void Shutdown()
        {
            EditorApplication.update -= OnEditorUpdate;
            Timer timerToDispose;
            lock (s_Lock)
            {
                s_Stopped = true;
                s_DrainingTestRunnerCleanup = false;
                s_TimerActive = false;
                timerToDispose = s_Timer;
                s_Timer = null;
            }

            if (timerToDispose != null)
            {
                try { timerToDispose.Dispose(); } catch { }
            }
        }

        internal static void SetTestRunnerCleanupDraining(bool draining)
        {
            s_DrainingTestRunnerCleanup = draining;
            NotifyActivityChanged();
        }

        internal static bool HasActiveWork()
        {
            return UnityLeanMcpDispatcher.HasPendingWork ||
                UnityCommandGate.ReadSnapshot() != null ||
                PendingResultPublisher.HasAnyPendingResult ||
                s_DrainingTestRunnerCleanup;
        }

        /// <summary>
        /// Returns <c>true</c> when the Editor main thread is actively stepping
        /// frame-bound work (queued dispatch, Test Runner lifecycle/cleanup, or
        /// post-compile settlement) and should immediately re-signal the next
        /// tick instead of waiting for the 16 ms fallback timer. Out-of-process
        /// compilation and idle async evals use the 16 ms timer so they do not
        /// spin a CPU core while waiting.
        /// </summary>
        internal static bool ShouldChainUpdates()
        {
            if (UnityLeanMcpDispatcher.HasPendingWork ||
                s_DrainingTestRunnerCleanup)
            {
                return true;
            }

            if (PendingResultPublisher.HasAnyPendingResult)
            {
                return PendingResultPublisher.IsRetryReady;
            }

            ActiveOperationSnapshot snapshot = UnityCommandGate.ReadSnapshot();
            if (snapshot == null)
            {
                return false;
            }

            if (string.Equals(snapshot.Kind, OperationKinds.Test, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(snapshot.Kind, OperationKinds.Refresh, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(snapshot.Kind, OperationKinds.Recompile, StringComparison.OrdinalIgnoreCase))
            {
                return !UnityLeanMcpCompilationTracker.IsCompiling &&
                    !UnityLeanMcpCompilationTracker.CompilationInProgress;
            }

            return false;
        }

        internal static void NotifyActivityChanged(bool forceImmediateTick = false)
        {
            bool shouldSignalImmediately = forceImmediateTick;
            lock (s_Lock)
            {
                if (s_Stopped || !HasActiveWork())
                {
                    StopTimerUnderLock();
                    return;
                }

                if (!s_TimerActive)
                {
                    int interval = Math.Max(1, PulseIntervalMs);
                    if (s_Timer == null)
                    {
                        s_Timer = new Timer(_ => OnTimerTick(), null, interval, interval);
                    }
                    else
                    {
                        s_Timer.Change(interval, interval);
                    }

                    s_TimerActive = true;
                    shouldSignalImmediately = true;
                }
            }

            if (shouldSignalImmediately)
            {
                RequestImmediateTick();
            }
        }

        internal static void RequestImmediateTick()
        {
            if (s_Stopped)
            {
                return;
            }

            Action overrideAction = TickActionOverride;
            if (overrideAction != null)
            {
                try { overrideAction(); } catch { }
                return;
            }

            if (s_NativeSignalTick != null)
            {
                try
                {
                    s_NativeSignalTick();
                    return;
                }
                catch
                {
                }
            }

            try
            {
                EditorApplication.QueuePlayerLoopUpdate();
            }
            catch
            {
            }
        }

        private static void OnEditorUpdate()
        {
            if (!s_Stopped && ShouldChainUpdates())
            {
                RequestImmediateTick();
            }
        }

        private static void OnTimerTick()
        {
            if (s_Stopped || !HasActiveWork())
            {
                lock (s_Lock)
                {
                    if (s_Stopped || !HasActiveWork())
                    {
                        StopTimerUnderLock();
                        return;
                    }
                }
            }

            RequestImmediateTick();
        }

        private static void StopTimerUnderLock()
        {
            if (!s_TimerActive)
            {
                return;
            }

            s_TimerActive = false;
            if (s_Timer != null)
            {
                try { s_Timer.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            }
        }
    }
}
