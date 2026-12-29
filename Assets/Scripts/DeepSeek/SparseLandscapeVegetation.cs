using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace DeepSeek.Landscape
{
    /// <summary>
    /// Scatters stylised low-poly conifers and shrubs on the living landscape.
    /// A vegetation chunk mirrors each terrain chunk. While its terrain is visible
    /// the plants are frozen; once the terrain has changed out of sight the scatter
    /// is rebuilt against the new height field, with a fresh recipe revision giving
    /// a new arrangement of species and positions.
    /// </summary>
    [ExecuteAlways]
    [DefaultExecutionOrder(100)]
    [DisallowMultipleComponent]
    public sealed class SparseLandscapeVegetation : MonoBehaviour
    {
        private struct PlantVertex
        {
            public Vector3 position;
            public Vector3 normal;
            public Color color;
        }

        private sealed class Prototype
        {
            public PlantVertex[] vertices;
        }

        private sealed class VegetationChunk
        {
            public int coordX;
            public int coordZ;
            public GameObject gameObject;
            public Mesh mesh;
            public MeshRenderer meshRenderer;
            public int recipeRevision;
            public int geometryVersion;
            public int plantCount;
            public int treeCount;
            public int shrubCount;
            public int refreshCount;
        }

        [Header("References")]
        [SerializeField] private FrustumRegeneratingLandscape landscape;
        [SerializeField] private Material vegetationMaterial;

        [Header("Sparse Scatter")]
        [SerializeField] private int vegetationSeed = 48271;
        [SerializeField, Range(3, 10)] private int scatterCells = 6;
        [SerializeField, Range(0f, 1f)] private float treeChance = 0.23f;
        [SerializeField, Range(0f, 1f)] private float shrubChance = 0.25f;
        [SerializeField, Range(0f, 1f)] private float goldenTreeChance = 0.16f;
        [SerializeField, Range(0f, 1f)] private float blueSpruceChance = 0.20f;
        [SerializeField, Range(0f, 1f)] private float autumnShrubChance = 0.22f;

        [Header("Where Plants Grow")]
        [SerializeField, Range(-2f, 10f)] private float treeLineHeight = 3.6f;
        [SerializeField, Range(-2f, 12f)] private float shrubLineHeight = 4.8f;
        [SerializeField, Range(0f, 1f)] private float maxTreeSlope = 0.34f;
        [SerializeField, Range(0f, 1f)] private float maxShrubSlope = 0.38f;
        [SerializeField, Range(0.2f, 2f)] private float slopeProbeDistance = 0.65f;
        [SerializeField, Range(1f, 20f)] private float treeExclusionRadius = 6f;
        [SerializeField, Range(1f, 20f)] private float shrubExclusionRadius = 4.6f;

        [Header("Instance Size")]
        [SerializeField, Range(0.3f, 2f)] private float treeScaleMin = 0.78f;
        [SerializeField, Range(0.3f, 2f)] private float treeScaleMax = 1.16f;
        [SerializeField, Range(0.3f, 2f)] private float shrubScaleMin = 0.78f;
        [SerializeField, Range(0.3f, 2f)] private float shrubScaleMax = 1.42f;
        [SerializeField, Range(0f, 10f)] private float maxTreeTilt = 2.2f;
        [SerializeField, Range(0f, 15f)] private float maxShrubTilt = 5f;

        private Prototype _pine;
        private Prototype _blueSpruce;
        private Prototype _goldenLarch;
        private Prototype _shrubGreen;
        private Prototype _shrubAutumn;
        private bool _prototypesReady;

        private VegetationChunk[] _chunks;
        private int _chunkSide;
        private bool _initialized;
        private bool _subscribed;
        private int _plantInstances;
        private int _treeInstances;
        private int _shrubInstances;
        private int _chunkRefreshes;
        private float _patternOffsetX;
        private float _patternOffsetZ;

        private readonly List<Vector3> _meshVertices = new List<Vector3>(1536);
        private readonly List<Vector3> _meshNormals = new List<Vector3>(1536);
        private readonly List<Color> _meshColors = new List<Color>(1536);
        private readonly List<int> _meshTriangles = new List<int>(1536);

        public bool IsReady => _initialized;
        public int PlantInstances => _plantInstances;
        public int TreeInstances => _treeInstances;
        public int ShrubInstances => _shrubInstances;
        public int ChunkRefreshes => _chunkRefreshes;
        public int ChunkCount => _chunks != null ? _chunks.Length : 0;

        public int GetChunkPlantCount(int coordX, int coordZ)
        {
            VegetationChunk chunk = GetChunk(coordX, coordZ);
            return chunk != null ? chunk.plantCount : 0;
        }

        public int GetChunkTreeCount(int coordX, int coordZ)
        {
            VegetationChunk chunk = GetChunk(coordX, coordZ);
            return chunk != null ? chunk.treeCount : 0;
        }

        public int GetChunkShrubCount(int coordX, int coordZ)
        {
            VegetationChunk chunk = GetChunk(coordX, coordZ);
            return chunk != null ? chunk.shrubCount : 0;
        }

        public int GetChunkRefreshCount(int coordX, int coordZ)
        {
            VegetationChunk chunk = GetChunk(coordX, coordZ);
            return chunk != null ? chunk.refreshCount : -1;
        }

        public int GetChunkRecipeRevision(int coordX, int coordZ)
        {
            VegetationChunk chunk = GetChunk(coordX, coordZ);
            return chunk != null ? chunk.recipeRevision : -1;
        }

        public int GetChunkGeometryVersion(int coordX, int coordZ)
        {
            VegetationChunk chunk = GetChunk(coordX, coordZ);
            return chunk != null ? chunk.geometryVersion : -1;
        }

        private VegetationChunk GetChunk(int coordX, int coordZ)
        {
            if (_chunks == null || coordX < 0 || coordZ < 0 || coordX >= _chunkSide || coordZ >= _chunkSide)
            {
                return null;
            }

            return _chunks[coordZ * _chunkSide + coordX];
        }

        private void OnEnable()
        {
            ResolveLandscape();
            Subscribe();
            RebuildAll();
        }

        private void OnDisable()
        {
            Unsubscribe();
            CleanupGenerated();
        }

        private void OnDestroy()
        {
            Unsubscribe();
            CleanupGenerated();
        }

#if UNITY_EDITOR
        private void OnValidate()
        {
            if (Application.isPlaying || !isActiveAndEnabled)
            {
                return;
            }

            UnityEditor.EditorApplication.delayCall += RefreshPreviewAfterValidation;
        }

        private void RefreshPreviewAfterValidation()
        {
            if (this == null || Application.isPlaying || !isActiveAndEnabled)
            {
                return;
            }

            RebuildAll();
        }
#endif

        private void ResolveLandscape()
        {
            if (landscape != null)
            {
                return;
            }

            landscape = GetComponent<FrustumRegeneratingLandscape>();
            if (landscape == null)
            {
                landscape = FindAnyObjectByType<FrustumRegeneratingLandscape>();
            }
        }

        private void Subscribe()
        {
            if (!_subscribed && landscape != null)
            {
                landscape.TerrainRebuilt += HandleTerrainRebuilt;
                _subscribed = true;
            }
        }

        private void Unsubscribe()
        {
            if (_subscribed && landscape != null)
            {
                landscape.TerrainRebuilt -= HandleTerrainRebuilt;
            }

            _subscribed = false;
        }

        private void HandleTerrainRebuilt()
        {
            if (isActiveAndEnabled)
            {
                RebuildAll();
            }
        }

        private void Update()
        {
            if (!Application.isPlaying || !_initialized || landscape == null || !landscape.IsReady)
            {
                return;
            }

            int side = landscape.ChunksPerSide;
            if (side <= 0 || side != _chunkSide || _chunks == null || _chunks.Length != side * side)
            {
                RebuildAll();
                return;
            }

            for (int i = 0; i < _chunks.Length; i++)
            {
                VegetationChunk chunk = _chunks[i];
                int revision = landscape.GetChunkRevision(chunk.coordX, chunk.coordZ);
                int geometryVersion = landscape.GetChunkGeometryVersion(chunk.coordX, chunk.coordZ);
                if (revision == chunk.recipeRevision && geometryVersion == chunk.geometryVersion)
                {
                    continue;
                }

                // Visible terrain is frozen by the landscape component. Never
                // rebuild its vegetation either; hidden chunks catch up first.
                if (landscape.IsChunkVisible(chunk.coordX, chunk.coordZ))
                {
                    continue;
                }

                BuildChunkVegetation(chunk, revision, geometryVersion, true);
            }
        }

        private void RebuildAll()
        {
            ResolveLandscape();
            Subscribe();

            if (landscape == null || !landscape.IsReady || vegetationMaterial == null)
            {
                return;
            }

            int side = landscape.ChunksPerSide;
            if (side <= 0)
            {
                return;
            }

            if (!_prototypesReady || _pine == null || _blueSpruce == null || _goldenLarch == null || _shrubGreen == null || _shrubAutumn == null)
            {
                BuildPrototypes();
            }

            uint patternSeed = MixSeed(unchecked((uint)vegetationSeed) ^ unchecked((uint)landscape.WorldSeed) ^ 0x51ED270Bu);
            if (patternSeed == 0u)
            {
                patternSeed = 0x8F3C2A11u;
            }

            _patternOffsetX = Next01(ref patternSeed) * 43f;
            _patternOffsetZ = Next01(ref patternSeed) * 43f;

            CleanupGenerated();

            _chunkSide = side;
            _chunks = new VegetationChunk[side * side];
            for (int cz = 0; cz < side; cz++)
            {
                for (int cx = 0; cx < side; cx++)
                {
                    VegetationChunk chunk = CreateVegetationChunk(cx, cz);
                    _chunks[cz * side + cx] = chunk;
                    BuildChunkVegetation(
                        chunk,
                        landscape.GetChunkRevision(cx, cz),
                        landscape.GetChunkGeometryVersion(cx, cz),
                        false);
                }
            }

            _initialized = true;
        }

        private void CleanupGenerated()
        {
            _initialized = false;

            if (_chunks != null)
            {
                for (int i = 0; i < _chunks.Length; i++)
                {
                    VegetationChunk chunk = _chunks[i];
                    if (chunk == null)
                    {
                        continue;
                    }

                    DestroyGeneratedObject(chunk.gameObject);
                    DestroyGeneratedObject(chunk.mesh);
                }
            }

            _chunks = null;
            _chunkSide = 0;
            _plantInstances = 0;
            _treeInstances = 0;
            _shrubInstances = 0;
            _chunkRefreshes = 0;
        }

        private static void DestroyGeneratedObject(UnityEngine.Object target)
        {
            if (target == null)
            {
                return;
            }

            if (Application.isPlaying)
            {
                Destroy(target);
            }
            else
            {
                DestroyImmediate(target);
            }
        }

        private VegetationChunk CreateVegetationChunk(int coordX, int coordZ)
        {
            Vector3 center = landscape.GetChunkCenter(coordX, coordZ);
            GameObject vegetationObject = new GameObject($"Vegetation_{coordX:00}_{coordZ:00}");
            bool editing = !Application.isPlaying;
            if (editing)
            {
                vegetationObject.hideFlags = HideFlags.DontSave | HideFlags.HideInHierarchy;
            }

            vegetationObject.transform.SetParent(transform, false);
            vegetationObject.transform.position = new Vector3(center.x, 0f, center.z);
            vegetationObject.transform.rotation = Quaternion.identity;
            vegetationObject.transform.localScale = Vector3.one;

            Mesh mesh = new Mesh
            {
                name = $"LivingVegetationChunk_{coordX:00}_{coordZ:00}",
                indexFormat = IndexFormat.UInt16
            };
            if (editing)
            {
                mesh.hideFlags = HideFlags.DontSave;
            }

            mesh.MarkDynamic();

            MeshFilter meshFilter = vegetationObject.AddComponent<MeshFilter>();
            meshFilter.sharedMesh = mesh;

            MeshRenderer meshRenderer = vegetationObject.AddComponent<MeshRenderer>();
            meshRenderer.sharedMaterial = vegetationMaterial;
            meshRenderer.shadowCastingMode = ShadowCastingMode.On;
            meshRenderer.receiveShadows = true;
            meshRenderer.lightProbeUsage = LightProbeUsage.Off;
            meshRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            meshRenderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;

            return new VegetationChunk
            {
                coordX = coordX,
                coordZ = coordZ,
                gameObject = vegetationObject,
                mesh = mesh,
                meshRenderer = meshRenderer
            };
        }

        private void BuildChunkVegetation(VegetationChunk chunk, int revision, int geometryVersion, bool countRefresh)
        {
            _meshVertices.Clear();
            _meshNormals.Clear();
            _meshColors.Clear();

            int trees = 0;
            int shrubs = 0;
            float chunkSize = landscape.ChunkSizeMeters;
            float halfSize = chunkSize * 0.5f;
            int cells = Mathf.Clamp(scatterCells, 3, 10);
            float cellSize = chunkSize / cells;
            Vector3 center = landscape.GetChunkCenter(chunk.coordX, chunk.coordZ);
            Vector3 domain = landscape.DomainOrigin;

            uint chunkSeed = MixSeed(unchecked((uint)vegetationSeed) ^ 0x6C8E9CF5u);
            chunkSeed = MixSeed(chunkSeed ^ unchecked((uint)landscape.WorldSeed));
            chunkSeed = MixSeed(chunkSeed ^ unchecked(((uint)(chunk.coordX + 19) * 0x9E3779B1u) ^ ((uint)(chunk.coordZ + 37) * 0x85EBCA77u)));
            chunkSeed = MixSeed(chunkSeed ^ unchecked((uint)(revision + 1) * 0xC2B2AE3Du));

            for (int gz = 0; gz < cells; gz++)
            {
                for (int gx = 0; gx < cells; gx++)
                {
                    uint state = MixSeed(chunkSeed ^ unchecked(((uint)(gx + 3) * 0x27D4EB2Fu) ^ ((uint)(gz + 7) * 0x165667B1u)));
                    if (state == 0u)
                    {
                        state = 0xA341316Cu;
                    }

                    float jitterX = Next01(ref state);
                    float jitterZ = Next01(ref state);
                    float treeRoll = Next01(ref state);
                    float shrubRoll = Next01(ref state);
                    float speciesRoll = Next01(ref state);
                    float scaleRoll = Next01(ref state);
                    float yawRoll = Next01(ref state);
                    float aspectRoll = Next01(ref state);
                    float tiltRoll = Next01(ref state);
                    float brightnessRoll = Next01(ref state);
                    float extraRoll = Next01(ref state);
                    float tiltRollZ = Next01(ref state);

                    float localX = -halfSize + (gx + 0.24f + 0.52f * jitterX) * cellSize;
                    float localZ = -halfSize + (gz + 0.24f + 0.52f * jitterZ) * cellSize;
                    float worldX = center.x + localX;
                    float worldZ = center.z + localZ;
                    float height = landscape.GetHeightAtWorld(worldX, worldZ);
                    float elevation = height - domain.y;

                    float pattern = DensityPattern(worldX - domain.x, worldZ - domain.z);
                    float pattern01 = Mathf.Clamp01(pattern * 0.5f + 0.5f);
                    float treeFactor = Mathf.Lerp(0.45f, 1.18f, pattern01);
                    float shrubFactor = Mathf.Lerp(1.10f, 0.68f, pattern01);

                    if (treeRoll < treeChance * treeFactor)
                    {
                        float dx = worldX - domain.x;
                        float dz = worldZ - domain.z;
                        float distanceFromFocus = Mathf.Sqrt(dx * dx + dz * dz);
                        if (distanceFromFocus >= treeExclusionRadius &&
                            elevation <= treeLineHeight &&
                            IsSlopeAllowed(worldX, worldZ, maxTreeSlope))
                        {
                            Prototype prototype;
                            if (speciesRoll < goldenTreeChance)
                            {
                                prototype = _goldenLarch;
                            }
                            else if (speciesRoll < goldenTreeChance + blueSpruceChance)
                            {
                                prototype = _blueSpruce;
                            }
                            else
                            {
                                prototype = _pine;
                            }

                            float scale = Mathf.Lerp(treeScaleMin, treeScaleMax, scaleRoll);
                            float horizontal = Mathf.Lerp(0.90f, 1.12f, aspectRoll);
                            float vertical = Mathf.Lerp(0.92f, 1.12f, extraRoll);
                            Vector3 instanceScale = new Vector3(scale * horizontal, scale * vertical, scale * horizontal);
                            Quaternion rotation = Quaternion.Euler(
                                (tiltRoll * 2f - 1f) * maxTreeTilt,
                                yawRoll * 360f,
                                (tiltRollZ * 2f - 1f) * maxTreeTilt);
                            float brightness = Mathf.Lerp(0.84f, 1.12f, brightnessRoll);
                            AppendInstance(prototype, new Vector3(localX, height, localZ), rotation, instanceScale, brightness);
                            trees++;
                        }
                    }
                    else if (shrubRoll < shrubChance * shrubFactor)
                    {
                        float dx = worldX - domain.x;
                        float dz = worldZ - domain.z;
                        float distanceFromFocus = Mathf.Sqrt(dx * dx + dz * dz);
                        if (distanceFromFocus >= shrubExclusionRadius &&
                            elevation <= shrubLineHeight &&
                            IsSlopeAllowed(worldX, worldZ, maxShrubSlope))
                        {
                            Prototype prototype = speciesRoll < autumnShrubChance ? _shrubAutumn : _shrubGreen;
                            float scale = Mathf.Lerp(shrubScaleMin, shrubScaleMax, scaleRoll);
                            float horizontal = Mathf.Lerp(0.85f, 1.20f, aspectRoll);
                            float vertical = Mathf.Lerp(0.80f, 1.15f, extraRoll);
                            Vector3 instanceScale = new Vector3(scale * horizontal, scale * vertical, scale * horizontal);
                            Quaternion rotation = Quaternion.Euler(
                                (tiltRoll * 2f - 1f) * maxShrubTilt,
                                yawRoll * 360f,
                                (tiltRollZ * 2f - 1f) * maxShrubTilt);
                            float brightness = Mathf.Lerp(0.85f, 1.12f, brightnessRoll);
                            AppendInstance(prototype, new Vector3(localX, height - 0.02f, localZ), rotation, instanceScale, brightness);
                            shrubs++;
                        }
                    }
                }
            }

            int vertexCount = _meshVertices.Count;
            if (vertexCount == 0)
            {
                chunk.mesh.Clear();
                chunk.meshRenderer.enabled = false;
            }
            else
            {
                _meshTriangles.Clear();
                for (int i = 0; i < vertexCount; i++)
                {
                    _meshTriangles.Add(i);
                }

                chunk.mesh.Clear();
                chunk.mesh.SetVertices(_meshVertices);
                chunk.mesh.SetNormals(_meshNormals);
                chunk.mesh.SetColors(_meshColors);
                chunk.mesh.SetTriangles(_meshTriangles, 0, true);
                chunk.mesh.RecalculateBounds();
                Bounds bounds = chunk.mesh.bounds;
                bounds.Expand(new Vector3(4f, 6f, 4f));
                chunk.mesh.bounds = bounds;
                chunk.meshRenderer.enabled = true;
            }

            _treeInstances += trees - chunk.treeCount;
            _shrubInstances += shrubs - chunk.shrubCount;
            _plantInstances = _treeInstances + _shrubInstances;
            chunk.treeCount = trees;
            chunk.shrubCount = shrubs;
            chunk.plantCount = trees + shrubs;
            chunk.recipeRevision = revision;
            chunk.geometryVersion = geometryVersion;
            if (countRefresh)
            {
                chunk.refreshCount++;
                _chunkRefreshes++;
            }
        }

        private bool IsSlopeAllowed(float worldX, float worldZ, float maxSlope)
        {
            float probe = Mathf.Max(0.2f, slopeProbeDistance);
            float heightLeft = landscape.GetHeightAtWorld(worldX - probe, worldZ);
            float heightRight = landscape.GetHeightAtWorld(worldX + probe, worldZ);
            float heightBack = landscape.GetHeightAtWorld(worldX, worldZ - probe);
            float heightFront = landscape.GetHeightAtWorld(worldX, worldZ + probe);
            float dx = (heightRight - heightLeft) / (2f * probe);
            float dz = (heightFront - heightBack) / (2f * probe);
            float normalY = 1f / Mathf.Sqrt(1f + dx * dx + dz * dz);
            return 1f - normalY <= maxSlope;
        }

        private float DensityPattern(float x, float z)
        {
            float a = Mathf.Sin((x + _patternOffsetX) * 0.094f + Mathf.Sin((z + _patternOffsetZ) * 0.071f) * 1.6f);
            float b = Mathf.Sin((z + _patternOffsetZ) * 0.083f + Mathf.Sin((x + _patternOffsetX) * 0.057f) * 1.4f);
            return Mathf.Clamp(a * 0.58f + b * 0.42f, -1f, 1f);
        }

        private void AppendInstance(Prototype prototype, Vector3 basePosition, Quaternion rotation, Vector3 scale, float brightness)
        {
            PlantVertex[] vertices = prototype.vertices;
            for (int i = 0; i < vertices.Length; i++)
            {
                PlantVertex vertex = vertices[i];
                Vector3 localPosition = Vector3.Scale(vertex.position, scale);
                Vector3 localNormal = new Vector3(vertex.normal.x / scale.x, vertex.normal.y / scale.y, vertex.normal.z / scale.z);
                Vector3 normal = rotation * localNormal;
                normal.Normalize();
                Color color = vertex.color;
                color.r *= brightness;
                color.g *= brightness;
                color.b *= brightness;

                _meshVertices.Add(basePosition + rotation * localPosition);
                _meshNormals.Add(normal);
                _meshColors.Add(color);
            }
        }

        private void BuildPrototypes()
        {
            _pine = BuildConifer(Hex("#1A4637"), Hex("#2F6750"), Hex("#5A8A6C"));
            _blueSpruce = BuildConifer(Hex("#1B3B44"), Hex("#2E5B66"), Hex("#638D98"));
            _goldenLarch = BuildConifer(Hex("#6C4C20"), Hex("#B4802D"), Hex("#EDBD58"));
            _shrubGreen = BuildShrub(Hex("#213D2C"), Hex("#48653A"), Hex("#81955A"));
            _shrubAutumn = BuildShrub(Hex("#3F3521"), Hex("#74612F"), Hex("#B69A52"));
            _prototypesReady = true;
        }

        private static Prototype BuildConifer(Color low, Color middle, Color high)
        {
            List<PlantVertex> vertices = new List<PlantVertex>(112);
            Color trunkColor = Hex("#4D3A2C");

            AddTrunk(vertices, trunkColor, 0.13f, 0.065f, -0.14f, 1.52f, 6);

            float[] tierBaseY = { 0.80f, 1.64f, 2.36f };
            float[] tierRadius = { 0.96f, 0.77f, 0.55f };
            float[] tierHeight = { 1.80f, 1.60f, 1.52f };
            Color[] tierBaseColor = { Multiply(low, 0.82f), Multiply(low, 1.02f), Multiply(middle, 0.95f) };
            Color[] tierTipColor = { Multiply(low, 1.18f), Multiply(middle, 1.02f), Multiply(high, 1.05f) };

            for (int tier = 0; tier < 3; tier++)
            {
                AddConeTier(
                    vertices,
                    tierBaseY[tier],
                    tierRadius[tier],
                    tierHeight[tier],
                    7,
                    tierBaseColor[tier],
                    tierTipColor[tier],
                    0.25f + 0.15f * tier,
                    0.52f + 0.21f * tier,
                    (uint)(tier * 31 + 11));
            }

            return new Prototype { vertices = vertices.ToArray() };
        }

        private static void AddTrunk(List<PlantVertex> vertices, Color color, float radiusBottom, float radiusTop, float yBottom, float yTop, int segments)
        {
            for (int i = 0; i < segments; i++)
            {
                float angle0 = i * Mathf.PI * 2f / segments;
                float angle1 = (i + 1) * Mathf.PI * 2f / segments;
                float c0 = Mathf.Cos(angle0);
                float s0 = Mathf.Sin(angle0);
                float c1 = Mathf.Cos(angle1);
                float s1 = Mathf.Sin(angle1);

                Vector3 b0 = new Vector3(c0 * radiusBottom, yBottom, s0 * radiusBottom);
                Vector3 b1 = new Vector3(c1 * radiusBottom, yBottom, s1 * radiusBottom);
                Vector3 t0 = new Vector3(c0 * radiusTop, yTop, s0 * radiusTop);
                Vector3 t1 = new Vector3(c1 * radiusTop, yTop, s1 * radiusTop);

                float shade = 0.86f + 0.14f * ((i * 37) % segments) / Mathf.Max(1f, segments - 1f);
                Color shaded = Multiply(color, shade);
                shaded.a = 0f;
                AddTriangle(vertices, b0, t0, t1, shaded, shaded, shaded);
                AddTriangle(vertices, b0, t1, b1, shaded, shaded, shaded);
            }
        }

        private static void AddConeTier(List<PlantVertex> vertices, float baseY, float radius, float height, int segments, Color baseColor, Color tipColor, float baseSway, float tipSway, uint variationSeed)
        {
            Vector3 apex = new Vector3(0f, baseY + height, 0f);
            for (int i = 0; i < segments; i++)
            {
                float angle0 = i * Mathf.PI * 2f / segments;
                float angle1 = (i + 1) * Mathf.PI * 2f / segments;
                float radius0 = radius * (((i & 1) == 0) ? 1.04f : 0.92f);
                float radius1 = radius * ((((i + 1) & 1) == 0) ? 1.04f : 0.92f);
                Vector3 b0 = new Vector3(Mathf.Cos(angle0) * radius0, baseY, Mathf.Sin(angle0) * radius0);
                Vector3 b1 = new Vector3(Mathf.Cos(angle1) * radius1, baseY, Mathf.Sin(angle1) * radius1);

                float variation = 0.92f + 0.11f * Hash01(unchecked((uint)(i * 73 + 19) * 0x9E3779B9u ^ variationSeed));
                Color faceBase = Multiply(baseColor, variation);
                Color faceTip = Multiply(tipColor, variation);
                faceBase.a = baseSway;
                faceTip.a = tipSway;
                AddTriangle(vertices, b0, apex, b1, faceBase, faceTip, faceBase);
            }
        }

        private static Prototype BuildShrub(Color dark, Color middle, Color light)
        {
            List<PlantVertex> vertices = new List<PlantVertex>(256);
            Vector3[] raw =
            {
                new Vector3(-1f, 1.61803399f, 0f), new Vector3(1f, 1.61803399f, 0f),
                new Vector3(-1f, -1.61803399f, 0f), new Vector3(1f, -1.61803399f, 0f),
                new Vector3(0f, -1f, 1.61803399f), new Vector3(0f, 1f, 1.61803399f),
                new Vector3(0f, -1f, -1.61803399f), new Vector3(0f, 1f, -1.61803399f),
                new Vector3(1.61803399f, 0f, -1f), new Vector3(1.61803399f, 0f, 1f),
                new Vector3(-1.61803399f, 0f, -1f), new Vector3(-1.61803399f, 0f, 1f)
            };
            float inverseNorm = 1f / 1.902113f;
            Vector3[] ico = new Vector3[raw.Length];
            for (int i = 0; i < raw.Length; i++)
            {
                ico[i] = raw[i] * inverseNorm;
            }

            int[] faces =
            {
                0, 11, 5, 0, 5, 1, 0, 1, 7, 0, 7, 10, 0, 10, 11,
                1, 5, 9, 5, 11, 4, 11, 10, 2, 10, 7, 6, 7, 1, 8,
                3, 9, 4, 3, 4, 2, 3, 2, 6, 3, 6, 8, 3, 8, 9,
                4, 9, 5, 2, 4, 11, 6, 2, 10, 8, 6, 7, 9, 8, 1
            };

            Vector3[] centers =
            {
                new Vector3(0f, 0.47f, 0f),
                new Vector3(0.34f, 0.38f, 0.11f),
                new Vector3(-0.33f, 0.36f, -0.08f),
                new Vector3(0.04f, 0.72f, -0.12f)
            };
            Vector3[] radii =
            {
                new Vector3(0.52f, 0.45f, 0.50f),
                new Vector3(0.36f, 0.34f, 0.35f),
                new Vector3(0.34f, 0.32f, 0.34f),
                new Vector3(0.29f, 0.31f, 0.30f)
            };
            float[] shades = { 1f, 0.94f, 0.87f, 1.03f };

            for (int blob = 0; blob < centers.Length; blob++)
            {
                for (int face = 0; face < faces.Length; face += 3)
                {
                    Vector3 p0 = centers[blob] + Vector3.Scale(ico[faces[face]], radii[blob]);
                    Vector3 p1 = centers[blob] + Vector3.Scale(ico[faces[face + 1]], radii[blob]);
                    Vector3 p2 = centers[blob] + Vector3.Scale(ico[faces[face + 2]], radii[blob]);
                    Vector3 centroid = (p0 + p1 + p2) / 3f;
                    Vector3 cross = Vector3.Cross(p1 - p0, p2 - p0);
                    if (Vector3.Dot(cross, centroid - centers[blob]) < 0f)
                    {
                        Vector3 temp = p1;
                        p1 = p2;
                        p2 = temp;
                    }

                    float faceShade = shades[blob] * (0.93f + 0.10f * Hash01(unchecked((uint)(blob * 1009 + face * 131 + 17))));
                    Color c0 = ShrubColor(p0, centers[blob], radii[blob].y, dark, middle, light, faceShade);
                    Color c1 = ShrubColor(p1, centers[blob], radii[blob].y, dark, middle, light, faceShade);
                    Color c2 = ShrubColor(p2, centers[blob], radii[blob].y, dark, middle, light, faceShade);
                    AddTriangle(vertices, p0, p1, p2, c0, c1, c2);
                }
            }

            return new Prototype { vertices = vertices.ToArray() };
        }

        private static Color ShrubColor(Vector3 point, Vector3 center, float radiusY, Color dark, Color middle, Color light, float shade)
        {
            float t = Mathf.Clamp01(0.5f + (point.y - center.y) / (2f * radiusY));
            Color color = t < 0.5f ? Color.Lerp(dark, middle, t * 2f) : Color.Lerp(middle, light, (t - 0.5f) * 2f);
            color = Multiply(color, shade);
            color.a = 0.22f + 0.28f * t;
            return color;
        }

        private static void AddTriangle(List<PlantVertex> vertices, Vector3 a, Vector3 b, Vector3 c, Color ca, Color cb, Color cc)
        {
            Vector3 normal = Vector3.Cross(b - a, c - a);
            if (normal.sqrMagnitude < 0.0000001f)
            {
                return;
            }

            normal.Normalize();
            vertices.Add(new PlantVertex { position = a, normal = normal, color = ca });
            vertices.Add(new PlantVertex { position = b, normal = normal, color = cb });
            vertices.Add(new PlantVertex { position = c, normal = normal, color = cc });
        }

        private static Color Hex(string hex)
        {
            if (!ColorUtility.TryParseHtmlString(hex, out Color color))
            {
                return Color.magenta;
            }

            return color.linear;
        }

        private static Color Multiply(Color color, float factor)
        {
            return new Color(color.r * factor, color.g * factor, color.b * factor, color.a);
        }

        private static float Next01(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            if (state == 0u)
            {
                state = 0x9E3779B9u;
            }

            return (state & 0x00FFFFFFu) / 16777216f;
        }

        private static uint MixSeed(uint value)
        {
            unchecked
            {
                value ^= value >> 16;
                value *= 0x7FEB352Du;
                value ^= value >> 15;
                value *= 0x846CA68Bu;
                value ^= value >> 16;
            }

            return value;
        }

        private static float Hash01(uint value)
        {
            return (MixSeed(value) & 0x00FFFFFFu) / 16777216f;
        }
    }
}
