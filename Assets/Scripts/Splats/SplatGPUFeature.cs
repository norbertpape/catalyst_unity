using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace SplatXR
{
    /// <summary>Add this feature to the active URP Renderer Data asset.</summary>
    public class SplatGPUFeature : ScriptableRendererFeature
    {
        [SerializeField] private RenderPassEvent renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;
        private DrawPass pass;

        public override void Create()
        {
            pass = new DrawPass { renderPassEvent = renderPassEvent };
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            Camera camera = renderingData.cameraData.camera;
            if (camera == null || camera.cameraType == CameraType.Preview || camera.cameraType == CameraType.Reflection)
                return;

            pass.Setup(renderingData.cameraData.xrRendering || camera.stereoEnabled);
            renderer.EnqueuePass(pass);
        }

        // Draw only. The sort now runs from BaseRendererSplatXR_GPU on beginCameraRendering.
        private sealed class DrawPass : ScriptableRenderPass
        {
            private class PassData { public bool stereo; }
            private bool stereo;

            public void Setup(bool isStereo) => stereo = isStereo;

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resourceData = frameData.Get<UniversalResourceData>();

                using (var builder = renderGraph.AddRasterRenderPass<PassData>("SplatXR Draw", out var data))
                {
                    data.stereo = stereo;
                    builder.SetRenderAttachment(resourceData.activeColorTexture, 0, AccessFlags.ReadWrite);
                    builder.SetRenderAttachmentDepth(resourceData.activeDepthTexture, AccessFlags.Read);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc((PassData d, RasterGraphContext ctx) =>
                    {
                        foreach (var s in BaseRendererSplatXR_GPU.ActiveRenderers)
                            if (s != null && s.isActiveAndEnabled)
                                s.RecordDraw(ctx.cmd, d.stereo);
                        foreach (var grass in ProceduralGrassSplatXR_GPU.ActiveGrassRenderers)
                            if (grass != null && grass.isActiveAndEnabled)
                                grass.RecordDraw(ctx.cmd, d.stereo);
                    });
                }
            }
        }
    }
}
