using System;
using System.Collections.Generic;
using System.Globalization;

namespace UnityEngine
{
    public static class JsonUtility
    {
        private static readonly System.Text.Json.JsonSerializerOptions Options = new() { IncludeFields = true };
        public static string ToJson<T>(T value, bool prettyPrint = false) => System.Text.Json.JsonSerializer.Serialize(value, Options);
        public static T? FromJson<T>(string json) => System.Text.Json.JsonSerializer.Deserialize<T>(json, Options);
    }

    public enum HideFlags
    {
        None = 0,
        HideAndDontSave = 61
    }

    public class Object
    {
        public string name { get; set; } = string.Empty;
        public HideFlags hideFlags { get; set; }
        public bool _isDestroyed { get; internal set; }
        public override string ToString() => string.IsNullOrEmpty(name) ? GetType().Name : name;

        public static bool operator ==(Object? x, Object? y)
        {
            bool xNull = ReferenceEquals(x, null) || x._isDestroyed;
            bool yNull = ReferenceEquals(y, null) || y._isDestroyed;
            if (xNull && yNull) return true;
            if (xNull || yNull) return false;
            return ReferenceEquals(x, y);
        }

        public static bool operator !=(Object? x, Object? y) => !(x == y);
        public override bool Equals(object? obj) => this == (obj as Object);
        public override int GetHashCode() => ReferenceEquals(this, null) ? 0 : base.GetHashCode();

        public static void DestroyImmediate(Object? obj)
        {
            if (!ReferenceEquals(obj, null))
            {
                obj._isDestroyed = true;
                if (obj is GameObject go)
                {
                    if (go.transform != null) go.transform._isDestroyed = true;
                    foreach (var c in go.GetComponents<Component>())
                    {
                        if (c != null) c._isDestroyed = true;
                    }
                }
            }
        }

        public static void DestroyImmediate(Object? obj, bool allowDestroyingAssets) => DestroyImmediate(obj);
        public static void Destroy(Object? obj) => DestroyImmediate(obj);

        public static Func<Type, object[]>? FindObjectsOfTypeFunc;
        public static Func<Type, bool, object[]>? FindObjectsOfTypeWithInactiveFunc;

        public static T? FindObjectOfType<T>() where T : Object
        {
            var arr = FindObjectsOfType<T>();
            return arr.Length > 0 ? arr[0] : null;
        }

        public static T? FindFirstObjectByType<T>() where T : Object
        {
            return FindObjectOfType<T>();
        }

        public static T[] FindObjectsOfType<T>() where T : Object => FindObjectsOfType<T>(false);

        public static Object[] FindObjectsOfType(Type type)
        {
            if (FindObjectsOfTypeFunc != null)
            {
                var custom = FindObjectsOfTypeFunc(type);
                var res = new List<Object>();
                foreach (var obj in custom)
                {
                    if (obj is Object o && type.IsAssignableFrom(o.GetType())) res.Add(o);
                }
                return res.ToArray();
            }

            return Array.Empty<Object>();
        }

        public static T[] FindObjectsOfType<T>(bool includeInactive) where T : Object
        {
            if (FindObjectsOfTypeWithInactiveFunc != null)
            {
                var custom = FindObjectsOfTypeWithInactiveFunc(typeof(T), includeInactive);
                var res = new List<T>();
                foreach (var obj in custom)
                {
                    if (obj is T t) res.Add(t);
                }
                return res.ToArray();
            }

            if (FindObjectsOfTypeFunc != null)
            {
                var custom = FindObjectsOfTypeFunc(typeof(T));
                var res = new List<T>();
                foreach (var obj in custom)
                {
                    if (obj is T t) res.Add(t);
                }
                return res.ToArray();
            }

            if (typeof(T) == typeof(Camera) || typeof(T).IsSubclassOf(typeof(Camera)))
            {
                var res = new List<T>();
                foreach (var c in Camera.AllCamerasList)
                {
                    if (c is T t && (includeInactive || c.gameObject == null || c.gameObject.activeInHierarchy)) res.Add(t);
                }
                return res.ToArray();
            }

            if (typeof(T) == typeof(UnityEngine.UIElements.UIDocument) || typeof(T).IsSubclassOf(typeof(UnityEngine.UIElements.UIDocument)))
            {
                var res = new List<T>();
                foreach (var d in UnityEngine.UIElements.UIDocument.AllUIDocuments)
                {
                    if (d is T t && !d._isDestroyed && (includeInactive || d.gameObject == null || d.gameObject.activeInHierarchy)) res.Add(t);
                }
                return res.ToArray();
            }

            return Array.Empty<T>();
        }
    }

    [AttributeUsage(AttributeTargets.Field)]
    public sealed class SerializeField : Attribute { }

    public struct Vector2
    {
        public float x, y;
        public Vector2(float x, float y) { this.x = x; this.y = y; }
        public override string ToString() => $"({x.ToString("F2", CultureInfo.InvariantCulture)}, {y.ToString("F2", CultureInfo.InvariantCulture)})";
        public string ToString(string format, IFormatProvider provider) => $"({x.ToString(format, provider)}, {y.ToString(format, provider)})";
        public static bool operator ==(Vector2 a, Vector2 b) => a.x == b.x && a.y == b.y;
        public static bool operator !=(Vector2 a, Vector2 b) => !(a == b);
        public override bool Equals(object? obj) => obj is Vector2 other && this == other;
        public override int GetHashCode() => HashCode.Combine(x, y);
    }

    public struct Vector3
    {
        public float x, y, z;
        public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
        public static Vector3 zero => new Vector3(0f, 0f, 0f);
        public static Vector3 one => new Vector3(1f, 1f, 1f);
        public static Vector3 up => new Vector3(0f, 1f, 0f);
        public static Vector3 forward => new Vector3(0f, 0f, 1f);
        public float sqrMagnitude => x * x + y * y + z * z;
        public float magnitude => (float)Math.Sqrt(sqrMagnitude);
        public Vector3 normalized
        {
            get
            {
                float m = magnitude;
                return m > 1e-6f ? new Vector3(x / m, y / m, z / m) : zero;
            }
        }
        public static float Dot(Vector3 a, Vector3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
        public static Vector3 operator +(Vector3 a, Vector3 b) => new Vector3(a.x + b.x, a.y + b.y, a.z + b.z);
        public static Vector3 operator -(Vector3 a, Vector3 b) => new Vector3(a.x - b.x, a.y - b.y, a.z - b.z);
        public static Vector3 operator -(Vector3 a) => new Vector3(-a.x, -a.y, -a.z);
        public static Vector3 operator *(Vector3 a, float d) => new Vector3(a.x * d, a.y * d, a.z * d);
        public static Vector3 operator *(float d, Vector3 a) => new Vector3(a.x * d, a.y * d, a.z * d);
        public override string ToString() => $"({x.ToString("F2", CultureInfo.InvariantCulture)}, {y.ToString("F2", CultureInfo.InvariantCulture)}, {z.ToString("F2", CultureInfo.InvariantCulture)})";
        public string ToString(string format, IFormatProvider provider) => $"({x.ToString(format, provider)}, {y.ToString(format, provider)}, {z.ToString(format, provider)})";
    }

    public struct Vector4
    {
        public float x, y, z, w;
        public Vector4(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public override string ToString() => $"({x.ToString("F2", CultureInfo.InvariantCulture)}, {y.ToString("F2", CultureInfo.InvariantCulture)}, {z.ToString("F2", CultureInfo.InvariantCulture)}, {w.ToString("F2", CultureInfo.InvariantCulture)})";
        public string ToString(string format, IFormatProvider provider) => $"({x.ToString(format, provider)}, {y.ToString(format, provider)}, {z.ToString(format, provider)}, {w.ToString(format, provider)})";
    }

    public struct Vector2Int
    {
        public int x, y;
        public Vector2Int(int x, int y) { this.x = x; this.y = y; }
        public override string ToString() => $"({x}, {y})";
    }

    public struct Vector3Int
    {
        public int x, y, z;
        public Vector3Int(int x, int y, int z) { this.x = x; this.y = y; this.z = z; }
        public override string ToString() => $"({x}, {y}, {z})";
    }

    public struct Quaternion
    {
        public float x, y, z, w;
        public Quaternion(float x, float y, float z, float w) { this.x = x; this.y = y; this.z = z; this.w = w; }
        public override string ToString() => $"({x.ToString("F2", CultureInfo.InvariantCulture)}, {y.ToString("F2", CultureInfo.InvariantCulture)}, {z.ToString("F2", CultureInfo.InvariantCulture)}, {w.ToString("F2", CultureInfo.InvariantCulture)})";
        public string ToString(string format, IFormatProvider provider) => $"({x.ToString(format, provider)}, {y.ToString(format, provider)}, {z.ToString(format, provider)}, {w.ToString(format, provider)})";
    }

    public struct Rect
    {
        public float x, y, width, height;
        public Rect(float x, float y, float width, float height) { this.x = x; this.y = y; this.width = width; this.height = height; }
        public override string ToString() => $"(x:{x.ToString("F2", CultureInfo.InvariantCulture)}, y:{y.ToString("F2", CultureInfo.InvariantCulture)}, w:{width.ToString("F2", CultureInfo.InvariantCulture)}, h:{height.ToString("F2", CultureInfo.InvariantCulture)})";
        public string ToString(string format, IFormatProvider provider) => $"(x:{x.ToString(format, provider)}, y:{y.ToString(format, provider)}, width:{width.ToString(format, provider)}, height:{height.ToString(format, provider)})";
    }

    public struct RectInt
    {
        public int x, y, width, height;
        public RectInt(int x, int y, int width, int height) { this.x = x; this.y = y; this.width = width; this.height = height; }
        public override string ToString() => $"(x:{x}, y:{y}, width:{width}, height:{height})";
    }

    public struct Color
    {
        public float r, g, b, a;
        public Color(float r, float g, float b, float a = 1f) { this.r = r; this.g = g; this.b = b; this.a = a; }
        public override string ToString() => $"RGBA({r.ToString("F3", CultureInfo.InvariantCulture)}, {g.ToString("F3", CultureInfo.InvariantCulture)}, {b.ToString("F3", CultureInfo.InvariantCulture)}, {a.ToString("F3", CultureInfo.InvariantCulture)})";
        public string ToString(string format, IFormatProvider provider) => $"RGBA({r.ToString(format, provider)}, {g.ToString(format, provider)}, {b.ToString(format, provider)}, {a.ToString(format, provider)})";
    }

    public struct Color32
    {
        public byte r, g, b, a;
        public Color32(byte r, byte g, byte b, byte a) { this.r = r; this.g = g; this.b = b; this.a = a; }
    }

    public struct Bounds
    {
        public Vector3 center, extents;
        public Bounds(Vector3 center, Vector3 size)
        {
            this.center = center;
            this.extents = new Vector3(size.x * 0.5f, size.y * 0.5f, size.z * 0.5f);
        }
        public Vector3 size
        {
            get => new Vector3(extents.x * 2f, extents.y * 2f, extents.z * 2f);
            set => extents = new Vector3(value.x * 0.5f, value.y * 0.5f, value.z * 0.5f);
        }
        public Vector3 min => center - extents;
        public Vector3 max => center + extents;
        public void Encapsulate(Vector3 point)
        {
            var curMin = min;
            var curMax = max;
            var newMin = new Vector3(Math.Min(curMin.x, point.x), Math.Min(curMin.y, point.y), Math.Min(curMin.z, point.z));
            var newMax = new Vector3(Math.Max(curMax.x, point.x), Math.Max(curMax.y, point.y), Math.Max(curMax.z, point.z));
            center = (newMin + newMax) * 0.5f;
            extents = (newMax - newMin) * 0.5f;
        }
        public void Encapsulate(Bounds bounds)
        {
            Encapsulate(bounds.min);
            Encapsulate(bounds.max);
        }
    }

    public struct BoundsInt
    {
        public Vector3Int position, size;
        public BoundsInt(Vector3Int position, Vector3Int size) { this.position = position; this.size = size; }
    }

    public struct Ray
    {
        public Vector3 origin, direction;
        public Ray(Vector3 origin, Vector3 direction) { this.origin = origin; this.direction = direction; }
    }

    public struct Ray2D
    {
        public Vector2 origin, direction;
        public Ray2D(Vector2 origin, Vector2 direction) { this.origin = origin; this.direction = direction; }
    }

    public struct Plane
    {
        public Vector3 normal;
        public float distance;
        public Plane(Vector3 normal, float distance) { this.normal = normal; this.distance = distance; }
    }

    public static class LayerMask
    {
        public static string LayerToName(int layer) => layer == 0 ? "Default" : $"Layer{layer}";
    }

    public class ScriptableObject : Object
    {
        public static T CreateInstance<T>() where T : ScriptableObject, new() => new T();
    }

    public static class Resources
    {
        public static Func<Type, Object[]>? FindObjectsOfTypeAllFunc;
        public static T[] FindObjectsOfTypeAll<T>() where T : Object => Array.Empty<T>();
        public static Object[] FindObjectsOfTypeAll(Type type) => FindObjectsOfTypeAllFunc?.Invoke(type) ?? Array.Empty<Object>();
    }

    public class Transform : Component, System.Collections.IEnumerable
    {
        private readonly List<Transform> _children = new();
        public Transform? parent { get; set; }
        public int childCount => _children.Count;
        public Vector3 position { get; set; }
        public Vector3 localPosition { get; set; }
        public Vector3 eulerAngles { get; set; }
        public Vector3 localEulerAngles { get; set; }
        public Vector3 localScale { get; set; } = new Vector3(1, 1, 1);
        public Vector3 forward { get; set; } = Vector3.forward;
        public Vector3? LastLookAtPosition { get; private set; }
        public Vector3? LastLookAtUp { get; private set; }

        public Vector3 TransformDirection(Vector3 direction)
        {
            float rx = eulerAngles.x * Mathf.Deg2Rad;
            float ry = eulerAngles.y * Mathf.Deg2Rad;
            float rz = eulerAngles.z * Mathf.Deg2Rad;

            float cz = (float)Math.Cos(rz), sz = (float)Math.Sin(rz);
            float x1 = direction.x * cz - direction.y * sz;
            float y1 = direction.x * sz + direction.y * cz;
            float z1 = direction.z;

            float cx = (float)Math.Cos(rx), sx = (float)Math.Sin(rx);
            float x2 = x1;
            float y2 = y1 * cx - z1 * sx;
            float z2 = y1 * sx + z1 * cx;

            float cy = (float)Math.Cos(ry), sy = (float)Math.Sin(ry);
            return new Vector3(
                x2 * cy + z2 * sy,
                y2,
                -x2 * sy + z2 * cy);
        }

        public Vector3 TransformPoint(Vector3 position)
        {
            return this.position + position;
        }

        public void LookAt(Vector3 worldPosition) => LookAt(worldPosition, Vector3.up);

        public void LookAt(Vector3 worldPosition, Vector3 worldUp)
        {
            LastLookAtPosition = worldPosition;
            LastLookAtUp = worldUp;
            var diff = worldPosition - position;
            if (diff.sqrMagnitude > 1e-6f)
            {
                forward = diff.normalized;
            }
        }

        public Transform GetChild(int index) => _children[index];
        public void AddChild(Transform child)
        {
            child.parent = this;
            _children.Add(child);
        }
        public bool IsChildOf(Transform parent)
        {
            var cur = this;
            var seen = new HashSet<Transform>();
            while (cur != null && seen.Add(cur))
            {
                if (ReferenceEquals(cur, parent)) return true;
                cur = cur.parent;
            }
            return false;
        }
        public System.Collections.IEnumerator GetEnumerator() => _children.GetEnumerator();
    }

    public class RectTransform : Transform
    {
        public Vector2 anchoredPosition { get; set; }
        public Vector2 sizeDelta { get; set; }
        public Rect rect { get; set; }
        public Vector2 anchorMin { get; set; } = new Vector2(0.5f, 0.5f);
        public Vector2 anchorMax { get; set; } = new Vector2(0.5f, 0.5f);
        public Vector2 pivot { get; set; } = new Vector2(0.5f, 0.5f);
        public Vector2 offsetMin { get; set; }
        public Vector2 offsetMax { get; set; }

        public void GetWorldCorners(Vector3[] fourCornersArray)
        {
            if (fourCornersArray == null || fourCornersArray.Length < 4) return;
            var center = position + new Vector3(rect.x + rect.width * 0.5f, rect.y + rect.height * 0.5f, 0f);
            float hw = rect.width * 0.5f;
            float hh = rect.height * 0.5f;
            fourCornersArray[0] = new Vector3(center.x - hw, center.y - hh, center.z);
            fourCornersArray[1] = new Vector3(center.x - hw, center.y + hh, center.z);
            fourCornersArray[2] = new Vector3(center.x + hw, center.y + hh, center.z);
            fourCornersArray[3] = new Vector3(center.x + hw, center.y - hh, center.z);
        }
    }

    public class Component : Object
    {
        public GameObject gameObject { get; internal set; } = null!;
        public Transform transform => gameObject.transform;
    }

    public class Behaviour : Component
    {
        public bool enabled { get; set; } = true;
        public bool isActiveAndEnabled => enabled && (gameObject == null || gameObject.activeInHierarchy);
    }

    public class MonoBehaviour : Behaviour { }
    public class Collider : Component { public bool enabled { get; set; } = true; public Bounds bounds { get; set; } }
    public class Collider2D : Behaviour { public Bounds bounds { get; set; } }
    public class Renderer : Component
    {
        public bool enabled { get; set; } = true;
        public Bounds bounds { get; set; }
        public Material[]? sharedMaterials { get; set; }
        public Material? sharedMaterial
        {
            get => sharedMaterials != null && sharedMaterials.Length > 0 ? sharedMaterials[0] : null;
            set => sharedMaterials = value != null ? new[] { value } : Array.Empty<Material>();
        }

        public void GetSharedMaterials(List<Material> m)
        {
            m.Clear();
            if (sharedMaterials != null)
            {
                m.AddRange(sharedMaterials);
            }
        }
    }
    public class AudioSource : Behaviour { }
    public class AudioListener : Behaviour { }
    public class Rigidbody : Component { }
    public class Shader : Object
    {
        public static Func<string, Shader?>? FindFunc;
        public static Shader? Find(string name) => FindFunc != null ? FindFunc(name) : new Shader { name = name };
    }
    public class Material : Object
    {
        public Shader? shader { get; set; }
        public Texture? mainTexture { get; set; }
        public Material() { }
        public Material(Shader? shader) { this.shader = shader; }
        public void SetTexture(string name, Texture? value) { }
    }

    public enum RenderMode
    {
        ScreenSpaceOverlay = 0,
        ScreenSpaceCamera = 1,
        WorldSpace = 2
    }

    public class Canvas : Behaviour
    {
        public RenderMode renderMode { get; set; } = RenderMode.ScreenSpaceOverlay;
        public int sortingOrder { get; set; }
        public string sortingLayerName { get; set; } = "Default";
        public bool isRootCanvas { get; set; } = true;
        public float scaleFactor { get; set; } = 1f;
        public Rect pixelRect { get; set; } = new Rect(0, 0, 1920, 1080);
        public Camera? worldCamera { get; set; }
        public static void ForceUpdateCanvases() { }
    }

    public class CanvasGroup : Behaviour
    {
        public float alpha { get; set; } = 1f;
        public bool interactable { get; set; } = true;
        public bool blocksRaycasts { get; set; } = true;
        public bool ignoreParentGroups { get; set; } = false;
    }

    public static class SortingLayer
    {
        public static Func<int, int>? GetLayerValueFromIDFunc;
        public static Func<int, string>? IDToNameFunc;
        public static int GetLayerValueFromID(int id) => GetLayerValueFromIDFunc != null ? GetLayerValueFromIDFunc(id) : id;
        public static string IDToName(int id) => IDToNameFunc != null ? IDToNameFunc(id) : string.Empty;
    }

    public static class Screen
    {
        public static int width { get; set; } = 0;
        public static int height { get; set; } = 0;
    }

    public static class RectTransformUtility
    {
        public static Func<Camera?, Vector3, Vector2>? WorldToScreenPointFunc;
        public static Vector2 WorldToScreenPoint(Camera? cam, Vector3 worldPoint)
            => WorldToScreenPointFunc != null ? WorldToScreenPointFunc(cam, worldPoint) : new Vector2(worldPoint.x, worldPoint.y);
    }

    public static class Mathf
    {
        public const float Deg2Rad = (float)(Math.PI / 180.0);
        public static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(max, value));
        public static float Clamp(float value, float min, float max) => Math.Max(min, Math.Min(max, value));
        public static float Max(float a, float b) => Math.Max(a, b);
        public static float Min(float a, float b) => Math.Min(a, b);
        public static float Tan(float f) => (float)Math.Tan(f);
        public static float Atan(float f) => (float)Math.Atan(f);
        public static float Sin(float f) => (float)Math.Sin(f);
        public static float Abs(float f) => Math.Abs(f);
    }

    public class Texture : Object { }
    public enum TextureFormat { RGB24, RGBA32 }
    public class Texture2D : Texture
    {
        public static Action<Texture2D>? OnReadPixelsAction;
        public int width { get; set; }
        public int height { get; set; }
        public Texture2D(int width, int height, TextureFormat format = TextureFormat.RGBA32, bool mipChain = false)
        {
            this.width = width;
            this.height = height;
        }
        public void ReadPixels(Rect source, int destX, int destY, bool recalculateMipMaps = true)
        {
            OnReadPixelsAction?.Invoke(this);
        }
        public void Apply(bool updateMipmaps = true, bool makeNoLongerReadable = false) { }
        public byte[] EncodeToPNG() => new byte[128];
    }

    public enum RenderTextureFormat { Default }
    public enum RenderTextureReadWrite { Default }
    public class RenderTexture : Texture
    {
        public static RenderTexture? active { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public static RenderTexture GetTemporary(int width, int height, int depthBuffer = 0, RenderTextureFormat format = RenderTextureFormat.Default, RenderTextureReadWrite readWrite = RenderTextureReadWrite.Default)
        {
            return new RenderTexture { width = width, height = height };
        }
        public static void ReleaseTemporary(RenderTexture temp) { }
    }

    public enum CameraClearFlags
    {
        Skybox = 1,
        Color = 2,
        SolidColor = 2,
        Depth = 3,
        Nothing = 4
    }

    public class Camera : Behaviour
    {
        public static Camera? main;
        public static Action<Camera>? OnBeforeRenderAction;
        public static readonly List<Camera> AllCamerasList = new();
        public static Camera[] allCameras => AllCamerasList.ToArray();
        public static int allCamerasCount => AllCamerasList.Count;

        public UnityEngine.SceneManagement.Scene scene { get; set; }
        public bool orthographic { get; set; }
        public float orthographicSize { get; set; } = 5f;
        public float fieldOfView { get; set; } = 60f;
        public float nearClipPlane { get; set; } = 0.3f;
        public float farClipPlane { get; set; } = 1000f;
        public Rect rect { get; set; } = new Rect(0, 0, 1, 1);
        public int pixelWidth { get; set; } = 1920;
        public int pixelHeight { get; set; } = 1080;
        public CameraClearFlags clearFlags { get; set; } = CameraClearFlags.Skybox;
        public Color backgroundColor { get; set; } = new Color(0.19f, 0.30f, 0.47f);
        public int cullingMask { get; set; } = -1;
        public float depth { get; set; } = 0f;
        public string renderingPath { get; set; } = "UsePlayerSettings";
        public RenderTexture? targetTexture { get; set; }
        public void Render() => OnBeforeRenderAction?.Invoke(this);
    }

    public class GameObject : Object
    {
        private readonly List<Component?> _components = new();
        public bool activeSelf { get; set; } = true;
        public bool activeInHierarchy
        {
            get
            {
                if (!activeSelf) return false;
                var cur = transform.parent;
                var seen = new HashSet<Transform>();
                while (cur != null && seen.Add(cur))
                {
                    if (cur.gameObject != null && !cur.gameObject.activeSelf) return false;
                    cur = cur.parent;
                }
                return true;
            }
        }
        public string tag { get; set; } = "Untagged";
        public bool CompareTag(string tag) => string.Equals(this.tag, tag, StringComparison.Ordinal);
        public int layer { get; set; } = 0;
        public UnityEngine.SceneManagement.Scene scene { get; set; }
        public Transform transform { get; internal set; }

        public GameObject(string name = "")
        {
            this.name = name;
            transform = new Transform { gameObject = this, name = name };
            _components.Add(transform);
        }

        public GameObject(string name, params Type[] components)
        {
            this.name = name;
            if (components != null && components.Any(t => typeof(RectTransform).IsAssignableFrom(t)))
            {
                var rt = new RectTransform { gameObject = this, name = name };
                transform = rt;
                _components.Add(rt);
            }
            else
            {
                transform = new Transform { gameObject = this, name = name };
                _components.Add(transform);
            }

            if (components != null)
            {
                foreach (var t in components)
                {
                    if (typeof(Transform).IsAssignableFrom(t)) continue;
                    var comp = (Component)Activator.CreateInstance(t)!;
                    comp.gameObject = this;
                    comp.name = t.Name;
                    _components.Add(comp);
                }
            }
        }

        public T AddComponent<T>() where T : Component, new()
        {
            if (typeof(RectTransform).IsAssignableFrom(typeof(T)))
            {
                var rt = new RectTransform { gameObject = this, name = typeof(T).Name };
                _components.Remove(transform);
                transform = rt;
                _components.Insert(0, rt);
                return (T)(Component)rt;
            }

            var comp = new T { gameObject = this, name = typeof(T).Name };
            _components.Add(comp);
            return comp;
        }

        public void AddRawComponent(Component? comp)
        {
            if (comp != null) comp.gameObject = this;
            _components.Add(comp);
        }

        public T? GetComponent<T>() where T : Component
        {
            foreach (var c in _components)
            {
                if (c is T t) return t;
            }
            return null;
        }

        public T[] GetComponents<T>() where T : class
        {
            var result = new List<T>();
            foreach (var c in _components)
            {
                if (c == null)
                {
                    if (typeof(T) == typeof(Component) || typeof(T) == typeof(object))
                    {
                        result.Add(null!);
                    }
                }
                else if (c is T t)
                {
                    result.Add(t);
                }
            }
            return result.ToArray();
        }

        public void GetComponents<T>(List<T> results) where T : class
        {
            results.Clear();
            foreach (var c in _components)
            {
                if (c == null)
                {
                    if (typeof(T) == typeof(Component) || typeof(T) == typeof(object))
                    {
                        results.Add(null!);
                    }
                }
                else if (c is T t)
                {
                    results.Add(t);
                }
            }
        }

        public T[] GetComponentsInChildren<T>(bool includeInactive = false) where T : class
        {
            var result = new List<T>();
            CollectComponentsInChildren(transform, includeInactive, result);
            return result.ToArray();
        }

        private static void CollectComponentsInChildren<T>(Transform tr, bool includeInactive, List<T> result) where T : class
        {
            if (tr?.gameObject == null) return;
            if (!includeInactive && !tr.gameObject.activeSelf) return;

            foreach (var c in tr.gameObject._components)
            {
                if (c is T t)
                {
                    result.Add(t);
                }
            }

            foreach (Transform child in tr)
            {
                CollectComponentsInChildren(child, includeInactive, result);
            }
        }
    }

    public enum LogType
    {
        Error,
        Assert,
        Warning,
        Log,
        Exception
    }

    public static class Application
    {
        public static string dataPath { get; set; } = System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "Assets");
        public static string unityVersion { get; set; } = "6000.7.0f1";
        public static bool isPlaying { get; set; } = false;
        public static bool isBatchMode { get; set; } = false;
        public delegate void LogCallback(string condition, string stackTrace, LogType type);
        public static event LogCallback? logMessageReceivedThreaded;

        public static void RaiseLogMessageReceivedThreaded(string condition, string stackTrace, LogType type) =>
            logMessageReceivedThreaded?.Invoke(condition, stackTrace, type);
    }

    public static class SystemInfo
    {
        public static UnityEngine.Rendering.GraphicsDeviceType graphicsDeviceType { get; set; } = UnityEngine.Rendering.GraphicsDeviceType.Direct3D11;
    }

    public static class ScreenCapture
    {
        public static Action<string, int>? CaptureScreenshotAction;
        public static void CaptureScreenshot(string filename, int superSize = 1)
        {
            CaptureScreenshotAction?.Invoke(filename, superSize);
        }
    }

    public static class Debug
    {
        public static void Log(object? message) { }
        public static void LogError(object? message) { }
        public static void LogWarning(object? message) { }
        public static void LogException(Exception? exception) { }
    }
}
