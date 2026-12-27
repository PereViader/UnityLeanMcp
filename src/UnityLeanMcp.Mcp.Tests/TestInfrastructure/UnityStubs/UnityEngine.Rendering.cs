using System;

namespace UnityEngine.Rendering
{
    public enum GraphicsDeviceType
    {
        Direct3D11 = 2,
        Null = 4,
        Metal = 16,
        OpenGLCore = 17,
        Vulkan = 21
    }

    public static class GraphicsSettings
    {
        public static RenderPipelineAsset? currentRenderPipeline { get; set; }
    }

    public class RenderPipelineAsset : Object { }

    public static class RenderPipeline
    {
        public class StandardRequest
        {
            public RenderTexture? destination;
        }

        public static Func<Camera, StandardRequest, bool>? SupportsRenderRequestFunc;
        public static Action<Camera, StandardRequest>? SubmitRenderRequestAction;

        public static bool SupportsRenderRequest(Camera camera, StandardRequest data) =>
            SupportsRenderRequestFunc?.Invoke(camera, data) ?? false;
        public static void SubmitRenderRequest(Camera camera, StandardRequest data) =>
            SubmitRenderRequestAction?.Invoke(camera, data);
    }
}
