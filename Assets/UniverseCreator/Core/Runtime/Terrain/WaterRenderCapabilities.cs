// UC-T04-08: conservative per-camera URP texture availability; no renderer asset mutation or texture ownership.
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace UniverseCreator.TerrainSystem
{
    internal static class WaterRenderCapabilities
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Initialize()
        {
            RenderPipelineManager.beginCameraRendering -= BeginCamera;
            RenderPipelineManager.beginCameraRendering += BeginCamera;
            RenderPipelineManager.endCameraRendering -= EndCamera;
            RenderPipelineManager.endCameraRendering += EndCamera;
            UCUnderwaterView.ResetCameraViews();
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void InitializeEditor() => Initialize();
#endif

        private static void BeginCamera(ScriptableRenderContext context, Camera camera)
        {
            if (!(GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset asset) || camera == null) return;
            if (camera.TryGetComponent<UniversalAdditionalCameraData>(out var data))
                UCUnderwaterView.BeginCameraView(camera, data.requiresDepthTexture, data.requiresColorTexture);
            else
                UCUnderwaterView.BeginCameraView(camera, asset.supportsCameraDepthTexture, asset.supportsCameraOpaqueTexture);
        }

        private static void EndCamera(ScriptableRenderContext context, Camera camera) => UCUnderwaterView.EndCameraView(camera);
    }
}
