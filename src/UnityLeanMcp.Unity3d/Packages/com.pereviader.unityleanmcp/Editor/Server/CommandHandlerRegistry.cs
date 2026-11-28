using System;
using System.Collections.Concurrent;
using System.Threading;

namespace UnityLeanMcp
{
    internal static class CommandHandlerRegistry
    {
        private static readonly ConcurrentDictionary<string, ICommandHandler> s_Handlers =
            new ConcurrentDictionary<string, ICommandHandler>(StringComparer.OrdinalIgnoreCase);
        private static bool s_DefaultHandlersRegistered;
        private static readonly object s_HandlersLock = new object();

        internal static void Register(string command, ICommandHandler handler)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                throw new ArgumentException("Command name cannot be null or empty.", nameof(command));
            }

            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }

            EnsureDefaultHandlers();
            s_Handlers[command.Trim()] = handler;
        }

        internal static bool Unregister(string command)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                return false;
            }

            EnsureDefaultHandlers();
            return s_Handlers.TryRemove(command.Trim(), out _);
        }

        internal static bool TryGet(string command, out ICommandHandler handler)
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                handler = null;
                return false;
            }

            EnsureDefaultHandlers();
            return s_Handlers.TryGetValue(command.Trim(), out handler);
        }

        internal static void EnsureDefaultHandlers()
        {
            if (Volatile.Read(ref s_DefaultHandlersRegistered))
            {
                return;
            }

            lock (s_HandlersLock)
            {
                if (Volatile.Read(ref s_DefaultHandlersRegistered))
                {
                    return;
                }

                s_Handlers.TryAdd("PING", new PingHandler());
                s_Handlers.TryAdd("EXIT", new ExitHandler());
                s_Handlers.TryAdd("REFRESH", new RefreshHandler());
                s_Handlers.TryAdd("POLL_REFRESH", new PollRefreshHandler());
                s_Handlers.TryAdd("RECOMPILE", new RecompileHandler());
                s_Handlers.TryAdd("RUN_TESTS", new RunTestsHandler());
                s_Handlers.TryAdd("POLL_TESTS", new PollTestsHandler());
                s_Handlers.TryAdd("CANCEL_OPERATION", new CancelOperationHandler());
                s_Handlers.TryAdd("EVAL", new EvalHandler());
                s_Handlers.TryAdd("POLL_EVAL", new PollEvalHandler());
                s_Handlers.TryAdd("GET_COVERAGE", new GetCoverageHandler());
                Volatile.Write(ref s_DefaultHandlersRegistered, true);
            }
        }
    }
}
