#nullable disable
#pragma warning disable CS0618

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace UnityLeanMcp
{
    public static partial class Inspect
    {
        private const int MaxCachedNonUnityEventPaths = 4096;

        [Flags]
        private enum ComponentAuditCapabilities : byte
        {
            None = 0,
            IsTransform = 1 << 0,
            IsRenderer = 1 << 1,
            IsCamera = 1 << 2,
            IsAudioListener = 1 << 3,
            IsEventSystem = 1 << 4,
            IsTmpText = 1 << 5,
            IsGraphic = 1 << 6,
            HasNonRendererMaterialProps = 1 << 7
        }

        private sealed class ComponentAuditInfo
        {
            public readonly ComponentAuditCapabilities Capabilities;
            public readonly PropertyInfo SharedMaterialProp;
            public readonly PropertyInfo FontSharedMaterialProp;
            public readonly PropertyInfo FontSharedMaterialsProp;
            public readonly PropertyInfo GraphicMaterialProp;

            public ComponentAuditInfo(
                ComponentAuditCapabilities capabilities,
                PropertyInfo sharedMaterialProp,
                PropertyInfo fontSharedMaterialProp,
                PropertyInfo fontSharedMaterialsProp,
                PropertyInfo graphicMaterialProp)
            {
                Capabilities = capabilities;
                SharedMaterialProp = sharedMaterialProp;
                FontSharedMaterialProp = fontSharedMaterialProp;
                FontSharedMaterialsProp = fontSharedMaterialsProp;
                GraphicMaterialProp = graphicMaterialProp;
            }
        }

        private enum ShaderAuditStatus : byte
        {
            Valid = 0,
            Missing = 1,
            InternalErrorShader = 2,
            CompilationError = 3
        }

        private readonly struct ShaderAuditResult
        {
            public readonly ShaderAuditStatus Status;
            public readonly string ShaderName;

            public ShaderAuditResult(ShaderAuditStatus status, string shaderName)
            {
                Status = status;
                ShaderName = shaderName;
            }
        }

        private readonly struct MaterialAuditResult
        {
            public readonly ShaderAuditStatus Status;
            public readonly string MaterialName;
            public readonly string ShaderName;

            public MaterialAuditResult(ShaderAuditStatus status, string materialName, string shaderName)
            {
                Status = status;
                MaterialName = materialName;
                ShaderName = shaderName;
            }
        }

        private readonly struct ComponentPropertyKey : IEquatable<ComponentPropertyKey>
        {
            public readonly Type ComponentType;
            public readonly string PropertyPath;

            public ComponentPropertyKey(Type componentType, string propertyPath)
            {
                ComponentType = componentType;
                PropertyPath = propertyPath;
            }

            public bool Equals(ComponentPropertyKey other)
            {
                return ComponentType == other.ComponentType &&
                       string.Equals(PropertyPath, other.PropertyPath, StringComparison.Ordinal);
            }

            public override bool Equals(object obj) => obj is ComponentPropertyKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int hash = ComponentType != null ? ComponentType.GetHashCode() : 0;
                    hash = (hash * 397) ^ (PropertyPath != null ? StringComparer.Ordinal.GetHashCode(PropertyPath) : 0);
                    return hash;
                }
            }
        }

        private sealed class AuditContext
        {
            public readonly Dictionary<Material, MaterialAuditResult> MaterialCache =
                new Dictionary<Material, MaterialAuditResult>(ReferenceIdentityComparer<Material>.Instance);
            public readonly Dictionary<Shader, ShaderAuditResult> ShaderCache =
                new Dictionary<Shader, ShaderAuditResult>(ReferenceIdentityComparer<Shader>.Instance);
            public readonly HashSet<ComponentPropertyKey> NonUnityEventGenericPaths =
                new HashSet<ComponentPropertyKey>();

            public void ClearAssetCaches()
            {
                MaterialCache.Clear();
                ShaderCache.Clear();
            }
        }

        private static readonly ConcurrentDictionary<Type, ComponentAuditInfo> s_ComponentAuditInfoCache =
            new ConcurrentDictionary<Type, ComponentAuditInfo>();
        private static readonly Dictionary<string, Type> s_PersistentArgTypeCache = new Dictionary<string, Type>(StringComparer.Ordinal);

        private static ComponentAuditInfo GetComponentAuditInfo(Type compType)
        {
            if (s_ComponentAuditInfoCache.TryGetValue(compType, out ComponentAuditInfo cached))
            {
                return cached;
            }

            ComponentAuditInfo created = CreateComponentAuditInfo(compType);
            return s_ComponentAuditInfoCache.GetOrAdd(compType, created);
        }

        private static ComponentAuditInfo CreateComponentAuditInfo(Type compType)
        {
            ComponentAuditCapabilities caps = ComponentAuditCapabilities.None;

            if (typeof(Transform).IsAssignableFrom(compType))
            {
                caps |= ComponentAuditCapabilities.IsTransform;
            }
            if (typeof(Renderer).IsAssignableFrom(compType))
            {
                caps |= ComponentAuditCapabilities.IsRenderer;
            }
            if (typeof(Camera).IsAssignableFrom(compType))
            {
                caps |= ComponentAuditCapabilities.IsCamera;
            }

            for (Type cur = compType; cur != null && cur != typeof(UnityEngine.Object) && cur != typeof(object); cur = cur.BaseType)
            {
                string shortName = cur.Name;
                if (string.Equals(shortName, "AudioListener", StringComparison.Ordinal))
                {
                    caps |= ComponentAuditCapabilities.IsAudioListener;
                }
                else if (string.Equals(shortName, "EventSystem", StringComparison.Ordinal))
                {
                    caps |= ComponentAuditCapabilities.IsEventSystem;
                }

                string fullName = cur.FullName;
                if (string.Equals(fullName, "TMPro.TMP_Text", StringComparison.Ordinal))
                {
                    caps |= ComponentAuditCapabilities.IsTmpText;
                }
                else if (string.Equals(fullName, "UnityEngine.UI.Graphic", StringComparison.Ordinal))
                {
                    caps |= ComponentAuditCapabilities.IsGraphic;
                }
            }

            PropertyInfo sharedMaterialProp = null;
            PropertyInfo fontSharedMaterialProp = null;
            PropertyInfo fontSharedMaterialsProp = null;
            PropertyInfo graphicMaterialProp = null;

            if ((caps & ComponentAuditCapabilities.IsRenderer) == 0)
            {
                sharedMaterialProp = ResolvePublicInstanceProperty(compType, "sharedMaterial", typeof(Material));
                if ((caps & ComponentAuditCapabilities.IsTmpText) != 0)
                {
                    fontSharedMaterialProp = ResolvePublicInstanceProperty(compType, "fontSharedMaterial", typeof(Material));
                    fontSharedMaterialsProp = ResolvePublicInstanceProperty(compType, "fontSharedMaterials", typeof(Material[]));
                }
                if ((caps & ComponentAuditCapabilities.IsGraphic) != 0)
                {
                    graphicMaterialProp = ResolvePublicInstanceProperty(compType, "material", typeof(Material));
                }

                if (sharedMaterialProp != null ||
                    fontSharedMaterialProp != null ||
                    fontSharedMaterialsProp != null ||
                    graphicMaterialProp != null)
                {
                    caps |= ComponentAuditCapabilities.HasNonRendererMaterialProps;
                }
            }

            return new ComponentAuditInfo(
                caps,
                sharedMaterialProp,
                fontSharedMaterialProp,
                fontSharedMaterialsProp,
                graphicMaterialProp);
        }

        private static PropertyInfo ResolvePublicInstanceProperty(Type type, string propertyName, Type expectedPropertyType)
        {
            try
            {
                PropertyInfo prop = type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
                if (prop != null && prop.PropertyType == expectedPropertyType)
                {
                    return prop;
                }
            }
            catch { }
            return null;
        }

        private static void AuditComponentMaterialsAndShaders(
            Component comp,
            Type compType,
            ComponentAuditInfo compInfo,
            ref LazyAuditTarget target,
            string containerLabel,
            AuditReport report,
            List<Material> reusableMaterials,
            AuditContext auditContext)
        {
            if ((compInfo.Capabilities & ComponentAuditCapabilities.IsRenderer) != 0 && comp is Renderer renderer)
            {
                reusableMaterials.Clear();
                try { renderer.GetSharedMaterials(reusableMaterials); } catch { }
                for (int m = 0; m < reusableMaterials.Count; m++)
                {
                    var mat = reusableMaterials[m];
                    if (ReferenceEquals(mat, null) || mat == null) continue;
                    AuditMaterialShader(
                        mat,
                        compType.Name,
                        "sharedMaterials",
                        m,
                        ref target,
                        containerLabel,
                        report,
                        auditContext);
                }
                return;
            }

            // Deduplication is only needed when a component exposes multiple material properties (e.g., TMP_Text + Graphic)
            bool needsDedup = (compInfo.Capabilities & (ComponentAuditCapabilities.IsTmpText | ComponentAuditCapabilities.IsGraphic)) != 0;
            HashSet<Material> auditedMaterials = null;

            // Safely inspect sharedMaterial on non-Renderer components that expose it without touching arbitrary .material
            if (compInfo.SharedMaterialProp != null)
            {
                AuditSingleMaterialProperty(comp, compType, compInfo.SharedMaterialProp, "sharedMaterial", ref target, containerLabel, report, needsDedup, ref auditedMaterials, auditContext);
            }

            // TMP_Text inherits from Graphic; inspect fontSharedMaterial/fontSharedMaterials first so they take precedence over Graphic.material during deduplication
            if (compInfo.FontSharedMaterialProp != null)
            {
                AuditSingleMaterialProperty(comp, compType, compInfo.FontSharedMaterialProp, "fontSharedMaterial", ref target, containerLabel, report, needsDedup, ref auditedMaterials, auditContext);
            }
            if (compInfo.FontSharedMaterialsProp != null)
            {
                AuditMaterialArrayProperty(comp, compType, compInfo.FontSharedMaterialsProp, "fontSharedMaterials", ref target, containerLabel, report, needsDedup, ref auditedMaterials, auditContext);
            }

            // UnityEngine.UI.Graphic.material is a non-instantiating getter (unlike Renderer.material or Collider.material)
            if (compInfo.GraphicMaterialProp != null)
            {
                AuditSingleMaterialProperty(comp, compType, compInfo.GraphicMaterialProp, "material", ref target, containerLabel, report, needsDedup, ref auditedMaterials, auditContext);
            }
        }

        private static void AuditSingleMaterialProperty(
            Component comp,
            Type compType,
            PropertyInfo prop,
            string propertyName,
            ref LazyAuditTarget target,
            string containerLabel,
            AuditReport report,
            bool trackDeduplication,
            ref HashSet<Material> auditedMaterials,
            AuditContext auditContext)
        {
            Material mat = null;
            try { mat = prop.GetValue(comp, null) as Material; } catch { }
            if (ReferenceEquals(mat, null) || mat == null) return;
            if (trackDeduplication && !TryMarkMaterialAudited(mat, ref auditedMaterials)) return;

            AuditMaterialShader(mat, compType.Name, propertyName, -1, ref target, containerLabel, report, auditContext);
        }

        private static void AuditMaterialArrayProperty(
            Component comp,
            Type compType,
            PropertyInfo prop,
            string propertyName,
            ref LazyAuditTarget target,
            string containerLabel,
            AuditReport report,
            bool trackDeduplication,
            ref HashSet<Material> auditedMaterials,
            AuditContext auditContext)
        {
            Material[] mats = null;
            try { mats = prop.GetValue(comp, null) as Material[]; } catch { }
            if (mats == null) return;

            for (int m = 0; m < mats.Length; m++)
            {
                var mat = mats[m];
                if (ReferenceEquals(mat, null) || mat == null) continue;
                if (trackDeduplication && !TryMarkMaterialAudited(mat, ref auditedMaterials)) continue;

                AuditMaterialShader(mat, compType.Name, propertyName, m, ref target, containerLabel, report, auditContext);
            }
        }

        private static bool TryMarkMaterialAudited(Material mat, ref HashSet<Material> auditedMaterials)
        {
            if (auditedMaterials == null)
            {
                auditedMaterials = new HashSet<Material>(ReferenceIdentityComparer<Material>.Instance);
            }
            return auditedMaterials.Add(mat);
        }

        private static MaterialAuditResult GetOrEvaluateMaterialAudit(Material mat, AuditContext auditContext)
        {
            if (auditContext.MaterialCache.TryGetValue(mat, out MaterialAuditResult cached))
            {
                return cached;
            }

            MaterialAuditResult result = EvaluateMaterialAudit(mat, auditContext);
            auditContext.MaterialCache[mat] = result;
            return result;
        }

        private static MaterialAuditResult EvaluateMaterialAudit(Material mat, AuditContext auditContext)
        {
            Shader shader = null;
            try { shader = mat.shader; } catch { }

            if (ReferenceEquals(shader, null) || shader == null)
            {
                return new MaterialAuditResult(ShaderAuditStatus.Missing, ReadMaterialNameSafe(mat), null);
            }

            if (!auditContext.ShaderCache.TryGetValue(shader, out ShaderAuditResult shaderResult))
            {
                shaderResult = EvaluateShaderAudit(shader);
                auditContext.ShaderCache[shader] = shaderResult;
            }

            if (shaderResult.Status == ShaderAuditStatus.Valid)
            {
                return new MaterialAuditResult(ShaderAuditStatus.Valid, null, null);
            }

            return new MaterialAuditResult(shaderResult.Status, ReadMaterialNameSafe(mat), shaderResult.ShaderName);
        }

        private static ShaderAuditResult EvaluateShaderAudit(Shader shader)
        {
            string shaderName = string.Empty;
            try { shaderName = shader.name ?? string.Empty; } catch { }

            if (string.Equals(shaderName, "Hidden/InternalErrorShader", StringComparison.OrdinalIgnoreCase))
            {
                return new ShaderAuditResult(ShaderAuditStatus.InternalErrorShader, null);
            }

            bool hasShaderError = false;
            try { hasShaderError = ShaderUtil.ShaderHasError(shader); } catch { }
            if (hasShaderError)
            {
                return new ShaderAuditResult(ShaderAuditStatus.CompilationError, shaderName);
            }

            return new ShaderAuditResult(ShaderAuditStatus.Valid, null);
        }

        private static string ReadMaterialNameSafe(Material mat)
        {
            try
            {
                string name = mat.name;
                return !string.IsNullOrEmpty(name) ? name : "Unnamed";
            }
            catch
            {
                return "Unnamed";
            }
        }

        private static void AuditMaterialShader(
            Material mat,
            string compTypeName,
            string propertyName,
            int arrayIndex,
            ref LazyAuditTarget target,
            string containerLabel,
            AuditReport report,
            AuditContext auditContext)
        {
            MaterialAuditResult result = GetOrEvaluateMaterialAudit(mat, auditContext);
            if (result.Status == ShaderAuditStatus.Valid)
            {
                return;
            }

            string accessorPath = arrayIndex >= 0
                ? FormattableString.Invariant($"{compTypeName}.{propertyName}[{arrayIndex}]")
                : $"{compTypeName}.{propertyName}";

            if (result.Status == ShaderAuditStatus.Missing)
            {
                report.TryAddMaterialAndShaderIssue(
                    $"  • {target.GetName()} (path: \"{target.GetPath()}\", {containerLabel}): {accessorPath} (\"{result.MaterialName}\") has missing/null Shader");
                return;
            }

            if (result.Status == ShaderAuditStatus.InternalErrorShader)
            {
                report.TryAddMaterialAndShaderIssue(
                    $"  • {target.GetName()} (path: \"{target.GetPath()}\", {containerLabel}): {accessorPath} (\"{result.MaterialName}\") uses error shader \"Hidden/InternalErrorShader\"");
                return;
            }

            report.TryAddMaterialAndShaderIssue(
                $"  • {target.GetName()} (path: \"{target.GetPath()}\", {containerLabel}): {accessorPath} (\"{result.MaterialName}\") shader \"{result.ShaderName}\" has compilation errors");
        }

        private static void AuditComponentSerializedProperties(
            Component comp,
            Type compType,
            ref LazyAuditTarget target,
            string containerLabel,
            AuditReport report,
            AuditContext auditContext)
        {
            if (comp is Transform)
            {
                return;
            }

            try
            {
                using (var so = new SerializedObject(comp))
                using (var sp = so.GetIterator())
                {
                    bool enterChildren = true;
                    bool hasManagedReference = false;

                    while (sp.NextVisible(enterChildren))
                    {
                        enterChildren = true;
                        SerializedPropertyType propType = sp.propertyType;

                        switch (propType)
                        {
                            case SerializedPropertyType.ObjectReference:
                            {
                                enterChildren = false;
                                UnityEngine.Object refVal = null;
                                try { refVal = sp.objectReferenceValue; } catch { }
                                if (refVal == null)
                                {
                                    bool hasRefId = false;
                                    string refIdLabel = null;
                                    try { hasRefId = TryGetMissingReferenceId(sp, out refIdLabel); } catch { }
                                    if (hasRefId)
                                    {
                                        string propPath = sp.propertyPath;
                                        if (!string.IsNullOrEmpty(propPath) && !string.Equals(propPath, "m_Script", StringComparison.Ordinal))
                                        {
                                            report.TryAddBrokenReference(
                                                FormattableString.Invariant($"  • {target.GetName()} (path: \"{target.GetPath()}\", {containerLabel}): {compType.Name}.{propPath} is Missing (instanceID: {refIdLabel})"));
                                        }
                                    }
                                }
                                continue;
                            }

                            case SerializedPropertyType.Generic:
                            {
                                if (sp.isArray)
                                {
                                    if (sp.arraySize == 0)
                                    {
                                        enterChildren = false;
                                        continue;
                                    }

                                    SerializedProperty elem0 = null;
                                    try
                                    {
                                        try { elem0 = sp.GetArrayElementAtIndex(0); } catch { }
                                        if (elem0 == null)
                                        {
                                            enterChildren = false;
                                        }
                                        else
                                        {
                                            SerializedPropertyType elemType = elem0.propertyType;
                                            if (elemType != SerializedPropertyType.ObjectReference &&
                                                elemType != SerializedPropertyType.Generic &&
                                                elemType != SerializedPropertyType.ManagedReference &&
                                                elemType != SerializedPropertyType.ExposedReference)
                                            {
                                                enterChildren = false;
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        elem0?.Dispose();
                                    }
                                    continue;
                                }

                                // Check if this non-array Generic property is a UnityEvent (contains m_PersistentCalls.m_Calls)
                                string propPath = null;
                                ComponentPropertyKey cacheKey = default;
                                bool canUseCache = !hasManagedReference;
                                if (canUseCache)
                                {
                                    propPath = sp.propertyPath;
                                    if (string.IsNullOrEmpty(propPath) || string.Equals(propPath, "m_Script", StringComparison.Ordinal))
                                    {
                                        enterChildren = false;
                                        continue;
                                    }

                                    cacheKey = new ComponentPropertyKey(compType, propPath);
                                    if (auditContext.NonUnityEventGenericPaths.Contains(cacheKey))
                                    {
                                        continue;
                                    }
                                }

                                using (var callsProp = sp.FindPropertyRelative("m_PersistentCalls.m_Calls"))
                                {
                                    if (callsProp != null && callsProp.isArray)
                                    {
                                        AuditUnityEventCalls(callsProp, compType.Name, propPath, sp, ref target, containerLabel, report);
                                        enterChildren = false;
                                        continue;
                                    }
                                }

                                if (canUseCache && auditContext.NonUnityEventGenericPaths.Count < MaxCachedNonUnityEventPaths)
                                {
                                    auditContext.NonUnityEventGenericPaths.Add(cacheKey);
                                }
                                continue;
                            }

                            case SerializedPropertyType.ManagedReference:
                                hasManagedReference = true;
                                continue;

                            case SerializedPropertyType.ExposedReference:
                                continue;

                            default:
                                enterChildren = false;
                                continue;
                        }
                    }
                }
            }
            catch
            {
                // SerializedObject creation or traversal may not be supported on unusual/stubbed components
            }
        }

        private static void AuditUnityEventCalls(
            SerializedProperty callsProp,
            string compTypeName,
            string eventPropertyPath,
            SerializedProperty eventProp,
            ref LazyAuditTarget target,
            string containerLabel,
            AuditReport report)
        {
            int callCount = 0;
            try { callCount = callsProp.arraySize; } catch { }

            for (int i = 0; i < callCount; i++)
            {
                SerializedProperty callElement = null;
                try { callElement = callsProp.GetArrayElementAtIndex(i); } catch { }
                if (callElement == null) continue;

                using (callElement)
                using (var modeProp = callElement.FindPropertyRelative("m_Mode"))
                using (var targetProp = callElement.FindPropertyRelative("m_Target"))
                using (var methodNameProp = callElement.FindPropertyRelative("m_MethodName"))
                {
                    int? mode = modeProp != null ? modeProp.intValue : (int?)null;

                    UnityEngine.Object targetObj = null;
                    bool hasTargetId = false;
                    string targetIdLabel = null;
                    if (targetProp != null)
                    {
                        try { targetObj = targetProp.objectReferenceValue; } catch { }
                        if (targetObj == null)
                        {
                            try { hasTargetId = TryGetMissingReferenceId(targetProp, out targetIdLabel); } catch { }
                        }
                    }

                    string methodName = methodNameProp != null ? (methodNameProp.stringValue ?? string.Empty) : string.Empty;

                    if (mode == 0) // PersistentListenerMode.EventDefined / Off
                    {
                        bool hasTargetRef = targetObj != null || hasTargetId;
                        if (!hasTargetRef && string.IsNullOrEmpty(methodName))
                        {
                            continue;
                        }
                    }

                    if (targetObj == null)
                    {
                        string reason = hasTargetId
                            ? FormattableString.Invariant($"missing target object (instanceID: {targetIdLabel})")
                            : "null target object";
                        string methodDetail = !string.IsNullOrEmpty(methodName) ? $" (method: \"{methodName}\")" : "";
                        string eventPath = eventPropertyPath ?? (eventPropertyPath = eventProp.propertyPath);
                        report.TryAddBrokenUnityEvent(
                            FormattableString.Invariant($"  • {target.GetName()} (path: \"{target.GetPath()}\", {containerLabel}): {compTypeName}.{eventPath}[{i}] has {reason}{methodDetail}"));
                        continue;
                    }

                    if (string.IsNullOrEmpty(methodName))
                    {
                        string eventPath = eventPropertyPath ?? (eventPropertyPath = eventProp.propertyPath);
                        report.TryAddBrokenUnityEvent(
                            FormattableString.Invariant($"  • {target.GetName()} (path: \"{target.GetPath()}\", {containerLabel}): {compTypeName}.{eventPath}[{i}] on target \"{targetObj.name}\" ({targetObj.GetType().Name}) has no method assigned"));
                        continue;
                    }

                    // m_Arguments is only needed for PersistentListenerMode.Object (mode == 2)
                    if (mode == 2)
                    {
                        using (var argumentsProp = callElement.FindPropertyRelative("m_Arguments"))
                        {
                            Type targetType = targetObj.GetType();
                            if (!HasMatchingPersistentListenerMethod(targetType, methodName, mode, argumentsProp))
                            {
                                string eventPath = eventPropertyPath ?? (eventPropertyPath = eventProp.propertyPath);
                                report.TryAddBrokenUnityEvent(
                                    FormattableString.Invariant($"  • {target.GetName()} (path: \"{target.GetPath()}\", {containerLabel}): {compTypeName}.{eventPath}[{i}] method \"{targetType.Name}.{methodName}\" not found on target \"{targetObj.name}\""));
                            }

                            AuditUnityEventObjectArgument(
                                callElement,
                                argumentsProp,
                                compTypeName,
                                eventProp,
                                ref eventPropertyPath,
                                i,
                                methodName,
                                ref target,
                                containerLabel,
                                report);
                        }
                    }
                    else
                    {
                        Type targetType = targetObj.GetType();
                        if (!HasMatchingPersistentListenerMethod(targetType, methodName, mode, null))
                        {
                            string eventPath = eventPropertyPath ?? (eventPropertyPath = eventProp.propertyPath);
                            report.TryAddBrokenUnityEvent(
                                FormattableString.Invariant($"  • {target.GetName()} (path: \"{target.GetPath()}\", {containerLabel}): {compTypeName}.{eventPath}[{i}] method \"{targetType.Name}.{methodName}\" not found on target \"{targetObj.name}\""));
                        }
                    }
                }
            }
        }

        private static void AuditUnityEventObjectArgument(
            SerializedProperty callElement,
            SerializedProperty argumentsProp,
            string compTypeName,
            SerializedProperty eventProp,
            ref string eventPropertyPath,
            int callIndex,
            string methodName,
            ref LazyAuditTarget target,
            string containerLabel,
            AuditReport report)
        {
            SerializedProperty objectArgProp = null;
            try
            {
                if (argumentsProp != null)
                {
                    objectArgProp = argumentsProp.FindPropertyRelative("m_ObjectArgument");
                }
                if (objectArgProp == null)
                {
                    objectArgProp = callElement.FindPropertyRelative("m_Arguments.m_ObjectArgument");
                }
                if (objectArgProp == null)
                {
                    return;
                }

                UnityEngine.Object objArg = null;
                try { objArg = objectArgProp.objectReferenceValue; } catch { }
                if (objArg == null)
                {
                    bool hasObjArgId = false;
                    string objArgIdLabel = null;
                    try { hasObjArgId = TryGetMissingReferenceId(objectArgProp, out objArgIdLabel); } catch { }

                    if (hasObjArgId)
                    {
                        string methodDetail = !string.IsNullOrEmpty(methodName) ? $" (method: \"{methodName}\")" : "";
                        string eventPath = eventPropertyPath ?? (eventPropertyPath = eventProp.propertyPath);
                        report.TryAddBrokenUnityEvent(
                            FormattableString.Invariant($"  • {target.GetName()} (path: \"{target.GetPath()}\", {containerLabel}): {compTypeName}.{eventPath}[{callIndex}] has missing object argument (instanceID: {objArgIdLabel}){methodDetail}"));
                    }
                }
            }
            finally
            {
                objectArgProp?.Dispose();
            }
        }

        private static bool TryGetMissingReferenceId(SerializedProperty property, out string idLabel)
        {
            idLabel = null;
            if (property == null) return false;
#if UNITY_6000_3_OR_NEWER
            var entityId = property.objectReferenceEntityIdValue;
            if (entityId.Equals(default(EntityId))) return false;
            idLabel = entityId.ToString();
            return true;
#else
            int instanceId = property.objectReferenceInstanceIDValue;
            if (instanceId == 0) return false;
            idLabel = FormattableString.Invariant($"{instanceId}");
            return true;
#endif
        }

        private static bool HasMatchingPersistentListenerMethod(
            Type targetType,
            string methodName,
            int? mode,
            SerializedProperty argumentsProp)
        {
            if (targetType == null || string.IsNullOrEmpty(methodName)) return false;

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            string objectArgTypeName = null;
            if (mode == 2 && argumentsProp != null)
            {
                using (var typeNameProp = argumentsProp.FindPropertyRelative("m_ObjectArgumentAssemblyTypeName"))
                {
                    if (typeNameProp != null)
                    {
                        objectArgTypeName = typeNameProp.stringValue;
                    }
                }
            }

            for (Type current = targetType; current != null && current != typeof(object); current = current.BaseType)
            {
                MethodInfo[] methods = null;
                try { methods = current.GetMethods(flags | BindingFlags.DeclaredOnly); } catch { }
                if (methods == null) continue;

                for (int i = 0; i < methods.Length; i++)
                {
                    var m = methods[i];
                    if (!string.Equals(m.Name, methodName, StringComparison.Ordinal)) continue;
                    if (m.ReturnType != typeof(void)) continue;

                    var parameters = m.GetParameters();
                    if (IsMethodCompatibleWithPersistentMode(parameters, mode, objectArgTypeName))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsMethodCompatibleWithPersistentMode(
            ParameterInfo[] parameters,
            int? mode,
            string objectArgTypeName)
        {
            if (parameters == null) return false;

            // PersistentListenerMode:
            // 0 = EventDefined (1 or more parameters, or any void method)
            // 1 = Void (0 parameters)
            // 2 = Object (1 parameter assignable from UnityEngine.Object / specified type)
            // 3 = Int (1 int parameter)
            // 4 = Float (1 float parameter)
            // 5 = String (1 string parameter)
            // 6 = Bool (1 bool parameter)
            if (!mode.HasValue || mode.Value == 0)
            {
                return true;
            }

            switch (mode.Value)
            {
                case 1: // Void
                    return parameters.Length == 0;
                case 2: // Object
                    if (parameters.Length != 1) return false;
                    Type paramType = parameters[0].ParameterType;
                    if (!typeof(UnityEngine.Object).IsAssignableFrom(paramType)) return false;
                    if (!string.IsNullOrEmpty(objectArgTypeName))
                    {
                        Type expectedType = ResolvePersistentArgumentType(objectArgTypeName);
                        if (expectedType != null && !paramType.IsAssignableFrom(expectedType) && !expectedType.IsAssignableFrom(paramType))
                        {
                            return false;
                        }
                    }
                    return true;
                case 3: // Int
                    return parameters.Length == 1 && (parameters[0].ParameterType == typeof(int) || parameters[0].ParameterType.IsEnum);
                case 4: // Float
                    return parameters.Length == 1 && parameters[0].ParameterType == typeof(float);
                case 5: // String
                    return parameters.Length == 1 && parameters[0].ParameterType == typeof(string);
                case 6: // Bool
                    return parameters.Length == 1 && parameters[0].ParameterType == typeof(bool);
                default:
                    return true;
            }
        }

        internal static Type ResolvePersistentArgumentType(string assemblyQualifiedTypeName)
        {
            if (string.IsNullOrWhiteSpace(assemblyQualifiedTypeName)) return null;

            lock (s_PersistentArgTypeCache)
            {
                if (s_PersistentArgTypeCache.TryGetValue(assemblyQualifiedTypeName, out Type cached))
                {
                    return cached;
                }
            }

            Type resolved = ResolvePersistentArgumentTypeUncached(assemblyQualifiedTypeName);

            lock (s_PersistentArgTypeCache)
            {
                s_PersistentArgTypeCache[assemblyQualifiedTypeName] = resolved;
            }

            return resolved;
        }

        private static Type ResolvePersistentArgumentTypeUncached(string assemblyQualifiedTypeName)
        {
            try
            {
                Type resolved = Type.GetType(assemblyQualifiedTypeName, throwOnError: false);
                if (resolved != null) return resolved;

                int commaIdx = assemblyQualifiedTypeName.IndexOf(',');
                string fullTypeName = commaIdx > 0 ? assemblyQualifiedTypeName.Substring(0, commaIdx).Trim() : assemblyQualifiedTypeName.Trim();

                var assemblies = UnityRuntimeCompat.GetLoadedAssemblies();
                for (int i = 0; i < assemblies.Count; i++)
                {
                    try
                    {
                        resolved = assemblies[i].GetType(fullTypeName, throwOnError: false);
                        if (resolved != null) return resolved;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private static bool IsComponentActiveAndEnabled(Component comp)
        {
            if (comp == null) return false;
            if (comp is Behaviour beh)
            {
                try { return beh.isActiveAndEnabled; } catch { }
            }
            try
            {
                return comp.gameObject == null || comp.gameObject.activeInHierarchy;
            }
            catch
            {
                return true;
            }
        }
    }
}
