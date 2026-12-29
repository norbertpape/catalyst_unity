using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace SplatXR
{
    /// <summary>
    /// Procedural-grass variant of BaseRendererSplatXR_GPU. It builds a GPU-resident
    /// Gaussian splat field from scratch instead of loading a CSV: every grass blade
    /// is a tapered, curved chain of elongated Gaussian segments, with an optional
    /// layer of broad, flat ground-cover splats. A per-splat wind buffer identifies
    /// each splat's blade root and height along the blade. The grass shader rotates
    /// each segment about its root with a height-weighted, multi-frequency gust, so
    /// the blades bend and flutter gently while remaining rooted to the ground.
    /// </summary>
    [DisallowMultipleComponent]
    public class ProceduralGrassSplatXR_GPU : MonoBehaviour
    {
        public static readonly List<ProceduralGrassSplatXR_GPU> ActiveGrassRenderers = new List<ProceduralGrassSplatXR_GPU>();

        [Header("GPU Splat Pipeline")]
        [SerializeField] private ComputeShader radixSort;
        [SerializeField] private Material material;
        [SerializeField, Min(0.001f)] private float scaleFactor = 1f;
        [SerializeField] private bool sortEveryFrame = true;
        [SerializeField, Min(0f)] private float sortIntervalSeconds = 0.1f;

        [Header("Procedural Grass Field")]
        [SerializeField] private int seed = 20261229;
        [SerializeField, Range(32, 12000)] private int bladeCount = 2400;
        [SerializeField, Range(2, 12)] private int splatsPerBlade = 6;
        [SerializeField] private Vector3 fieldCenter = new Vector3(0f, 0f, 0.35f);
        [SerializeField, Range(0.5f, 12f)] private float fieldWidth = 4.8f;
        [SerializeField, Range(0.5f, 12f)] private float fieldDepth = 3.6f;
        [SerializeField, Range(0.05f, 3f)] private float bladeHeightMin = 0.34f;
        [SerializeField, Range(0.1f, 4f)] private float bladeHeightMax = 0.92f;
        [SerializeField, Range(0f, 45f)] private float bladeLeanMinDegrees = 3f;
        [SerializeField, Range(0f, 60f)] private float bladeLeanMaxDegrees = 22f;
        [SerializeField, Range(0.0005f, 0.05f)] private float bladeWidthMin = 0.008f;
        [SerializeField, Range(0.0005f, 0.05f)] private float bladeWidthMax = 0.018f;
        [SerializeField, Range(0.05f, 2f)] private float bladeTipWidthScale = 0.24f;
        [SerializeField, Range(0.2f, 2f)] private float bladeLengthSigma = 0.62f;
        [SerializeField, Range(0.1f, 1f)] private float bladeTipLengthSigmaScale = 0.62f;
        [SerializeField, Range(1f, 4f)] private float bladeCurvaturePower = 1.65f;
        [SerializeField, Range(0.02f, 1f)] private float bladeOpacity = 0.38f;
        [SerializeField, Range(0f, 1f)] private float dryBladeChance = 0.08f;

        [Header("Linear Grass Colours")]
        [SerializeField] private Color rootColor = new Color(0.018f, 0.085f, 0.022f, 1f);
        [SerializeField] private Color midColor = new Color(0.065f, 0.235f, 0.045f, 1f);
        [SerializeField] private Color tipColor = new Color(0.38f, 0.56f, 0.13f, 1f);
        [SerializeField] private Color dryRootColor = new Color(0.085f, 0.060f, 0.018f, 1f);
        [SerializeField] private Color dryMidColor = new Color(0.25f, 0.165f, 0.050f, 1f);
        [SerializeField] private Color dryTipColor = new Color(0.56f, 0.39f, 0.13f, 1f);

        [Header("Ground Cover Splats")]
        [SerializeField] private bool includeGroundLayer = true;
        [SerializeField, Range(16, 4096)] private int groundSplatCount = 420;
        [SerializeField, Min(0f)] private float groundMargin = 0.55f;
        [SerializeField, Range(0.05f, 1.5f)] private float groundPatchSize = 0.34f;
        [SerializeField, Range(0.01f, 1f)] private float groundOpacity = 0.55f;
        [SerializeField] private Color groundDarkColor = new Color(0.015f, 0.035f, 0.018f, 1f);
        [SerializeField] private Color groundLightColor = new Color(0.045f, 0.090f, 0.040f, 1f);

        [Header("Wind")]
        [SerializeField] private Vector3 windDirection = new Vector3(1f, 0f, 0.35f);
        [SerializeField, Range(0f, 45f)] private float windStrengthDegrees = 11f;
        [SerializeField, Range(0.05f, 5f)] private float windSpeed = 0.95f;
        [SerializeField, Range(0f, 5f)] private float windSpatialFrequency = 1.35f;
        [SerializeField, Range(0f, 15f)] private float windFlutterDegrees = 2f;
        [SerializeField, Range(0.5f, 4f)] private float windBendPower = 1.7f;

        private const int Threads = 64;

        private int count;
        private int groupCount;
        private int kInit, kDepth, kHistogram, kScan, kScatter;
        private ComputeBuffer positionsBuffer;
        private ComputeBuffer colorsBuffer;
        private ComputeBuffer opacityBuffer;
        private ComputeBuffer cov03Buffer;
        private ComputeBuffer cov36Buffer;
        private ComputeBuffer windDataBuffer;
        private ComputeBuffer keysBuffer;
        private ComputeBuffer indicesA;
        private ComputeBuffer indicesB;
        private ComputeBuffer histogramsBuffer;
        private ComputeBuffer offsetsBuffer;
        private GraphicsBuffer quadIndexBuffer;
        private MaterialPropertyBlock properties;
        private bool initialized;
        private bool indicesInitialized;
        private bool hasSortCamera;
        private float lastSortTime;
        private Vector3 lastCameraPosition;
        private Quaternion lastCameraRotation;
        private Matrix4x4 lastLocalToWorld;
        private float lastScaleFactor;
        private Matrix4x4 currentLocalToWorld;

        public int GeneratedBladeCount { get; private set; }
        public int GeneratedGroundSplatCount { get; private set; }
        public int SplatCount => count;
        public int BladeSplatCount => GeneratedBladeCount * Mathf.Max(1, splatsPerBlade);
        public bool IsInitialized => initialized;

        [ContextMenu("Regenerate Procedural Grass")]
        public void Regenerate()
        {
            ReleaseBuffers();
            Initialize();
        }

        private void OnEnable()
        {
            if (!ActiveGrassRenderers.Contains(this)) ActiveGrassRenderers.Add(this);
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            ActiveGrassRenderers.Remove(this);
            ReleaseBuffers();
        }

        private void OnDestroy()
        {
            ReleaseBuffers();
        }

        private void Start()
        {
            Initialize();
        }

        private void OnValidate()
        {
            scaleFactor = Mathf.Max(0.001f, scaleFactor);
            sortIntervalSeconds = Mathf.Max(0f, sortIntervalSeconds);
            bladeCount = Mathf.Clamp(bladeCount, 32, 12000);
            splatsPerBlade = Mathf.Clamp(splatsPerBlade, 2, 12);
            groundSplatCount = Mathf.Clamp(groundSplatCount, 16, 4096);
            fieldWidth = Mathf.Max(0.1f, fieldWidth);
            fieldDepth = Mathf.Max(0.1f, fieldDepth);
            bladeHeightMin = Mathf.Max(0.02f, bladeHeightMin);
            bladeHeightMax = Mathf.Max(bladeHeightMin, bladeHeightMax);
            bladeWidthMin = Mathf.Max(0.0005f, bladeWidthMin);
            bladeWidthMax = Mathf.Max(bladeWidthMin, bladeWidthMax);
        }

        private void OnBeginCameraRendering(ScriptableRenderContext context, Camera cam)
        {
            if (cam.cameraType == CameraType.Preview || cam.cameraType == CameraType.Reflection) return;

            CommandBuffer cmd = CommandBufferPool.Get("SplatXR Procedural Grass Sort");
            RecordSort(cmd, cam);
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        private void Initialize()
        {
            if (initialized) return;
            if (radixSort == null || material == null)
            {
                Debug.LogError($"[SplatXR Grass GPU] Assign the radix compute shader and grass material on {name}.", this);
                return;
            }

            GenerateSplatData(
                out Vector3[] positions,
                out Vector3[] colors,
                out float[] opacities,
                out Vector3[] cov03,
                out Vector3[] cov36,
                out Vector4[] windData);

            count = positions.Length;
            if (count == 0)
            {
                Debug.LogError("[SplatXR Grass GPU] Procedural generation produced no splats.", this);
                return;
            }

            positionsBuffer = Structured(count, 12);
            colorsBuffer = Structured(count, 12);
            opacityBuffer = Structured(count, 4);
            cov03Buffer = Structured(count, 12);
            cov36Buffer = Structured(count, 12);
            windDataBuffer = Structured(count, 16);

            positionsBuffer.SetData(positions);
            colorsBuffer.SetData(colors);
            opacityBuffer.SetData(opacities);
            cov03Buffer.SetData(cov03);
            cov36Buffer.SetData(cov36);
            windDataBuffer.SetData(windData);

            groupCount = Mathf.CeilToInt(count / (float)Threads);
            keysBuffer = Structured(count, 4);
            indicesA = Structured(count, 4);
            indicesB = Structured(count, 4);
            histogramsBuffer = Structured(groupCount * 256, 4);
            offsetsBuffer = Structured(groupCount * 256, 4);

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
            properties.SetBuffer("_GrassWindData", windDataBuffer);
            properties.SetFloat("_ScaleFactor", scaleFactor);

            initialized = true;
            Debug.Log($"[SplatXR Grass GPU] Generated {GeneratedBladeCount:N0} grass blades ({GeneratedBladeCount * Mathf.Clamp(splatsPerBlade, 2, 12):N0} blade splats) + {GeneratedGroundSplatCount:N0} ground splats = {count:N0} total splats on {name}.", this);
        }

        private static ComputeBuffer Structured(int elements, int stride)
        {
            return new ComputeBuffer(elements, stride, ComputeBufferType.Structured);
        }

        public void RecordSort(CommandBuffer cmd, Camera camera)
        {
            if (!initialized) Initialize();
            if (!initialized || camera == null) return;

            Matrix4x4 localToWorld = transform.localToWorldMatrix;
            currentLocalToWorld = localToWorld;

            SetWindProperties();
            properties.SetFloat("_ScaleFactor", scaleFactor);

            bool needsSort = !hasSortCamera || sortEveryFrame;
            if (!needsSort && Time.unscaledTime - lastSortTime >= sortIntervalSeconds)
                needsSort = true;
            if (!needsSort && Vector3.Distance(camera.transform.position, lastCameraPosition) > 0.001f)
                needsSort = true;
            if (!needsSort && Quaternion.Angle(camera.transform.rotation, lastCameraRotation) > 0.05f)
                needsSort = true;
            if (!needsSort && !Mathf.Approximately(scaleFactor, lastScaleFactor))
                needsSort = true;
            if (!needsSort && MatrixChanged(localToWorld, lastLocalToWorld))
                needsSort = true;

            if (needsSort)
            {
                SortSplats(cmd, camera, localToWorld);
                lastSortTime = Time.unscaledTime;
                lastCameraPosition = camera.transform.position;
                lastCameraRotation = camera.transform.rotation;
                lastLocalToWorld = localToWorld;
                lastScaleFactor = scaleFactor;
                hasSortCamera = true;
            }

            properties.SetBuffer("_SortedIndices", indicesA);
        }

        public void RecordDraw(RasterCommandBuffer cmd, bool stereo)
        {
            if (!initialized || material == null) return;
            cmd.DrawProcedural(quadIndexBuffer, currentLocalToWorld, material, 0,
                MeshTopology.Triangles, 6, count, properties);
        }

        private void SetWindProperties()
        {
            float strength = windStrengthDegrees * Mathf.Deg2Rad;
            float flutter = windFlutterDegrees * Mathf.Deg2Rad;
            properties.SetVector("_GrassWindDirection", new Vector4(windDirection.x, 0f, windDirection.z, 0f));
            properties.SetFloat("_GrassWindTime", Time.time);
            properties.SetFloat("_GrassWindStrength", strength);
            properties.SetFloat("_GrassWindSpeed", windSpeed);
            properties.SetFloat("_GrassWindSpatial", windSpatialFrequency);
            properties.SetFloat("_GrassWindFlutter", flutter);
            properties.SetFloat("_GrassWindBendPower", windBendPower);
        }

        private void SortSplats(CommandBuffer cmd, Camera camera, Matrix4x4 localToWorld)
        {
            cmd.SetComputeIntParam(radixSort, "_ElementCount", count);
            cmd.SetComputeIntParam(radixSort, "_GroupCount", groupCount);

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

                ComputeBuffer swap = src;
                src = dst;
                dst = swap;
            }
            // Four 8-bit passes return the final sorted indices to indicesA.
        }

        private void GenerateSplatData(
            out Vector3[] positions,
            out Vector3[] colors,
            out float[] opacities,
            out Vector3[] cov03,
            out Vector3[] cov36,
            out Vector4[] windData)
        {
            int requestedBlades = Mathf.Clamp(bladeCount, 1, 20000);
            int segments = Mathf.Clamp(splatsPerBlade, 2, 16);
            float width = Mathf.Max(0.1f, fieldWidth);
            float depth = Mathf.Max(0.1f, fieldDepth);
            float heightMin = Mathf.Max(0.02f, Mathf.Min(bladeHeightMin, bladeHeightMax));
            float heightMax = Mathf.Max(heightMin, Mathf.Max(bladeHeightMin, bladeHeightMax));
            float leanMin = Mathf.Clamp(Mathf.Min(bladeLeanMinDegrees, bladeLeanMaxDegrees), 0f, 80f);
            float leanMax = Mathf.Clamp(Mathf.Max(bladeLeanMinDegrees, bladeLeanMaxDegrees), 0f, 80f);
            float halfWidthMin = Mathf.Max(0.0005f, Mathf.Min(bladeWidthMin, bladeWidthMax));
            float halfWidthMax = Mathf.Max(halfWidthMin, Mathf.Max(bladeWidthMin, bladeWidthMax));

            int bladeColumns = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(requestedBlades * width / depth)));
            int bladeRows = Mathf.Max(1, Mathf.CeilToInt(requestedBlades / (float)bladeColumns));
            int actualBlades = bladeColumns * bladeRows;

            int groundColumns = 0;
            int groundRows = 0;
            int actualGround = 0;
            float expandedWidth = width + Mathf.Max(0f, groundMargin) * 2f;
            float expandedDepth = depth + Mathf.Max(0f, groundMargin) * 2f;
            if (includeGroundLayer)
            {
                int requestedGround = Mathf.Clamp(groundSplatCount, 1, 8096);
                groundColumns = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(requestedGround * expandedWidth / expandedDepth)));
                groundRows = Mathf.Max(1, Mathf.CeilToInt(requestedGround / (float)groundColumns));
                actualGround = groundColumns * groundRows;
            }

            GeneratedBladeCount = actualBlades;
            GeneratedGroundSplatCount = actualGround;
            int total = actualBlades * segments + actualGround;

            positions = new Vector3[total];
            colors = new Vector3[total];
            opacities = new float[total];
            cov03 = new Vector3[total];
            cov36 = new Vector3[total];
            windData = new Vector4[total];

            System.Random rng = new System.Random(seed == 0 ? 1 : seed);
            Vector2 windXZ = new Vector2(windDirection.x, windDirection.z);
            if (windXZ.sqrMagnitude < 0.000001f) windXZ = new Vector2(1f, 0f);
            windXZ.Normalize();

            int cursor = 0;
            float curvature = Mathf.Max(1f, bladeCurvaturePower);
            float tipWidth = Mathf.Clamp(bladeTipWidthScale, 0.05f, 2f);
            float lengthSigma = Mathf.Max(0.05f, bladeLengthSigma);
            float tipLengthSigma = Mathf.Clamp(bladeTipLengthSigmaScale, 0.1f, 1f);
            float dryChance = Mathf.Clamp01(dryBladeChance);

            for (int row = 0; row < bladeRows; row++)
            {
                for (int col = 0; col < bladeColumns; col++)
                {
                    float jitterX = Next01(rng);
                    float jitterZ = Next01(rng);
                    float heightRoll = Next01(rng);
                    float leanRoll = Next01(rng);
                    float widthRoll = Next01(rng);
                    float azimuthRoll = Next01(rng);
                    float sideRoll = Next01(rng);
                    float warmthRoll = Next01(rng);
                    float dryRoll = Next01(rng);
                    float brightnessRoll = Next01(rng);
                    float opacityRoll = Next01(rng);

                    float u = (col + 0.12f + 0.76f * jitterX) / bladeColumns;
                    float v = (row + 0.12f + 0.76f * jitterZ) / bladeRows;
                    float x = fieldCenter.x + (u - 0.5f) * width;
                    float z = fieldCenter.z + (v - 0.5f) * depth;

                    float patch = 0.82f + 0.18f * Mathf.Sin(x * 1.45f + seed * 0.013f) * Mathf.Sin(z * 1.15f - seed * 0.019f);
                    float height = Mathf.Lerp(heightMin, heightMax, Mathf.Pow(heightRoll, 1.35f)) * patch;
                    float leanAngle = Mathf.Lerp(leanMin, leanMax, Mathf.Pow(leanRoll, 1.4f)) * Mathf.Deg2Rad;
                    float lean = Mathf.Tan(leanAngle);
                    float azimuth = azimuthRoll * Mathf.PI * 2f;
                    Vector2 leanDirection = new Vector2(Mathf.Cos(azimuth), Mathf.Sin(azimuth)) + windXZ * 0.28f;
                    if (leanDirection.sqrMagnitude < 0.0001f) leanDirection = windXZ;
                    leanDirection.Normalize();

                    float halfWidth = Mathf.Lerp(halfWidthMin, halfWidthMax, Mathf.Sqrt(widthRoll));
                    bool dry = dryRoll < dryChance;
                    float brightness = Mathf.Lerp(0.80f, 1.15f, brightnessRoll);
                    float opacityFactor = Mathf.Lerp(0.85f, 1.12f, opacityRoll);
                    float warmth = warmthRoll * 2f - 1f;
                    float sideAngle = sideRoll * Mathf.PI * 2f;
                    Vector3 sideReference = new Vector3(Mathf.Cos(sideAngle), 0f, Mathf.Sin(sideAngle));
                    Vector3 root = new Vector3(x, fieldCenter.y, z);

                    Color cRoot = dry ? dryRootColor : rootColor;
                    Color cMid = dry ? dryMidColor : midColor;
                    Color cTip = dry ? dryTipColor : tipColor;

                    for (int segment = 0; segment < segments; segment++)
                    {
                        float t = Mathf.Lerp(0.10f, 0.94f, (segment + 0.5f) / segments);
                        float horizontal = lean * height * Mathf.Pow(t, curvature);
                        Vector3 center = root + new Vector3(leanDirection.x * horizontal, height * t, leanDirection.y * horizontal);

                        float slope = lean * curvature * Mathf.Pow(t, curvature - 1f);
                        Vector3 tangent = new Vector3(leanDirection.x * slope, 1f, leanDirection.y * slope).normalized;
                        Vector3 side = sideReference - tangent * Vector3.Dot(sideReference, tangent);
                        if (side.sqrMagnitude < 0.000001f)
                        {
                            side = Vector3.Cross(tangent, Vector3.right);
                            if (side.sqrMagnitude < 0.000001f) side = Vector3.Cross(tangent, Vector3.forward);
                        }
                        side.Normalize();
                        Vector3 normal = Vector3.Cross(tangent, side).normalized;

                        float spacing = height / segments;
                        float sigmaLong = spacing * lengthSigma * Mathf.Lerp(1f, tipLengthSigma, t);
                        float sigmaWidth = halfWidth * Mathf.Lerp(1f, tipWidth, Mathf.Pow(t, 1.15f));
                        float sigmaThick = sigmaWidth * 0.72f;
                        float long2 = sigmaLong * sigmaLong;
                        float wide2 = sigmaWidth * sigmaWidth;
                        float thick2 = sigmaThick * sigmaThick;

                        float xx = long2 * tangent.x * tangent.x + wide2 * side.x * side.x + thick2 * normal.x * normal.x;
                        float xy = long2 * tangent.x * tangent.y + wide2 * side.x * side.y + thick2 * normal.x * normal.y;
                        float xz = long2 * tangent.x * tangent.z + wide2 * side.x * side.z + thick2 * normal.x * normal.z;
                        float yy = long2 * tangent.y * tangent.y + wide2 * side.y * side.y + thick2 * normal.y * normal.y;
                        float yz = long2 * tangent.y * tangent.z + wide2 * side.y * side.z + thick2 * normal.y * normal.z;
                        float zz = long2 * tangent.z * tangent.z + wide2 * side.z * side.z + thick2 * normal.z * normal.z;

                        Color color = t < 0.55f
                            ? Color.Lerp(cRoot, cMid, Mathf.SmoothStep(0f, 1f, t / 0.55f))
                            : Color.Lerp(cMid, cTip, Mathf.SmoothStep(0f, 1f, (t - 0.55f) / 0.45f));
                        color.r *= brightness * (1f + 0.10f * warmth);
                        color.g *= brightness;
                        color.b *= brightness * (1f - 0.10f * warmth);

                        positions[cursor] = center;
                        colors[cursor] = new Vector3(color.r, color.g, color.b);
                        opacities[cursor] = Mathf.Clamp01(bladeOpacity * Mathf.Lerp(1f, 0.68f, t) * opacityFactor);
                        cov03[cursor] = new Vector3(xx, xy, xz);
                        cov36[cursor] = new Vector3(yy, yz, zz);
                        windData[cursor] = new Vector4(root.x, root.y, root.z, t);
                        cursor++;
                    }
                }
            }

            float groundSigmaYBase = Mathf.Max(0.005f, groundPatchSize * 0.055f);
            for (int row = 0; row < groundRows; row++)
            {
                for (int col = 0; col < groundColumns; col++)
                {
                    float u = (col + 0.10f + 0.80f * Next01(rng)) / groundColumns;
                    float v = (row + 0.10f + 0.80f * Next01(rng)) / groundRows;
                    float x = fieldCenter.x + (u - 0.5f) * expandedWidth;
                    float z = fieldCenter.z + (v - 0.5f) * expandedDepth;
                    float size = Mathf.Max(0.05f, groundPatchSize) * Mathf.Lerp(0.75f, 1.30f, Next01(rng));
                    float sigmaY = groundSigmaYBase * Mathf.Lerp(0.6f, 1.2f, Next01(rng));
                    float brightness = Mathf.Lerp(0.82f, 1.15f, Next01(rng));
                    Color color = Color.Lerp(groundDarkColor, groundLightColor, Next01(rng));
                    color.r *= brightness;
                    color.g *= brightness;
                    color.b *= brightness;

                    positions[cursor] = new Vector3(x, fieldCenter.y - Mathf.Lerp(0.004f, 0.020f, Next01(rng)), z);
                    colors[cursor] = new Vector3(color.r, color.g, color.b);
                    opacities[cursor] = Mathf.Clamp01(groundOpacity * Mathf.Lerp(0.75f, 1.15f, Next01(rng)));
                    cov03[cursor] = new Vector3(size * size, 0f, 0f);
                    cov36[cursor] = new Vector3(sigmaY * sigmaY, 0f, size * size);
                    windData[cursor] = new Vector4(x, fieldCenter.y, z, 0f);
                    cursor++;
                }
            }
        }

        private static float Next01(System.Random rng)
        {
            return (float)rng.NextDouble();
        }

        private static bool MatrixChanged(Matrix4x4 a, Matrix4x4 b)
        {
            for (int i = 0; i < 16; i++)
                if (Mathf.Abs(a[i] - b[i]) > 0.0001f) return true;
            return false;
        }

        private void ReleaseBuffers()
        {
            Release(ref positionsBuffer);
            Release(ref colorsBuffer);
            Release(ref opacityBuffer);
            Release(ref cov03Buffer);
            Release(ref cov36Buffer);
            Release(ref windDataBuffer);
            Release(ref keysBuffer);
            Release(ref indicesA);
            Release(ref indicesB);
            Release(ref histogramsBuffer);
            Release(ref offsetsBuffer);
            Release(ref quadIndexBuffer);
            initialized = false;
            indicesInitialized = false;
            hasSortCamera = false;
            count = 0;
        }

        private static void Release(ref ComputeBuffer buffer)
        {
            if (buffer == null) return;
            buffer.Release();
            buffer = null;
        }

        private static void Release(ref GraphicsBuffer buffer)
        {
            if (buffer == null) return;
            buffer.Release();
            buffer = null;
        }
    }
}
