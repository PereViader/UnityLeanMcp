using System;
using System.Collections.Generic;

namespace UnityEditor
{
    public enum ImportAssetOptions { Default = 0, ForceSynchronousImport = 1 }

    public class InitializeOnLoadAttribute : System.Attribute { }
    public class InitializeOnLoadMethodAttribute : System.Attribute { }
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class MenuItem : System.Attribute
    {
        public MenuItem(string itemName) { }
    }
    public static class AssemblyReloadEvents
    {
        public delegate void AssemblyReloadCallback();
        public static event AssemblyReloadCallback? beforeAssemblyReload { add { } remove { } }
    }
    public static class EditorUtility
    {
        public static bool scriptCompilationFailed;
        public static Func<UnityEngine.Object, bool>? IsPersistentFunc;
        public static Action? UnloadUnusedAssetsImmediateAction;
        public static bool IsPersistent(UnityEngine.Object target) => IsPersistentFunc?.Invoke(target) ?? false;
        public static void UnloadUnusedAssetsImmediate() => UnloadUnusedAssetsImmediateAction?.Invoke();
        public static UnityEngine.GameObject CreateGameObjectWithHideFlags(string name, UnityEngine.HideFlags flags, params Type[] components)
        {
            var go = new UnityEngine.GameObject(name, components);
            go.hideFlags = flags;
            return go;
        }
        public static bool DisplayDialog(string title, string message, string ok) => true;
    }
    public static class EditorSettings
    {
        public static bool prefabModeAllowAutoSave { get; set; } = true;
    }
    public static class SessionState
    {
        private static readonly Dictionary<string, string> Values = new();
        private static readonly Dictionary<string, int> IntValues = new();
        public static int SetStringCount { get; set; }
        public static string? GetString(string key, string? fallback) => Values.TryGetValue(key, out var value) ? value : fallback;
        public static void SetString(string key, string value)
        {
            SetStringCount++;
            Values[key] = value;
        }
        public static void EraseString(string key) => Values.Remove(key);
        public static int GetInt(string key, int fallback) => IntValues.TryGetValue(key, out var value) ? value : fallback;
        public static void SetInt(string key, int value) => IntValues[key] = value;
        public static void EraseInt(string key) => IntValues.Remove(key);
    }
    public class Editor { }

    public sealed class LogEntry
    {
        public string message = string.Empty;
        public string file = string.Empty;
        public int line;
        public int mode;
    }

    public static class LogEntries
    {
        public sealed class StubEntry
        {
            public string Message { get; set; } = string.Empty;
            public string File { get; set; } = string.Empty;
            public int Line { get; set; }
            public int Mode { get; set; }
            public int Count { get; set; } = 1;
        }

        public static readonly List<StubEntry> Entries = new();
        public static int StartGettingEntriesCallCount { get; private set; }
        public static int EndGettingEntriesCallCount { get; private set; }
        public static bool ThrowOnGetEntry { get; set; }
        public static int? UnfilteredErrorCount { get; set; }
        public static int? UnfilteredWarningCount { get; set; }
        public static int? UnfilteredLogCount { get; set; }
        public static string FilteringText { get; set; } = string.Empty;

        public static void Reset()
        {
            Entries.Clear();
            StartGettingEntriesCallCount = 0;
            EndGettingEntriesCallCount = 0;
            ThrowOnGetEntry = false;
            UnfilteredErrorCount = null;
            UnfilteredWarningCount = null;
            UnfilteredLogCount = null;
            FilteringText = string.Empty;
        }

        public static int StartGettingEntries()
        {
            StartGettingEntriesCallCount++;
            return Entries.Count;
        }

        public static void EndGettingEntries()
        {
            EndGettingEntriesCallCount++;
        }

        public static int GetCount() => Entries.Count;

        public static bool GetEntryInternal(int row, LogEntry outputEntry)
        {
            if (ThrowOnGetEntry)
            {
                throw new InvalidOperationException("Simulated LogEntries failure");
            }

            if (row < 0 || row >= Entries.Count || outputEntry == null)
            {
                return false;
            }

            var src = Entries[row];
            outputEntry.message = src.Message;
            outputEntry.file = src.File;
            outputEntry.line = src.Line;
            outputEntry.mode = src.Mode;
            return true;
        }

        public static int GetEntryCount(int row)
        {
            if (row < 0 || row >= Entries.Count)
            {
                return 0;
            }

            return Entries[row].Count;
        }

        public static void GetCountsByType(ref int errorCount, ref int warningCount, ref int logCount)
        {
            const int errorMask = (1 << 0) | (1 << 1) | (1 << 4) | (1 << 6) | (1 << 8) | (1 << 11) | (1 << 17) | (1 << 20) | (1 << 21);
            const int warningMask = (1 << 7) | (1 << 9) | (1 << 12);

            int computedErrors = 0;
            int computedWarnings = 0;
            int computedLogs = 0;
            foreach (StubEntry entry in Entries)
            {
                int count = Math.Max(1, entry.Count);
                if ((entry.Mode & errorMask) != 0)
                {
                    computedErrors += count;
                }
                else if ((entry.Mode & warningMask) != 0)
                {
                    computedWarnings += count;
                }
                else
                {
                    computedLogs += count;
                }
            }

            errorCount = UnfilteredErrorCount ?? computedErrors;
            warningCount = UnfilteredWarningCount ?? computedWarnings;
            logCount = UnfilteredLogCount ?? computedLogs;
        }

        public static string GetFilteringText() => FilteringText;
    }
    public class EditorWindow : UnityEngine.ScriptableObject
    {
        public static EditorWindow? focusedWindow { get; set; }
        public static Func<Type, bool, string?, bool, EditorWindow?>? GetWindowFunc;
        public int FocusCount { get; private set; }
        public int RepaintCount { get; private set; }
        public bool IsClosed { get; private set; }

        public virtual void Focus()
        {
            FocusCount++;
            focusedWindow = this;
        }

        public virtual void Repaint()
        {
            RepaintCount++;
        }

        public virtual void Close()
        {
            IsClosed = true;
        }

        public static EditorWindow? GetWindow(Type t, bool utility = false, string? title = null, bool focus = true)
        {
            if (GetWindowFunc != null)
            {
                return GetWindowFunc(t, utility, title, focus);
            }

            if (Activator.CreateInstance(t) is EditorWindow ew)
            {
                if (focus)
                {
                    focusedWindow = ew;
                }
                return ew;
            }
            return null;
        }
    }

    public static class Handles
    {
        public static Func<UnityEngine.Vector2>? GetMainGameViewSizeFunc;
        public static UnityEngine.Vector2 GetMainGameViewSize()
            => GetMainGameViewSizeFunc != null ? GetMainGameViewSizeFunc() : new UnityEngine.Vector2(0f, 0f);
    }

    public class GameView : EditorWindow
    {
        public static Func<UnityEngine.Vector2>? GetSizeOfMainGameViewFunc;
        internal static UnityEngine.Vector2 GetSizeOfMainGameView()
            => GetSizeOfMainGameViewFunc != null ? GetSizeOfMainGameViewFunc() : new UnityEngine.Vector2(0f, 0f);
    }
    public class SceneView
    {
        public static SceneView? lastActiveSceneView { get; set; }
        public static readonly List<SceneView> SceneViewsList = new();
        public static System.Collections.ArrayList sceneViews => new System.Collections.ArrayList(SceneViewsList);
        public UnityEngine.Camera? camera { get; set; }
    }
    public enum PlayModeStateChange
    {
        EnteredEditMode,
        ExitingEditMode,
        EnteredPlayMode,
        ExitingPlayMode
    }

    public static class EditorApplication
    {
        public static bool isCompiling;
        public static bool isUpdating;
        public static bool isPlaying;
        public static bool isPlayingOrWillChangePlaymode;
        private static Action? s_Update;
        public static Action? UpdateSubscribeAction;
        public static event Action? update
        {
            add
            {
                UpdateSubscribeAction?.Invoke();
                s_Update += value;
            }
            remove
            {
                s_Update -= value;
            }
        }
        public static event Action<PlayModeStateChange>? playModeStateChanged { add { } remove { } }
        public static event Action? projectChanged { add { } remove { } }
        public static event Action? quitting { add { } remove { } }
        public static void Tick() => s_Update?.Invoke();
        public static Action? QueuePlayerLoopUpdateAction;
        public static void QueuePlayerLoopUpdate() => QueuePlayerLoopUpdateAction?.Invoke();
        public static Action<int>? ExitAction;
        public static void Exit(int returnValue) => ExitAction?.Invoke(returnValue);
        public static string applicationContentsPath { get; set; } = string.Empty;
    }

    public enum SerializedPropertyType
    {
        Generic, Integer, Boolean, Float, String, Color, ObjectReference, LayerMask, Enum, Vector2, Vector3, Vector4, Rect, ArraySize, Character, AnimationCurve, Bounds, Gradient, Quaternion, ExposedReference, FixedBufferSize, Vector2Int, Vector3Int, RectInt, BoundsInt, ManagedReference, Hash128
    }

    public class SerializedProperty : IDisposable
    {
        public static readonly List<(string PropertyPath, string RelativePath)> FindPropertyRelativeCalls = new();
        public static readonly List<(string PropertyPath, bool EnterChildren)> NextVisibleCalls = new();
        public static int DisposeCount { get; set; }
        public static int PropertyPathReadCount { get; set; }
        public bool IsDisposed { get; private set; }

        public string name { get; set; } = string.Empty;
        public string displayName { get; set; } = string.Empty;
        private string _propertyPath = string.Empty;
        public string propertyPath
        {
            get
            {
                PropertyPathReadCount++;
                return _propertyPath;
            }
            set => _propertyPath = value;
        }
        public SerializedPropertyType propertyType { get; set; }
        public int intValue { get; set; }
        public bool boolValue { get; set; }
        public float floatValue { get; set; }
        public string stringValue { get; set; } = string.Empty;
        public UnityEngine.Color colorValue { get; set; }
        public string[]? enumNames { get; set; }
        public int enumValueIndex { get; set; }
        public UnityEngine.Vector2 vector2Value { get; set; }
        public UnityEngine.Vector3 vector3Value { get; set; }
        public UnityEngine.Vector4 vector4Value { get; set; }
        public UnityEngine.Rect rectValue { get; set; }
        public UnityEngine.Object? objectReferenceValue { get; set; }
        public int objectReferenceInstanceIDValue { get; set; }
        private bool _isArray;
        public bool isArray
        {
            get => _isArray || propertyType == SerializedPropertyType.String;
            set => _isArray = value;
        }
        public int arraySize { get; set; }

        private readonly List<SerializedProperty> _visibleProperties = new();
        private readonly Dictionary<string, SerializedProperty> _relativeProperties = new(StringComparer.Ordinal);
        private readonly List<SerializedProperty> _arrayElements = new();
        private int _currentIndex = -1;
        private SerializedProperty? _currentProperty;

        public void AddChildProperty(SerializedProperty prop) => _visibleProperties.Add(prop);

        public void SetRelativeProperty(string relativePath, SerializedProperty prop)
        {
            _relativeProperties[relativePath] = prop;
        }

        public void AddArrayElement(SerializedProperty element)
        {
            _arrayElements.Add(element);
            isArray = true;
            arraySize = _arrayElements.Count;
        }

        public SerializedProperty? FindPropertyRelative(string relativePropertyPath)
        {
            FindPropertyRelativeCalls.Add((_propertyPath, relativePropertyPath));
            return _relativeProperties.TryGetValue(relativePropertyPath, out var prop) ? prop : null;
        }

        public SerializedProperty GetArrayElementAtIndex(int index)
        {
            return _arrayElements[index];
        }

        public bool NextVisible(bool enterChildren)
        {
            if (_currentProperty != null)
            {
                NextVisibleCalls.Add((_currentProperty._propertyPath, enterChildren));
                if (enterChildren && _currentProperty._visibleProperties.Count > 0)
                {
                    _visibleProperties.InsertRange(_currentIndex + 1, _currentProperty._visibleProperties);
                }
            }

            _currentIndex++;
            if (_currentIndex < _visibleProperties.Count)
            {
                var cur = _visibleProperties[_currentIndex];
                _currentProperty = cur;
                name = cur.name;
                displayName = cur.displayName;
                _propertyPath = cur._propertyPath;
                propertyType = cur.propertyType;
                intValue = cur.intValue;
                boolValue = cur.boolValue;
                floatValue = cur.floatValue;
                stringValue = cur.stringValue;
                colorValue = cur.colorValue;
                enumNames = cur.enumNames;
                enumValueIndex = cur.enumValueIndex;
                vector2Value = cur.vector2Value;
                vector3Value = cur.vector3Value;
                vector4Value = cur.vector4Value;
                rectValue = cur.rectValue;
                objectReferenceValue = cur.objectReferenceValue;
                objectReferenceInstanceIDValue = cur.objectReferenceInstanceIDValue;
                isArray = cur.isArray;
                arraySize = cur.arraySize;
                _relativeProperties.Clear();
                foreach (var kv in cur._relativeProperties)
                {
                    _relativeProperties[kv.Key] = kv.Value;
                }
                _arrayElements.Clear();
                _arrayElements.AddRange(cur._arrayElements);
                return true;
            }
            _currentProperty = null;
            return false;
        }

        public void Dispose()
        {
            IsDisposed = true;
            DisposeCount++;
        }
    }

    public class SerializedObject : IDisposable
    {
        public static readonly Dictionary<UnityEngine.Object, List<SerializedProperty>> CustomProperties = new();
        public static readonly List<UnityEngine.Object> CreatedTargets = new();
        public static int DisposeCount { get; set; }
        public UnityEngine.Object targetObject { get; }
        public bool IsDisposed { get; private set; }
        public readonly List<SerializedProperty> Properties = new();

        public SerializedObject(UnityEngine.Object target)
        {
            targetObject = target;
            if (target != null)
            {
                CreatedTargets.Add(target);
                if (CustomProperties.TryGetValue(target, out var props))
                {
                    Properties.AddRange(props);
                }
            }
        }

        public SerializedProperty GetIterator()
        {
            var iterator = new SerializedProperty();
            foreach (var p in Properties) iterator.AddChildProperty(p);
            return iterator;
        }

        public void Dispose()
        {
            IsDisposed = true;
            DisposeCount++;
        }
    }

    public static class Selection
    {
        public static UnityEngine.GameObject? activeGameObject { get; set; }
        public static UnityEngine.Object? activeObject { get; set; }
        public static UnityEngine.Object[] objects { get; set; } = Array.Empty<UnityEngine.Object>();
        public static UnityEngine.GameObject[] gameObjects { get; set; } = Array.Empty<UnityEngine.GameObject>();
    }

    public static class AssetDatabase
    {
        public static Action<ImportAssetOptions>? RefreshFunc;
        public static Func<string, string[]>? FindAssetsFunc;
        public static Func<string, string[], string[]>? FindAssetsInFoldersFunc;
        public static Func<string, string>? GUIDToAssetPathFunc;
        public static Func<string, Type>? GetMainAssetTypeAtPathFunc;
        public static Func<UnityEngine.Object, string>? GetAssetPathFunc;
        public static Func<string, UnityEngine.Object?>? LoadMainAssetAtPathFunc;
        public static Func<string, string>? AssetPathToGUIDFunc;
        public static Func<string, bool, string[]>? GetDependenciesFunc;
        public static Func<string, bool>? IsValidFolderFunc;

        public static string[] FindAssets(string filter) => FindAssetsFunc?.Invoke(filter) ?? Array.Empty<string>();
        public static string[] FindAssets(string filter, string[] searchInFolders) =>
            FindAssetsInFoldersFunc != null ? FindAssetsInFoldersFunc(filter, searchInFolders) : (FindAssetsFunc?.Invoke(filter) ?? Array.Empty<string>());
        public static string GUIDToAssetPath(string guid) => GUIDToAssetPathFunc?.Invoke(guid) ?? string.Empty;
        public static Type GetMainAssetTypeAtPath(string path) => GetMainAssetTypeAtPathFunc?.Invoke(path) ?? typeof(UnityEngine.Object);
        public static string GetAssetPath(UnityEngine.Object obj) => GetAssetPathFunc?.Invoke(obj) ?? string.Empty;
        public static UnityEngine.Object? LoadMainAssetAtPath(string path) =>
            LoadMainAssetAtPathFunc != null ? LoadMainAssetAtPathFunc(path) : new UnityEngine.Object { name = System.IO.Path.GetFileNameWithoutExtension(path) };
        public static string AssetPathToGUID(string path) =>
            AssetPathToGUIDFunc != null ? AssetPathToGUIDFunc(path) : "test_guid_" + Math.Abs(path.GetHashCode()).ToString("x");
        public static string[] GetDependencies(string pathName, bool recursive = true) =>
            GetDependenciesFunc?.Invoke(pathName, recursive) ?? Array.Empty<string>();
        public static string[] GetDependencies(string pathName) =>
            GetDependencies(pathName, true);
        public static bool IsValidFolder(string path) =>
            IsValidFolderFunc?.Invoke(path) ?? false;
        public static void Refresh(ImportAssetOptions options = ImportAssetOptions.Default) => RefreshFunc?.Invoke(options);
    }

    public class PropertyModification
    {
        public UnityEngine.Object? target { get; set; }
        public string propertyPath { get; set; } = string.Empty;
        public string value { get; set; } = string.Empty;
        public UnityEngine.Object? objectReference { get; set; }
    }

    public static class PrefabUtility
    {
        public static Func<UnityEngine.Object, bool>? IsPartOfAnyPrefabInstanceFunc;
        public static Func<UnityEngine.Object, UnityEngine.Object?>? GetCorrespondingObjectFromSourceFunc;
        public static Func<UnityEngine.Object, PropertyModification[]>? GetPropertyModificationsFunc;
        public static Func<UnityEngine.GameObject, List<SceneManagement.AddedComponent>>? GetAddedComponentsFunc;
        public static Func<UnityEngine.GameObject, List<SceneManagement.RemovedComponent>>? GetRemovedComponentsFunc;

        public static bool IsPartOfPrefabInstance(UnityEngine.Object target) =>
            IsPartOfAnyPrefabInstanceFunc?.Invoke(target) ?? false;

        public static bool IsPartOfAnyPrefabInstance(UnityEngine.Object target) =>
            IsPartOfAnyPrefabInstanceFunc?.Invoke(target) ?? false;

        public static T? GetCorrespondingObjectFromSource<T>(T target) where T : UnityEngine.Object =>
            GetCorrespondingObjectFromSourceFunc?.Invoke(target) as T;

        public static PropertyModification[] GetPropertyModifications(UnityEngine.Object target) =>
            GetPropertyModificationsFunc?.Invoke(target) ?? Array.Empty<PropertyModification>();

        public static List<SceneManagement.AddedComponent> GetAddedComponents(UnityEngine.GameObject instance) =>
            GetAddedComponentsFunc?.Invoke(instance) ?? new List<SceneManagement.AddedComponent>();

        public static List<SceneManagement.RemovedComponent> GetRemovedComponents(UnityEngine.GameObject instance) =>
            GetRemovedComponentsFunc?.Invoke(instance) ?? new List<SceneManagement.RemovedComponent>();

        public static Func<string, UnityEngine.GameObject?>? LoadPrefabContentsFunc;
        public static Action<UnityEngine.GameObject>? UnloadPrefabContentsAction;
        public static Func<UnityEngine.Object, UnityEngine.SceneManagement.Scene, UnityEngine.Object?>? InstantiatePrefabInSceneFunc;

        public static UnityEngine.GameObject? LoadPrefabContents(string assetPath) =>
            LoadPrefabContentsFunc != null
                ? LoadPrefabContentsFunc(assetPath)
                : AssetDatabase.LoadMainAssetAtPath(assetPath) as UnityEngine.GameObject;

        public static void UnloadPrefabContents(UnityEngine.GameObject contentsRoot) =>
            UnloadPrefabContentsAction?.Invoke(contentsRoot);

        public static UnityEngine.Object? InstantiatePrefab(UnityEngine.Object assetComponentOrGameObject, UnityEngine.SceneManagement.Scene destinationScene) =>
            InstantiatePrefabInSceneFunc?.Invoke(assetComponentOrGameObject, destinationScene);
    }

    public static class ShaderUtil
    {
        public static Func<UnityEngine.Shader, bool>? ShaderHasErrorFunc;
        public static bool ShaderHasError(UnityEngine.Shader s) => ShaderHasErrorFunc?.Invoke(s) ?? false;
    }
}
