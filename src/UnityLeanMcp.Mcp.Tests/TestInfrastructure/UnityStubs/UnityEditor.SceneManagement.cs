using System;
using System.Collections.Generic;

namespace UnityEditor.SceneManagement
{
    public class AddedComponent
    {
        public UnityEngine.Component? instanceComponent { get; set; }
    }

    public class RemovedComponent
    {
        public UnityEngine.Component? assetComponent { get; set; }
    }

    public class PrefabStage
    {
        public enum Mode
        {
            InIsolation = 0,
            InContext = 1
        }

        public string assetPath { get; set; } = string.Empty;
        public string prefabAssetPath { get; set; } = string.Empty;
        public UnityEngine.GameObject? prefabContentsRoot { get; set; }
        public UnityEngine.SceneManagement.Scene scene { get; set; }
        public Mode mode { get; set; } = Mode.InIsolation;
        public bool autoSave { get; set; } = true;
    }

    public static class PrefabStageUtility
    {
        public static Func<PrefabStage?>? GetCurrentPrefabStageFunc;
        public static PrefabStage? GetCurrentPrefabStage() => GetCurrentPrefabStageFunc?.Invoke();
    }

    public static class EditorSceneManager
    {
        public static Func<UnityEngine.SceneManagement.Scene>? NewPreviewSceneFunc;
        public static Func<UnityEngine.SceneManagement.Scene, bool>? ClosePreviewSceneFunc;

        public static UnityEngine.SceneManagement.Scene NewPreviewScene() =>
            NewPreviewSceneFunc != null
                ? NewPreviewSceneFunc()
                : new UnityEngine.SceneManagement.Scene { name = "PreviewScene", isLoaded = true };

        public static bool ClosePreviewScene(UnityEngine.SceneManagement.Scene scene) =>
            ClosePreviewSceneFunc?.Invoke(scene) ?? true;
    }
}
