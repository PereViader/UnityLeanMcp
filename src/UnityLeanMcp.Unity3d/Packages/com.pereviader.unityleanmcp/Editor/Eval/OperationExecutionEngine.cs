using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace UnityLeanMcp
{
    internal static class OperationExecutionEngine
    {
        private static readonly object s_CtsLock = new object();
        private static CancellationTokenSource s_ActiveCts;
        private static string s_ActiveOperationId;
        private static bool s_ActiveIsCancelable;
        private static ConsoleLogCapture s_ActiveLogCapture;

        public static CancellationTokenSource RegisterActiveOperation(string operationId, bool isCancelable)
        {
            CancellationTokenSource cts;
            CancellationTokenSource oldCtsToDispose = null;
            ConsoleLogCapture oldCaptureToDispose = null;
            lock (s_CtsLock)
            {
                oldCtsToDispose = s_ActiveCts;
                oldCaptureToDispose = s_ActiveLogCapture;
                cts = new CancellationTokenSource();
                s_ActiveCts = cts;
                s_ActiveOperationId = operationId;
                s_ActiveIsCancelable = isCancelable;
                s_ActiveLogCapture = null;
            }

            oldCtsToDispose?.Dispose();
            DisposeCapture(oldCaptureToDispose);
            if (isCancelable && UnityCommandGate.IsCancellationRequested(operationId))
            {
                cts.Cancel();
            }
            return cts;
        }

        public static CancellationToken GetActiveOperationToken()
        {
            lock (s_CtsLock)
            {
                if (s_ActiveCts == null)
                {
                    return CancellationToken.None;
                }

                try
                {
                    return s_ActiveCts.Token;
                }
                catch (ObjectDisposedException)
                {
                    return CancellationToken.None;
                }
            }
        }

        public static bool TryCancel(string operationId)
        {
            if (string.IsNullOrWhiteSpace(operationId))
            {
                return false;
            }

            CancellationTokenSource ctsToCancel = null;
            lock (s_CtsLock)
            {
                if (s_ActiveCts != null && s_ActiveIsCancelable && s_ActiveOperationId == operationId)
                {
                    ctsToCancel = s_ActiveCts;
                }
            }

            if (ctsToCancel != null)
            {
                try
                {
                    ctsToCancel.Cancel();
                    return true;
                }
                catch (Exception)
                {
                    // Cancellation is requested from a socket worker thread.
                    // Do not call Unity logging here; the main-thread
                    // operation will publish its terminal state if needed.
                }
            }
            return false;
        }

        public static void MarkInterrupted(string operationKind, string resultFilePath, string message, string targetOperationId = null)
        {
            var operation = UnityCommandGate.ReadSnapshot();
            string opId = targetOperationId ?? operation?.OperationId;
            if (string.IsNullOrEmpty(opId))
            {
                return;
            }
            if (operation != null && operation.Kind != operationKind && targetOperationId == null)
            {
                return;
            }

            try
            {
                var result = new UnityOperationResult
                {
                    operationId = opId,
                    success = false,
                    interrupted = true,
                    message = message,
                    duration = 0,
                    payload = null,
                    logs = null
                };
                UnityCommandGate.PublishResult(operationKind, opId, resultFilePath, JsonUtility.ToJson(result, false));
            }
            catch (Exception ex)
            {
                Debug.LogError($"UnityLeanMcp: Failed to persist interrupted {operationKind} result: {ex}");
            }
            finally
            {
                ReleaseActiveOperation(opId);
            }
        }

        public static void Execute(
            string operationId,
            string operationKind,
            string resultFilePath,
            bool isVoid,
            Func<CancellationToken, object> invoker,
            bool canCancel = true)
        {
            UnityLeanMcpDispatcher.EnsureInitialized();

            CancellationTokenSource cts;
            CancellationTokenSource oldCtsToDispose = null;
            ConsoleLogCapture oldCaptureToDispose = null;
            lock (s_CtsLock)
            {
                if (s_ActiveOperationId == operationId && s_ActiveCts != null)
                {
                    cts = s_ActiveCts;
                    s_ActiveIsCancelable = canCancel;
                }
                else
                {
                    oldCtsToDispose = s_ActiveCts;
                    oldCaptureToDispose = s_ActiveLogCapture;
                    s_ActiveCts = new CancellationTokenSource();
                    s_ActiveOperationId = operationId;
                    s_ActiveIsCancelable = canCancel;
                    s_ActiveLogCapture = null;
                    cts = s_ActiveCts;
                }
            }

            oldCtsToDispose?.Dispose();
            DisposeCapture(oldCaptureToDispose);

            if (canCancel && UnityCommandGate.IsCancellationRequested(operationId) && !cts.IsCancellationRequested)
            {
                cts.Cancel();
            }

            if (cts.IsCancellationRequested)
            {
                string cancelMsg = GetCancellationMessage(operationKind);
                FinishOperation(operationId, operationKind, resultFilePath, false, cancelMsg, 0, null, new List<ConsoleLogEntry>(), interrupted: true);
                return;
            }

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var logCapture = new ConsoleLogCapture();
            bool isActive;
            lock (s_CtsLock)
            {
                isActive = (s_ActiveOperationId == operationId);
                if (isActive)
                {
                    s_ActiveLogCapture = logCapture;
                }
            }

            if (!isActive)
            {
                DisposeCapture(logCapture);
                string cancelMsg = GetCancellationMessage(operationKind);
                FinishOperation(operationId, operationKind, resultFilePath, false, cancelMsg, 0, null, new List<ConsoleLogEntry>(), interrupted: true);
                return;
            }

            try
            {
                object result = invoker(cts.Token);
                UnwrapAndFinish(result, operationId, operationKind, resultFilePath, isVoid, stopwatch, logCapture);
            }
            catch (Exception ex)
            {
                FailWithException(ex, operationId, operationKind, resultFilePath, stopwatch, logCapture);
            }
        }

        private static void UnwrapAndFinish(
            object rawResult,
            string operationId,
            string operationKind,
            string resultFilePath,
            bool isVoid,
            System.Diagnostics.Stopwatch stopwatch,
            ConsoleLogCapture logCapture)
        {
            // Check if rawResult is a Task first (common eval path; avoids GetType().FullName on Task instances)
            if (rawResult is Task innerTask)
            {
                if (!innerTask.IsCompleted)
                {
                    EditorApplication.QueuePlayerLoopUpdate();
                    innerTask.ContinueWith(t =>
                    {
                        UnityLeanMcpDispatcher.Enqueue(() =>
                        {
                            try
                            {
                                EditorApplication.QueuePlayerLoopUpdate();
                                UnwrapCompletedTask(t, operationId, operationKind, resultFilePath, isVoid, stopwatch, logCapture);
                            }
                            catch (Exception ex)
                            {
                                FailWithException(ex, operationId, operationKind, resultFilePath, stopwatch, logCapture);
                            }
                        });
                    }, TaskScheduler.Default);
                    return;
                }

                UnwrapCompletedTask(innerTask, operationId, operationKind, resultFilePath, isVoid, stopwatch, logCapture);
                return;
            }

            // Check if rawResult is a ValueTask or ValueTask<T>
            if (rawResult != null)
            {
                Type resultType = rawResult.GetType();
                if (resultType.FullName != null && resultType.FullName.StartsWith("System.Threading.Tasks.ValueTask", StringComparison.Ordinal))
                {
                    var asTaskMethod = resultType.GetMethod("AsTask", BindingFlags.Public | BindingFlags.Instance);
                    if (asTaskMethod != null && asTaskMethod.GetParameters().Length == 0 && typeof(Task).IsAssignableFrom(asTaskMethod.ReturnType))
                    {
                        try
                        {
                            rawResult = asTaskMethod.Invoke(rawResult, null);
                            if (rawResult is Task convertedTask)
                            {
                                UnwrapAndFinish(convertedTask, operationId, operationKind, resultFilePath, isVoid, stopwatch, logCapture);
                                return;
                            }
                        }
                        catch (Exception ex)
                        {
                            FailWithException(ex, operationId, operationKind, resultFilePath, stopwatch, logCapture);
                            return;
                        }
                    }
                }
            }

            // Not a task, finish directly
            stopwatch.Stop();
            double duration = stopwatch.Elapsed.TotalSeconds;
            var finalLogs = logCapture.GetLogs();
            DisposeCapture(logCapture);
            string payload = null;
            if (!isVoid)
            {
                if (IsUnawaitedAwaitable(rawResult))
                {
                    payload = UnawaitedAwaitableMessage;
                }
                else
                {
                    try
                    {
                        payload = CommandHelper.FormatResult(rawResult, false, false);
                    }
                    catch (Exception ex)
                    {
                        Debug.LogWarning($"UnityLeanMcp: Failed to format result: {ex.Message}");
                        payload = rawResult?.ToString();
                    }
                }
            }
            FinishOperation(operationId, operationKind, resultFilePath, true, "", duration, payload, finalLogs);
        }

        internal const string UnawaitedAwaitableMessage =
            "(Evaluation returned an un-awaited Awaitable. Use 'return await <expr>;' to await the result.)";

        internal static bool IsUnawaitedAwaitable(object rawResult)
        {
            if (rawResult == null) return false;
            string fullName = rawResult.GetType().FullName;
            return fullName != null && (fullName == "UnityEngine.Awaitable" || fullName.StartsWith("UnityEngine.Awaitable`", StringComparison.Ordinal));
        }

        private static void UnwrapCompletedTask(
            Task innerTask,
            string operationId,
            string operationKind,
            string resultFilePath,
            bool isVoid,
            System.Diagnostics.Stopwatch stopwatch,
            ConsoleLogCapture logCapture)
        {
            if (innerTask.IsFaulted)
            {
                FailWithException(innerTask.Exception ?? new Exception("Unknown task failure"), operationId, operationKind, resultFilePath, stopwatch, logCapture);
                return;
            }

            if (innerTask.IsCanceled)
            {
                FailWithCancellation(operationId, operationKind, resultFilePath, stopwatch, logCapture);
                return;
            }

            // Check if generic Task<T>
            if (!isVoid)
            {
                if (innerTask is Task<object> objTask)
                {
                    UnwrapAndFinish(objTask.Result, operationId, operationKind, resultFilePath, isVoid, stopwatch, logCapture);
                    return;
                }

                Type tType = innerTask.GetType();
                PropertyInfo resultProp = null;
                Type cur = tType;
                while (cur != null && cur != typeof(object))
                {
                    if (cur.IsGenericType && cur.GetGenericTypeDefinition() == typeof(Task<>))
                    {
                        var genericArgs = cur.GetGenericArguments();
                        if (genericArgs.Length > 0 && genericArgs[0].Name != "VoidTaskResult")
                        {
                            resultProp = cur.GetProperty("Result");
                        }
                        break;
                    }
                    cur = cur.BaseType;
                }

                if (resultProp != null)
                {
                    object innerVal = resultProp.GetValue(innerTask);
                    UnwrapAndFinish(innerVal, operationId, operationKind, resultFilePath, isVoid, stopwatch, logCapture);
                    return;
                }
            }

            // Non-generic Task (void completion)
            stopwatch.Stop();
            double duration = stopwatch.Elapsed.TotalSeconds;
            var logs = logCapture.GetLogs();
            DisposeCapture(logCapture);
            FinishOperation(operationId, operationKind, resultFilePath, true, "", duration, null, logs);
        }

        public static void FinishOperation(
            string operationId,
            string operationKind,
            string resultFilePath,
            bool success,
            string message,
            double duration,
            string payload,
            List<ConsoleLogEntry> logs = null,
            bool interrupted = false)
        {
            try
            {
                if (!UnityCommandGate.IsOwnedBy(operationId, operationKind))
                {
                    return;
                }

                var runResult = new UnityOperationResult
                {
                    operationId = operationId,
                    success = success,
                    interrupted = interrupted,
                    message = message,
                    duration = duration,
                    payload = payload,
                    logs = logs
                };
                string json = JsonUtility.ToJson(runResult, false);
                UnityCommandGate.PublishResult(operationKind, operationId, resultFilePath, json);
            }
            catch (Exception ex)
            {
                Debug.LogError($"UnityLeanMcp: Failed to write {operationKind} result: {ex}");
                if (UnityCommandGate.IsOwnedBy(operationId, operationKind) &&
                    !UnityCommandGate.HasPendingResult(operationId))
                {
                    try
                    {
                        var fallback = new UnityOperationResult
                        {
                            operationId = operationId,
                            runId = operationId,
                            success = false,
                            interrupted = interrupted,
                            resultState = interrupted ? OperationStatus.Interrupted : null,
                            message = $"Failed to serialize {operationKind} result: {ex.Message}"
                        };
                        UnityCommandGate.PublishResult(operationKind, operationId, resultFilePath, JsonUtility.ToJson(fallback, false));
                    }
                    catch
                    {
                        UnityCommandGate.Complete(operationId);
                    }
                }
            }
            finally
            {
                ReleaseActiveOperation(operationId);
            }
        }

        private static void ReleaseActiveOperation(string operationId)
        {
            CancellationTokenSource ctsToDispose = null;
            ConsoleLogCapture captureToDispose = null;
            lock (s_CtsLock)
            {
                if (s_ActiveOperationId != operationId)
                {
                    return;
                }

                ctsToDispose = s_ActiveCts;
                s_ActiveCts = null;
                s_ActiveOperationId = null;
                s_ActiveIsCancelable = false;
                captureToDispose = s_ActiveLogCapture;
                s_ActiveLogCapture = null;
            }

            ctsToDispose?.Dispose();
            DisposeCapture(captureToDispose);
        }

        private static void DisposeCapture(ConsoleLogCapture logCapture)
        {
            if (logCapture == null) return;
            lock (s_CtsLock)
            {
                if (s_ActiveLogCapture == logCapture)
                {
                    s_ActiveLogCapture = null;
                }
            }
            try
            {
                logCapture.Dispose();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"UnityLeanMcp: Failed to dispose log capture: {ex.Message}");
            }
        }

        private static void FailWithException(
            Exception exception,
            string operationId,
            string operationKind,
            string resultFilePath,
            System.Diagnostics.Stopwatch stopwatch,
            ConsoleLogCapture logCapture)
        {
            stopwatch.Stop();
            var logs = logCapture?.GetLogs();
            DisposeCapture(logCapture);

            Exception current = exception;
            while (current != null)
            {
                if (current is TargetInvocationException tie && tie.InnerException != null)
                {
                    current = tie.InnerException;
                    continue;
                }

                if (current is AggregateException ae)
                {
                    var flattened = ae.Flatten();
                    if (flattened.InnerExceptions.Count == 1)
                    {
                        current = flattened.InnerExceptions[0];
                        continue;
                    }

                    var cancelEx = flattened.InnerExceptions.FirstOrDefault(e => e is OperationCanceledException);
                    if (cancelEx != null)
                    {
                        current = cancelEx;
                        break;
                    }

                    current = flattened;
                    break;
                }

                break;
            }

            if (current is OperationCanceledException oce)
            {
                string cancelMsg = GetCancellationMessage(operationKind);
                Debug.LogWarning($"UnityLeanMcp: {operationKind} execution was canceled: {oce.Message}");
                FinishOperation(operationId, operationKind, resultFilePath, false, cancelMsg, stopwatch.Elapsed.TotalSeconds, null, logs, interrupted: true);
                return;
            }

            string errorMsg = current?.ToString() ?? "Unknown error";
            FinishOperation(operationId, operationKind, resultFilePath, false, errorMsg, stopwatch.Elapsed.TotalSeconds, null, logs);
        }

        private static void FailWithCancellation(
            string operationId,
            string operationKind,
            string resultFilePath,
            System.Diagnostics.Stopwatch stopwatch,
            ConsoleLogCapture logCapture,
            string message = null)
        {
            stopwatch.Stop();
            var logs = logCapture?.GetLogs();
            DisposeCapture(logCapture);
            string cancelMsg = GetCancellationMessage(operationKind);
            Debug.LogWarning($"UnityLeanMcp: {operationKind} execution was canceled." + (string.IsNullOrEmpty(message) ? "" : $" {message}"));
            FinishOperation(operationId, operationKind, resultFilePath, false, cancelMsg, stopwatch.Elapsed.TotalSeconds, null, logs, interrupted: true);
        }

        private static string GetCancellationMessage(string operationKind)
        {
            return operationKind == OperationKinds.Eval
                ? "Evaluation was canceled."
                : "Operation was canceled.";
        }
    }
}
