using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEngine.UIElements;
using UnityLeanMcp;
using Xunit;
using UguiButton = UnityEngine.UI.Button;
using UitkButton = UnityEngine.UIElements.Button;

namespace UnityLeanMcp.Mcp.Tests;

[Trait("Category", "Unit")]
[Collection("CommandGate")]
public sealed class UnityInspectUiHitTestTests : IDisposable
{
    private readonly UnityInspectTestScope _scope = new();

    public void Dispose() => _scope.Dispose();

    [Fact]
    public void UiHitTest_NormalizedTopLeft_FlipsYForUguiAndPreservesTopLeftForUiToolkit()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1000f, 500f);

        var raycasterGo = new GameObject("Canvas");
        var raycaster = raycasterGo.AddComponent<GraphicRaycaster>();

        Vector2? capturedUguiPos = null;
        PointerEventData? capturedEventData = null;
        GraphicRaycaster.RaycastAction = (_, data, _) =>
        {
            capturedUguiPos = data.position;
            capturedEventData = data;
        };

        var panel = new TestPanel
        {
            visualTree = new VisualElement { layout = new Rect(0, 0, 1000f, 500f) }
        };
        var docGo = new GameObject("Hud");
        var doc = docGo.AddComponent<UIDocument>();
        doc.rootVisualElement = new VisualElement { panel = panel };

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
        {
            if (type == typeof(GraphicRaycaster)) return new UnityEngine.Object[] { raycaster };
            if (type == typeof(UIDocument)) return new UnityEngine.Object[] { doc };
            return Array.Empty<UnityEngine.Object>();
        };

        string result = Inspect.UiHitTest(0.25f, 0.2f);

        Assert.NotNull(capturedUguiPos);
        Assert.Equal(250f, capturedUguiPos!.Value.x, 1);
        Assert.Equal(400f, capturedUguiPos.Value.y, 1); // (1 - 0.2) * 500 = 400
        Assert.NotNull(capturedEventData);
        Assert.Null(capturedEventData!.eventSystem);

        Assert.NotNull(panel.LastPickPoint);
        Assert.Equal(250f, panel.LastPickPoint!.Value.x, 1);
        Assert.Equal(100f, panel.LastPickPoint.Value.y, 1); // 0.2 * 500 = 100

        Assert.Contains("viewport: 1000x500 via Handles.GetMainGameViewSize", result);
        Assert.Contains("uGUI: (250.0, 400.0)", result);
        Assert.Contains("UIToolkit: (250.0, 100.0)", result);
        Assert.Contains("EventSystem: none (synthetic PointerEventData(null))", result);
    }

    [Fact]
    public void UiHitTest_RawScreenVector2_FlipsYForUiToolkitAndReportsNormalizedEquivalent()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1000f, 500f);

        var raycasterGo = new GameObject("Canvas");
        var raycaster = raycasterGo.AddComponent<GraphicRaycaster>();
        Vector2? capturedUguiPos = null;
        GraphicRaycaster.RaycastAction = (_, data, _) => capturedUguiPos = data.position;

        var panel = new TestPanel
        {
            visualTree = new VisualElement { layout = new Rect(0, 0, 1000f, 500f) }
        };
        var docGo = new GameObject("Hud");
        var doc = docGo.AddComponent<UIDocument>();
        doc.rootVisualElement = new VisualElement { panel = panel };

        var esGo = new GameObject("EventSystem");
        var es = esGo.AddComponent<EventSystem>();
        es.name = "MainEventSystem";
        EventSystem.current = es;

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
        {
            if (type == typeof(GraphicRaycaster)) return new UnityEngine.Object[] { raycaster };
            if (type == typeof(UIDocument)) return new UnityEngine.Object[] { doc };
            return Array.Empty<UnityEngine.Object>();
        };

        string result = Inspect.UiHitTest(new Vector2(250f, 400f));

        Assert.NotNull(capturedUguiPos);
        Assert.Equal(250f, capturedUguiPos!.Value.x, 1);
        Assert.Equal(400f, capturedUguiPos.Value.y, 1);

        Assert.NotNull(panel.LastPickPoint);
        Assert.Equal(250f, panel.LastPickPoint!.Value.x, 1);
        Assert.Equal(100f, panel.LastPickPoint.Value.y, 1);

        Assert.Contains("EventSystem: active (MainEventSystem)", result);
        Assert.Contains("normalized top-left=(0.250, 0.200)", result);
    }

    [Fact]
    public void UiHitTest_InvalidOrOutOfRangeNormalizedCoordinates_HandlesGracefully()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(800f, 600f);

        Assert.Contains("Invalid normalized coordinates", Inspect.UiHitTest(float.NaN, 0.5f));
        Assert.Contains("Invalid normalized coordinates", Inspect.UiHitTest(0.5f, float.PositiveInfinity));
        Assert.Contains("Invalid screenPosition", Inspect.UiHitTest(new Vector2(float.NegativeInfinity, 10f)));

        string outOfRange = Inspect.UiHitTest(1.5f, -0.2f);
        Assert.Contains("outside [0, 1]", outOfRange);
        Assert.Contains("Inspect.CaptureGameView", outOfRange);
    }

    [Fact]
    public void UiHitTest_ViewportResolution_FollowsPriorityOrder()
    {
        // Priority 1: Handles.GetMainGameViewSize
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1280f, 720f);
        GameView.GetSizeOfMainGameViewFunc = () => new Vector2(1111f, 222f);
        Screen.width = 300;
        Screen.height = 400;
        Assert.Contains("viewport: 1280x720 via Handles.GetMainGameViewSize", Inspect.UiHitTest(0.5f, 0.5f));

        // Priority 2: GameView.GetSizeOfMainGameView
        Handles.GetMainGameViewSizeFunc = () => new Vector2(0f, 0f);
        Assert.Contains("viewport: 1111x222 via GameView.GetSizeOfMainGameView", Inspect.UiHitTest(0.5f, 0.5f));

        // Priority 3: Active Canvas.pixelRect
        GameView.GetSizeOfMainGameViewFunc = null;
        var canvasGo = new GameObject("HudCanvas");
        var canvas = canvasGo.AddComponent<Canvas>();
        canvas.name = "HudCanvas";
        canvas.isRootCanvas = true;
        canvas.pixelRect = new Rect(0f, 0f, 1600f, 900f);
        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
            type == typeof(Canvas) ? new UnityEngine.Object[] { canvas } : Array.Empty<UnityEngine.Object>();
        Assert.Contains("viewport: 1600x900 via Canvas.pixelRect (HudCanvas)", Inspect.UiHitTest(0.5f, 0.5f));

        // Priority 4: ResolveTargetCamera()
        UnityEngine.Object.FindObjectsOfTypeFunc = null;
        var camGo = new GameObject("MainCam");
        var cam = camGo.AddComponent<Camera>();
        cam.name = "MainCam";
        cam.pixelWidth = 1024;
        cam.pixelHeight = 768;
        Camera.main = cam;
        Assert.Contains("viewport: 1024x768 via Camera (MainCam)", Inspect.UiHitTest(0.5f, 0.5f));

        // Priority 5: Screen.width / Screen.height last resort
        Camera.main = null;
        Assert.Contains("viewport: 300x400 via Screen", Inspect.UiHitTest(0.5f, 0.5f));
    }

    [Fact]
    public void UiHitTest_UguiSortingAndBlockerDetection_MatchesRaycastComparerAndFlagsBlockers()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1920f, 1080f);
        SortingLayer.GetLayerValueFromIDFunc = id => id == 100 ? 5 : (id == 200 ? 10 : 0);
        SortingLayer.IDToNameFunc = id => id == 100 ? "HUD" : (id == 200 ? "Modal" : string.Empty);

        var canvasGo = new GameObject("Canvas");
        var canvas = canvasGo.AddComponent<Canvas>();
        var raycaster = canvasGo.AddComponent<GraphicRaycaster>();

        var frontLayerGo = new GameObject("OverlayDimmer");
        frontLayerGo.transform.parent = canvasGo.transform;
        var frontImg = frontLayerGo.AddComponent<Image>();
        frontImg.raycastTarget = true;

        var buttonGo = new GameObject("PlayButton");
        buttonGo.transform.parent = canvasGo.transform;
        var btnImg = buttonGo.AddComponent<Image>();
        btnImg.raycastTarget = true;
        var btn = buttonGo.AddComponent<UguiButton>();
        btn.interactable = true;

        var sameLayerLowerOrderGo = new GameObject("BehindButton");
        sameLayerLowerOrderGo.transform.parent = canvasGo.transform;
        sameLayerLowerOrderGo.AddComponent<Image>();

        var deeperTieBreakGo = new GameObject("DeeperHit");
        deeperTieBreakGo.transform.parent = canvasGo.transform;
        deeperTieBreakGo.AddComponent<Image>();

        GraphicRaycaster.RaycastAction = (_, _, results) =>
        {
            results.Add(new RaycastResult { gameObject = deeperTieBreakGo, sortingLayer = 100, sortingOrder = 1, depth = 1, distance = 10f, index = 2f });
            results.Add(new RaycastResult { gameObject = sameLayerLowerOrderGo, sortingLayer = 100, sortingOrder = 1, depth = 1, distance = 5f, index = 1f });
            results.Add(new RaycastResult { gameObject = buttonGo, sortingLayer = 100, sortingOrder = 2, depth = 5, distance = 0f, index = 0f });
            results.Add(new RaycastResult { gameObject = frontLayerGo, sortingLayer = 200, sortingOrder = 0, depth = 0, distance = 0f, index = 0f });
        };

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
        {
            if (type == typeof(GraphicRaycaster)) return new UnityEngine.Object[] { raycaster };
            if (type == typeof(Canvas)) return new UnityEngine.Object[] { canvas };
            return Array.Empty<UnityEngine.Object>();
        };

        string result = Inspect.UiHitTest(0.5f, 0.5f);

        int idx1 = result.IndexOf("#1 /Canvas/OverlayDimmer", StringComparison.Ordinal);
        int idx2 = result.IndexOf("#2 /Canvas/PlayButton", StringComparison.Ordinal);
        int idx3 = result.IndexOf("#3 /Canvas/BehindButton", StringComparison.Ordinal);
        int idx4 = result.IndexOf("#4 /Canvas/DeeperHit", StringComparison.Ordinal);

        Assert.True(idx1 >= 0 && idx2 > idx1 && idx3 > idx2 && idx4 > idx3, result);
        Assert.Contains("/Canvas/OverlayDimmer [Image] [non-interactive] [BLOCKER: occludes interactive control below] (sortLayer=\"Modal\", depth=0)", result);
        Assert.Contains("/Canvas/PlayButton [Image, Button] [interactive] (sortLayer=\"HUD\", sortOrder=2, depth=5)", result);
        Assert.DoesNotContain("raycastTarget=true", result);
        Assert.DoesNotContain("interactable=true", result);
        Assert.DoesNotContain("UI Toolkit Hits", result);
        Assert.DoesNotContain("UIToolkit:", result);
    }

    [Fact]
    public void UiHitTest_ChildGraphicInsideInteractiveButton_BubblesAndIsNotFlaggedAsBlocker()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1920f, 1080f);

        var canvasGo = new GameObject("Canvas");
        var raycaster = canvasGo.AddComponent<GraphicRaycaster>();

        var buttonGo = new GameObject("ConfirmButton");
        buttonGo.transform.parent = canvasGo.transform;
        buttonGo.AddComponent<Image>();
        var btn = buttonGo.AddComponent<UguiButton>();
        btn.interactable = true;

        var labelGo = new GameObject("Label");
        labelGo.transform.parent = buttonGo.transform;
        var labelText = labelGo.AddComponent<Text>();
        labelText.raycastTarget = true;

        GraphicRaycaster.RaycastAction = (_, _, results) =>
        {
            results.Add(new RaycastResult { gameObject = labelGo, depth = 2 });
            results.Add(new RaycastResult { gameObject = buttonGo, depth = 1 });
        };

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
            type == typeof(GraphicRaycaster) ? new UnityEngine.Object[] { raycaster } : Array.Empty<UnityEngine.Object>();

        string result = Inspect.UiHitTest(0.5f, 0.5f);

        Assert.Contains("[bubble: /Canvas/ConfirmButton (Button)]", result);
        Assert.DoesNotContain("[BLOCKER:", result);
    }

    [Fact]
    public void UiHitTest_CanvasGroupChain_RespectsIgnoreParentGroups()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1920f, 1080f);

        var canvasGo = new GameObject("Canvas");
        var raycaster = canvasGo.AddComponent<GraphicRaycaster>();
        var rootGroup = canvasGo.AddComponent<CanvasGroup>();
        rootGroup.interactable = false;
        rootGroup.blocksRaycasts = false;

        var modalGo = new GameObject("Modal");
        modalGo.transform.parent = canvasGo.transform;
        var modalGroup = modalGo.AddComponent<CanvasGroup>();
        modalGroup.interactable = true;
        modalGroup.blocksRaycasts = true;
        modalGroup.ignoreParentGroups = true;

        var modalBtnGo = new GameObject("CloseButton");
        modalBtnGo.transform.parent = modalGo.transform;
        modalBtnGo.AddComponent<Image>();
        modalBtnGo.AddComponent<UguiButton>().interactable = true;

        var nonIgnoredBtnGo = new GameObject("BgButton");
        nonIgnoredBtnGo.transform.parent = canvasGo.transform;
        nonIgnoredBtnGo.AddComponent<Image>();
        nonIgnoredBtnGo.AddComponent<UguiButton>().interactable = true;

        GraphicRaycaster.RaycastAction = (_, _, results) =>
        {
            results.Add(new RaycastResult { gameObject = modalBtnGo, depth = 2 });
            results.Add(new RaycastResult { gameObject = nonIgnoredBtnGo, depth = 1 });
        };

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
            type == typeof(GraphicRaycaster) ? new UnityEngine.Object[] { raycaster } : Array.Empty<UnityEngine.Object>();

        string result = Inspect.UiHitTest(0.5f, 0.5f);

        string[] lines = result.Split('\n');
        string modalLine = Array.Find(lines, l => l.Contains("/Canvas/Modal/CloseButton")) ?? string.Empty;
        string bgLine = Array.Find(lines, l => l.Contains("/Canvas/BgButton")) ?? string.Empty;

        Assert.Contains("ignoreParentGroups=true", modalLine);
        Assert.Contains("[interactive]", modalLine);
        Assert.DoesNotContain("/Canvas(", modalLine);

        Assert.Contains("/Canvas(blocksRaycasts=false, interactable=false)", bgLine);
        Assert.Contains("[non-interactive]", bgLine);
    }

    [Fact]
    public void UiHitTest_GameObjectTarget_NullDestroyedAndUnprojectable()
    {
        Assert.Equal("(GameObject is null)", Inspect.UiHitTest((GameObject)null!));

        var dead = new GameObject("DeadUi");
        UnityEngine.Object.DestroyImmediate(dead);
        Assert.Equal("(GameObject is destroyed)", Inspect.UiHitTest(dead));

        var plain = new GameObject("PlainObject");
        string plainResult = Inspect.UiHitTest(plain);
        Assert.Contains("CANNOT PROJECT", plainResult);
        Assert.Contains("no RectTransform or UIDocument", plainResult);
    }

    [Theory]
    [InlineData(RenderMode.ScreenSpaceOverlay, true)]
    [InlineData(RenderMode.ScreenSpaceCamera, false)]
    [InlineData(RenderMode.WorldSpace, false)]
    public void UiHitTest_RectTransformTarget_UsesExpectedProjectionCamera(RenderMode mode, bool expectNullCamera)
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1920f, 1080f);

        var worldCamGo = new GameObject("UiCamera");
        var worldCam = worldCamGo.AddComponent<Camera>();
        worldCam.name = "UiCamera";

        var canvasGo = new GameObject("Canvas");
        var canvas = canvasGo.AddComponent<Canvas>();
        canvas.name = "TestCanvas";
        canvas.renderMode = mode;
        canvas.worldCamera = worldCam;
        var raycaster = canvasGo.AddComponent<GraphicRaycaster>();

        var btnGo = new GameObject("TargetBtn");
        var rt = btnGo.AddComponent<RectTransform>();
        rt.name = "TargetBtn";
        rt.parent = canvasGo.transform;
        rt.position = new Vector3(100f, 200f, 0f);
        rt.rect = new Rect(-50f, -20f, 100f, 40f);
        btnGo.AddComponent<Image>();
        btnGo.AddComponent<UguiButton>().interactable = true;

        Camera? passedCam = new Camera(); // sentinel
        RectTransformUtility.WorldToScreenPointFunc = (cam, pt) =>
        {
            passedCam = cam;
            return new Vector2(pt.x + 10f, pt.y + 20f);
        };

        GraphicRaycaster.RaycastAction = (_, _, results) =>
        {
            results.Add(new RaycastResult { gameObject = btnGo, depth = 1 });
        };

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
            type == typeof(GraphicRaycaster) ? new UnityEngine.Object[] { raycaster } : Array.Empty<UnityEngine.Object>();

        string result = Inspect.UiHitTest(btnGo);

        if (expectNullCamera)
        {
            Assert.Null(passedCam);
        }
        else
        {
            Assert.Same(worldCam, passedCam);
        }

        Assert.Contains("Target Status: TOP HIT", result);
        Assert.Contains("screen=(110.0, 220.0)", result);
    }

    [Fact]
    public void UiHitTest_RectTransformTarget_ReportsOcclusionAndMissReasons()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1920f, 1080f);

        var canvasGo = new GameObject("Canvas");
        var canvas = canvasGo.AddComponent<Canvas>();
        var raycaster = canvasGo.AddComponent<GraphicRaycaster>();

        var blockerGo = new GameObject("Blocker");
        blockerGo.transform.parent = canvasGo.transform;
        blockerGo.AddComponent<Image>().raycastTarget = true;

        var targetGo = new GameObject("TargetBtn");
        var rt = targetGo.AddComponent<RectTransform>();
        rt.parent = canvasGo.transform;
        rt.position = new Vector3(500f, 500f, 0f);
        rt.rect = new Rect(-50f, -25f, 100f, 50f);
        var targetImg = targetGo.AddComponent<Image>();
        targetImg.raycastTarget = true;
        targetGo.AddComponent<UguiButton>().interactable = true;

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
            type == typeof(GraphicRaycaster) ? new UnityEngine.Object[] { raycaster } : Array.Empty<UnityEngine.Object>();

        // Occluded case
        GraphicRaycaster.RaycastAction = (_, _, results) =>
        {
            results.Add(new RaycastResult { gameObject = blockerGo, depth = 5 });
            results.Add(new RaycastResult { gameObject = targetGo, depth = 1 });
        };

        string occluded = Inspect.UiHitTest(targetGo);
        Assert.Contains("Target Status: OCCLUDED by \"/Canvas/Blocker\" [NON-INTERACTIVE BLOCKER]", occluded);

        // Missed case with raycastTarget=false and CanvasGroup.blocksRaycasts=false
        targetImg.raycastTarget = false;
        var cg = targetGo.AddComponent<CanvasGroup>();
        cg.blocksRaycasts = false;
        GraphicRaycaster.RaycastAction = (_, _, results) =>
        {
            results.Add(new RaycastResult { gameObject = blockerGo, depth = 5 });
        };

        string missed = Inspect.UiHitTest(targetGo);
        Assert.Contains("Target Status: MISSED", missed);
        Assert.Contains("Image.raycastTarget is false", missed);
        Assert.Contains("blocksRaycasts=false", missed);
        Assert.Contains("point hit \"/Canvas/Blocker\" instead", missed);
    }

    [Fact]
    public void UiHitTest_UiToolkit_DeduplicatesPanelsSortsByOrderFallsBackAndFlagsBlockers()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1000f, 500f);

        var sharedPanel = new TestPanel
        {
            visualTree = new VisualElement { layout = new Rect(0, 0, 500f, 250f) }
        };
        var overlayVe = new VisualElement
        {
            name = "blocker",
            pickingMode = PickingMode.Position,
            enabledInHierarchy = true,
            visible = true,
            panel = sharedPanel
        };
        overlayVe.AddToClassList("overlay");

        var btnVe = new UitkButton
        {
            name = "play-btn",
            pickingMode = PickingMode.Position,
            enabledInHierarchy = true,
            visible = true,
            panel = sharedPanel
        };
        btnVe.AddToClassList("primary");

        var ignoredVe = new VisualElement
        {
            name = "ghost",
            pickingMode = PickingMode.Ignore,
            panel = sharedPanel
        };

        sharedPanel.PickAllAction = (_, picked) =>
        {
            picked.Add(ignoredVe);
            picked.Add(overlayVe);
            picked.Add(btnVe);
        };

        var highPanel = new TestPanel
        {
            visualTree = new VisualElement { layout = new Rect(0, 0, 1000f, 500f) },
            ThrowOnPickAll = true,
            PickFunc = _ => new UitkButton { name = "top-toast", panel = null }
        };

        var doc1Go = new GameObject("SharedDoc1");
        var doc1 = doc1Go.AddComponent<UIDocument>();
        doc1.sortingOrder = 1f;
        doc1.rootVisualElement = new VisualElement { panel = sharedPanel, worldBound = new Rect(0, 0, 500f, 250f) };

        var doc2Go = new GameObject("SharedDoc2");
        var doc2 = doc2Go.AddComponent<UIDocument>();
        doc2.sortingOrder = 2f;
        doc2.rootVisualElement = new VisualElement { panel = sharedPanel, worldBound = new Rect(0, 0, 500f, 250f) };

        var highDocGo = new GameObject("HighDoc");
        var highDoc = highDocGo.AddComponent<UIDocument>();
        highDoc.sortingOrder = 10f;
        highDoc.rootVisualElement = new VisualElement { panel = highPanel, worldBound = new Rect(100, 100, 200, 100) };

        // Make RuntimePanelUtils.ScreenToPanel return NaN to force panel.visualTree.layout fallback on sharedPanel
        RuntimePanelUtils.ScreenToPanelFunc = (p, pt) =>
            ReferenceEquals(p, sharedPanel) ? new Vector2(float.NaN, float.NaN) : pt;

        string result = Inspect.UiHitTest(0.5f, 0.5f);

        // Shared panel deduplicated -> 2 unique panels total
        Assert.Contains("panels: 2", result);
        // High sorting order panel appears first (via Pick fallback)
        int topToastIdx = result.IndexOf("#top-toast", StringComparison.Ordinal);
        int blockerIdx = result.IndexOf("#blocker", StringComparison.Ordinal);
        int playBtnIdx = result.IndexOf("#play-btn", StringComparison.Ordinal);
        Assert.True(topToastIdx >= 0 && blockerIdx > topToastIdx && playBtnIdx > blockerIdx, result);

        // Ignored element is NOT flagged as blocker; Position non-interactive element IS flagged
        string[] lines = result.Split('\n');
        string ghostLine = Array.Find(lines, l => l.Contains("#ghost")) ?? string.Empty;
        string blockerLine = Array.Find(lines, l => l.Contains("#blocker")) ?? string.Empty;
        Assert.DoesNotContain("[BLOCKER:", ghostLine);
        Assert.Contains("pickingMode=Ignore", ghostLine);
        Assert.Contains("[BLOCKER: occludes interactive control below]", blockerLine);

        // Fallback scaled (500, 250) on 1000x500 viewport into (250, 125) on 500x250 layout
        Assert.NotNull(sharedPanel.LastPickPoint);
        Assert.Equal(250f, sharedPanel.LastPickPoint!.Value.x, 1);
        Assert.Equal(125f, sharedPanel.LastPickPoint.Value.y, 1);
    }

    [Fact]
    public void UiHitTest_UiToolkit_SortsDistinctPanelsByPanelSettingsSortingOrder()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1000f, 500f);

        var hudPanelSettings = new PanelSettings { name = "HudPanelSettings", sortingOrder = 0f };
        var modalPanelSettings = new PanelSettings { name = "ModalPanelSettings", sortingOrder = 100f };

        var hudPanel = new TestPanel
        {
            visualTree = new VisualElement { layout = new Rect(0, 0, 1000f, 500f) }
        };
        var hudBtn = new UitkButton { name = "hud-btn", panel = hudPanel };
        hudPanel.PickAllAction = (_, picked) => picked.Add(hudBtn);

        var modalPanel = new TestPanel
        {
            visualTree = new VisualElement { layout = new Rect(0, 0, 1000f, 500f) }
        };
        var modalOverlay = new VisualElement { name = "modal-scrim", pickingMode = PickingMode.Position, panel = modalPanel };
        modalPanel.PickAllAction = (_, picked) => picked.Add(modalOverlay);

        // HUD doc has higher UIDocument.sortingOrder (10), but LOWER PanelSettings.sortingOrder (0)
        var hudDocGo = new GameObject("HudDoc");
        var hudDoc = hudDocGo.AddComponent<UIDocument>();
        hudDoc.panelSettings = hudPanelSettings;
        hudDoc.sortingOrder = 10f;
        hudDoc.rootVisualElement = new VisualElement { panel = hudPanel, worldBound = new Rect(0, 0, 1000f, 500f) };

        // Modal doc has lower UIDocument.sortingOrder (0), but HIGHER PanelSettings.sortingOrder (100)
        var modalDocGo = new GameObject("ModalDoc");
        var modalDoc = modalDocGo.AddComponent<UIDocument>();
        modalDoc.panelSettings = modalPanelSettings;
        modalDoc.sortingOrder = 0f;
        modalDoc.rootVisualElement = new VisualElement { panel = modalPanel, worldBound = new Rect(0, 0, 1000f, 500f) };

        string result = Inspect.UiHitTest(0.5f, 0.5f);

        int modalIdx = result.IndexOf("#modal-scrim", StringComparison.Ordinal);
        int hudIdx = result.IndexOf("#hud-btn", StringComparison.Ordinal);
        Assert.True(modalIdx >= 0 && hudIdx > modalIdx, result);
        Assert.Contains("[panel: \"ModalPanelSettings\", order=100] VisualElement #modal-scrim", result);
        Assert.Contains("[panel: \"HudPanelSettings\", order=0] Button #hud-btn", result);
        Assert.Contains("[BLOCKER: occludes interactive control below]", result);
        Assert.DoesNotContain("pickingMode=Position", result);
        Assert.DoesNotContain("enabledInHierarchy=true", result);
        Assert.DoesNotContain("visible=true", result);
        Assert.DoesNotContain("uGUI Hits", result);
        Assert.DoesNotContain("EventSystem:", result);
    }

    [Fact]
    public void UiHitTest_UiToolkit_ChildElementInsideInteractiveAncestorBubblesAndIsNotBlocker()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1000f, 500f);

        var panel = new TestPanel
        {
            visualTree = new VisualElement { layout = new Rect(0, 0, 1000f, 500f) }
        };

        var root = new VisualElement { name = "root", panel = panel };
        var activeBtn = new UitkButton { name = "play-btn", panel = panel };
        var btnLabel = new Label("Play") { name = "play-label", pickingMode = PickingMode.Position, panel = panel };
        activeBtn.Add(btnLabel);

        var disabledBtn = new UitkButton { name = "disabled-btn", enabledInHierarchy = false, panel = panel };
        var disabledLabel = new Label("Locked") { name = "disabled-label", pickingMode = PickingMode.Position, enabledInHierarchy = false, panel = panel };
        disabledBtn.Add(disabledLabel);

        var siblingOverlay = new VisualElement { name = "sibling-overlay", pickingMode = PickingMode.Position, panel = panel };

        root.Add(activeBtn);
        root.Add(disabledBtn);
        root.Add(siblingOverlay);

        // PickAll order front-to-back:
        // 1. sibling-overlay (unrelated non-interactive -> BLOCKER)
        // 2. disabled-label inside disabled-btn (ancestor disabled -> non-interactive, BLOCKER)
        // 3. disabled-btn (non-interactive, BLOCKER)
        // 4. play-label inside play-btn (bubbles to active play-btn -> interactive, NOT BLOCKER)
        // 5. play-btn (interactive)
        panel.PickAllAction = (_, picked) =>
        {
            picked.Add(siblingOverlay);
            picked.Add(disabledLabel);
            picked.Add(disabledBtn);
            picked.Add(btnLabel);
            picked.Add(activeBtn);
        };

        var docGo = new GameObject("UiDoc");
        var doc = docGo.AddComponent<UIDocument>();
        doc.rootVisualElement = root;

        string result = Inspect.UiHitTest(0.5f, 0.5f);
        string[] lines = result.Split('\n');

        string siblingLine = Array.Find(lines, l => l.Contains("#sibling-overlay")) ?? string.Empty;
        string disabledLabelLine = Array.Find(lines, l => l.Contains("#disabled-label")) ?? string.Empty;
        string playLabelLine = Array.Find(lines, l => l.Contains("#play-label")) ?? string.Empty;

        Assert.Contains("[BLOCKER: occludes interactive control below]", siblingLine);
        Assert.Contains("[disabled]", disabledLabelLine);
        Assert.Contains("[bubble: Button #disabled-btn (disabled)]", disabledLabelLine);
        Assert.Contains("[non-interactive]", disabledLabelLine);
        Assert.Contains("[bubble: Button #play-btn]", playLabelLine);
        Assert.Contains("[interactive]", playLabelLine);
        Assert.DoesNotContain("[BLOCKER:", playLabelLine);
    }

    [Fact]
    public void UiHitTest_UguiCrossModulePriorities_OrdersByCameraDepthSortOrderAndRenderOrder()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1920f, 1080f);

        // Case 1: eventCamera.depth wins across distinct raycasters even when lower sortingOrder/depth
        var lowCam = new GameObject("LowCam").AddComponent<Camera>();
        lowCam.depth = 0f;
        var highCam = new GameObject("HighCam").AddComponent<Camera>();
        highCam.depth = 5f;

        var rcLowCam = new GameObject("CanvasLowCam").AddComponent<GraphicRaycaster>();
        rcLowCam.eventCamera = lowCam;
        var rcHighCam = new GameObject("CanvasHighCam").AddComponent<GraphicRaycaster>();
        rcHighCam.eventCamera = highCam;

        var lowCamHitGo = new GameObject("LowCamHit");
        lowCamHitGo.AddComponent<Image>();
        var highCamHitGo = new GameObject("HighCamHit");
        highCamHitGo.AddComponent<Image>();

        GraphicRaycaster.RaycastAction = (rc, _, results) =>
        {
            if (ReferenceEquals(rc, rcLowCam))
            {
                results.Add(new RaycastResult { gameObject = lowCamHitGo, module = rcLowCam, sortingOrder = 99, depth = 99 });
            }
            else if (ReferenceEquals(rc, rcHighCam))
            {
                results.Add(new RaycastResult { gameObject = highCamHitGo, module = rcHighCam, sortingOrder = 0, depth = 0 });
            }
        };

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
            type == typeof(GraphicRaycaster) ? new UnityEngine.Object[] { rcLowCam, rcHighCam } : Array.Empty<UnityEngine.Object>();

        string camResult = Inspect.UiHitTest(0.5f, 0.5f);
        Assert.True(
            camResult.IndexOf("/HighCamHit", StringComparison.Ordinal) <
            camResult.IndexOf("/LowCamHit", StringComparison.Ordinal),
            camResult);
        Assert.Contains("canvas=\"CanvasHighCam\"", camResult);
        Assert.Contains("canvas=\"CanvasLowCam\"", camResult);

        // Case 2: sortOrderPriority and renderOrderPriority beat cross-raycaster depth
        var rcSortLow = new GameObject("OverlayLow").AddComponent<GraphicRaycaster>();
        rcSortLow.sortOrderPriority = 1;
        rcSortLow.renderOrderPriority = 10;

        var rcSortHighRenderLow = new GameObject("OverlayHighRenderLow").AddComponent<GraphicRaycaster>();
        rcSortHighRenderLow.sortOrderPriority = 5;
        rcSortHighRenderLow.renderOrderPriority = 1;

        var rcSortHighRenderHigh = new GameObject("OverlayHighRenderHigh").AddComponent<GraphicRaycaster>();
        rcSortHighRenderHigh.sortOrderPriority = 5;
        rcSortHighRenderHigh.renderOrderPriority = 20;

        var goA = new GameObject("LowSortHighDepth"); goA.AddComponent<Image>();
        var goB = new GameObject("HighSortLowRenderHighDepth"); goB.AddComponent<Image>();
        var goC = new GameObject("HighSortHighRenderLowDepth"); goC.AddComponent<Image>();

        GraphicRaycaster.RaycastAction = (rc, _, results) =>
        {
            if (ReferenceEquals(rc, rcSortLow))
                results.Add(new RaycastResult { gameObject = goA, module = rcSortLow, depth = 999 });
            else if (ReferenceEquals(rc, rcSortHighRenderLow))
                results.Add(new RaycastResult { gameObject = goB, module = rcSortHighRenderLow, depth = 500 });
            else if (ReferenceEquals(rc, rcSortHighRenderHigh))
                results.Add(new RaycastResult { gameObject = goC, module = rcSortHighRenderHigh, depth = 1 });
        };

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
            type == typeof(GraphicRaycaster)
                ? new UnityEngine.Object[] { rcSortLow, rcSortHighRenderLow, rcSortHighRenderHigh }
                : Array.Empty<UnityEngine.Object>();

        string overlayResult = Inspect.UiHitTest(0.5f, 0.5f);
        int idxC = overlayResult.IndexOf("/HighSortHighRenderLowDepth", StringComparison.Ordinal);
        int idxB = overlayResult.IndexOf("/HighSortLowRenderHighDepth", StringComparison.Ordinal);
        int idxA = overlayResult.IndexOf("/LowSortHighDepth", StringComparison.Ordinal);
        Assert.True(idxC >= 0 && idxB > idxC && idxA > idxB, overlayResult);
    }

    [Fact]
    public void UiHitTest_UguiDisabledButtonComponent_IsNotTreatedAsInteractive()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1920f, 1080f);

        var canvasGo = new GameObject("Canvas");
        var raycaster = canvasGo.AddComponent<GraphicRaycaster>();

        var disabledBtnGo = new GameObject("DisabledCompBtn");
        disabledBtnGo.transform.parent = canvasGo.transform;
        disabledBtnGo.AddComponent<Image>();
        var disabledBtn = disabledBtnGo.AddComponent<UguiButton>();
        disabledBtn.interactable = true;
        disabledBtn.enabled = false;

        var activeBtnGo = new GameObject("ActiveBtn");
        activeBtnGo.transform.parent = canvasGo.transform;
        activeBtnGo.AddComponent<Image>();
        activeBtnGo.AddComponent<UguiButton>().interactable = true;

        GraphicRaycaster.RaycastAction = (_, _, results) =>
        {
            results.Add(new RaycastResult { gameObject = disabledBtnGo, depth = 2 });
            results.Add(new RaycastResult { gameObject = activeBtnGo, depth = 1 });
        };

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
            type == typeof(GraphicRaycaster) ? new UnityEngine.Object[] { raycaster } : Array.Empty<UnityEngine.Object>();

        string result = Inspect.UiHitTest(0.5f, 0.5f);
        string[] lines = result.Split('\n');
        string disabledLine = Array.Find(lines, l => l.Contains("/Canvas/DisabledCompBtn")) ?? string.Empty;

        Assert.Contains("[non-interactive]", disabledLine);
        Assert.Contains("[BLOCKER: occludes interactive control below]", disabledLine);
    }

    [Fact]
    public void UiHitTest_UIDocumentTarget_ProjectsWorldBoundCenter()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1000f, 500f);

        var panel = new TestPanel
        {
            visualTree = new VisualElement { layout = new Rect(0, 0, 1000f, 500f) }
        };
        var root = new VisualElement
        {
            name = "root",
            panel = panel,
            worldBound = new Rect(100f, 50f, 200f, 100f)
        };
        var btn = new UitkButton { name = "ok-btn", panel = panel };
        root.Add(btn);
        panel.PickAllAction = (_, picked) => picked.Add(btn);

        var docGo = new GameObject("DialogDoc");
        var doc = docGo.AddComponent<UIDocument>();
        doc.rootVisualElement = root;

        string result = Inspect.UiHitTest(docGo);

        Assert.NotNull(panel.LastPickPoint);
        Assert.Equal(200f, panel.LastPickPoint!.Value.x, 1);
        Assert.Equal(100f, panel.LastPickPoint.Value.y, 1);
        Assert.Contains("Target Status: TOP HIT", result);
        Assert.Contains("UIDocument worldBound.center=(200.0, 100.0)", result);
    }

    [Fact]
    public void UiHitTest_MaxItemsAndInvariantCulture_TruncatesAndFormatsWithDotDecimals()
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        try
        {
            Handles.GetMainGameViewSizeFunc = () => new Vector2(1000f, 500f);

            var canvasGo = new GameObject("Canvas");
            var raycaster = canvasGo.AddComponent<GraphicRaycaster>();
            var g1 = new GameObject("Hit1"); g1.transform.parent = canvasGo.transform; g1.AddComponent<Image>();
            var g2 = new GameObject("Hit2"); g2.transform.parent = canvasGo.transform; g2.AddComponent<Image>();
            var g3 = new GameObject("Hit3"); g3.transform.parent = canvasGo.transform; g3.AddComponent<Image>();

            GraphicRaycaster.RaycastAction = (_, _, results) =>
            {
                results.Add(new RaycastResult { gameObject = g1, depth = 3, distance = 1.5f });
                results.Add(new RaycastResult { gameObject = g2, depth = 2, distance = 2.5f });
                results.Add(new RaycastResult { gameObject = g3, depth = 1, distance = 3.5f });
            };

            UnityEngine.Object.FindObjectsOfTypeFunc = type =>
                type == typeof(GraphicRaycaster) ? new UnityEngine.Object[] { raycaster } : Array.Empty<UnityEngine.Object>();

            string result = Inspect.UiHitTest(0.125f, 0.25f, maxItems: 2);

            Assert.Contains("(0.125, 0.250)", result);
            Assert.Contains("dist=1.5", result);
            Assert.Contains("#1 /Canvas/Hit1", result);
            Assert.Contains("#2 /Canvas/Hit2", result);
            Assert.DoesNotContain("#3 /Canvas/Hit3", result);
            Assert.Contains(Inspect.ItemTruncationMarker, result);
            Assert.Contains("(+1 more uGUI hit(s))", result);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task CaptureGameView_WithValidIhdrPng_ReportsParsedDimensions()
    {
        var gameView = new GameView();
        Resources.FindObjectsOfTypeAllFunc = type =>
            type == typeof(GameView) ? new UnityEngine.Object[] { gameView } : Array.Empty<UnityEngine.Object>();

        byte[] pngWithIhdr = CreateTestPngWithIhdr(1920, 1080);
        ScreenCapture.CaptureScreenshotAction = (path, _) => File.WriteAllBytes(path, pngWithIhdr);

        string outputPath = "Temp/test_gameview_ihdr_dims.png";
        _scope.TrackFile(outputPath);

        string result = await Inspect.CaptureGameView(outputPath, superSize: 2);

        Assert.Contains("Captured GameView (1920x1080, superSize: 2,", result);
        Assert.Contains("Temp/test_gameview_ihdr_dims.png", result);
    }

    [Fact]
    public async Task CaptureGameView_WithMalformedIhdrPng_FallsBackWithoutDimensions()
    {
        var gameView = new GameView();
        Resources.FindObjectsOfTypeAllFunc = type =>
            type == typeof(GameView) ? new UnityEngine.Object[] { gameView } : Array.Empty<UnityEngine.Object>();

        // 24+ bytes with valid PNG signature and IEND trailer, but zero width/height in IHDR
        byte[] zeroDimPng = CreateTestPngWithIhdr(0, 0);
        ScreenCapture.CaptureScreenshotAction = (path, _) => File.WriteAllBytes(path, zeroDimPng);

        string outputPath = "Temp/test_gameview_ihdr_zero.png";
        _scope.TrackFile(outputPath);

        string result = await Inspect.CaptureGameView(outputPath, superSize: 1);

        Assert.Contains("Captured GameView (superSize: 1,", result);
        Assert.DoesNotContain("0x0", result);
    }

    [Fact]
    public void UiHitTest_HealthyCanvasGroup_IsOmittedFromHitLine()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1920f, 1080f);

        var canvasGo = new GameObject("Canvas");
        var raycaster = canvasGo.AddComponent<GraphicRaycaster>();
        var cg = canvasGo.AddComponent<CanvasGroup>();
        cg.blocksRaycasts = true;
        cg.interactable = true;
        cg.ignoreParentGroups = false;

        var btnGo = new GameObject("PlayButton");
        btnGo.transform.parent = canvasGo.transform;
        btnGo.AddComponent<Image>();
        btnGo.AddComponent<UguiButton>().interactable = true;

        GraphicRaycaster.RaycastAction = (_, _, results) =>
        {
            results.Add(new RaycastResult { gameObject = btnGo, depth = 1 });
        };

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
            type == typeof(GraphicRaycaster) ? new UnityEngine.Object[] { raycaster } : Array.Empty<UnityEngine.Object>();

        string result = Inspect.UiHitTest(0.5f, 0.5f);

        Assert.DoesNotContain("[CanvasGroup:", result);
        Assert.Contains("#1 /Canvas/PlayButton [Image, Button] [interactive] (depth=1)", result);
    }

    [Fact]
    public void UiHitTest_BothSystemsEmpty_CollapsesToSingleSummaryLine()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1280f, 720f);

        string result = Inspect.UiHitTest(0.5f, 0.5f);

        Assert.Contains("No UI hits (0 active GraphicRaycasters, 0 active UIDocuments with panel)", result);
        Assert.DoesNotContain("EventSystem:", result);
        Assert.DoesNotContain("uGUI Hits", result);
        Assert.DoesNotContain("UI Toolkit Hits", result);
    }

    [Fact]
    public void UiHitTest_RectTransformTarget_DescendantHitWarnsOnCanvasGroupAndCrossSystemUiToolkit()
    {
        Handles.GetMainGameViewSizeFunc = () => new Vector2(1000f, 500f);

        var canvasGo = new GameObject("Canvas");
        var canvas = canvasGo.AddComponent<Canvas>();
        var raycaster = canvasGo.AddComponent<GraphicRaycaster>();
        var cg = canvasGo.AddComponent<CanvasGroup>();
        cg.interactable = false;
        cg.blocksRaycasts = true;

        var btnGo = new GameObject("TargetBtn");
        var rt = btnGo.AddComponent<RectTransform>();
        rt.name = "TargetBtn";
        rt.parent = canvasGo.transform;
        rt.position = new Vector3(500f, 250f, 0f);
        rt.rect = new Rect(-50f, -25f, 100f, 50f);
        btnGo.AddComponent<Image>();
        btnGo.AddComponent<UguiButton>().interactable = true;

        var childGo = new GameObject("Label");
        childGo.transform.parent = btnGo.transform;
        childGo.AddComponent<Text>();

        GraphicRaycaster.RaycastAction = (_, _, results) =>
        {
            results.Add(new RaycastResult { gameObject = childGo, depth = 2 });
            results.Add(new RaycastResult { gameObject = btnGo, depth = 1 });
        };

        var panel = new TestPanel
        {
            visualTree = new VisualElement { layout = new Rect(0, 0, 1000f, 500f) }
        };
        var uitkOverlay = new VisualElement { name = "uitk-overlay", panel = panel };
        panel.PickAllAction = (_, picked) => picked.Add(uitkOverlay);

        var docGo = new GameObject("OverlayDoc");
        var doc = docGo.AddComponent<UIDocument>();
        doc.rootVisualElement = new VisualElement { panel = panel };

        UnityEngine.Object.FindObjectsOfTypeFunc = type =>
        {
            if (type == typeof(GraphicRaycaster)) return new UnityEngine.Object[] { raycaster };
            if (type == typeof(UIDocument)) return new UnityEngine.Object[] { doc };
            return Array.Empty<UnityEngine.Object>();
        };

        string result = Inspect.UiHitTest(btnGo);

        Assert.Contains("Target Status: HIT (top hit is descendant \"/Canvas/TargetBtn/Label\"", result);
        Assert.Contains("Warning: hit descendant is under a CanvasGroup (on ancestor \"/Canvas\") with interactable=false.", result);
        Assert.Contains("Note: UI Toolkit also hit 1 element(s) at this point (see UI Toolkit Hits below).", result);
        Assert.DoesNotContain("\nCoordinates:", result);
    }

    private static byte[] CreateTestPngWithIhdr(int width, int height)
    {
        return new byte[]
        {
            // PNG signature (8 bytes)
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            // IHDR length = 13 (4 bytes big-endian)
            0x00, 0x00, 0x00, 0x0D,
            // Chunk type "IHDR" (4 bytes)
            (byte)'I', (byte)'H', (byte)'D', (byte)'R',
            // Width (4 bytes big-endian)
            (byte)((width >> 24) & 0xFF),
            (byte)((width >> 16) & 0xFF),
            (byte)((width >> 8) & 0xFF),
            (byte)(width & 0xFF),
            // Height (4 bytes big-endian)
            (byte)((height >> 24) & 0xFF),
            (byte)((height >> 16) & 0xFF),
            (byte)((height >> 8) & 0xFF),
            (byte)(height & 0xFF),
            // Bit depth, color type, compression, filter, interlace + CRC (9 bytes placeholder)
            0x08, 0x06, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            // IEND trailer (12 bytes)
            0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82
        };
    }
}
