#nullable disable
#pragma warning disable CS0618

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityLeanMcp
{
    public static partial class Inspect
    {
        #region UI Hit Test Diagnostics

        private static readonly object s_UguiCacheLock = new object();
        private static UguiReflectionCache s_UguiCache;

        private static readonly object s_UiToolkitCacheLock = new object();
        private static bool s_UiToolkitCacheInitialized;
        private static MethodInfo s_ScreenToPanelMethod;

        private sealed class UguiReflectionCache
        {
            public bool IsAvailable;
            public Type GraphicRaycasterType;
            public MethodInfo RaycastMethod;
            public PropertyInfo ModuleEventCameraProp;
            public PropertyInfo ModuleSortOrderPriorityProp;
            public PropertyInfo ModuleRenderOrderPriorityProp;
            public PropertyInfo ModuleRootRaycasterProp;
            public readonly Dictionary<Type, RaycasterModuleProps> ModulePropsByType = new Dictionary<Type, RaycasterModuleProps>();
            public Type GraphicType;
            public PropertyInfo GraphicRaycastTargetProp;
            public Type SelectableType;
            public PropertyInfo SelectableInteractableProp;
            public Type EventSystemType;
            public PropertyInfo EventSystemCurrentProp;
            public Type PointerEventDataType;
            public ConstructorInfo PointerEventDataCtor;
            public MemberInfo PointerEventDataPositionMember;
            public Type RaycastResultType;
            public MemberInfo RaycastResultGameObjectMember;
            public MemberInfo RaycastResultModuleMember;
            public MemberInfo RaycastResultDistanceMember;
            public MemberInfo RaycastResultIndexMember;
            public MemberInfo RaycastResultDepthMember;
            public MemberInfo RaycastResultSortingLayerMember;
            public MemberInfo RaycastResultSortingOrderMember;
            public Type IPointerClickHandlerType;
        }

        private sealed class RaycasterModuleProps
        {
            public PropertyInfo EventCameraProp;
            public PropertyInfo SortOrderPriorityProp;
            public PropertyInfo RenderOrderPriorityProp;
            public PropertyInfo RootRaycasterProp;
        }

        private readonly struct ViewportInfo
        {
            public readonly float Width;
            public readonly float Height;
            public readonly string Source;

            public ViewportInfo(float width, float height, string source)
            {
                Width = width;
                Height = height;
                Source = source;
            }

            public bool IsValid => Width > 0f && Height > 0f;
        }

        private sealed class CanvasGroupStatus
        {
            public string Path;
            public bool BlocksRaycasts;
            public bool Interactable;
            public bool IgnoreParentGroups;
        }

        private sealed class UguiHitInfo
        {
            public GameObject GameObject;
            public string Path;
            public object ModuleObject;
            public object RaycasterKey;
            public string ModuleName;
            public bool HasEventCamera;
            public float EventCameraDepth;
            public int SortOrderPriority;
            public int RenderOrderPriority;
            public float Distance;
            public float Index;
            public int Depth;
            public int SortingLayer;
            public int SortingLayerValue;
            public int SortingOrder;
            public string GraphicTypeName;
            public bool HasGraphic;
            public bool RaycastTarget;
            public string SelectableTypeName;
            public bool HasSelectable;
            public bool SelectableInteractable;
            public bool HasPointerClickHandler;
            public string InteractiveAncestorPath;
            public string InteractiveAncestorTypeName;
            public bool InteractiveAncestorEnabled;
            public bool EffectiveBlocksRaycasts;
            public bool EffectiveInteractable;
            public List<CanvasGroupStatus> CanvasGroups;
            public bool IsInteractive;
            public bool IsNonInteractiveBlocker;
        }

        private sealed class UiToolkitHitInfo
        {
            public VisualElement Element;
            public string PanelName;
            public float PanelSortingOrder;
            public string TypeName;
            public string Name;
            public string Classes;
            public PickingMode PickingMode;
            public bool EnabledInHierarchy;
            public bool Visible;
            public string InteractiveAncestorLabel;
            public bool InteractiveAncestorEnabledAndVisible;
            public string InteractiveAncestorDisabledReason;
            public bool IsInteractive;
            public bool IsNonInteractiveBlocker;
        }

        private sealed class TargetProjectionInfo
        {
            public bool HasProjection;
            public bool IsRectTransform;
            public bool IsUIDocument;
            public Vector2 UguiScreenPos;
            public Vector2 UiToolkitTopLeftPos;
            public string ProjectionSummary;
            public List<string> DiagnosticReasons = new List<string>();
        }

        private static readonly HashSet<string> s_InteractiveUiToolkitTypeNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "Button",
            "RepeatButton",
            "Toggle",
            "DropdownField",
            "TextField",
            "Slider",
            "SliderInt",
            "MinMaxSlider",
            "RadioButton",
            "RadioButtonGroup",
            "EnumField",
            "PopupField",
            "Scroller",
            "Tab",
            "ListView",
            "TreeView",
            "Foldout"
        };

        /// <summary>
        /// Performs a read-only runtime UI raycast diagnostic at normalized top-left GameView coordinates in [0, 1].
        /// (0, 0) is top-left and (1, 1) is bottom-right, pairing directly with Inspect.CaptureGameView regardless of
        /// superSize, HiDPI scaling, or vision-model downscaling. Flips Y for uGUI while preserving top-left orientation for UI Toolkit.
        /// </summary>
        public static string UiHitTest(float normalizedX, float normalizedY, int maxItems = DefaultMaxItems)
        {
            if (float.IsNaN(normalizedX) || float.IsInfinity(normalizedX) ||
                float.IsNaN(normalizedY) || float.IsInfinity(normalizedY))
            {
                return "(Invalid normalized coordinates: values must be finite numbers in [0, 1])";
            }

            maxItems = Math.Max(1, maxItems);
            ViewportInfo viewport = ResolveGameViewViewport();
            if (!viewport.IsValid)
            {
                return "(Unable to resolve GameView viewport dimensions for normalized UiHitTest)";
            }

            Vector2 uguiScreenPos = new Vector2(normalizedX * viewport.Width, (1f - normalizedY) * viewport.Height);
            Vector2 uiToolkitTopLeftPos = new Vector2(normalizedX * viewport.Width, normalizedY * viewport.Height);

            string outOfBoundsNote = null;
            if (normalizedX < 0f || normalizedX > 1f || normalizedY < 0f || normalizedY > 1f)
            {
                outOfBoundsNote = "Note: normalized coordinates are outside [0, 1]; expected top-left normalized GameView coordinates pairing with Inspect.CaptureGameView.";
            }

            string headerPrefix = FormattableString.Invariant($"normalized top-left: ({normalizedX:F3}, {normalizedY:F3})");
            return ExecuteUiHitTest(headerPrefix, outOfBoundsNote, uguiScreenPos, uiToolkitTopLeftPos, viewport, null, null, maxItems);
        }

        /// <summary>
        /// Performs a read-only runtime UI raycast diagnostic at raw Unity bottom-left screen-pixel coordinates.
        /// (0, 0) is bottom-left. Converts Y for UI Toolkit using the resolved viewport height.
        /// </summary>
        public static string UiHitTest(Vector2 screenPosition, int maxItems = DefaultMaxItems)
        {
            if (float.IsNaN(screenPosition.x) || float.IsInfinity(screenPosition.x) ||
                float.IsNaN(screenPosition.y) || float.IsInfinity(screenPosition.y))
            {
                return "(Invalid screenPosition: coordinates must be finite numbers)";
            }

            maxItems = Math.Max(1, maxItems);
            ViewportInfo viewport = ResolveGameViewViewport();
            Vector2 uguiScreenPos = screenPosition;
            Vector2 uiToolkitTopLeftPos = viewport.IsValid
                ? new Vector2(screenPosition.x, viewport.Height - screenPosition.y)
                : screenPosition;

            string normSuffix = viewport.IsValid
                ? FormattableString.Invariant($" | normalized top-left=({screenPosition.x / viewport.Width:F3}, {(viewport.Height - screenPosition.y) / viewport.Height:F3})")
                : string.Empty;

            string headerPrefix = FormattableString.Invariant($"screen bottom-left: ({screenPosition.x:F1}, {screenPosition.y:F1}){normSuffix}");
            return ExecuteUiHitTest(headerPrefix, null, uguiScreenPos, uiToolkitTopLeftPos, viewport, null, null, maxItems);
        }

        /// <summary>
        /// Performs a read-only runtime UI raycast diagnostic projected onto the center of a target GameObject's
        /// RectTransform or UIDocument rootVisualElement, reporting whether the target is top hit, occluded, or missed.
        /// </summary>
        public static string UiHitTest(GameObject target, int maxItems = DefaultMaxItems)
        {
            if (ReferenceEquals(target, null))
            {
                return "(GameObject is null)";
            }

            if (target == null)
            {
                return "(GameObject is destroyed)";
            }

            maxItems = Math.Max(1, maxItems);
            ViewportInfo viewport = ResolveGameViewViewport();
            string targetPath = GetHierarchyPath(target.transform);
            string header = $"UI Hit Test (target: \"{targetPath}\")";

            TargetProjectionInfo projection = ProjectTargetForHitTest(target, viewport);
            if (!projection.HasProjection)
            {
                var sb = new StringBuilder();
                sb.AppendLine(header);
                sb.AppendLine(FormatViewportLine(viewport));
                sb.AppendLine("Target Status: CANNOT PROJECT");
                if (projection.DiagnosticReasons.Count > 0)
                {
                    sb.AppendLine($"Reasons: {string.Join("; ", projection.DiagnosticReasons)}");
                }
                return LimitOutput(sb.ToString().TrimEnd());
            }

            return ExecuteUiHitTest(
                header,
                null,
                projection.UguiScreenPos,
                projection.UiToolkitTopLeftPos,
                viewport,
                target,
                projection,
                maxItems);
        }

        private static string ExecuteUiHitTest(
            string header,
            string note,
            Vector2 uguiScreenPos,
            Vector2 uiToolkitTopLeftPos,
            ViewportInfo viewport,
            GameObject target,
            TargetProjectionInfo targetProjection,
            int maxItems)
        {
            UguiReflectionCache ugui = GetUguiReflectionCache();
            List<UguiHitInfo> uguiHits = PerformUguiRaycast(
                ugui,
                uguiScreenPos,
                out bool hasEventSystem,
                out string eventSystemName,
                out int activeRaycasterCount,
                out string uguiError);

            List<UiToolkitHitInfo> uiToolkitHits = PerformUiToolkitPick(
                uiToolkitTopLeftPos,
                viewport,
                out int activePanelCount,
                out string uiToolkitError);

            bool isTargetQuery = target != null && targetProjection != null;
            bool showUgui = activeRaycasterCount > 0 || uguiHits.Count > 0 || !ugui.IsAvailable || !string.IsNullOrEmpty(uguiError) || (targetProjection != null && targetProjection.IsRectTransform);
            bool showUiToolkit = activePanelCount > 0 || uiToolkitHits.Count > 0 || !string.IsNullOrEmpty(uiToolkitError) || (targetProjection != null && targetProjection.IsUIDocument);
            bool bothEmpty = !showUgui && !showUiToolkit;

            var sb = new StringBuilder();
            if (isTargetQuery)
            {
                sb.AppendLine(header);
                if (!string.IsNullOrEmpty(note))
                {
                    sb.AppendLine(note);
                }

                AppendTargetStatusSection(sb, target, targetProjection, viewport, uguiHits, uiToolkitHits, activeRaycasterCount, ugui);
                if (!string.IsNullOrEmpty(targetProjection.ProjectionSummary))
                {
                    sb.AppendLine(targetProjection.ProjectionSummary);
                }
                sb.AppendLine(FormatViewportLine(viewport));
            }
            else
            {
                var headerParts = new List<string>(4) { header };
                if (showUgui || bothEmpty)
                {
                    headerParts.Add(FormattableString.Invariant($"uGUI: ({uguiScreenPos.x:F1}, {uguiScreenPos.y:F1})"));
                }
                if (showUiToolkit || bothEmpty)
                {
                    headerParts.Add(FormattableString.Invariant($"UIToolkit: ({uiToolkitTopLeftPos.x:F1}, {uiToolkitTopLeftPos.y:F1})"));
                }
                headerParts.Add(FormatViewportCompact(viewport));

                sb.AppendLine($"UI Hit Test ({string.Join(" | ", headerParts)})");
                if (!string.IsNullOrEmpty(note))
                {
                    sb.AppendLine(note);
                }
            }

            if (bothEmpty)
            {
                sb.AppendLine("No UI hits (0 active GraphicRaycasters, 0 active UIDocuments with panel)");
                return LimitOutput(sb.ToString().TrimEnd());
            }

            int remainingItems = maxItems;

            // uGUI section
            if (showUgui)
            {
                if (!ugui.IsAvailable)
                {
                    sb.AppendLine("uGUI: unavailable (UnityEngine.UI / GraphicRaycaster not loaded)");
                }
                else if (!string.IsNullOrEmpty(uguiError))
                {
                    sb.AppendLine($"uGUI: error ({uguiError})");
                }
                else
                {
                    sb.AppendLine(hasEventSystem
                        ? $"EventSystem: active ({eventSystemName})"
                        : "EventSystem: none (synthetic PointerEventData(null))");

                    if (uguiHits.Count == 0)
                    {
                        string extra = activeRaycasterCount == 0 ? " (no active GraphicRaycaster found)" : string.Empty;
                        sb.AppendLine($"uGUI Hits (0){extra}");
                    }
                    else
                    {
                        sb.AppendLine($"uGUI Hits ({uguiHits.Count}, raycasters: {activeRaycasterCount}):");
                        int toShow = Math.Min(uguiHits.Count, remainingItems);
                        for (int i = 0; i < toShow; i++)
                        {
                            sb.AppendLine(FormatUguiHitLine(i + 1, uguiHits[i], activeRaycasterCount));
                        }
                        remainingItems -= toShow;
                        if (uguiHits.Count > toShow)
                        {
                            sb.AppendLine($"  {ItemTruncationMarker} (+{uguiHits.Count - toShow} more uGUI hit(s))");
                        }
                    }
                }
            }

            // UI Toolkit section
            if (showUiToolkit)
            {
                if (!string.IsNullOrEmpty(uiToolkitError))
                {
                    sb.AppendLine($"UI Toolkit: error ({uiToolkitError})");
                }
                else if (uiToolkitHits.Count == 0)
                {
                    string extra = activePanelCount == 0 ? " (no active UIDocument with panel found)" : string.Empty;
                    sb.AppendLine($"UI Toolkit Hits (0){extra}");
                }
                else
                {
                    sb.AppendLine($"UI Toolkit Hits ({uiToolkitHits.Count}, panels: {activePanelCount}):");
                    if (remainingItems <= 0)
                    {
                        sb.AppendLine($"  {ItemTruncationMarker} (+{uiToolkitHits.Count} more UI Toolkit hit(s))");
                    }
                    else
                    {
                        int toShow = Math.Min(uiToolkitHits.Count, remainingItems);
                        for (int i = 0; i < toShow; i++)
                        {
                            sb.AppendLine(FormatUiToolkitHitLine(i + 1, uiToolkitHits[i], activePanelCount));
                        }
                        if (uiToolkitHits.Count > toShow)
                        {
                            sb.AppendLine($"  {ItemTruncationMarker} (+{uiToolkitHits.Count - toShow} more UI Toolkit hit(s))");
                        }
                    }
                }
            }

            return LimitOutput(sb.ToString().TrimEnd());
        }

        private static string FormatViewportCompact(ViewportInfo viewport)
        {
            if (!viewport.IsValid)
            {
                return $"viewport: unresolved via {viewport.Source}";
            }

            return FormattableString.Invariant($"viewport: {viewport.Width:F0}x{viewport.Height:F0} via {viewport.Source}");
        }

        private static string FormatViewportLine(ViewportInfo viewport)
        {
            if (!viewport.IsValid)
            {
                return $"Viewport: unresolved via {viewport.Source}";
            }

            return FormattableString.Invariant($"Viewport: {viewport.Width:F0}x{viewport.Height:F0} via {viewport.Source}");
        }

        private static ViewportInfo ResolveGameViewViewport()
        {
            // 1. UnityEditor.Handles.GetMainGameViewSize()
            try
            {
                Vector2 gvSize = Handles.GetMainGameViewSize();
                if (IsValidPositiveSize(gvSize.x, gvSize.y))
                {
                    return new ViewportInfo(gvSize.x, gvSize.y, "Handles.GetMainGameViewSize");
                }
            }
            catch { }

            // 2. Reflected UnityEditor.GameView.GetSizeOfMainGameView()
            try
            {
                Type gameViewType = typeof(Editor).Assembly.GetType("UnityEditor.GameView");
                if (gameViewType != null)
                {
                    MethodInfo method = gameViewType.GetMethod(
                        "GetSizeOfMainGameView",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        null,
                        Type.EmptyTypes,
                        null);
                    if (method != null)
                    {
                        object result = method.Invoke(null, null);
                        if (result is Vector2 size && IsValidPositiveSize(size.x, size.y))
                        {
                            return new ViewportInfo(size.x, size.y, "GameView.GetSizeOfMainGameView");
                        }
                    }
                }
            }
            catch { }

            // 3. Active Canvas.pixelRect
            try
            {
#if UNITY_2023_1_OR_NEWER
                Canvas[] canvases = UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
                Canvas[] canvases = UnityEngine.Object.FindObjectsOfType<Canvas>();
#endif
                if (canvases != null)
                {
                    Canvas fallbackCanvas = null;
                    for (int i = 0; i < canvases.Length; i++)
                    {
                        Canvas c = canvases[i];
                        if (c == null || !c.isActiveAndEnabled) continue;
                        Rect pr = SafeGet(() => c.pixelRect);
                        if (!IsValidPositiveSize(pr.width, pr.height)) continue;

                        if (SafeGet(() => c.isRootCanvas))
                        {
                            string cName = SafeGet(() => c.name, "Canvas");
                            return new ViewportInfo(pr.width, pr.height, $"Canvas.pixelRect ({cName})");
                        }

                        if (fallbackCanvas == null)
                        {
                            fallbackCanvas = c;
                        }
                    }

                    if (fallbackCanvas != null)
                    {
                        Rect pr = fallbackCanvas.pixelRect;
                        string cName = SafeGet(() => fallbackCanvas.name, "Canvas");
                        return new ViewportInfo(pr.width, pr.height, $"Canvas.pixelRect ({cName})");
                    }
                }
            }
            catch { }

            // 4. ResolveTargetCamera() pixel dimensions
            try
            {
                Camera cam = ResolveTargetCamera();
                if (cam != null)
                {
                    int w = SafeGet(() => cam.pixelWidth);
                    int h = SafeGet(() => cam.pixelHeight);
                    if (w > 0 && h > 0)
                    {
                        string camName = SafeGet(() => cam.name, "Camera");
                        return new ViewportInfo(w, h, $"Camera ({camName})");
                    }
                }
            }
            catch { }

            // 5. Last resort: Screen.width / Screen.height
            try
            {
                int w = Screen.width;
                int h = Screen.height;
                if (w > 0 && h > 0)
                {
                    return new ViewportInfo(w, h, "Screen");
                }
            }
            catch { }

            return new ViewportInfo(0f, 0f, "unresolved");
        }

        private static bool IsValidPositiveSize(float width, float height)
        {
            return width > 0f && height > 0f &&
                   !float.IsNaN(width) && !float.IsInfinity(width) &&
                   !float.IsNaN(height) && !float.IsInfinity(height);
        }

        private static TargetProjectionInfo ProjectTargetForHitTest(GameObject target, ViewportInfo viewport)
        {
            var info = new TargetProjectionInfo();

            if (!SafeGet(() => target.activeInHierarchy))
            {
                info.DiagnosticReasons.Add("target GameObject is inactive in hierarchy");
            }

            RectTransform rt = target.transform as RectTransform;
            if (rt != null)
            {
                info.IsRectTransform = true;
                Canvas enclosingCanvas = FindEnclosingCanvas(rt);
                Camera projCam = null;
                string cameraDesc = "none";
                string canvasDesc = "none";

                if (enclosingCanvas != null)
                {
                    string canvasName = SafeGet(() => enclosingCanvas.name, "Canvas");
                    RenderMode renderMode = SafeGet(() => enclosingCanvas.renderMode, RenderMode.ScreenSpaceOverlay);
                    canvasDesc = $"\"{canvasName}\", mode: {renderMode}";

                    if (renderMode == RenderMode.ScreenSpaceOverlay)
                    {
                        projCam = null;
                        cameraDesc = "none (ScreenSpaceOverlay)";
                    }
                    else
                    {
                        Camera worldCam = SafeGet(() => enclosingCanvas.worldCamera);
                        if (worldCam != null)
                        {
                            projCam = worldCam;
                            cameraDesc = $"\"{SafeGet(() => worldCam.name, "Camera")}\" (canvas.worldCamera)";
                        }
                        else
                        {
                            projCam = ResolveTargetCamera();
                            cameraDesc = projCam != null
                                ? $"\"{SafeGet(() => projCam.name, "Camera")}\" (fallback ResolveTargetCamera)"
                                : "none";
                            if (projCam == null)
                            {
                                info.DiagnosticReasons.Add($"canvas mode is {renderMode} but no worldCamera or fallback Camera was found");
                            }
                        }
                    }

                    if (!SafeGet(() => enclosingCanvas.isActiveAndEnabled))
                    {
                        info.DiagnosticReasons.Add($"enclosing Canvas \"{canvasName}\" is disabled");
                    }
                }
                else
                {
                    projCam = ResolveTargetCamera();
                    cameraDesc = projCam != null
                        ? $"\"{SafeGet(() => projCam.name, "Camera")}\" (fallback ResolveTargetCamera)"
                        : "none";
                    info.DiagnosticReasons.Add("no enclosing Canvas found on target or ancestors");
                }

                Rect r = SafeGet(() => rt.rect);
                if (r.width <= 0f || r.height <= 0f)
                {
                    info.DiagnosticReasons.Add(FormattableString.Invariant($"RectTransform has zero/empty size ({r.width:F1}x{r.height:F1})"));
                }

                Vector3 worldCenter;
                try
                {
                    Vector3[] corners = new Vector3[4];
                    rt.GetWorldCorners(corners);
                    worldCenter = (corners[0] + corners[2]) * 0.5f;
                }
                catch
                {
                    try
                    {
                        Vector3 localCenter = new Vector3(r.x + r.width * 0.5f, r.y + r.height * 0.5f, 0f);
                        worldCenter = rt.TransformPoint(localCenter);
                    }
                    catch
                    {
                        worldCenter = SafeGet(() => rt.position);
                    }
                }

                Vector2 screenPos;
                try
                {
                    screenPos = RectTransformUtility.WorldToScreenPoint(projCam, worldCenter);
                }
                catch (Exception ex)
                {
                    info.DiagnosticReasons.Add($"RectTransformUtility.WorldToScreenPoint failed: {ex.Message}");
                    return info;
                }

                if (float.IsNaN(screenPos.x) || float.IsInfinity(screenPos.x) ||
                    float.IsNaN(screenPos.y) || float.IsInfinity(screenPos.y))
                {
                    info.DiagnosticReasons.Add("projected screen position is NaN or Infinity");
                    return info;
                }

                if (viewport.IsValid && (screenPos.x < 0f || screenPos.x > viewport.Width || screenPos.y < 0f || screenPos.y > viewport.Height))
                {
                    info.DiagnosticReasons.Add(FormattableString.Invariant(
                        $"projected screen point ({screenPos.x:F1}, {screenPos.y:F1}) is outside viewport ({viewport.Width:F0}x{viewport.Height:F0})"));
                }

                info.HasProjection = true;
                info.UguiScreenPos = screenPos;
                info.UiToolkitTopLeftPos = viewport.IsValid
                    ? new Vector2(screenPos.x, viewport.Height - screenPos.y)
                    : screenPos;
                info.ProjectionSummary = FormattableString.Invariant(
                    $"Target Projection: RectTransform worldCenter=({worldCenter.x:F1}, {worldCenter.y:F1}, {worldCenter.z:F1}) -> screen=({screenPos.x:F1}, {screenPos.y:F1}) (canvas: {canvasDesc}, camera: {cameraDesc})");
                return info;
            }

            UIDocument doc = SafeGet(() => target.GetComponent<UIDocument>());
            if (doc != null)
            {
                info.IsUIDocument = true;
                VisualElement root = SafeGet(() => doc.rootVisualElement);
                if (root == null)
                {
                    info.DiagnosticReasons.Add("UIDocument.rootVisualElement is null");
                    return info;
                }

                if (!SafeGet(() => doc.isActiveAndEnabled))
                {
                    info.DiagnosticReasons.Add("UIDocument component is disabled or inactive");
                }

                Rect wb = SafeGet(() => root.worldBound);
                if (float.IsNaN(wb.x) || float.IsNaN(wb.y) || float.IsNaN(wb.width) || float.IsNaN(wb.height))
                {
                    info.DiagnosticReasons.Add("UIDocument rootVisualElement.worldBound contains NaN");
                    return info;
                }

                if (wb.width <= 0f || wb.height <= 0f)
                {
                    info.DiagnosticReasons.Add(FormattableString.Invariant($"UIDocument rootVisualElement has zero/empty worldBound ({wb.width:F1}x{wb.height:F1})"));
                }

                Vector2 panelCenter = new Vector2(wb.x + wb.width * 0.5f, wb.y + wb.height * 0.5f);
                Vector2 topLeftScreenPos = panelCenter;
                IPanel panel = SafeGet(() => root.panel);
                if (panel != null && viewport.IsValid)
                {
                    Rect panelLayout = SafeGet(() => panel.visualTree != null ? panel.visualTree.layout : default);
                    if (IsValidPositiveSize(panelLayout.width, panelLayout.height))
                    {
                        topLeftScreenPos = new Vector2(
                            (panelCenter.x / panelLayout.width) * viewport.Width,
                            (panelCenter.y / panelLayout.height) * viewport.Height);
                    }
                }
                else if (panel == null)
                {
                    info.DiagnosticReasons.Add("UIDocument rootVisualElement.panel is null");
                }

                info.HasProjection = true;
                info.UiToolkitTopLeftPos = topLeftScreenPos;
                info.UguiScreenPos = viewport.IsValid
                    ? new Vector2(topLeftScreenPos.x, viewport.Height - topLeftScreenPos.y)
                    : topLeftScreenPos;
                info.ProjectionSummary = FormattableString.Invariant(
                    $"Target Projection: UIDocument worldBound.center=({panelCenter.x:F1}, {panelCenter.y:F1}) -> top-left screen=({topLeftScreenPos.x:F1}, {topLeftScreenPos.y:F1})");
                return info;
            }

            info.DiagnosticReasons.Add("target has no RectTransform or UIDocument component");
            return info;
        }

        private static Canvas FindEnclosingCanvas(Transform start)
        {
            var visited = new HashSet<Transform>(ReferenceIdentityComparer<Transform>.Instance);
            Transform cur = start;
            while (cur != null && visited.Add(cur))
            {
                GameObject go = SafeGet(() => cur.gameObject);
                if (go != null)
                {
                    Canvas canvas = SafeGet(() => go.GetComponent<Canvas>());
                    if (canvas != null)
                    {
                        return canvas;
                    }
                }
                cur = SafeGet(() => cur.parent);
            }
            return null;
        }

        private static void AppendTargetStatusSection(
            StringBuilder sb,
            GameObject target,
            TargetProjectionInfo projection,
            ViewportInfo viewport,
            List<UguiHitInfo> uguiHits,
            List<UiToolkitHitInfo> uiToolkitHits,
            int activeRaycasterCount,
            UguiReflectionCache ugui)
        {
            if (projection.IsRectTransform)
            {
                int exactIndex = -1;
                int descendantIndex = -1;
                for (int i = 0; i < uguiHits.Count; i++)
                {
                    GameObject hitGo = uguiHits[i].GameObject;
                    if (hitGo == null) continue;
                    if (hitGo == target)
                    {
                        if (exactIndex < 0) exactIndex = i;
                    }
                    else if (IsDescendantOf(hitGo.transform, target.transform))
                    {
                        if (descendantIndex < 0) descendantIndex = i;
                    }
                }

                if (exactIndex == 0)
                {
                    sb.AppendLine($"Target Status: TOP HIT (rank #1 of {uguiHits.Count} uGUI hit(s))");
                    if (!uguiHits[0].EffectiveInteractable)
                    {
                        string cgSource = FormatNonInteractableCanvasGroupSource(uguiHits[0]);
                        sb.AppendLine($"Warning: target is hit first, but a CanvasGroup ({cgSource}) has interactable=false.");
                    }
                    else if (uguiHits[0].HasSelectable && !uguiHits[0].SelectableInteractable)
                    {
                        sb.AppendLine($"Warning: target is hit first, but {uguiHits[0].SelectableTypeName}.interactable is false.");
                    }
                    AppendCrossSystemUiToolkitNote(sb, uiToolkitHits);
                    return;
                }

                if (descendantIndex == 0)
                {
                    UguiHitInfo childHit = uguiHits[0];
                    string extra = exactIndex > 0 ? $" (target itself at rank #{exactIndex + 1})" : string.Empty;
                    sb.AppendLine($"Target Status: HIT (top hit is descendant \"{childHit.Path}\"{extra})");
                    if (!childHit.EffectiveInteractable)
                    {
                        string cgSource = FormatNonInteractableCanvasGroupSource(childHit);
                        sb.AppendLine($"Warning: hit descendant is under a CanvasGroup ({cgSource}) with interactable=false.");
                    }
                    else if (childHit.HasSelectable && !childHit.SelectableInteractable)
                    {
                        sb.AppendLine($"Warning: hit descendant {childHit.SelectableTypeName}.interactable is false.");
                    }
                    else if (!string.IsNullOrEmpty(childHit.InteractiveAncestorPath) && !childHit.InteractiveAncestorEnabled)
                    {
                        sb.AppendLine($"Warning: hit descendant bubbles to {childHit.InteractiveAncestorTypeName} on \"{childHit.InteractiveAncestorPath}\", which has interactable=false.");
                    }
                    else if (exactIndex > 0 && uguiHits[exactIndex].HasSelectable && !uguiHits[exactIndex].SelectableInteractable)
                    {
                        sb.AppendLine($"Warning: target {uguiHits[exactIndex].SelectableTypeName}.interactable is false.");
                    }
                    AppendCrossSystemUiToolkitNote(sb, uiToolkitHits);
                    return;
                }

                int bestIndex = -1;
                if (exactIndex >= 0 && descendantIndex >= 0) bestIndex = Math.Min(exactIndex, descendantIndex);
                else if (exactIndex >= 0) bestIndex = exactIndex;
                else if (descendantIndex >= 0) bestIndex = descendantIndex;

                if (bestIndex > 0)
                {
                    UguiHitInfo front = uguiHits[0];
                    string blockerFlag = front.IsNonInteractiveBlocker ? " [NON-INTERACTIVE BLOCKER]" : string.Empty;
                    sb.AppendLine($"Target Status: OCCLUDED by \"{front.Path}\"{blockerFlag} (front rank #1, target rank #{bestIndex + 1} of {uguiHits.Count} uGUI hit(s))");
                    if (projection.DiagnosticReasons.Count > 0)
                    {
                        sb.AppendLine($"Notes: {string.Join("; ", projection.DiagnosticReasons)}");
                    }
                    return;
                }

                // Target missed completely in uGUI hits
                var reasons = new List<string>(projection.DiagnosticReasons);
                if (!ugui.IsAvailable)
                {
                    reasons.Add("UnityEngine.UI / GraphicRaycaster assembly is not loaded");
                }
                else
                {
                    if (activeRaycasterCount == 0)
                    {
                        reasons.Add("no active and enabled GraphicRaycaster found");
                    }

                    Canvas enclosingCanvas = FindEnclosingCanvas(target.transform);
                    if (enclosingCanvas != null && enclosingCanvas.gameObject != null)
                    {
                        Component raycaster = FindComponentOfType(enclosingCanvas.gameObject, ugui.GraphicRaycasterType);
                        if (raycaster == null)
                        {
                            reasons.Add($"enclosing Canvas \"{SafeGet(() => enclosingCanvas.name, "Canvas")}\" has no GraphicRaycaster");
                        }
                        else if (raycaster is Behaviour b && !SafeGet(() => b.isActiveAndEnabled))
                        {
                            reasons.Add($"GraphicRaycaster on Canvas \"{SafeGet(() => enclosingCanvas.name, "Canvas")}\" is disabled");
                        }
                    }

                    InspectGraphicAndCanvasGroupReasons(target, ugui, reasons);
                }

                if (uguiHits.Count > 0)
                {
                    reasons.Add($"point hit \"{uguiHits[0].Path}\" instead");
                }

                sb.AppendLine("Target Status: MISSED");
                if (reasons.Count > 0)
                {
                    sb.AppendLine($"Reasons: {string.Join("; ", reasons)}");
                }
                return;
            }

            if (projection.IsUIDocument)
            {
                UIDocument doc = SafeGet(() => target.GetComponent<UIDocument>());
                VisualElement root = doc != null ? SafeGet(() => doc.rootVisualElement) : null;
                if (root == null)
                {
                    sb.AppendLine("Target Status: MISSED");
                    if (projection.DiagnosticReasons.Count > 0)
                    {
                        sb.AppendLine($"Reasons: {string.Join("; ", projection.DiagnosticReasons)}");
                    }
                    return;
                }

                int matchIndex = -1;
                for (int i = 0; i < uiToolkitHits.Count; i++)
                {
                    if (IsVisualElementEqualOrDescendant(uiToolkitHits[i].Element, root))
                    {
                        matchIndex = i;
                        break;
                    }
                }

                if (matchIndex == 0)
                {
                    sb.AppendLine($"Target Status: TOP HIT (rank #1 of {uiToolkitHits.Count} UI Toolkit hit(s))");
                }
                else if (matchIndex > 0)
                {
                    UiToolkitHitInfo front = uiToolkitHits[0];
                    string frontDesc = FormatUiToolkitElementLabel(front);
                    sb.AppendLine($"Target Status: OCCLUDED by {frontDesc} (front rank #1, target rank #{matchIndex + 1} of {uiToolkitHits.Count} UI Toolkit hit(s))");
                }
                else
                {
                    var reasons = new List<string>(projection.DiagnosticReasons);
                    if (root.pickingMode == PickingMode.Ignore && root.childCount == 0)
                    {
                        reasons.Add("rootVisualElement has pickingMode=Ignore");
                    }
                    if (!root.visible)
                    {
                        reasons.Add("rootVisualElement is not visible");
                    }
                    if (!root.enabledInHierarchy)
                    {
                        reasons.Add("rootVisualElement is disabled in hierarchy");
                    }
                    sb.AppendLine("Target Status: MISSED");
                    if (reasons.Count > 0)
                    {
                        sb.AppendLine($"Reasons: {string.Join("; ", reasons)}");
                    }
                }
            }
        }

        private static void AppendCrossSystemUiToolkitNote(StringBuilder sb, List<UiToolkitHitInfo> uiToolkitHits)
        {
            if (uiToolkitHits != null && uiToolkitHits.Count > 0)
            {
                sb.AppendLine($"Note: UI Toolkit also hit {uiToolkitHits.Count} element(s) at this point (see UI Toolkit Hits below).");
            }
        }

        private static void InspectGraphicAndCanvasGroupReasons(GameObject target, UguiReflectionCache ugui, List<string> reasons)
        {
            Component graphic = ugui.GraphicType != null ? FindComponentOfType(target, ugui.GraphicType) : null;
            if (graphic == null)
            {
                reasons.Add("target has no Graphic component (raycasts require a Graphic with raycastTarget=true)");
            }
            else if (ugui.GraphicRaycastTargetProp != null)
            {
                bool rtEnabled = SafeGet(() => (bool)ugui.GraphicRaycastTargetProp.GetValue(graphic, null));
                if (!rtEnabled)
                {
                    reasons.Add($"{graphic.GetType().Name}.raycastTarget is false");
                }
            }

            List<CanvasGroupStatus> groups = CollectCanvasGroupChain(target.transform, out bool blocksRaycasts, out bool interactable);
            if (!blocksRaycasts)
            {
                for (int i = 0; i < groups.Count; i++)
                {
                    if (!groups[i].BlocksRaycasts)
                    {
                        reasons.Add($"CanvasGroup on \"{groups[i].Path}\" has blocksRaycasts=false");
                        break;
                    }
                }
            }
            if (!interactable)
            {
                for (int i = 0; i < groups.Count; i++)
                {
                    if (!groups[i].Interactable)
                    {
                        reasons.Add($"CanvasGroup on \"{groups[i].Path}\" has interactable=false");
                        break;
                    }
                }
            }
        }

        private static bool IsDescendantOf(Transform candidate, Transform ancestor)
        {
            if (candidate == null || ancestor == null) return false;
            var visited = new HashSet<Transform>(ReferenceIdentityComparer<Transform>.Instance);
            Transform cur = SafeGet(() => candidate.parent);
            while (cur != null && visited.Add(cur))
            {
                if (ReferenceEquals(cur, ancestor)) return true;
                cur = SafeGet(() => cur.parent);
            }
            return false;
        }

        private static bool IsVisualElementEqualOrDescendant(VisualElement candidate, VisualElement ancestor)
        {
            if (candidate == null || ancestor == null) return false;
            var visited = new HashSet<VisualElement>(ReferenceIdentityComparer<VisualElement>.Instance);
            VisualElement cur = candidate;
            while (cur != null && visited.Add(cur))
            {
                if (ReferenceEquals(cur, ancestor)) return true;
                cur = SafeGet(() => cur.parent);
            }
            return false;
        }

        #region uGUI Raycasting (via Reflection)

        private static UguiReflectionCache GetUguiReflectionCache()
        {
            lock (s_UguiCacheLock)
            {
                if (s_UguiCache != null)
                {
                    return s_UguiCache;
                }

                s_UguiCache = BuildUguiReflectionCache();
                return s_UguiCache;
            }
        }

        private static UguiReflectionCache BuildUguiReflectionCache()
        {
            var cache = new UguiReflectionCache();

            Type graphicRaycasterType = FindTypeAcrossLoadedAssemblies("UnityEngine.UI.GraphicRaycaster");
            Type pointerEventDataType = FindTypeAcrossLoadedAssemblies("UnityEngine.EventSystems.PointerEventData");
            Type raycastResultType = FindTypeAcrossLoadedAssemblies("UnityEngine.EventSystems.RaycastResult");
            Type eventSystemType = FindTypeAcrossLoadedAssemblies("UnityEngine.EventSystems.EventSystem");

            if (graphicRaycasterType == null || pointerEventDataType == null || raycastResultType == null)
            {
                return cache;
            }

            Type listType = typeof(List<>).MakeGenericType(raycastResultType);
            MethodInfo raycastMethod = graphicRaycasterType.GetMethod(
                "Raycast",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new[] { pointerEventDataType, listType },
                null);

            ConstructorInfo pointerCtor = eventSystemType != null
                ? pointerEventDataType.GetConstructor(new[] { eventSystemType })
                : null;

            MemberInfo positionMember = FindInstanceMember(pointerEventDataType, "position");
            if (raycastMethod == null || pointerCtor == null || positionMember == null)
            {
                return cache;
            }

            cache.GraphicRaycasterType = graphicRaycasterType;
            cache.RaycastMethod = raycastMethod;
            cache.ModuleEventCameraProp = ResolveModuleProperty(graphicRaycasterType, "eventCamera", typeof(Camera));
            cache.ModuleSortOrderPriorityProp = ResolveModuleProperty(graphicRaycasterType, "sortOrderPriority", typeof(int));
            cache.ModuleRenderOrderPriorityProp = ResolveModuleProperty(graphicRaycasterType, "renderOrderPriority", typeof(int));
            cache.ModuleRootRaycasterProp = graphicRaycasterType.GetProperty("rootRaycaster", BindingFlags.Public | BindingFlags.Instance);
            cache.EventSystemType = eventSystemType;
            cache.EventSystemCurrentProp = eventSystemType != null
                ? eventSystemType.GetProperty("current", BindingFlags.Public | BindingFlags.Static)
                : null;
            cache.PointerEventDataType = pointerEventDataType;
            cache.PointerEventDataCtor = pointerCtor;
            cache.PointerEventDataPositionMember = positionMember;
            cache.RaycastResultType = raycastResultType;
            cache.RaycastResultGameObjectMember = FindInstanceMember(raycastResultType, "gameObject");
            cache.RaycastResultModuleMember = FindInstanceMember(raycastResultType, "module");
            cache.RaycastResultDistanceMember = FindInstanceMember(raycastResultType, "distance");
            cache.RaycastResultIndexMember = FindInstanceMember(raycastResultType, "index");
            cache.RaycastResultDepthMember = FindInstanceMember(raycastResultType, "depth");
            cache.RaycastResultSortingLayerMember = FindInstanceMember(raycastResultType, "sortingLayer");
            cache.RaycastResultSortingOrderMember = FindInstanceMember(raycastResultType, "sortingOrder");

            cache.GraphicType = FindTypeAcrossLoadedAssemblies("UnityEngine.UI.Graphic");
            if (cache.GraphicType != null)
            {
                cache.GraphicRaycastTargetProp = cache.GraphicType.GetProperty("raycastTarget", BindingFlags.Public | BindingFlags.Instance);
            }

            cache.SelectableType = FindTypeAcrossLoadedAssemblies("UnityEngine.UI.Selectable");
            if (cache.SelectableType != null)
            {
                cache.SelectableInteractableProp = cache.SelectableType.GetProperty("interactable", BindingFlags.Public | BindingFlags.Instance);
            }

            cache.IPointerClickHandlerType = FindTypeAcrossLoadedAssemblies("UnityEngine.EventSystems.IPointerClickHandler");
            cache.IsAvailable = true;
            return cache;
        }

        private static Type FindTypeAcrossLoadedAssemblies(string fullTypeName)
        {
            IReadOnlyList<Assembly> assemblies = UnityRuntimeCompat.GetLoadedAssemblies();
            if (assemblies == null) return null;

            for (int i = 0; i < assemblies.Count; i++)
            {
                Assembly asm = assemblies[i];
                if (asm == null) continue;
                try
                {
                    Type found = asm.GetType(fullTypeName, throwOnError: false);
                    if (found != null)
                    {
                        return found;
                    }
                }
                catch { }
            }

            return null;
        }

        private static MemberInfo FindInstanceMember(Type type, string name)
        {
            if (type == null || string.IsNullOrEmpty(name)) return null;
            PropertyInfo prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (prop != null) return prop;
            return type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
        }

        private static object GetMemberValue(MemberInfo member, object instance)
        {
            if (member == null || instance == null) return null;
            if (member is PropertyInfo prop) return prop.GetValue(instance, null);
            if (member is FieldInfo field) return field.GetValue(instance);
            return null;
        }

        private static void SetMemberValue(MemberInfo member, object instance, object value)
        {
            if (member == null || instance == null) return;
            if (member is PropertyInfo prop) prop.SetValue(instance, value, null);
            else if (member is FieldInfo field) field.SetValue(instance, value);
        }

        private static UnityEngine.Object[] FindActiveObjectsByType(Type type)
        {
            if (type == null) return Array.Empty<UnityEngine.Object>();
#if UNITY_2023_1_OR_NEWER
            return UnityEngine.Object.FindObjectsByType(type, FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
            return UnityEngine.Object.FindObjectsOfType(type);
#endif
        }

        private static Component FindComponentOfType(GameObject go, Type type)
        {
            if (go == null || type == null) return null;
            Component[] comps = SafeGet(() => go.GetComponents<Component>());
            if (comps == null) return null;
            for (int i = 0; i < comps.Length; i++)
            {
                Component c = comps[i];
                if (c != null && type.IsAssignableFrom(c.GetType()))
                {
                    return c;
                }
            }
            return null;
        }

        private static List<UguiHitInfo> PerformUguiRaycast(
            UguiReflectionCache cache,
            Vector2 screenPos,
            out bool hasEventSystem,
            out string eventSystemName,
            out int activeRaycasterCount,
            out string error)
        {
            var hits = new List<UguiHitInfo>();
            hasEventSystem = false;
            eventSystemName = null;
            activeRaycasterCount = 0;
            error = null;

            if (!cache.IsAvailable)
            {
                return hits;
            }

            try
            {
                object eventSystem = null;
                if (cache.EventSystemCurrentProp != null)
                {
                    try { eventSystem = cache.EventSystemCurrentProp.GetValue(null, null); } catch { }
                }

                if (eventSystem is UnityEngine.Object esObj && esObj != null)
                {
                    hasEventSystem = true;
                    eventSystemName = SafeGet(() => esObj.name, "EventSystem");
                }
                else if (eventSystem != null && !(eventSystem is UnityEngine.Object))
                {
                    hasEventSystem = true;
                    eventSystemName = eventSystem.GetType().Name;
                }
                else
                {
                    eventSystem = null;
                }

                object pointerEventData = cache.PointerEventDataCtor.Invoke(new object[] { eventSystem });
                SetMemberValue(cache.PointerEventDataPositionMember, pointerEventData, screenPos);

                UnityEngine.Object[] raycasters = FindActiveObjectsByType(cache.GraphicRaycasterType);
                if (raycasters == null || raycasters.Length == 0)
                {
                    return hits;
                }

                Type listType = typeof(List<>).MakeGenericType(cache.RaycastResultType);
                IList resultsList = (IList)Activator.CreateInstance(listType);
                var invokeArgs = new object[] { pointerEventData, resultsList };
                float accumulatedIndexOffset = 0f;

                for (int i = 0; i < raycasters.Length; i++)
                {
                    UnityEngine.Object rcObj = raycasters[i];
                    if (rcObj == null) continue;
                    if (rcObj is Behaviour behaviour && !SafeGet(() => behaviour.isActiveAndEnabled))
                    {
                        continue;
                    }

                    activeRaycasterCount++;
                    resultsList.Clear();

                    try
                    {
                        cache.RaycastMethod.Invoke(rcObj, invokeArgs);
                    }
                    catch
                    {
                        continue;
                    }

                    for (int r = 0; r < resultsList.Count; r++)
                    {
                        object rawResult = resultsList[r];
                        if (rawResult == null) continue;

                        GameObject hitGo = GetMemberValue(cache.RaycastResultGameObjectMember, rawResult) as GameObject;
                        if (hitGo == null) continue;

                        object rawModuleObj = GetMemberValue(cache.RaycastResultModuleMember, rawResult);
                        object moduleObj = rawModuleObj ?? rcObj;
                        string moduleName = moduleObj is Component mc && mc.gameObject != null
                            ? SafeGet(() => mc.gameObject.name, mc.GetType().Name)
                            : moduleObj is UnityEngine.Object mo && mo != null
                                ? SafeGet(() => mo.name, mo.GetType().Name)
                                : moduleObj?.GetType().Name;

                        ReadRaycasterModulePriorities(
                            cache,
                            moduleObj,
                            out bool hasEventCamera,
                            out float eventCameraDepth,
                            out int sortOrderPriority,
                            out int renderOrderPriority,
                            out object rootRaycaster);

                        object raycasterKey = rootRaycaster ?? moduleObj;
                        float distance = ReadFloatMember(cache.RaycastResultDistanceMember, rawResult);
                        float rawIndex = ReadFloatMember(cache.RaycastResultIndexMember, rawResult);
                        float globalIndex = accumulatedIndexOffset + (rawIndex > 0f ? rawIndex : r);
                        int depth = ReadIntMember(cache.RaycastResultDepthMember, rawResult);
                        int sortingLayer = ReadIntMember(cache.RaycastResultSortingLayerMember, rawResult);
                        int sortingOrder = ReadIntMember(cache.RaycastResultSortingOrderMember, rawResult);
                        int sortingLayerValue = SafeGet(() => SortingLayer.GetLayerValueFromID(sortingLayer), sortingLayer);

                        hits.Add(BuildUguiHitInfo(
                            hitGo,
                            moduleObj,
                            raycasterKey,
                            moduleName,
                            hasEventCamera,
                            eventCameraDepth,
                            sortOrderPriority,
                            renderOrderPriority,
                            distance,
                            globalIndex,
                            depth,
                            sortingLayer,
                            sortingLayerValue,
                            sortingOrder,
                            cache));
                    }

                    accumulatedIndexOffset += resultsList.Count;
                }

                // Sort front-to-back matching Unity's EventSystem.RaycastComparer
                hits.Sort(CompareUguiHitsFrontToBack);

                // Flag non-interactive blockers occluding any interactive control beneath them
                bool hasInteractiveBehind = false;
                for (int i = hits.Count - 1; i >= 0; i--)
                {
                    if (!hits[i].IsInteractive && hasInteractiveBehind)
                    {
                        hits[i].IsNonInteractiveBlocker = true;
                    }
                    if (hits[i].IsInteractive)
                    {
                        hasInteractiveBehind = true;
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            return hits;
        }

        private static PropertyInfo ResolveModuleProperty(Type type, string name, Type expectedType)
        {
            if (type == null) return null;
            try
            {
                PropertyInfo prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                if (prop != null && expectedType.IsAssignableFrom(prop.PropertyType))
                {
                    return prop;
                }
            }
            catch { }
            return null;
        }

        private static RaycasterModuleProps GetRaycasterModuleProps(UguiReflectionCache cache, Type moduleType)
        {
            if (moduleType == null) return null;
            if (cache.GraphicRaycasterType != null && cache.GraphicRaycasterType.IsAssignableFrom(moduleType))
            {
                lock (cache.ModulePropsByType)
                {
                    if (!cache.ModulePropsByType.TryGetValue(moduleType, out RaycasterModuleProps cached))
                    {
                        cached = new RaycasterModuleProps
                        {
                            EventCameraProp = cache.ModuleEventCameraProp,
                            SortOrderPriorityProp = cache.ModuleSortOrderPriorityProp,
                            RenderOrderPriorityProp = cache.ModuleRenderOrderPriorityProp,
                            RootRaycasterProp = cache.ModuleRootRaycasterProp
                        };
                        cache.ModulePropsByType[moduleType] = cached;
                    }
                    return cached;
                }
            }

            lock (cache.ModulePropsByType)
            {
                if (!cache.ModulePropsByType.TryGetValue(moduleType, out RaycasterModuleProps cached))
                {
                    cached = new RaycasterModuleProps
                    {
                        EventCameraProp = ResolveModuleProperty(moduleType, "eventCamera", typeof(Camera)),
                        SortOrderPriorityProp = ResolveModuleProperty(moduleType, "sortOrderPriority", typeof(int)),
                        RenderOrderPriorityProp = ResolveModuleProperty(moduleType, "renderOrderPriority", typeof(int)),
                        RootRaycasterProp = moduleType.GetProperty("rootRaycaster", BindingFlags.Public | BindingFlags.Instance)
                    };
                    cache.ModulePropsByType[moduleType] = cached;
                }
                return cached;
            }
        }

        private static void ReadRaycasterModulePriorities(
            UguiReflectionCache cache,
            object moduleObj,
            out bool hasEventCamera,
            out float eventCameraDepth,
            out int sortOrderPriority,
            out int renderOrderPriority,
            out object rootRaycaster)
        {
            hasEventCamera = false;
            eventCameraDepth = 0f;
            sortOrderPriority = int.MinValue;
            renderOrderPriority = int.MinValue;
            rootRaycaster = null;

            if (moduleObj == null) return;
            RaycasterModuleProps props = GetRaycasterModuleProps(cache, moduleObj.GetType());
            if (props == null) return;

            if (props.EventCameraProp != null)
            {
                Camera eventCam = SafeGet(() => props.EventCameraProp.GetValue(moduleObj, null) as Camera);
                if (eventCam != null)
                {
                    hasEventCamera = true;
                    eventCameraDepth = SafeGet(() => eventCam.depth);
                }
            }

            if (props.SortOrderPriorityProp != null)
            {
                sortOrderPriority = SafeGet(() => (int)props.SortOrderPriorityProp.GetValue(moduleObj, null), int.MinValue);
            }

            if (props.RenderOrderPriorityProp != null)
            {
                renderOrderPriority = SafeGet(() => (int)props.RenderOrderPriorityProp.GetValue(moduleObj, null), int.MinValue);
            }

            if (props.RootRaycasterProp != null)
            {
                rootRaycaster = SafeGet(() => props.RootRaycasterProp.GetValue(moduleObj, null));
            }
        }

        private static string FormatNonInteractableCanvasGroupSource(UguiHitInfo hit)
        {
            if (hit.CanvasGroups != null)
            {
                for (int i = 0; i < hit.CanvasGroups.Count; i++)
                {
                    CanvasGroupStatus cg = hit.CanvasGroups[i];
                    if (!cg.Interactable)
                    {
                        return string.Equals(cg.Path, hit.Path, StringComparison.Ordinal)
                            ? "on target"
                            : $"on ancestor \"{cg.Path}\"";
                    }
                }
            }
            return "on target or ancestor";
        }

        private static int CompareUguiHitsFrontToBack(UguiHitInfo a, UguiHitInfo b)
        {
            if (!ReferenceEquals(a.ModuleObject, b.ModuleObject))
            {
                if (a.HasEventCamera && b.HasEventCamera && a.EventCameraDepth != b.EventCameraDepth)
                {
                    return b.EventCameraDepth.CompareTo(a.EventCameraDepth);
                }

                if (a.SortOrderPriority != b.SortOrderPriority)
                {
                    return b.SortOrderPriority.CompareTo(a.SortOrderPriority);
                }

                if (a.RenderOrderPriority != b.RenderOrderPriority)
                {
                    return b.RenderOrderPriority.CompareTo(a.RenderOrderPriority);
                }
            }

            int cmp = b.SortingLayerValue.CompareTo(a.SortingLayerValue);
            if (cmp != 0) return cmp;

            cmp = b.SortingOrder.CompareTo(a.SortingOrder);
            if (cmp != 0) return cmp;

            if (a.Depth != b.Depth && ReferenceEquals(a.RaycasterKey, b.RaycasterKey))
            {
                return b.Depth.CompareTo(a.Depth);
            }

            cmp = a.Distance.CompareTo(b.Distance);
            if (cmp != 0) return cmp;

            return a.Index.CompareTo(b.Index);
        }

        private static float ReadFloatMember(MemberInfo member, object instance)
        {
            object val = GetMemberValue(member, instance);
            if (val is float f) return f;
            if (val is double d) return (float)d;
            if (val is int i) return i;
            return 0f;
        }

        private static UguiHitInfo BuildUguiHitInfo(
            GameObject go,
            object moduleObj,
            object raycasterKey,
            string moduleName,
            bool hasEventCamera,
            float eventCameraDepth,
            int sortOrderPriority,
            int renderOrderPriority,
            float distance,
            float index,
            int depth,
            int sortingLayer,
            int sortingLayerValue,
            int sortingOrder,
            UguiReflectionCache cache)
        {
            var hit = new UguiHitInfo
            {
                GameObject = go,
                Path = GetHierarchyPath(go.transform),
                ModuleObject = moduleObj,
                RaycasterKey = raycasterKey,
                ModuleName = moduleName,
                HasEventCamera = hasEventCamera,
                EventCameraDepth = eventCameraDepth,
                SortOrderPriority = sortOrderPriority,
                RenderOrderPriority = renderOrderPriority,
                Distance = distance,
                Index = index,
                Depth = depth,
                SortingLayer = sortingLayer,
                SortingLayerValue = sortingLayerValue,
                SortingOrder = sortingOrder
            };

            Component[] comps = SafeGet(() => go.GetComponents<Component>());
            if (comps != null)
            {
                for (int i = 0; i < comps.Length; i++)
                {
                    Component comp = comps[i];
                    if (comp == null) continue;
                    Type compType = comp.GetType();

                    if (!hit.HasGraphic && cache.GraphicType != null && cache.GraphicType.IsAssignableFrom(compType))
                    {
                        hit.HasGraphic = true;
                        hit.GraphicTypeName = compType.Name;
                        hit.RaycastTarget = cache.GraphicRaycastTargetProp != null &&
                                            SafeGet(() => (bool)cache.GraphicRaycastTargetProp.GetValue(comp, null));
                    }

                    bool isCompActive = !(comp is Behaviour b) || SafeGet(() => b.isActiveAndEnabled);

                    if (!hit.HasSelectable && isCompActive && cache.SelectableType != null && cache.SelectableType.IsAssignableFrom(compType))
                    {
                        hit.HasSelectable = true;
                        hit.SelectableTypeName = compType.Name;
                        hit.SelectableInteractable = cache.SelectableInteractableProp != null &&
                                                     SafeGet(() => (bool)cache.SelectableInteractableProp.GetValue(comp, null));
                    }

                    if (!hit.HasPointerClickHandler && isCompActive && cache.IPointerClickHandlerType != null && cache.IPointerClickHandlerType.IsAssignableFrom(compType))
                    {
                        hit.HasPointerClickHandler = true;
                    }
                }
            }

            hit.CanvasGroups = CollectCanvasGroupChain(go.transform, out bool effectiveBlocksRaycasts, out bool effectiveInteractable);
            hit.EffectiveBlocksRaycasts = effectiveBlocksRaycasts;
            hit.EffectiveInteractable = effectiveInteractable;

            if (hit.HasSelectable)
            {
                hit.IsInteractive = hit.SelectableInteractable && effectiveInteractable;
            }
            else if (hit.HasPointerClickHandler)
            {
                hit.IsInteractive = effectiveInteractable;
            }
            else
            {
                // In Unity's ExecuteEvents, clicks on a child Graphic bubble up to the nearest interactive ancestor
                CheckInteractiveAncestor(
                    go.transform,
                    cache,
                    out string ancestorPath,
                    out string ancestorTypeName,
                    out bool ancestorEnabled);

                hit.InteractiveAncestorPath = ancestorPath;
                hit.InteractiveAncestorTypeName = ancestorTypeName;
                hit.InteractiveAncestorEnabled = ancestorEnabled;
                hit.IsInteractive = !string.IsNullOrEmpty(ancestorPath) && ancestorEnabled && effectiveInteractable;
            }

            return hit;
        }

        private static void CheckInteractiveAncestor(
            Transform start,
            UguiReflectionCache cache,
            out string ancestorPath,
            out string ancestorTypeName,
            out bool ancestorEnabled)
        {
            ancestorPath = null;
            ancestorTypeName = null;
            ancestorEnabled = false;

            if (cache.SelectableType == null && cache.IPointerClickHandlerType == null)
            {
                return;
            }

            var visited = new HashSet<Transform>(ReferenceIdentityComparer<Transform>.Instance);
            Transform cur = SafeGet(() => start.parent);
            while (cur != null && visited.Add(cur))
            {
                GameObject go = SafeGet(() => cur.gameObject);
                if (go != null)
                {
                    Component[] comps = SafeGet(() => go.GetComponents<Component>());
                    if (comps != null)
                    {
                        bool foundSelectable = false;
                        bool selectableInteractable = false;
                        string selectableName = null;
                        bool foundClickHandler = false;
                        string clickHandlerName = null;

                        for (int i = 0; i < comps.Length; i++)
                        {
                            Component c = comps[i];
                            if (c == null) continue;
                            if (c is Behaviour b && !SafeGet(() => b.isActiveAndEnabled)) continue;
                            Type t = c.GetType();
                            if (!foundSelectable && cache.SelectableType != null && cache.SelectableType.IsAssignableFrom(t))
                            {
                                foundSelectable = true;
                                selectableName = t.Name;
                                selectableInteractable = cache.SelectableInteractableProp != null &&
                                                         SafeGet(() => (bool)cache.SelectableInteractableProp.GetValue(c, null));
                            }
                            if (!foundClickHandler && cache.IPointerClickHandlerType != null && cache.IPointerClickHandlerType.IsAssignableFrom(t))
                            {
                                foundClickHandler = true;
                                if (clickHandlerName == null) clickHandlerName = t.Name;
                            }
                        }

                        if (foundSelectable || foundClickHandler)
                        {
                            ancestorPath = GetHierarchyPath(cur);
                            ancestorTypeName = foundSelectable ? selectableName : clickHandlerName;
                            ancestorEnabled = !foundSelectable || selectableInteractable;
                            return;
                        }
                    }
                }

                cur = SafeGet(() => cur.parent);
            }
        }

        private static List<CanvasGroupStatus> CollectCanvasGroupChain(
            Transform start,
            out bool effectiveBlocksRaycasts,
            out bool effectiveInteractable)
        {
            var chain = new List<CanvasGroupStatus>();
            effectiveBlocksRaycasts = true;
            effectiveInteractable = true;

            var visited = new HashSet<Transform>(ReferenceIdentityComparer<Transform>.Instance);
            Transform cur = start;
            while (cur != null && visited.Add(cur))
            {
                GameObject go = SafeGet(() => cur.gameObject);
                if (go != null)
                {
                    CanvasGroup[] groups = SafeGet(() => go.GetComponents<CanvasGroup>());
                    bool stopWalking = false;
                    if (groups != null)
                    {
                        for (int i = 0; i < groups.Length; i++)
                        {
                            CanvasGroup cg = groups[i];
                            if (cg == null) continue;
                            bool blocks = SafeGet(() => cg.blocksRaycasts, true);
                            bool interact = SafeGet(() => cg.interactable, true);
                            bool ignoreParents = SafeGet(() => cg.ignoreParentGroups, false);

                            chain.Add(new CanvasGroupStatus
                            {
                                Path = GetHierarchyPath(cur),
                                BlocksRaycasts = blocks,
                                Interactable = interact,
                                IgnoreParentGroups = ignoreParents
                            });

                            if (!blocks) effectiveBlocksRaycasts = false;
                            if (!interact) effectiveInteractable = false;
                            if (ignoreParents) stopWalking = true;
                        }
                    }

                    if (stopWalking)
                    {
                        break;
                    }
                }

                cur = SafeGet(() => cur.parent);
            }

            return chain;
        }

        private static string FormatUguiHitLine(int rank, UguiHitInfo hit, int activeRaycasterCount)
        {
            var sb = new StringBuilder();
            sb.Append($"  #{rank} {hit.Path}");

            var badgeParts = new List<string>(2);
            if (hit.HasGraphic)
            {
                badgeParts.Add(hit.RaycastTarget
                    ? hit.GraphicTypeName
                    : $"{hit.GraphicTypeName} (raycastTarget=false)");
            }

            if (hit.HasSelectable)
            {
                badgeParts.Add(hit.SelectableInteractable
                    ? hit.SelectableTypeName
                    : $"{hit.SelectableTypeName} (interactable=false)");
            }
            else if (hit.HasPointerClickHandler)
            {
                badgeParts.Add("IPointerClickHandler");
            }

            if (badgeParts.Count > 0)
            {
                sb.Append($" [{string.Join(", ", badgeParts)}]");
            }

            if (!hit.HasSelectable && !hit.HasPointerClickHandler && !string.IsNullOrEmpty(hit.InteractiveAncestorPath))
            {
                string interactableSuffix = hit.InteractiveAncestorEnabled ? string.Empty : ", interactable=false";
                sb.Append($" [bubble: {hit.InteractiveAncestorPath} ({hit.InteractiveAncestorTypeName}{interactableSuffix})]");
            }

            sb.Append(hit.IsInteractive ? " [interactive]" : " [non-interactive]");

            if (hit.IsNonInteractiveBlocker)
            {
                sb.Append(" [BLOCKER: occludes interactive control below]");
            }

            if (hit.CanvasGroups != null && hit.CanvasGroups.Count > 0)
            {
                var cgParts = new List<string>(hit.CanvasGroups.Count);
                for (int i = 0; i < hit.CanvasGroups.Count; i++)
                {
                    CanvasGroupStatus cg = hit.CanvasGroups[i];
                    if (cg.BlocksRaycasts && cg.Interactable && !cg.IgnoreParentGroups)
                    {
                        continue;
                    }

                    var abnormalFlags = new List<string>(3);
                    if (!cg.BlocksRaycasts) abnormalFlags.Add("blocksRaycasts=false");
                    if (!cg.Interactable) abnormalFlags.Add("interactable=false");
                    if (cg.IgnoreParentGroups) abnormalFlags.Add("ignoreParentGroups=true");
                    cgParts.Add($"{cg.Path}({string.Join(", ", abnormalFlags)})");
                }

                if (cgParts.Count > 0)
                {
                    sb.Append($" [CanvasGroup: {string.Join(" -> ", cgParts)}]");
                }
            }

            var metaParts = new List<string>(5);
            if (activeRaycasterCount > 1 && !string.IsNullOrEmpty(hit.ModuleName))
            {
                metaParts.Add($"canvas=\"{hit.ModuleName}\"");
            }
            if (hit.SortingLayer != 0)
            {
                string layerName = SafeGet(() => SortingLayer.IDToName(hit.SortingLayer), string.Empty);
                metaParts.Add(!string.IsNullOrEmpty(layerName)
                    ? $"sortLayer=\"{layerName}\""
                    : FormattableString.Invariant($"sortLayer={hit.SortingLayer}"));
            }
            if (hit.SortingOrder != 0)
            {
                metaParts.Add(FormattableString.Invariant($"sortOrder={hit.SortingOrder}"));
            }
            metaParts.Add(FormattableString.Invariant($"depth={hit.Depth}"));
            if (Math.Abs(hit.Distance) > 0.0001f)
            {
                metaParts.Add(FormattableString.Invariant($"dist={hit.Distance:F1}"));
            }

            if (metaParts.Count > 0)
            {
                sb.Append($" ({string.Join(", ", metaParts)})");
            }

            return sb.ToString();
        }

        #endregion

        #region UI Toolkit Hit-Testing

        private static MethodInfo GetScreenToPanelMethod()
        {
            lock (s_UiToolkitCacheLock)
            {
                if (s_UiToolkitCacheInitialized)
                {
                    return s_ScreenToPanelMethod;
                }

                s_UiToolkitCacheInitialized = true;
                try
                {
                    Type runtimePanelUtils = typeof(VisualElement).Assembly.GetType("UnityEngine.UIElements.RuntimePanelUtils");
                    if (runtimePanelUtils != null)
                    {
                        s_ScreenToPanelMethod = runtimePanelUtils.GetMethod(
                            "ScreenToPanel",
                            BindingFlags.Public | BindingFlags.Static,
                            null,
                            new[] { typeof(IPanel), typeof(Vector2) },
                            null);
                    }
                }
                catch { }

                return s_ScreenToPanelMethod;
            }
        }

        private static Vector2 MapTopLeftScreenToPanel(IPanel panel, Vector2 topLeftScreenPos, ViewportInfo viewport)
        {
            MethodInfo screenToPanel = GetScreenToPanelMethod();
            if (screenToPanel != null)
            {
                try
                {
                    object result = screenToPanel.Invoke(null, new object[] { panel, topLeftScreenPos });
                    if (result is Vector2 mapped &&
                        !float.IsNaN(mapped.x) && !float.IsInfinity(mapped.x) &&
                        !float.IsNaN(mapped.y) && !float.IsInfinity(mapped.y))
                    {
                        return mapped;
                    }
                }
                catch { }
            }

            if (viewport.IsValid)
            {
                try
                {
                    VisualElement vt = panel.visualTree;
                    if (vt != null)
                    {
                        Rect layout = vt.layout;
                        if (IsValidPositiveSize(layout.width, layout.height))
                        {
                            return new Vector2(
                                (topLeftScreenPos.x / viewport.Width) * layout.width,
                                (topLeftScreenPos.y / viewport.Height) * layout.height);
                        }
                    }
                }
                catch { }
            }

            return topLeftScreenPos;
        }

        private static List<UiToolkitHitInfo> PerformUiToolkitPick(
            Vector2 topLeftScreenPos,
            ViewportInfo viewport,
            out int activePanelCount,
            out string error)
        {
            var hits = new List<UiToolkitHitInfo>();
            activePanelCount = 0;
            error = null;

            try
            {
#if UNITY_2023_1_OR_NEWER
                UIDocument[] docs = UnityEngine.Object.FindObjectsByType<UIDocument>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
#else
                UIDocument[] docs = UnityEngine.Object.FindObjectsOfType<UIDocument>();
#endif
                if (docs == null || docs.Length == 0)
                {
                    return hits;
                }

                var orderedDocs = new List<UiToolkitDocEntry>(docs.Length);
                for (int i = 0; i < docs.Length; i++)
                {
                    UIDocument d = docs[i];
                    if (d != null && SafeGet(() => d.isActiveAndEnabled))
                    {
                        VisualElement root = SafeGet(() => d.rootVisualElement);
                        IPanel panel = root != null ? SafeGet(() => root.panel) : null;
                        if (panel != null)
                        {
                            float panelOrder = ResolvePanelSortingOrder(d);
                            float docOrder = SafeGet(() => d.sortingOrder);
                            string panelName = ResolvePanelName(d);
                            orderedDocs.Add(new UiToolkitDocEntry(panel, panelName, panelOrder, docOrder));
                        }
                    }
                }

                if (orderedDocs.Count == 0)
                {
                    return hits;
                }

                orderedDocs.Sort((a, b) =>
                {
                    int cmp = b.PanelSortingOrder.CompareTo(a.PanelSortingOrder);
                    if (cmp != 0) return cmp;
                    return b.DocSortingOrder.CompareTo(a.DocSortingOrder);
                });

                var seenPanels = new HashSet<IPanel>(ReferenceIdentityComparer<IPanel>.Instance);
                var pickedBuffer = new List<VisualElement>();

                for (int i = 0; i < orderedDocs.Count; i++)
                {
                    UiToolkitDocEntry entry = orderedDocs[i];
                    if (!seenPanels.Add(entry.Panel))
                    {
                        continue;
                    }

                    activePanelCount++;
                    Vector2 panelPos = MapTopLeftScreenToPanel(entry.Panel, topLeftScreenPos, viewport);

                    pickedBuffer.Clear();
                    bool pickAllSucceeded = false;
                    try
                    {
                        entry.Panel.PickAll(panelPos, pickedBuffer);
                        pickAllSucceeded = true;
                    }
                    catch { }

                    if (!pickAllSucceeded || pickedBuffer.Count == 0)
                    {
                        VisualElement single = null;
                        try { single = entry.Panel.Pick(panelPos); } catch { }
                        if (single != null)
                        {
                            pickedBuffer.Clear();
                            pickedBuffer.Add(single);
                        }
                    }

                    for (int p = 0; p < pickedBuffer.Count; p++)
                    {
                        VisualElement ve = pickedBuffer[p];
                        if (ve == null) continue;
                        hits.Add(BuildUiToolkitHitInfo(ve, entry.PanelName, entry.PanelSortingOrder));
                    }
                }

                bool hasInteractiveBehind = false;
                for (int i = hits.Count - 1; i >= 0; i--)
                {
                    UiToolkitHitInfo hit = hits[i];
                    if (!hit.IsInteractive && hasInteractiveBehind && hit.PickingMode == PickingMode.Position)
                    {
                        hit.IsNonInteractiveBlocker = true;
                    }
                    if (hit.IsInteractive)
                    {
                        hasInteractiveBehind = true;
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            return hits;
        }

        private readonly struct UiToolkitDocEntry
        {
            public readonly IPanel Panel;
            public readonly string PanelName;
            public readonly float PanelSortingOrder;
            public readonly float DocSortingOrder;

            public UiToolkitDocEntry(IPanel panel, string panelName, float panelSortingOrder, float docSortingOrder)
            {
                Panel = panel;
                PanelName = panelName;
                PanelSortingOrder = panelSortingOrder;
                DocSortingOrder = docSortingOrder;
            }
        }

        private static string ResolvePanelName(UIDocument doc)
        {
            try
            {
                PanelSettings ps = doc.panelSettings;
                if (ps != null && !string.IsNullOrEmpty(ps.name))
                {
                    return ps.name;
                }
            }
            catch { }

            return SafeGet(() => doc.name, string.Empty);
        }

        private static float ResolvePanelSortingOrder(UIDocument doc)
        {
            try
            {
                PanelSettings ps = doc.panelSettings;
                if (ps != null)
                {
                    return ps.sortingOrder;
                }
            }
            catch { }

            return SafeGet(() => doc.sortingOrder);
        }

        private static bool IsInteractiveUiToolkitElement(VisualElement ve, string typeName)
        {
            bool focusable = SafeGet(() => ve.focusable, false);
            return focusable || s_InteractiveUiToolkitTypeNames.Contains(typeName);
        }

        private static void CheckInteractiveUiToolkitAncestor(
            VisualElement start,
            out string ancestorLabel,
            out bool ancestorEnabledAndVisible,
            out string ancestorDisabledReason)
        {
            ancestorLabel = null;
            ancestorEnabledAndVisible = false;
            ancestorDisabledReason = null;

            var visited = new HashSet<VisualElement>(ReferenceIdentityComparer<VisualElement>.Instance);
            VisualElement cur = SafeGet(() => start.parent);
            while (cur != null && visited.Add(cur))
            {
                string typeName = cur.GetType().Name;
                if (IsInteractiveUiToolkitElement(cur, typeName))
                {
                    string name = SafeGet(() => cur.name, string.Empty);
                    ancestorLabel = !string.IsNullOrEmpty(name) ? $"{typeName} #{name}" : typeName;
                    bool enabled = SafeGet(() => cur.enabledInHierarchy, true);
                    bool visible = SafeGet(() => cur.visible, true);
                    ancestorEnabledAndVisible = enabled && visible;
                    if (!enabled && !visible) ancestorDisabledReason = "disabled, hidden";
                    else if (!enabled) ancestorDisabledReason = "disabled";
                    else if (!visible) ancestorDisabledReason = "hidden";
                    return;
                }

                cur = SafeGet(() => cur.parent);
            }
        }

        private static UiToolkitHitInfo BuildUiToolkitHitInfo(VisualElement ve, string panelName, float panelSortingOrder)
        {
            string typeName = ve.GetType().Name;
            string name = SafeGet(() => ve.name, string.Empty);
            string classStr = string.Empty;
            try
            {
                IEnumerable<string> classes = ve.GetClasses();
                if (classes != null)
                {
                    var classList = new List<string>();
                    foreach (string cls in classes)
                    {
                        if (!string.IsNullOrEmpty(cls)) classList.Add(cls);
                    }
                    if (classList.Count > 0)
                    {
                        classStr = "." + string.Join(".", classList);
                    }
                }
            }
            catch { }

            PickingMode pickingMode = SafeGet(() => ve.pickingMode, PickingMode.Position);
            bool enabledInHierarchy = SafeGet(() => ve.enabledInHierarchy, true);
            bool visible = SafeGet(() => ve.visible, true);
            bool isSelfInteractiveControl = IsInteractiveUiToolkitElement(ve, typeName);

            string ancestorLabel = null;
            bool ancestorEnabledAndVisible = false;
            string ancestorDisabledReason = null;
            bool isInteractive;

            if (isSelfInteractiveControl)
            {
                isInteractive = enabledInHierarchy && visible && pickingMode == PickingMode.Position;
            }
            else
            {
                // In UI Toolkit, pointer events bubble from child VisualElements up to interactive ancestors
                CheckInteractiveUiToolkitAncestor(
                    ve,
                    out ancestorLabel,
                    out ancestorEnabledAndVisible,
                    out ancestorDisabledReason);

                isInteractive = !string.IsNullOrEmpty(ancestorLabel) &&
                                ancestorEnabledAndVisible &&
                                enabledInHierarchy &&
                                visible &&
                                pickingMode == PickingMode.Position;
            }

            return new UiToolkitHitInfo
            {
                Element = ve,
                PanelName = panelName,
                PanelSortingOrder = panelSortingOrder,
                TypeName = typeName,
                Name = name,
                Classes = classStr,
                PickingMode = pickingMode,
                EnabledInHierarchy = enabledInHierarchy,
                Visible = visible,
                InteractiveAncestorLabel = ancestorLabel,
                InteractiveAncestorEnabledAndVisible = ancestorEnabledAndVisible,
                InteractiveAncestorDisabledReason = ancestorDisabledReason,
                IsInteractive = isInteractive
            };
        }

        private static string FormatUiToolkitElementLabel(UiToolkitHitInfo hit)
        {
            string namePart = !string.IsNullOrEmpty(hit.Name) ? $" #{hit.Name}" : string.Empty;
            string classPart = !string.IsNullOrEmpty(hit.Classes) ? $" {hit.Classes}" : string.Empty;
            return $"{hit.TypeName}{namePart}{classPart}";
        }

        private static string FormatUiToolkitHitLine(int rank, UiToolkitHitInfo hit, int activePanelCount)
        {
            var sb = new StringBuilder();
            sb.Append($"  #{rank}");

            bool showOrder = activePanelCount > 1 || Math.Abs(hit.PanelSortingOrder) > 0.0001f;
            if (!string.IsNullOrEmpty(hit.PanelName))
            {
                if (showOrder)
                {
                    sb.Append(FormattableString.Invariant($" [panel: \"{hit.PanelName}\", order={hit.PanelSortingOrder:F0}]"));
                }
                else
                {
                    sb.Append($" [panel: \"{hit.PanelName}\"]");
                }
            }
            else if (showOrder)
            {
                sb.Append(FormattableString.Invariant($" [panel order={hit.PanelSortingOrder:F0}]"));
            }

            sb.Append(' ');
            sb.Append(FormatUiToolkitElementLabel(hit));
            if (hit.PickingMode != PickingMode.Position)
            {
                sb.Append($" [pickingMode={hit.PickingMode}]");
            }
            if (!hit.EnabledInHierarchy)
            {
                sb.Append(" [disabled]");
            }
            if (!hit.Visible)
            {
                sb.Append(" [hidden]");
            }
            if (!string.IsNullOrEmpty(hit.InteractiveAncestorLabel))
            {
                string suffix = !hit.InteractiveAncestorEnabledAndVisible && !string.IsNullOrEmpty(hit.InteractiveAncestorDisabledReason)
                    ? $" ({hit.InteractiveAncestorDisabledReason})"
                    : string.Empty;
                sb.Append($" [bubble: {hit.InteractiveAncestorLabel}{suffix}]");
            }
            sb.Append(hit.IsInteractive ? " [interactive]" : " [non-interactive]");
            if (hit.IsNonInteractiveBlocker)
            {
                sb.Append(" [BLOCKER: occludes interactive control below]");
            }
            return sb.ToString();
        }

        #endregion

        #endregion
    }
}
