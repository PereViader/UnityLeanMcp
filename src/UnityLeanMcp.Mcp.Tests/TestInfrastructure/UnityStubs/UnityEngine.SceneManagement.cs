using System;
using System.Collections.Generic;

namespace UnityEngine.SceneManagement
{
    public struct Scene
    {
        public int handle { get; set; }
        public bool IsValid() => !string.IsNullOrEmpty(name);
        public string name { get; set; }
        public string path { get; set; }
        public bool isLoaded { get; set; }
        public bool isDirty { get; set; }
        public int rootCount => RootObjects != null ? RootObjects.Count : 0;
        public List<GameObject> RootObjects { get; set; }

        public GameObject[] GetRootGameObjects() => RootObjects != null ? RootObjects.ToArray() : Array.Empty<GameObject>();
    }

    public static class SceneManager
    {
        public static readonly List<Scene> Scenes = new();
        public static int sceneCount => Scenes.Count;
        public static Scene GetActiveScene() => Scenes.Count > 0 ? Scenes[0] : default;
        public static Scene GetSceneAt(int index) => Scenes[index];
    }
}
