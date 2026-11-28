using UnityEditor;

namespace UnityLeanMcp
{
    internal static class PlayModeStateTracker
    {
        private static volatile bool s_IsPlayModeActive;
        private static volatile bool s_IsPlayModeChanging;

        internal static bool IsPlayModeActive
        {
            get => s_IsPlayModeActive;
            set => s_IsPlayModeActive = value;
        }

        internal static bool IsPlayModeChanging
        {
            get => s_IsPlayModeChanging;
            set => s_IsPlayModeChanging = value;
        }

        internal static void Subscribe()
        {
            Reconcile();
            EditorApplication.update -= Reconcile;
            EditorApplication.update += Reconcile;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        internal static void UnsubscribeAndReset()
        {
            EditorApplication.update -= Reconcile;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            s_IsPlayModeActive = false;
            s_IsPlayModeChanging = false;
        }

        internal static void Reconcile()
        {
            s_IsPlayModeActive = EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode;
            s_IsPlayModeChanging = EditorApplication.isPlaying != EditorApplication.isPlayingOrWillChangePlaymode;
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange change)
        {
            switch (change)
            {
                case PlayModeStateChange.ExitingEditMode:
                case PlayModeStateChange.ExitingPlayMode:
                    s_IsPlayModeActive = false;
                    s_IsPlayModeChanging = true;
                    break;
                case PlayModeStateChange.EnteredPlayMode:
                    s_IsPlayModeActive = true;
                    s_IsPlayModeChanging = false;
                    break;
                case PlayModeStateChange.EnteredEditMode:
                    s_IsPlayModeActive = false;
                    s_IsPlayModeChanging = false;
                    break;
            }
        }
    }
}
