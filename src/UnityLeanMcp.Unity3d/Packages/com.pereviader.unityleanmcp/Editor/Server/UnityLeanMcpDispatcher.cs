using System;
using System.Collections.Concurrent;
using UnityEditor;
using UnityEngine;

namespace UnityLeanMcp
{
    internal static class UnityLeanMcpDispatcher
    {
        private static readonly ConcurrentQueue<Action> s_Queue = new ConcurrentQueue<Action>();
        private static volatile bool s_Initialized;
        private static readonly object s_InitLock = new object();

        public static void EnsureInitialized()
        {
            if (s_Initialized) return;
            lock (s_InitLock)
            {
                if (s_Initialized) return;
                EditorApplication.update -= Update;
                EditorApplication.update += Update;
                s_Initialized = true;
            }
        }

        internal static bool HasPendingWork => !s_Queue.IsEmpty;

        public static void Enqueue(Action action)
        {
            s_Queue.Enqueue(action);
            EditorWakeUpScheduler.NotifyActivityChanged(forceImmediateTick: true);
        }

        public static void Clear()
        {
            while (s_Queue.TryDequeue(out _))
            {
            }
            EditorWakeUpScheduler.NotifyActivityChanged();
        }

        public static void Update()
        {
            bool any = false;
            while (s_Queue.TryDequeue(out var action))
            {
                any = true;
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }
            if (any)
            {
                EditorWakeUpScheduler.NotifyActivityChanged();
            }
        }
    }
}
