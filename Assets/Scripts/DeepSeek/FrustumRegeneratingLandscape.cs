using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace DeepSeek.Landscape
{
    /// <summary>
    /// A continuous height-field landscape split into a grid of chunks.
    /// Chunks inside the camera frustum are frozen. A chunk that stays outside the
    /// frustum for a short grace period receives a new procedural recipe, then its
    /// new shape is harmonically blended into the surrounding frozen terrain.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class FrustumRegeneratingLandscape : MonoBehaviour
    {
        public enum TerrainStyle
        {
            Rolling = 0,
            Ridged = 1,
            Dunes = 2
        }

        [Serializable]
        private struct GenerationRecipe
        {
            public uint seed;
            public TerrainStyle style;
            public float frequencyScale;
            public float amplitudeScale;
        }

        private sealed class Chunk
        {
            public int coordX;
            public int coordZ;
            public GameObject gameObject;
            public Mesh mesh;
            public MeshRenderer meshRenderer;
            public Bounds bounds;
            public bool visible;
            public bool pendingRegeneration;
            public bool inCurrentBatch;
            public float hiddenSince;
            public int recipeRevision;
            public int geometryVersion;
            public GenerationRecipe recipe;
        }

        private const float MaxShapedNoise = 1.15f;
        private const float MaxRecipeAmplitude = 1.15f;
        private const int EdgeDistanceLimit = 1 << 20;

        [Header("Scene References")]
        [SerializeField] private Camera viewer;
        [SerializeField] private Material landscapeMaterial;

        [Header("Terrain Domain")]
        [SerializeField, Range(5, 15)] private int chunksPerSide = 11;
        [SerializeField, Range(8f, 64f)] private float chunkSize = 24f;
        [SerializeField, Range(4, 32)] private int cellsPerChunk = 16;
        [SerializeField] private Vector3 domainOrigin = Vector3.zero;

        [Header("Landscape Character")]
        [SerializeField] private int worldSeed = 20261227;
        [SerializeField, Range(1f, 12f)] private float relief = 6f;
        [SerializeField, Range(0.004f, 0.09f)] private float noiseFrequency = 0.018f;
        [SerializeField, Range(-10f, 2f)] private float basinFloor = -3f;
        [SerializeField, Range(0f, 10f)] private float outerRise = 3.4f;
        [SerializeField, Range(0.05f, 0.8f)] private float valleyReliefFactor = 0.22f;
        [SerializeField, Range(4f, 60f)] private float reliefRampStart = 5f;
        [SerializeField, Range(12f, 110f)] private float reliefRampEnd = 46f;
        [SerializeField, Range(2, 6)] private int octaves = 4;
        [SerializeField, Range(1.2f, 2.8f)] private float lacunarity = 2.03f;
        [SerializeField, Range(0.25f, 0.65f)] private float persistence = 0.48f;

        [Header("Frustum Regeneration")]
        [SerializeField] private bool regenerateWhenUnseen = true;
        [SerializeField, Range(0f, 4f)] private float visibilityPadding = 0.75f;
        [SerializeField, Range(0f, 5f)] private float offscreenGraceSeconds = 0.45f;
        [SerializeField, Range(1, 32)] private int maxChunksPerRegeneration = 6;
        [SerializeField, Range(1f, 24f)] private float transitionBand = 6f;
        [SerializeField, Range(8, 200)] private int relaxationIterations = 64;
        [SerializeField, Range(0.1f, 4f)] private float shapeFidelity = 1.2f;

        private int _side;
        private int _totalSamples;
        private int _cellsPerChunk;
        private int _verticesPerChunk;
        private float _chunkSize;
        private float _cellSize;
        private float _domainSize;
        private float _minPossibleElevation;
        private float _maxPossibleElevation;

        private Chunk[] _chunks;
        private GenerationRecipe _worldRecipe;
        private uint _randomState;
        private bool _initialized;
        private bool _visibilityInitialized;
        private bool _hasProtectedSamples;

        private float[] _heights;
        private float[] _work;
        private float[] _targetSums;
        private int[] _targetCounts;
        private int[] _distanceToSeed;
        private int[] _distanceToProtected;
        private int[] _queue;
        private int[] _regionNodes;
        private bool[] _visibleSamples;
        private bool[] _protectedSamples;
        private bool[] _sampleChanged;
        private Vector3[] _meshVertices;
        private Vector3[] _meshNormals;
        private int[] _meshTriangles;
        private Plane[] _frustumPlanes;
        private readonly System.Collections.Generic.List<Chunk> _eligible = new System.Collections.Generic.List<Chunk>(32);

        private int _visibleChunkCount;
        private int _hiddenChunkCount;
        private int _pendingChunkCount;
        private int _chunksReinvented;
        private int _regenerationBatches;
        private int _lastBatchSize;
        private int _neighbourRefreshes;

        public int TotalChunks => _chunks != null ? _chunks.Length : 0;
        public int VisibleChunkCount => _visibleChunkCount;
        public int HiddenChunkCount => _hiddenChunkCount;
        public int PendingRegenerationCount => _pendingChunkCount;
        public int ChunksReinvented => _chunksReinvented;
        public int RegenerationBatches => _regenerationBatches;
        public int LastBatchSize => _lastBatchSize;
        public int NeighbourRefreshes => _neighbourRefreshes;
        public float TransitionBandMeters => transitionBand;
        public bool IsReady => _initialized;
        public int ChunksPerSide => chunksPerSide;
        public float ChunkSizeMeters => _chunkSize > 0f ? _chunkSize : chunkSize;
        public Vector3 DomainOrigin => domainOrigin;
        public int WorldSeed => worldSeed;

        /// <summary>Raised after the terrain preview or runtime lattice has been rebuilt.</summary>
        public event Action TerrainRebuilt;

        /// <summary>Assigns the camera used for frustum tests. Call before enabling the component.</summary>
        public void SetViewer(Camera newViewer)
        {
            viewer = newViewer;
        }

        public int GetChunkRevision(int coordX, int coordZ)
        {
            Chunk chunk = GetChunk(coordX, coordZ);
            return chunk != null ? chunk.recipeRevision : -1;
        }

        public int GetChunkGeometryVersion(int coordX, int coordZ)
        {
            Chunk chunk = GetChunk(coordX, coordZ);
            return chunk != null ? chunk.geometryVersion : -1;
        }

        public bool IsChunkVisible(int coordX, int coordZ)
        {
            Chunk chunk = GetChunk(coordX, coordZ);
            return chunk != null && chunk.visible;
        }

        public bool IsChunkPending(int coordX, int coordZ)
        {
            Chunk chunk = GetChunk(coordX, coordZ);
            return chunk != null && chunk.pendingRegeneration;
        }

        public Vector3 GetChunkCenter(int coordX, int coordZ)
        {
            float size = _chunkSize > 0f ? _chunkSize : chunkSize;
            float domain = chunksPerSide * size;
            return domainOrigin + new Vector3(
                (coordX + 0.5f) * size - domain * 0.5f,
                0f,
                (coordZ + 0.5f) * size - domain * 0.5f);
        }

        public float GetHeightAtWorld(float worldX, float worldZ)
        {
            if (!_initialized)
            {
                return float.NaN;
            }

            float sampleX = Mathf.Clamp((worldX - domainOrigin.x + _domainSize * 0.5f) / _cellSize, 0f, _side - 1);
            float sampleZ = Mathf.Clamp((worldZ - domainOrigin.z + _domainSize * 0.5f) / _cellSize, 0f, _side - 1);
            int x0 = Mathf.Min((int)sampleX, _side - 2);
            int z0 = Mathf.Min((int)sampleZ, _side - 2);
            float tx = sampleX - x0;
            float tz = sampleZ - z0;
            float h00 = _heights[z0 * _side + x0];
            float h10 = _heights[z0 * _side + x0 + 1];
            float h01 = _heights[(z0 + 1) * _side + x0];
            float h11 = _heights[(z0 + 1) * _side + x0 + 1];
            return domainOrigin.y + Mathf.Lerp(Mathf.Lerp(h00, h10, tx), Mathf.Lerp(h01, h11, tx), tz);
        }

        private Chunk GetChunk(int coordX, int coordZ)
        {
            if (_chunks == null || coordX < 0 || coordZ < 0 || coordX >= chunksPerSide || coordZ >= chunksPerSide)
            {
                return null;
            }

            return _chunks[coordZ * chunksPerSide + coordX];
        }

        private void OnEnable()
        {
            CleanupGenerated();
            Initialize();
        }

        private void OnDisable()
        {
            CleanupGenerated();
        }

        private void OnDestroy()
        {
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

            CleanupGenerated();
            Initialize();
        }
#endif

        private void Initialize()
        {
            if (landscapeMaterial == null)
            {
                Debug.LogError("DeepSeek landscape needs a material that uses the 'DeepSeek/Living Landscape' shader.", this);
                return;
            }

            chunksPerSide = Mathf.Clamp(chunksPerSide, 5, 15);
            cellsPerChunk = Mathf.Clamp(cellsPerChunk, 4, 32);
            chunkSize = Mathf.Max(8f, chunkSize);
            relief = Mathf.Max(0.1f, relief);
            noiseFrequency = Mathf.Clamp(noiseFrequency, 0.004f, 0.09f);
            octaves = Mathf.Clamp(octaves, 2, 6);
            reliefRampEnd = Mathf.Max(reliefRampStart + 1f, reliefRampEnd);
            relaxationIterations = Mathf.Clamp(relaxationIterations, 8, 200);
            transitionBand = Mathf.Max(0.25f, transitionBand);
            offscreenGraceSeconds = Mathf.Max(0f, offscreenGraceSeconds);
            maxChunksPerRegeneration = Mathf.Max(1, maxChunksPerRegeneration);

            _cellsPerChunk = cellsPerChunk;
            _chunkSize = chunkSize;
            _domainSize = chunksPerSide * _chunkSize;
            _cellSize = _chunkSize / _cellsPerChunk;
            _side = chunksPerSide * _cellsPerChunk + 1;
            _totalSamples = _side * _side;
            _verticesPerChunk = (_cellsPerChunk + 1) * (_cellsPerChunk + 1);

            float maximumRelief = relief * MaxShapedNoise * MaxRecipeAmplitude;
            _minPossibleElevation = basinFloor - maximumRelief;
            _maxPossibleElevation = basinFloor + outerRise + maximumRelief;

            _heights = new float[_totalSamples];
            _work = new float[_totalSamples];
            _targetSums = new float[_totalSamples];
            _targetCounts = new int[_totalSamples];
            _distanceToSeed = new int[_totalSamples];
            _distanceToProtected = new int[_totalSamples];
            _queue = new int[_totalSamples];
            _regionNodes = new int[_totalSamples];
            _visibleSamples = new bool[_totalSamples];
            _protectedSamples = new bool[_totalSamples];
            _sampleChanged = new bool[_totalSamples];
            _frustumPlanes = new Plane[6];

            _meshVertices = new Vector3[_verticesPerChunk];
            _meshNormals = new Vector3[_verticesPerChunk];
            _meshTriangles = BuildTriangleIndices(_cellsPerChunk);

            _worldRecipe = CreateWorldRecipe();
            uint seedState = unchecked((uint)worldSeed);
            _randomState = seedState != 0u ? seedState : 0x9E3779B9u;

            int sampleIndex = 0;
            for (int iz = 0; iz < _side; iz++)
            {
                float localZ = LocalZ(iz);
                for (int ix = 0; ix < _side; ix++)
                {
                    _heights[sampleIndex++] = EvaluateElevation(_worldRecipe, LocalX(ix), localZ);
                }
            }

            int chunkCount = chunksPerSide * chunksPerSide;
            _chunks = new Chunk[chunkCount];
            for (int cz = 0; cz < chunksPerSide; cz++)
            {
                for (int cx = 0; cx < chunksPerSide; cx++)
                {
                    Chunk chunk = CreateChunk(cx, cz);
                    _chunks[cz * chunksPerSide + cx] = chunk;
                    RebuildChunkMesh(chunk);
                }
            }

            _visibleChunkCount = 0;
            _hiddenChunkCount = 0;
            _pendingChunkCount = 0;
            _chunksReinvented = 0;
            _regenerationBatches = 0;
            _lastBatchSize = 0;
            _neighbourRefreshes = 0;
            _visibilityInitialized = false;
            _hasProtectedSamples = false;
            _eligible.Clear();
            _initialized = true;

            if (!Application.isPlaying)
            {
                for (int i = 0; i < _chunks.Length; i++)
                {
                    _chunks[i].visible = true;
                    _chunks[i].pendingRegeneration = false;
                }

                _visibleChunkCount = _chunks.Length;
            }

            TerrainRebuilt?.Invoke();
        }

        private void CleanupGenerated()
        {
            _initialized = false;
            _visibilityInitialized = false;
            _eligible.Clear();

            if (_chunks != null)
            {
                for (int i = 0; i < _chunks.Length; i++)
                {
                    Chunk chunk = _chunks[i];
                    if (chunk == null)
                    {
                        continue;
                    }

                    DestroyGeneratedObject(chunk.gameObject);
                    DestroyGeneratedObject(chunk.mesh);
                }
            }

            _chunks = null;
            _heights = null;
            _work = null;
            _targetSums = null;
            _targetCounts = null;
            _distanceToSeed = null;
            _distanceToProtected = null;
            _queue = null;
            _regionNodes = null;
            _visibleSamples = null;
            _protectedSamples = null;
            _sampleChanged = null;
            _meshVertices = null;
            _meshNormals = null;
            _meshTriangles = null;
            _frustumPlanes = null;
            _visibleChunkCount = 0;
            _hiddenChunkCount = 0;
            _pendingChunkCount = 0;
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

        private Chunk CreateChunk(int coordX, int coordZ)
        {
            float localCenterX = (coordX + 0.5f) * _chunkSize - _domainSize * 0.5f;
            float localCenterZ = (coordZ + 0.5f) * _chunkSize - _domainSize * 0.5f;
            Vector3 localCenter = new Vector3(localCenterX, 0f, localCenterZ);

            GameObject chunkObject = new GameObject($"Chunk_{coordX:00}_{coordZ:00}");
            bool editing = !Application.isPlaying;
            if (editing)
            {
                chunkObject.hideFlags = HideFlags.DontSave | HideFlags.HideInHierarchy;
            }

            chunkObject.transform.SetParent(transform, false);
            chunkObject.transform.localPosition = domainOrigin + localCenter;
            chunkObject.transform.localRotation = Quaternion.identity;
            chunkObject.transform.localScale = Vector3.one;

            Mesh mesh = new Mesh
            {
                name = $"LivingLandscapeChunk_{coordX:00}_{coordZ:00}",
                indexFormat = IndexFormat.UInt16
            };
            if (editing)
            {
                mesh.hideFlags = HideFlags.DontSave;
            }

            mesh.MarkDynamic();

            MeshFilter meshFilter = chunkObject.AddComponent<MeshFilter>();
            meshFilter.sharedMesh = mesh;

            MeshRenderer meshRenderer = chunkObject.AddComponent<MeshRenderer>();
            meshRenderer.sharedMaterial = landscapeMaterial;
            meshRenderer.shadowCastingMode = ShadowCastingMode.On;
            meshRenderer.receiveShadows = true;
            meshRenderer.lightProbeUsage = LightProbeUsage.Off;
            meshRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            meshRenderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;

            float padding = Mathf.Max(0f, visibilityPadding);
            Vector3 worldCenter = domainOrigin + localCenter;
            Vector3 boundsCenter = new Vector3(
                worldCenter.x,
                domainOrigin.y + (_minPossibleElevation + _maxPossibleElevation) * 0.5f,
                worldCenter.z);
            Vector3 boundsSize = new Vector3(
                _chunkSize + padding * 2f,
                _maxPossibleElevation - _minPossibleElevation + padding * 2f,
                _chunkSize + padding * 2f);

            return new Chunk
            {
                coordX = coordX,
                coordZ = coordZ,
                gameObject = chunkObject,
                mesh = mesh,
                meshRenderer = meshRenderer,
                bounds = new Bounds(boundsCenter, boundsSize),
                recipe = _worldRecipe
            };
        }

        private int[] BuildTriangleIndices(int cells)
        {
            int row = cells + 1;
            int[] triangles = new int[cells * cells * 6];
            int cursor = 0;
            for (int z = 0; z < cells; z++)
            {
                for (int x = 0; x < cells; x++)
                {
                    int a = z * row + x;
                    int b = a + 1;
                    int c = a + row;
                    int d = c + 1;
                    triangles[cursor++] = a;
                    triangles[cursor++] = c;
                    triangles[cursor++] = b;
                    triangles[cursor++] = b;
                    triangles[cursor++] = c;
                    triangles[cursor++] = d;
                }
            }

            return triangles;
        }

        private void RebuildChunkMesh(Chunk chunk)
        {
            int vertex = 0;
            int gx0 = chunk.coordX * _cellsPerChunk;
            int gz0 = chunk.coordZ * _cellsPerChunk;
            float halfSize = _chunkSize * 0.5f;

            for (int lz = 0; lz <= _cellsPerChunk; lz++)
            {
                int gz = gz0 + lz;
                float localZ = -halfSize + lz * _cellSize;
                for (int lx = 0; lx <= _cellsPerChunk; lx++)
                {
                    int gx = gx0 + lx;
                    float localX = -halfSize + lx * _cellSize;
                    _meshVertices[vertex] = new Vector3(localX, _heights[gz * _side + gx], localZ);
                    _meshNormals[vertex] = ComputeNormal(gx, gz);
                    vertex++;
                }
            }

            chunk.mesh.SetVertices(_meshVertices);
            chunk.mesh.SetNormals(_meshNormals);
            if (chunk.geometryVersion == 0)
            {
                chunk.mesh.SetTriangles(_meshTriangles, 0, false);
            }

            chunk.mesh.RecalculateBounds();
            chunk.geometryVersion++;
        }

        private Vector3 ComputeNormal(int ix, int iz)
        {
            int left = Mathf.Max(ix - 1, 0);
            int right = Mathf.Min(ix + 1, _side - 1);
            int back = Mathf.Max(iz - 1, 0);
            int front = Mathf.Min(iz + 1, _side - 1);

            float dx = (_heights[iz * _side + right] - _heights[iz * _side + left]) /
                       ((right - left) * _cellSize);
            float dz = (_heights[front * _side + ix] - _heights[back * _side + ix]) /
                       ((front - back) * _cellSize);
            return new Vector3(-dx, 1f, -dz).normalized;
        }

        private float LocalX(int sampleX)
        {
            return -_domainSize * 0.5f + sampleX * _cellSize;
        }

        private float LocalZ(int sampleZ)
        {
            return -_domainSize * 0.5f + sampleZ * _cellSize;
        }

        private void Update()
        {
            if (!Application.isPlaying || !_initialized)
            {
                return;
            }

            if (viewer == null)
            {
                viewer = Camera.main;
            }

            if (viewer == null)
            {
                return;
            }

            float now = Time.time;
            UpdateVisibility(now);

            if (regenerateWhenUnseen)
            {
                RegenerateEligibleChunks(now);
            }
        }

        private void UpdateVisibility(float now)
        {
            GeometryUtility.CalculateFrustumPlanes(viewer, _frustumPlanes);
            _visibleChunkCount = 0;
            _hiddenChunkCount = 0;
            _pendingChunkCount = 0;

            for (int i = 0; i < _chunks.Length; i++)
            {
                Chunk chunk = _chunks[i];
                bool isVisible = GeometryUtility.TestPlanesAABB(_frustumPlanes, chunk.bounds);

                if (!_visibilityInitialized)
                {
                    chunk.visible = isVisible;
                    chunk.hiddenSince = now;
                    chunk.pendingRegeneration = !isVisible && regenerateWhenUnseen;
                }
                else if (isVisible)
                {
                    if (!chunk.visible)
                    {
                        chunk.visible = true;
                        chunk.pendingRegeneration = false;
                    }
                }
                else if (chunk.visible)
                {
                    chunk.visible = false;
                    chunk.hiddenSince = now;
                    chunk.pendingRegeneration = regenerateWhenUnseen;
                }

                if (chunk.visible)
                {
                    _visibleChunkCount++;
                }
                else
                {
                    _hiddenChunkCount++;
                    if (chunk.pendingRegeneration)
                    {
                        _pendingChunkCount++;
                    }
                }
            }

            _visibilityInitialized = true;
        }

        private void RegenerateEligibleChunks(float now)
        {
            _eligible.Clear();
            for (int i = 0; i < _chunks.Length; i++)
            {
                Chunk chunk = _chunks[i];
                if (!chunk.visible && chunk.pendingRegeneration && now - chunk.hiddenSince >= offscreenGraceSeconds)
                {
                    _eligible.Add(chunk);
                }
            }

            if (_eligible.Count == 0)
            {
                return;
            }

            _eligible.Sort((a, b) => a.hiddenSince.CompareTo(b.hiddenSince));
            int count = Mathf.Min(_eligible.Count, Mathf.Max(1, maxChunksPerRegeneration));
            ApplyRegeneration(count, now);
            _pendingChunkCount = 0;
            for (int i = 0; i < _chunks.Length; i++)
            {
                if (!_chunks[i].visible && _chunks[i].pendingRegeneration)
                {
                    _pendingChunkCount++;
                }
            }
        }

        private void ApplyRegeneration(int count, float now)
        {
            MarkVisibleAndProtectedSamples();

            Array.Clear(_targetSums, 0, _totalSamples);
            Array.Clear(_targetCounts, 0, _totalSamples);
            Array.Fill(_distanceToSeed, -1);

            int queueHead = 0;
            int queueTail = 0;

            for (int i = 0; i < count; i++)
            {
                Chunk chunk = _eligible[i];
                chunk.inCurrentBatch = true;
                chunk.recipe = CreateRegenerationRecipe(chunk.recipe.seed);
                chunk.recipeRevision++;
                chunk.pendingRegeneration = false;
                chunk.hiddenSince = now;

                int gx0 = chunk.coordX * _cellsPerChunk;
                int gz0 = chunk.coordZ * _cellsPerChunk;
                for (int lz = 0; lz <= _cellsPerChunk; lz++)
                {
                    int gz = gz0 + lz;
                    float localZ = LocalZ(gz);
                    for (int lx = 0; lx <= _cellsPerChunk; lx++)
                    {
                        int gx = gx0 + lx;
                        int index = gz * _side + gx;
                        _targetSums[index] += EvaluateElevation(chunk.recipe, LocalX(gx), localZ);
                        _targetCounts[index]++;
                        if (_distanceToSeed[index] < 0)
                        {
                            _distanceToSeed[index] = 0;
                            _queue[queueTail++] = index;
                        }
                    }
                }
            }

            int bandCells = Mathf.Max(1, Mathf.RoundToInt(transitionBand / _cellSize));
            int haloRadius = bandCells + 1;

            // Grow a thin halo of mutable samples around the new recipes. Nodes
            // outside the halo stay fixed and act as the surrounding old terrain.
            while (queueHead < queueTail)
            {
                int index = _queue[queueHead++];
                int distance = _distanceToSeed[index];
                if (distance >= haloRadius)
                {
                    continue;
                }

                int ix = index % _side;
                int iz = index / _side;
                int nextDistance = distance + 1;
                if (ix > 0)
                {
                    TryQueueSeedNeighbour(index - 1, nextDistance, ref queueTail);
                }

                if (ix < _side - 1)
                {
                    TryQueueSeedNeighbour(index + 1, nextDistance, ref queueTail);
                }

                if (iz > 0)
                {
                    TryQueueSeedNeighbour(index - _side, nextDistance, ref queueTail);
                }

                if (iz < _side - 1)
                {
                    TryQueueSeedNeighbour(index + _side, nextDistance, ref queueTail);
                }
            }

            // Multi-source BFS gives an exact Chebyshev-independent cell distance
            // from every sample to the protected rim around visible geometry.
            Array.Fill(_distanceToProtected, EdgeDistanceLimit);
            queueHead = 0;
            queueTail = 0;
            if (_hasProtectedSamples)
            {
                for (int index = 0; index < _totalSamples; index++)
                {
                    if (_protectedSamples[index])
                    {
                        _distanceToProtected[index] = 0;
                        _queue[queueTail++] = index;
                    }
                }

                while (queueHead < queueTail)
                {
                    int index = _queue[queueHead++];
                    int distance = _distanceToProtected[index] + 1;
                    int ix = index % _side;
                    int iz = index / _side;
                    if (ix > 0 && _distanceToProtected[index - 1] > distance)
                    {
                        _distanceToProtected[index - 1] = distance;
                        _queue[queueTail++] = index - 1;
                    }

                    if (ix < _side - 1 && _distanceToProtected[index + 1] > distance)
                    {
                        _distanceToProtected[index + 1] = distance;
                        _queue[queueTail++] = index + 1;
                    }

                    if (iz > 0 && _distanceToProtected[index - _side] > distance)
                    {
                        _distanceToProtected[index - _side] = distance;
                        _queue[queueTail++] = index - _side;
                    }

                    if (iz < _side - 1 && _distanceToProtected[index + _side] > distance)
                    {
                        _distanceToProtected[index + _side] = distance;
                        _queue[queueTail++] = index + _side;
                    }
                }
            }

            int regionCount = 0;
            for (int index = 0; index < _totalSamples; index++)
            {
                int distance = _distanceToSeed[index];
                if (distance >= 0 && distance <= haloRadius && !_protectedSamples[index])
                {
                    _regionNodes[regionCount++] = index;
                }
            }

            Array.Copy(_heights, _work, _totalSamples);
            for (int r = 0; r < regionCount; r++)
            {
                int index = _regionNodes[r];
                if (_targetCounts[index] > 0)
                {
                    _work[index] = _targetSums[index] / _targetCounts[index];
                }
            }

            // Gauss-Seidel relaxation of a screened Laplace equation:
            //   neighbour_average -> target as distance from the frozen rim grows.
            // The data weight is zero next to frozen geometry and ramps smoothly
            // to shapeFidelity across transitionBand, so position and slope match
            // the visible terrain before the new shape takes over.
            float inverseBand = 1f / bandCells;
            for (int iteration = 0; iteration < relaxationIterations; iteration++)
            {
                for (int r = 0; r < regionCount; r++)
                {
                    int index = _regionNodes[r];
                    int ix = index % _side;
                    int iz = index / _side;
                    float sum = 0f;
                    int neighbours = 0;

                    if (ix > 0)
                    {
                        sum += _work[index - 1];
                        neighbours++;
                    }

                    if (ix < _side - 1)
                    {
                        sum += _work[index + 1];
                        neighbours++;
                    }

                    if (iz > 0)
                    {
                        sum += _work[index - _side];
                        neighbours++;
                    }

                    if (iz < _side - 1)
                    {
                        sum += _work[index + _side];
                        neighbours++;
                    }

                    float dataWeight = shapeFidelity;
                    if (_hasProtectedSamples)
                    {
                        float blend = Mathf.Clamp01((_distanceToProtected[index] - 1f) * inverseBand);
                        blend = blend * blend * (3f - 2f * blend);
                        dataWeight *= blend;
                    }

                    int targetCount = _targetCounts[index];
                    float target = targetCount > 0 ? _targetSums[index] / targetCount : _heights[index];
                    _work[index] = (sum + dataWeight * target) / (neighbours + dataWeight);
                }
            }

            Array.Clear(_sampleChanged, 0, _totalSamples);
            for (int r = 0; r < regionCount; r++)
            {
                int index = _regionNodes[r];
                float nextHeight = _work[index];
                if (Mathf.Abs(nextHeight - _heights[index]) > 0.0001f)
                {
                    _heights[index] = nextHeight;
                    _sampleChanged[index] = true;
                }
            }

            for (int i = 0; i < _chunks.Length; i++)
            {
                Chunk chunk = _chunks[i];
                if (chunk.visible)
                {
                    chunk.inCurrentBatch = false;
                    continue;
                }

                bool touched = chunk.inCurrentBatch;
                if (!touched)
                {
                    int gx0 = chunk.coordX * _cellsPerChunk;
                    int gz0 = chunk.coordZ * _cellsPerChunk;
                    for (int lz = 0; lz <= _cellsPerChunk && !touched; lz++)
                    {
                        int rowStart = (gz0 + lz) * _side + gx0;
                        for (int lx = 0; lx <= _cellsPerChunk; lx++)
                        {
                            if (_sampleChanged[rowStart + lx])
                            {
                                touched = true;
                                break;
                            }
                        }
                    }
                }

                if (touched)
                {
                    RebuildChunkMesh(chunk);
                    if (!chunk.inCurrentBatch)
                    {
                        _neighbourRefreshes++;
                    }
                }

                chunk.inCurrentBatch = false;
            }

            _chunksReinvented += count;
            _regenerationBatches++;
            _lastBatchSize = count;
        }

        private void TryQueueSeedNeighbour(int neighbourIndex, int nextDistance, ref int queueTail)
        {
            if (_distanceToSeed[neighbourIndex] < 0)
            {
                _distanceToSeed[neighbourIndex] = nextDistance;
                _queue[queueTail++] = neighbourIndex;
            }
        }

        private void MarkVisibleAndProtectedSamples()
        {
            Array.Clear(_visibleSamples, 0, _totalSamples);
            Array.Clear(_protectedSamples, 0, _totalSamples);
            _hasProtectedSamples = false;

            for (int i = 0; i < _chunks.Length; i++)
            {
                Chunk chunk = _chunks[i];
                if (!chunk.visible)
                {
                    continue;
                }

                int gx0 = chunk.coordX * _cellsPerChunk;
                int gz0 = chunk.coordZ * _cellsPerChunk;
                for (int lz = 0; lz <= _cellsPerChunk; lz++)
                {
                    int rowStart = (gz0 + lz) * _side + gx0;
                    for (int lx = 0; lx <= _cellsPerChunk; lx++)
                    {
                        _visibleSamples[rowStart + lx] = true;
                    }
                }
            }

            for (int iz = 0; iz < _side; iz++)
            {
                for (int ix = 0; ix < _side; ix++)
                {
                    int index = iz * _side + ix;
                    if (!_visibleSamples[index])
                    {
                        continue;
                    }

                    int zMin = Mathf.Max(iz - 1, 0);
                    int zMax = Mathf.Min(iz + 1, _side - 1);
                    int xMin = Mathf.Max(ix - 1, 0);
                    int xMax = Mathf.Min(ix + 1, _side - 1);
                    for (int pz = zMin; pz <= zMax; pz++)
                    {
                        int rowStart = pz * _side;
                        for (int px = xMin; px <= xMax; px++)
                        {
                            _protectedSamples[rowStart + px] = true;
                            _hasProtectedSamples = true;
                        }
                    }
                }
            }
        }

        private GenerationRecipe CreateWorldRecipe()
        {
            uint seedState = unchecked((uint)worldSeed);
            if (seedState == 0u)
            {
                seedState = 0x9E3779B9u;
            }

            return new GenerationRecipe
            {
                seed = seedState,
                style = TerrainStyle.Ridged,
                frequencyScale = 1f,
                amplitudeScale = 1f
            };
        }

        private GenerationRecipe CreateRegenerationRecipe(uint previousSeed)
        {
            uint seed = previousSeed;
            for (int attempt = 0; attempt < 8 && seed == previousSeed; attempt++)
            {
                seed = NextRandom(ref _randomState);
            }

            if (seed == 0u)
            {
                seed = 0xA341316Cu;
            }

            TerrainStyle style = (TerrainStyle)(int)(Hash01(seed ^ 0xD1B54A35u) * 3f);
            return new GenerationRecipe
            {
                seed = seed,
                style = style,
                frequencyScale = Mathf.Lerp(0.80f, 1.24f, Hash01(seed ^ 0x94D049BBu)),
                amplitudeScale = Mathf.Lerp(0.86f, 1.12f, Hash01(seed ^ 0x369DEA0Fu))
            };
        }

        private float EvaluateElevation(GenerationRecipe recipe, float x, float z)
        {
            float radius = Mathf.Sqrt(x * x + z * z);
            float ramp = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(reliefRampStart, reliefRampEnd, radius));
            float rawShape = EvaluateRawShape(recipe, x, z);
            rawShape = Mathf.Clamp(rawShape, -MaxShapedNoise, MaxShapedNoise);
            float localRelief = Mathf.Lerp(valleyReliefFactor, 1f, ramp);
            return basinFloor + outerRise * ramp + rawShape * relief * recipe.amplitudeScale * localRelief;
        }

        private float EvaluateRawShape(GenerationRecipe recipe, float x, float z)
        {
            float frequency = noiseFrequency * recipe.frequencyScale;
            switch (recipe.style)
            {
                case TerrainStyle.Rolling:
                    return SampleFbm(recipe.seed, x, z, frequency, octaves, persistence, lacunarity, 1f, 1f);

                case TerrainStyle.Dunes:
                {
                    float dunes = SampleRidged(recipe.seed ^ 0xA5A5A5A5u, x, z, frequency * 0.78f, 3, 0.40f, lacunarity, 1f, 0.72f);
                    float detail = SampleFbm(recipe.seed ^ 0x3C6EF372u, x, z, frequency * 1.15f, 2, 0.42f, lacunarity, 1f, 1f);
                    return (dunes * 2f - 1f) * 0.84f + detail * 0.20f + 0.04f;
                }

                default:
                {
                    float ridges = SampleRidged(recipe.seed ^ 0x9E3779B9u, x, z, frequency * 0.92f, octaves, 0.47f, lacunarity, 1f, 1f);
                    float broad = SampleFbm(recipe.seed ^ 0x85EBCA6Bu, x, z, frequency * 0.52f, 2, 0.48f, lacunarity, 1f, 1f);
                    return (ridges * 2f - 1f) * 0.94f + broad * 0.34f + 0.10f;
                }
            }
        }

        private float SampleFbm(uint seed, float x, float z, float frequency, int octaveCount, float gain, float lacunarityValue, float stretchX, float stretchZ)
        {
            SeedOffsets(seed, out float offsetX, out float offsetZ);
            float px = x * stretchX;
            float pz = z * stretchZ;
            float amplitude = 1f;
            float sum = 0f;
            float normalization = 0f;
            float currentFrequency = frequency;
            const float cosine = 0.819648f;
            const float sine = 0.572867f;

            for (int octave = 0; octave < octaveCount; octave++)
            {
                float sample = Mathf.PerlinNoise(px * currentFrequency + offsetX + octave * 17.31f, pz * currentFrequency + offsetZ + octave * 29.17f);
                sum += (sample * 2f - 1f) * amplitude;
                normalization += amplitude;

                float rotatedX = px * cosine - pz * sine;
                pz = px * sine + pz * cosine;
                px = rotatedX;
                amplitude *= gain;
                currentFrequency *= lacunarityValue;
            }

            return sum / normalization;
        }

        private float SampleRidged(uint seed, float x, float z, float frequency, int octaveCount, float gain, float lacunarityValue, float stretchX, float stretchZ)
        {
            SeedOffsets(seed, out float offsetX, out float offsetZ);
            float px = x * stretchX;
            float pz = z * stretchZ;
            float amplitude = 1f;
            float sum = 0f;
            float normalization = 0f;
            float currentFrequency = frequency;
            const float cosine = 0.819648f;
            const float sine = 0.572867f;

            for (int octave = 0; octave < octaveCount; octave++)
            {
                float sample = Mathf.PerlinNoise(px * currentFrequency + offsetX + octave * 23.71f, pz * currentFrequency + offsetZ + octave * 41.39f);
                float ridge = 1f - Mathf.Abs(sample * 2f - 1f);
                sum += ridge * amplitude;
                normalization += amplitude;

                float rotatedX = px * cosine - pz * sine;
                pz = px * sine + pz * cosine;
                px = rotatedX;
                amplitude *= gain;
                currentFrequency *= lacunarityValue;
            }

            return sum / normalization;
        }

        private static void SeedOffsets(uint seed, out float offsetX, out float offsetZ)
        {
            offsetX = 13.17f + Hash01(seed ^ 0x9E3779B9u) * 1800f;
            offsetZ = 7.31f + Hash01(seed ^ 0x7F4A7C15u) * 1800f;
        }

        private static uint NextRandom(ref uint state)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return state;
        }

        private static float Hash01(uint value)
        {
            unchecked
            {
                value ^= value >> 16;
                value *= 0x7FEB352Du;
                value ^= value >> 15;
                value *= 0x846CA68Bu;
                value ^= value >> 16;
            }

            return (value & 0x00FFFFFFu) / 16777216f;
        }
    }
}
