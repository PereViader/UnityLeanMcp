using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityLeanMcp.Mcp.Tests;

internal sealed class UnityInspectTestScope : IDisposable
{
    private readonly List<string> _createdFiles = new();

    public UnityInspectTestScope()
    {
        ResetStubs();
    }

    public void TrackFile(string path)
    {
        _createdFiles.Add(path);
    }

    public static void ResetStubs()
    {
        SceneManager.Scenes.Clear();
        Selection.activeGameObject = null;
        Selection.activeObject = null;
        Selection.objects = Array.Empty<UnityEngine.Object>();
        Selection.gameObjects = Array.Empty<GameObject>();
        Camera.main = null;
        Camera.OnBeforeRenderAction = null;
        Camera.AllCamerasList.Clear();
        Texture2D.OnReadPixelsAction = null;
        RenderTexture.active = null;
        UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline = null;
        UnityEngine.Rendering.RenderPipeline.SupportsRenderRequestFunc = null;
        UnityEngine.Rendering.RenderPipeline.SubmitRenderRequestAction = null;
        SceneView.lastActiveSceneView = null;
        SceneView.SceneViewsList.Clear();
        UnityEngine.Object.FindObjectsOfTypeFunc = null;
        UnityEngine.Object.FindObjectsOfTypeWithInactiveFunc = null;
        Resources.FindObjectsOfTypeAllFunc = null;
        Application.isBatchMode = false;
        SystemInfo.graphicsDeviceType = UnityEngine.Rendering.GraphicsDeviceType.Direct3D11;
        ScreenCapture.CaptureScreenshotAction = null;
        EditorWindow.focusedWindow = null;
        EditorWindow.GetWindowFunc = null;
        EditorApplication.QueuePlayerLoopUpdateAction = null;
        EditorUtility.IsPersistentFunc = null;
        EditorUtility.UnloadUnusedAssetsImmediateAction = null;
        EditorSceneManager.NewPreviewSceneFunc = null;
        EditorSceneManager.ClosePreviewSceneFunc = null;
        AssetDatabase.FindAssetsFunc = null;
        AssetDatabase.FindAssetsInFoldersFunc = null;
        AssetDatabase.GUIDToAssetPathFunc = null;
        AssetDatabase.GetMainAssetTypeAtPathFunc = null;
        AssetDatabase.GetAssetPathFunc = null;
        AssetDatabase.LoadMainAssetAtPathFunc = null;
        AssetDatabase.AssetPathToGUIDFunc = null;
        AssetDatabase.GetDependenciesFunc = null;
        AssetDatabase.IsValidFolderFunc = null;
        PrefabUtility.IsPartOfAnyPrefabInstanceFunc = null;
        PrefabUtility.GetCorrespondingObjectFromSourceFunc = null;
        PrefabUtility.GetPropertyModificationsFunc = null;
        PrefabUtility.GetAddedComponentsFunc = null;
        PrefabUtility.GetRemovedComponentsFunc = null;
        PrefabUtility.LoadPrefabContentsFunc = null;
        PrefabUtility.UnloadPrefabContentsAction = null;
        PrefabUtility.InstantiatePrefabInSceneFunc = null;
        PrefabStageUtility.GetCurrentPrefabStageFunc = null;
        Shader.FindFunc = null;
        ShaderUtil.ShaderHasErrorFunc = null;
        EditorSettings.prefabModeAllowAutoSave = true;
        SerializedObject.CustomProperties.Clear();
        SerializedObject.CreatedTargets.Clear();
        SerializedObject.DisposeCount = 0;
        SerializedProperty.FindPropertyRelativeCalls.Clear();
        SerializedProperty.NextVisibleCalls.Clear();
        SerializedProperty.DisposeCount = 0;
        SerializedProperty.PropertyPathReadCount = 0;
        UnityEngine.UIElements.UIDocument.AllUIDocuments.Clear();
        UnityEngine.UIElements.RuntimePanelUtils.ScreenToPanelFunc = null;
        UnityEngine.UI.GraphicRaycaster.RaycastAction = null;
        UnityEngine.EventSystems.EventSystem.current = null;
        UnityEngine.SortingLayer.GetLayerValueFromIDFunc = null;
        UnityEngine.SortingLayer.IDToNameFunc = null;
        UnityEngine.Screen.width = 0;
        UnityEngine.Screen.height = 0;
        UnityEngine.RectTransformUtility.WorldToScreenPointFunc = null;
        Handles.GetMainGameViewSizeFunc = null;
        GameView.GetSizeOfMainGameViewFunc = null;
        LogEntries.Reset();
        EditorUserBuildSettings.Reset();
        BuildPipeline.Reset();
        UnityEditor.Build.Player.PlayerBuildInterface.Reset();
        Inspect.TreatEmptyAssembliesAsFailure = Inspect.DefaultTreatEmptyAssembliesAsFailure;
        EditorApplication.isPlaying = false;
        EditorApplication.isPlayingOrWillChangePlaymode = false;
        EditorApplication.isCompiling = false;
        EditorUtility.scriptCompilationFailed = false;
    }

    public void Dispose()
    {
        ResetStubs();

        foreach (var file in _createdFiles)
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch
            {
            }
        }
        _createdFiles.Clear();
    }
}
