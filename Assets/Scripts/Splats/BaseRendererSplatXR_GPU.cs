using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace SplatXR
{
    /// <summary>
    /// GPU-resident Gaussian splat renderer. Requires SplatGPUFeature in the active URP Renderer Data.
    /// Uses SplatCsvLoader.Load from the existing SplatXR project.
    /// </summary>
    [DisallowMultipleComponent]
    public class BaseRendererSplatXR_GPU : MonoBehaviour
    {
        public static readonly List<BaseRendererSplatXR_GPU> ActiveRenderers = new List<BaseRendererSplatXR_GPU>();

        [Header("Source")]
        [SerializeField] public TextAsset splatFilePath;
        [SerializeField] private ComputeShader radixSort;
        [SerializeField] private Material material;
        [SerializeField, Min(0.001f)] private float scaleFactor = 1f;

        [Header("Sorting")]
        [SerializeField, Min(0.001f)] private float positionThreshold = 0.05f;
        [SerializeField, Min(0.1f)] private float rotationThreshold = 2f;
        [SerializeField] private bool sortEveryFrame;
        [SerializeField, Min(1)] private int maxSplats = 200000;
        [SerializeField, Min(0f)] private float sortIntervalSeconds = 1f;
        private float lastSortTime = 0;
        [Header("Cropping")]
        [SerializeField] private bool enableCropping;
        [SerializeField] private Vector3 cropBoundsMin = new Vector3(-5, -5, -5);
        [SerializeField] private Vector3 cropBoundsMax = new Vector3(5, 5, 5);
        [SerializeField] private Vector3 cropBoundsRotation;

        private const int Threads = 64;
        private int count;
        private int groupCount;
        private int kInit, kDepth, kHistogram, kScan, kScatter;

        private ComputeBuffer positionsBuffer, colorsBuffer, opacityBuffer, cov03Buffer, cov36Buffer;
        private ComputeBuffer keysBuffer, indicesA, indicesB, histogramsBuffer, offsetsBuffer;
        //private GraphicsBuffer argsMono, argsStereo;
        private GraphicsBuffer quadIndexBuffer;
        private MaterialPropertyBlock properties;
        private bool initialized;
        private bool indicesInitialized;
        private bool hasSortCamera;
        private Vector3 lastCameraPosition;
        private Quaternion lastCameraRotation;
        private Matrix4x4 lastLocalToWorld;
        private float lastScaleFactor;
        private TextAsset loadedCsv;
        private int lastSortFrame = -1;
        private Matrix4x4 currentLocalToWorld;

        public int LoadedSplatCount => count;
        private void OnEnable()
        {
            if (!ActiveRenderers.Contains(this)) ActiveRenderers.Add(this);
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            ActiveRenderers.Remove(this);
            ReleaseBuffers();
        }

        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera cam)
        {
            if (cam.cameraType == CameraType.Preview || cam.cameraType == CameraType.Reflection) return;

            CommandBuffer cmd = CommandBufferPool.Get("SplatXR Sort");
            RecordSort(cmd, cam);
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        private void Start()
        {
            Initialize();
        }


        private void OnDestroy() => ReleaseBuffers();

        private void OnValidate()
        {
            maxSplats = Mathf.Max(1, maxSplats);
            scaleFactor = Mathf.Max(0.001f, scaleFactor);
        }

        private void Initialize()
        {
            if (initialized) return;
            if (splatFilePath == null || radixSort == null || material == null)
            {
                Debug.LogError($"[SplatXR GPU] Assign CSV, radix compute shader and material on {name}.", this);
                return;
            }

            SplatCsvLoader.Load(splatFilePath, out Vector3[] positions, out Vector3[] colors,
                out float[] opacities, out Vector3[] cov03, out Vector3[] cov36);

            count = Mathf.Min(positions.Length, maxSplats);
            if (count == 0)
            {
                Debug.LogError("[SplatXR GPU] CSV contains no splats.", this);
                return;
            }

            // If downsampling is needed, select a random subset rather than taking
            // the first N rows (which can introduce strong spatial bias in some CSVs).
            int[] selected = null;
            if (count < positions.Length)
            {
                selected = new int[positions.Length];
                for (int i = 0; i < selected.Length; i++) selected[i] = i;
                var rng = new System.Random(12345); // deterministic across runs
                for (int i = selected.Length - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    (selected[i], selected[j]) = (selected[j], selected[i]);
                }
            }

            // Match the coordinate conversion performed by the original CPU mesh builder.
            var flippedPositions = new Vector3[count];
            var flippedCov03 = new Vector3[count];
            var usedColors = new Vector3[count];
            var usedOpacities = new float[count];
            var usedCov36 = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                int source = selected == null ? i : selected[i];
                Vector3 p = positions[source]; p.x = -p.x; flippedPositions[i] = p;
                Vector3 c = cov03[source]; c.y = -c.y; c.z = -c.z; flippedCov03[i] = c;
                usedColors[i] = colors[source];
                usedOpacities[i] = opacities[source];
                usedCov36[i] = cov36[source];
            }

            positionsBuffer = Structured(count, 12); positionsBuffer.SetData(flippedPositions);
            colorsBuffer = Structured(count, 12); colorsBuffer.SetData(usedColors);
            opacityBuffer = Structured(count, 4); opacityBuffer.SetData(usedOpacities);
            cov03Buffer = Structured(count, 12); cov03Buffer.SetData(flippedCov03);
            cov36Buffer = Structured(count, 12); cov36Buffer.SetData(usedCov36);

            groupCount = Mathf.CeilToInt(count / (float)Threads);
            keysBuffer = Structured(count, 4);
            indicesA = Structured(count, 4);
            indicesB = Structured(count, 4);
            histogramsBuffer = Structured(groupCount * 256, 4);
            offsetsBuffer = Structured(groupCount * 256, 4);

    //        argsMono = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 1, GraphicsBuffer.IndirectDrawArgs.size);
    //        argsStereo = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 1, GraphicsBuffer.IndirectDrawArgs.size);
    //        argsMono.SetData(new[] { new GraphicsBuffer.IndirectDrawArgs
    //{ vertexCountPerInstance = (uint)(count * 6), instanceCount = 1, startVertex = 0, startInstance = 0 } });
    //        argsStereo.SetData(new[] { new GraphicsBuffer.IndirectDrawArgs
    //{ vertexCountPerInstance = (uint)(count * 6), instanceCount = 1, startVertex = 0, startInstance = 0 } });

            quadIndexBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Index, 6, sizeof(ushort));
            quadIndexBuffer.SetData(new ushort[] { 0, 1, 2, 1, 3, 2 });

            kInit = radixSort.FindKernel("InitIndices");
            kDepth = radixSort.FindKernel("CalculateDepthKeys");
            kHistogram = radixSort.FindKernel("BuildHistogram");
            kScan = radixSort.FindKernel("ScanHistograms");
            kScatter = radixSort.FindKernel("Scatter");

            properties = new MaterialPropertyBlock();
            properties.SetBuffer("_Positions", positionsBuffer);
            properties.SetBuffer("_Colors", colorsBuffer);
            properties.SetBuffer("_Opacities", opacityBuffer);
            properties.SetBuffer("_Cov0_3", cov03Buffer);
            properties.SetBuffer("_Cov3_6", cov36Buffer);
            properties.SetBuffer("_SortedIndices", indicesA);

            loadedCsv = splatFilePath;
            initialized = true;
            Debug.Log($"[SplatXR GPU] Initialized {count:N0} splats on {name}.", this);
        }

        private static ComputeBuffer Structured(int elements, int stride)
        {
            return new ComputeBuffer(elements, stride, ComputeBufferType.Structured);
        }
        // Called from the unsafe pass, once per camera, before the draw
        public void RecordSort(CommandBuffer cmd, Camera camera)
        {
            if (!initialized) Initialize();
            if (!initialized || camera == null) return;

            if (loadedCsv != splatFilePath)
            {
                ReleaseBuffers();
                Initialize();
                if (!initialized) return;
            }

            Matrix4x4 localToWorld = transform.localToWorldMatrix;
            currentLocalToWorld = localToWorld;

            bool needsSort = !hasSortCamera || Time.unscaledTime - lastSortTime >= sortIntervalSeconds;
                //|| Vector3.Distance(camera.transform.position, lastCameraPosition) >= positionThreshold
                //|| Quaternion.Angle(camera.transform.rotation, lastCameraRotation) >= rotationThreshold
                //|| MatrixChanged(localToWorld, lastLocalToWorld)
                //|| !Mathf.Approximately(scaleFactor, lastScaleFactor)
                //|| sortEveryFrame;

            if (needsSort)
            {
                lastSortTime = Time.unscaledTime;
                SortSplats(cmd, camera, localToWorld);
                lastCameraPosition = camera.transform.position;
                lastCameraRotation = camera.transform.rotation;
                lastLocalToWorld = localToWorld;
                lastScaleFactor = scaleFactor;
                hasSortCamera = true;
                lastSortFrame = Time.frameCount;
            }

            // Per-frame material properties (consumed by the draw pass that runs right after)
            properties.SetBuffer("_SortedIndices", indicesA);
            properties.SetFloat("_ScaleFactor", scaleFactor);
            properties.SetFloat("_CropEnabled", enableCropping ? 1f : 0f);
            properties.SetVector("_CropBoundsMin", cropBoundsMin);
            properties.SetVector("_CropBoundsMax", cropBoundsMax);
            properties.SetMatrix("_CropInverseRotation",
                Matrix4x4.Rotate(Quaternion.Inverse(Quaternion.Euler(cropBoundsRotation))));
        }

        // Called from the raster pass: draw only
        //public void RecordDraw(RasterCommandBuffer cmd, bool stereo)
        //{
        //    if (!initialized || material == null) return;
        //    GraphicsBuffer args = stereo ? argsStereo : argsMono;
        //    cmd.DrawProceduralIndirect(currentLocalToWorld, material, 0,
        //        MeshTopology.Triangles, args, 0, properties);
        //}
        public void RecordDraw(RasterCommandBuffer cmd, bool stereo)
        {
            if (!initialized || material == null) return;
            cmd.DrawProcedural(quadIndexBuffer, currentLocalToWorld, material, 0,
                MeshTopology.Triangles, 6, count, properties);
        }
        private void SortSplats(CommandBuffer cmd, Camera camera, Matrix4x4 localToWorld)
        {
            SetCommonComputeParams(cmd, _ElementCount: (uint)count, _GroupCount: (uint)groupCount);

            if (!indicesInitialized)
            {
                cmd.SetComputeBufferParam(radixSort, kInit, "_IndicesOut", indicesA);
                cmd.DispatchCompute(radixSort, kInit, groupCount, 1, 1);
                indicesInitialized = true;
            }

            cmd.SetComputeMatrixParam(radixSort, "_LocalToWorld", localToWorld);
            cmd.SetComputeMatrixParam(radixSort, "_WorldToView", camera.worldToCameraMatrix);
            cmd.SetComputeFloatParam(radixSort, "_ScaleFactor", scaleFactor);
            cmd.SetComputeBufferParam(radixSort, kDepth, "_Positions", positionsBuffer);
            cmd.SetComputeBufferParam(radixSort, kDepth, "_Keys", keysBuffer);
            cmd.DispatchCompute(radixSort, kDepth, groupCount, 1, 1);

            ComputeBuffer src = indicesA;
            ComputeBuffer dst = indicesB;
            for (int pass = 0; pass < 4; pass++)
            {
                cmd.SetComputeIntParam(radixSort, "_Shift", pass * 8);

                cmd.SetComputeBufferParam(radixSort, kHistogram, "_IndicesIn", src);
                cmd.SetComputeBufferParam(radixSort, kHistogram, "_Keys", keysBuffer);
                cmd.SetComputeBufferParam(radixSort, kHistogram, "_GroupHistograms", histogramsBuffer);
                cmd.DispatchCompute(radixSort, kHistogram, groupCount, 1, 1);

                cmd.SetComputeBufferParam(radixSort, kScan, "_GroupHistograms", histogramsBuffer);
                cmd.SetComputeBufferParam(radixSort, kScan, "_GroupOffsets", offsetsBuffer);
                cmd.DispatchCompute(radixSort, kScan, 1, 1, 1);

                cmd.SetComputeBufferParam(radixSort, kScatter, "_IndicesIn", src);
                cmd.SetComputeBufferParam(radixSort, kScatter, "_IndicesOut", dst);
                cmd.SetComputeBufferParam(radixSort, kScatter, "_Keys", keysBuffer);
                cmd.SetComputeBufferParam(radixSort, kScatter, "_GroupOffsets", offsetsBuffer);
                cmd.DispatchCompute(radixSort, kScatter, groupCount, 1, 1);

                ComputeBuffer swap = src; src = dst; dst = swap;
            }
            // Four passes return the final sorted indices to indicesA.
        }

        private void SetCommonComputeParams(CommandBuffer cmd, uint _ElementCount, uint _GroupCount)
        {
            cmd.SetComputeIntParam(radixSort, "_ElementCount", (int)_ElementCount);
            cmd.SetComputeIntParam(radixSort, "_GroupCount", (int)_GroupCount);
        }

        private static bool MatrixChanged(Matrix4x4 a, Matrix4x4 b)
        {
            for (int i = 0; i < 16; i++)
                if (Mathf.Abs(a[i] - b[i]) > 0.0001f) return true;
            return false;
        }

        public void SetCropBounds(Vector3 min, Vector3 max)
        {
            cropBoundsMin = min; cropBoundsMax = max;
        }

        public void SetCropBounds(Vector3 min, Vector3 max, Vector3 rotation)
        {
            cropBoundsMin = min; cropBoundsMax = max; cropBoundsRotation = rotation;
        }

        public void SetCropBoundsRotation(Vector3 rotation) => cropBoundsRotation = rotation;
        public void SetCroppingEnabled(bool enabled) => enableCropping = enabled;

        private void ReleaseBuffers()
        {
            Release(ref positionsBuffer); Release(ref colorsBuffer); Release(ref opacityBuffer);
            Release(ref cov03Buffer); Release(ref cov36Buffer); Release(ref keysBuffer);
            Release(ref indicesA); Release(ref indicesB); Release(ref histogramsBuffer); Release(ref offsetsBuffer);
            Release(ref quadIndexBuffer);
            //Release(ref argsMono); Release(ref argsStereo);
            initialized = false; indicesInitialized = false; hasSortCamera = false; count = 0;
        }

        private static void Release(ref ComputeBuffer buffer)
        {
            if (buffer == null) return;
            buffer.Release(); buffer = null;
        }

        private static void Release(ref GraphicsBuffer buffer)
        {
            if (buffer == null) return;
            buffer.Release(); buffer = null;
        }
    }
}
