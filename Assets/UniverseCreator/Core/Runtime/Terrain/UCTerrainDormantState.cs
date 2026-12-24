// UC-T09-04: native terrain retirement keeps a versioned, lossless payload on its original holder.
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace UniverseCreator.TerrainSystem
{
    /// <summary>World-owned dormant terrain payload, attached only by ChunkManager on the main thread. Keeps actual heights, painting, holes, native foliage and terrain settings independently of generation.</summary>
    /// <remarks>Version 1 uses serialized flat arrays so a domain reload cannot erase retired terrain. Shared layers and prototypes remain borrowed. This is a bounded residency cache, not a compressed disk archive or a host-game save service.</remarks>
    [AddComponentMenu(""), DisallowMultipleComponent]
    public sealed class UCTerrainDormantState : MonoBehaviour
    {
        [SerializeField] private int version = 1;
        [SerializeField] private int heightResolution, alphaResolution, alphaLayers, detailResolution, detailPatchResolution, baseResolution;
        [SerializeField] private Vector3 terrainSize;
        [SerializeField] private float[] heights, alphamaps;
        [SerializeField] private bool[] holes;
        [SerializeField] private TerrainLayer[] layers;
#if UNITY_EDITOR
        [SerializeField] private TerrainBuilder.ArchivedLayerRecipe[] rebuildLayerRecipes;
#endif
        [SerializeField] private SavedTreePrototype[] treePrototypes;
        [SerializeField] private SavedTree[] trees;
        [SerializeField] private SavedDetailPrototype[] detailPrototypes;
        [SerializeField] private DetailGrid[] details;
        [SerializeField] private DetailScatterMode scatterMode;
        [SerializeField] private bool compressHoles;
        [SerializeField] private float grassAmount, grassSpeed, grassStrength;
        [SerializeField] private Color grassTint;
        [SerializeField] private EdgeSet rebuildEdges; // UC repair 37: full grids can be evicted while seam ownership remains available.

        [Serializable] internal sealed class DetailGrid { public int[] Samples; }

        // UC-T09-04: Unity's native foliage types lack Serializable; explicit managed records survive reload.
        [Serializable] private struct SavedTreePrototype
        {
            public GameObject Prefab; public float BendFactor; public int NavMeshLod;
            internal TreePrototype Restore() => new TreePrototype { prefab = Prefab, bendFactor = BendFactor, navMeshLod = NavMeshLod };
        }
        [Serializable] private struct SavedTree
        {
            public Vector3 Position; public float WidthScale, HeightScale, Rotation;
            public int PrototypeIndex; public Color32 Color, LightmapColor;
            internal TreeInstance Restore() => new TreeInstance { position = Position, widthScale = WidthScale,
                heightScale = HeightScale, rotation = Rotation, prototypeIndex = PrototypeIndex, color = Color, lightmapColor = LightmapColor };
        }
        [Serializable] private struct SavedDetailPrototype
        {
            public GameObject Prototype; public Texture2D Texture;
            public float MinWidth, MaxWidth, MinHeight, MaxHeight, NoiseSpread, HolePadding, Density, Align, Jitter;
            public int NoiseSeed; public Color HealthyColor, DryColor; public DetailRenderMode RenderMode;
            public bool UseMesh, UseInstancing, UseDensityScaling;
            internal DetailPrototype Restore() => new DetailPrototype { prototype = Prototype, prototypeTexture = Texture,
                minWidth = MinWidth, maxWidth = MaxWidth, minHeight = MinHeight, maxHeight = MaxHeight,
                noiseSpread = NoiseSpread, noiseSeed = NoiseSeed, holeEdgePadding = HolePadding, density = Density,
                alignToGround = Align, positionJitter = Jitter, healthyColor = HealthyColor, dryColor = DryColor,
                renderMode = RenderMode, usePrototypeMesh = UseMesh, useInstancing = UseInstancing, useDensityScaling = UseDensityScaling };
        }

        internal long PayloadBytes => 4096L + (heights?.LongLength ?? 0) * 4 + (alphamaps?.LongLength ?? 0) * 4 +
            (holes?.LongLength ?? 0) + (trees?.LongLength ?? 0) * 64 + DetailBytes();

        // UC-T09-04: a wide multilayer alpha row can exceed the ordinary 256 KiB strip cap.
        internal long UploadScratchBytes => Math.Max(256 * 1024L, (long)alphaResolution * alphaLayers * 4);

        private long DetailBytes()
        {
            long bytes = 0;
            if (details != null) foreach (var detail in details) bytes += (detail?.Samples?.LongLength ?? 0) * 4 + 64;
            return bytes;
        }

        // The reservation includes a full getter result while it is flattened. Native calls are indivisible and measured by the existing pump.
        internal static long EstimateCaptureBytes(TerrainData data)
        {
            long h = (long)data.heightmapResolution * data.heightmapResolution * 4;
            long a = (long)data.alphamapWidth * data.alphamapHeight * data.alphamapLayers * 4;
            long hole = (long)data.holesResolution * data.holesResolution;
            long d = (long)data.detailWidth * data.detailHeight * 4;
            long t = (long)data.treeInstanceCount * 64;
            return checked(8192 + h + a + hole + d * data.detailPrototypes.Length + t + Math.Max(Math.Max(h, a), Math.Max(d, hole)));
        }

        internal static UCTerrainDormantState Capture(Terrain terrain)
        {
            TerrainData source = terrain.terrainData;
            if (source == null) throw new ArgumentException("Dormant capture requires attached native terrain.", nameof(terrain));
            return Capture(source, terrain.gameObject);
        }

        internal static UCTerrainDormantState Capture(TerrainData source, GameObject holder)
        {
            var state = holder.AddComponent<UCTerrainDormantState>();
            state.hideFlags = HideFlags.HideInInspector; // Keep serialization; HideAndDontSave would lose the only retired surface on reload.
            try
            {
                state.heightResolution = source.heightmapResolution; state.terrainSize = source.size;
                state.alphaResolution = source.alphamapResolution; state.alphaLayers = source.alphamapLayers;
                state.layers = source.terrainLayers; state.baseResolution = source.baseMapResolution;
                state.compressHoles = source.enableHolesTextureCompression;
                state.detailResolution = source.detailResolution; state.detailPatchResolution = source.detailResolutionPerPatch;
                state.scatterMode = source.detailScatterMode;
                state.detailPrototypes = Array.ConvertAll(source.detailPrototypes, p => new SavedDetailPrototype {
                    Prototype = p.prototype, Texture = p.prototypeTexture, MinWidth = p.minWidth, MaxWidth = p.maxWidth,
                    MinHeight = p.minHeight, MaxHeight = p.maxHeight, NoiseSpread = p.noiseSpread, NoiseSeed = p.noiseSeed,
                    HolePadding = p.holeEdgePadding, Density = p.density, Align = p.alignToGround, Jitter = p.positionJitter,
                    HealthyColor = p.healthyColor, DryColor = p.dryColor, RenderMode = p.renderMode, UseMesh = p.usePrototypeMesh,
                    UseInstancing = p.useInstancing, UseDensityScaling = p.useDensityScaling });
                state.treePrototypes = Array.ConvertAll(source.treePrototypes, p => new SavedTreePrototype {
                    Prefab = p.prefab, BendFactor = p.bendFactor, NavMeshLod = p.navMeshLod });
                state.trees = Array.ConvertAll(source.treeInstances, t => new SavedTree { Position = t.position,
                    WidthScale = t.widthScale, HeightScale = t.heightScale, Rotation = t.rotation,
                    PrototypeIndex = t.prototypeIndex, Color = t.color, LightmapColor = t.lightmapColor });
                state.grassAmount = source.wavingGrassAmount; state.grassSpeed = source.wavingGrassSpeed;
                state.grassStrength = source.wavingGrassStrength; state.grassTint = source.wavingGrassTint;
                state.heights = Flatten<float>(source.GetHeights(0, 0, state.heightResolution, state.heightResolution), 4);
                state.holes = Flatten<bool>(source.GetHoles(0, 0, source.holesResolution, source.holesResolution), 1);
                state.alphamaps = state.alphaLayers == 0 ? Array.Empty<float>() :
                    Flatten<float>(source.GetAlphamaps(0, 0, state.alphaResolution, state.alphaResolution), 4);
                state.details = new DetailGrid[state.detailPrototypes.Length];
                for (int i = 0; i < state.details.Length; i++)
                    state.details[i] = new DetailGrid { Samples = state.detailResolution == 0 ? Array.Empty<int>() :
                        Flatten<int>(source.GetDetailLayer(0, 0, state.detailResolution, state.detailResolution, i), 4) };
                return state;
            }
            catch { DestroyState(state); throw; } // Native source still belongs to the terrain; a failed capture cannot retire it.
        }

        private static T[] Flatten<T>(Array values, int elementBytes)
        {
            var result = new T[values.Length]; Buffer.BlockCopy(values, 0, result, 0, checked(values.Length * elementBytes));
            return result;
        }

        // UC repair 37: disk-backed rebuilds keep the native grids and both generation
        // baselines lossless. Unity object references remain serialized by the holder.
        private const int RebuildGridVersion = 2;
        private const int LegacyRebuildGridVersion = 1;
        private const int RebuildGridEnd = 0x5543454E;

        // Capture on the main thread before dispatching a writer. The worker owns references to
        // managed arrays only, so releasing a holder after cancellation cannot invalidate its input.
        internal Action<Stream> CaptureRebuildGridWriter(float[,] applied, float[,] pristine)
        {
            ValidatePayload();
            if (!IsHeightGrid(applied, heightResolution) || !IsHeightGrid(pristine, heightResolution))
                throw new InvalidDataException("Terrain rebuild baselines must use the native height lattice.");

            int height = heightResolution, alpha = alphaResolution, layerCount = alphaLayers, detail = detailResolution;
            float[] nativeHeights = heights, nativeAlphas = alphamaps;
            bool[] nativeHoles = holes;
            DetailGrid[] nativeDetails = details;
            return output => WriteRebuildGrids(output, height, alpha, layerCount, detail,
                nativeHeights, nativeHoles, nativeAlphas, nativeDetails, applied, pristine);
        }

        private static void WriteRebuildGrids(Stream output, int height, int alpha, int layerCount, int detailResolution,
            float[] heights, bool[] holes, float[] alphamaps, DetailGrid[] details, float[,] applied, float[,] pristine)
        {
            using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(RebuildGridVersion);
            writer.Write(height);
            writer.Write(alpha);
            writer.Write(layerCount);
            writer.Write(detailResolution);
            writer.Write(details.Length);
            var buffer = new byte[64 * 1024];
            // Water fitting can read the pristine lattice without inflating native paint or details.
            WriteGrid(writer, buffer, pristine);
            WriteGrid(writer, buffer, heights);
            WriteGrid(writer, buffer, holes);
            WriteGrid(writer, buffer, alphamaps);
            foreach (var detail in details) WriteGrid(writer, buffer, detail.Samples);
            WriteGrid(writer, buffer, applied);
            writer.Write(RebuildGridEnd);
        }

        internal void ReadRebuildGrids(Stream input, out float[,] applied, out float[,] pristine)
        {
            RebuildGrids grids = CreateRebuildGridReader()(input);
            AttachRebuildGrids(grids);
            applied = grids.Applied;
            pristine = grids.Pristine;
        }

        // UC repair 37: the worker gets validated dimensions only. The main thread
        // attaches the fully decoded payload after checking the holder is still alive.
        internal Func<Stream, RebuildGrids> CreateRebuildGridReader()
        {
            ValidatePayloadMetadata();
            int height = heightResolution, alpha = alphaResolution, layers = alphaLayers;
            int detail = detailResolution, detailCount = detailPrototypes.Length;
            return input => DecodeRebuildGrids(input, height, alpha, layers, detail, detailCount);
        }

        // UC repair 37: lake contours need settled native ground, while river refits
        // need the pristine lattice. Skip unrelated grids with fixed scratch in either format.
        internal Func<Stream, float[,]> CreateRebuildHeightReader(bool pristine)
        {
            ValidatePayloadMetadata();
            int height = heightResolution, alpha = alphaResolution, layers = alphaLayers;
            int detail = detailResolution, detailCount = detailPrototypes.Length;
            return input =>
            {
                using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
                int format = ReadRebuildGridHeader(reader, height, alpha, layers, detail, detailCount);
                var buffer = new byte[64 * 1024];
                if (pristine && format == LegacyRebuildGridVersion)
                {
                    long precedingBytes = 2L * height * height * sizeof(float) + (long)(height - 1) * (height - 1) +
                        (long)alpha * alpha * layers * sizeof(float) + (long)detail * detail * detailCount * sizeof(int);
                    ReadGridBytes(reader, buffer, precedingBytes, null);
                }
                else if (!pristine && format == RebuildGridVersion)
                {
                    ReadGridBytes(reader, buffer, (long)height * height * sizeof(float), null);
                }
                var samples = new float[height, height];
                ReadGrid(reader, buffer, samples);
                if (pristine && format == LegacyRebuildGridVersion) ValidateRebuildGridEnd(reader, input);
                return samples;
            };
        }

        // A candidate rewrite uses the same dimensions and grid format as initial capture.
        internal Action<Stream, RebuildGrids> CreateRebuildGridWriter()
        {
            ValidatePayloadMetadata();
            int height = heightResolution, alpha = alphaResolution, layers = alphaLayers, detail = detailResolution;
            return (output, grids) => WriteRebuildGrids(output, height, alpha, layers, detail,
                grids.Heights, grids.Holes, grids.Alphas, grids.Details, grids.Applied, grids.Pristine);
        }

        internal sealed class RebuildGrids
        {
            internal float[] Heights, Alphas;
            internal bool[] Holes;
            internal DetailGrid[] Details;
            internal float[,] Applied, Pristine;
        }

        private static RebuildGrids DecodeRebuildGrids(Stream input, int height, int alpha, int layers, int detail, int detailCount)
        {
            using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
            int format = ReadRebuildGridHeader(reader, height, alpha, layers, detail, detailCount);

            // Dimensions belong to the validated holder, so a file cannot request an arbitrary array length.
            var buffer = new byte[64 * 1024];
            var grids = new RebuildGrids
            {
                Heights = new float[height * height],
                Holes = new bool[(height - 1) * (height - 1)],
                Alphas = new float[checked(alpha * alpha * layers)],
                Details = new DetailGrid[detailCount],
                Applied = new float[height, height],
                Pristine = new float[height, height]
            };
            if (format == RebuildGridVersion) ReadGrid(reader, buffer, grids.Pristine);
            ReadGrid(reader, buffer, grids.Heights);
            ReadGrid(reader, buffer, grids.Holes);
            ReadGrid(reader, buffer, grids.Alphas);
            for (int i = 0; i < grids.Details.Length; i++)
            {
                var samples = new int[detail * detail];
                ReadGrid(reader, buffer, samples);
                grids.Details[i] = new DetailGrid { Samples = samples };
            }
            ReadGrid(reader, buffer, grids.Applied);
            if (format == LegacyRebuildGridVersion) ReadGrid(reader, buffer, grids.Pristine);
            ValidateRebuildGridEnd(reader, input);
            return grids;
        }

        private static int ReadRebuildGridHeader(BinaryReader reader, int height, int alpha, int layers, int detail, int detailCount)
        {
            int format = reader.ReadInt32();
            if ((format != RebuildGridVersion && format != LegacyRebuildGridVersion) || reader.ReadInt32() != height ||
                reader.ReadInt32() != alpha || reader.ReadInt32() != layers ||
                reader.ReadInt32() != detail || reader.ReadInt32() != detailCount)
                throw new InvalidDataException("Terrain rebuild grids do not match the holder's version and dimensions.");
            return format;
        }

        private static void ValidateRebuildGridEnd(BinaryReader reader, Stream input)
        {
            if (reader.ReadInt32() != RebuildGridEnd || input.ReadByte() != -1)
                throw new InvalidDataException("Terrain rebuild grids have a missing terminator or trailing data.");
        }

        internal void AttachRebuildGrids(RebuildGrids grids)
        {
            heights = grids.Heights; holes = grids.Holes; alphamaps = grids.Alphas; details = grids.Details;
        }

        internal long RebuildBaselineBytes => 128L + 2L * heightResolution * heightResolution * sizeof(float);

        internal long RebuildHeightBytes => 64L + (long)heightResolution * heightResolution * sizeof(float);

        internal long RebuildGridReadBytes => checked(256 * 1024L + (long)heightResolution * heightResolution * sizeof(float) +
            (long)(heightResolution - 1) * (heightResolution - 1) + (long)alphaResolution * alphaResolution * alphaLayers * sizeof(float) +
            detailPrototypes.LongLength * (64L + (long)detailResolution * detailResolution * sizeof(int)));

        // Only release grids after their cell write succeeds. Shared prototypes stay on the holder.
        internal void ReleaseRebuildGrids()
        {
            heights = null; holes = null; alphamaps = null; details = null;
        }

#if UNITY_EDITOR
        // Task 37: only the Editor archive owns serialized generated-layer recipes.
        internal long RebuildMetadataBytes => 4096L + layers.LongLength * 8 + (rebuildLayerRecipes?.LongLength ?? 0) * 128 + treePrototypes.LongLength * 24 +
            trees.LongLength * 64 + detailPrototypes.LongLength * 192 + RebuildEdgeBytes(heightResolution);

        internal void CaptureRebuildLayerRecipes()
        {
            rebuildLayerRecipes = new TerrainBuilder.ArchivedLayerRecipe[layers.Length];
            for (int i = 0; i < layers.Length; i++)
            {
                var recipe = TerrainBuilder.GetArchivedLayerRecipe(layers[i], i);
                rebuildLayerRecipes[i] = recipe;
                // UC repair 37: generated layers are HideAndDontSave. The recipe is their
                // scene representation, while authored TerrainLayer assets retain their identity.
                if (recipe.Source != TerrainBuilder.ArchivedLayerRecipe.LayerSource.Unrecognized)
                    layers[i] = null;
            }
        }
#endif

        internal static long RebuildEdgeBytes(int resolution) => 256L + 4L * resolution * sizeof(float);
        internal EdgeSet RebuildEdges => rebuildEdges;

        // The archive installs this witness on the main thread after the cell write has succeeded.
        internal void SetRebuildEdges(EdgeSet edges) => rebuildEdges = edges;

        internal static bool IsHeightGrid(float[,] grid, int resolution) => grid != null &&
            grid.GetLength(0) == resolution && grid.GetLength(1) == resolution;

        private static void WriteGrid(BinaryWriter writer, byte[] buffer, Array values)
        {
            int bytes = Buffer.ByteLength(values);
            for (int offset = 0; offset < bytes;)
            {
                int count = Math.Min(buffer.Length, bytes - offset);
                Buffer.BlockCopy(values, offset, buffer, 0, count);
                writer.Write(buffer, 0, count);
                offset += count;
            }
        }

        private static void ReadGrid(BinaryReader reader, byte[] buffer, Array values) =>
            ReadGridBytes(reader, buffer, Buffer.ByteLength(values), values);

        private static void ReadGridBytes(BinaryReader reader, byte[] buffer, long bytes, Array values)
        {
            for (long offset = 0; offset < bytes;)
            {
                int count = (int)Math.Min(buffer.Length, bytes - offset);
                int filled = 0;
                while (filled < count)
                {
                    int read = reader.Read(buffer, filled, count - filled);
                    if (read == 0) throw new EndOfStreamException("Terrain rebuild grids ended before all samples were read.");
                    filled += read;
                }
                if (values != null) Buffer.BlockCopy(buffer, 0, values, (int)offset, count);
                offset += count;
            }
        }

        private void ValidatePayloadMetadata()
        {
            bool h = heightResolution >= 33 && heightResolution <= 4097 &&
                ((heightResolution - 1) & (heightResolution - 2)) == 0;
            if (version != 1 || !h || !FinitePositive(terrainSize.x) || !FinitePositive(terrainSize.y) || !FinitePositive(terrainSize.z) ||
                // UC repair 37: the generator's splat lattice includes both endpoints (for example 65 or 513).
                alphaResolution < 16 || alphaResolution > 4096 || alphaLayers < 0 || alphaLayers > 64 ||
                layers == null || layers.Length != alphaLayers || treePrototypes == null || trees == null ||
                detailPrototypes == null ||
                detailResolution < 0 || detailResolution > 4048 || detailPatchResolution < 8 || detailPatchResolution > 128 ||
                baseResolution < 16 || baseResolution > 4096 || (baseResolution & (baseResolution - 1)) != 0 ||
                (scatterMode != DetailScatterMode.InstanceCountMode && scatterMode != DetailScatterMode.CoverageMode))
                throw new InvalidOperationException("Dormant terrain payload version or dimensions are invalid; native restoration was refused. " +
                    $"Version={version}, height={heightResolution}, size={terrainSize}, alpha={alphaResolution}, " +
                    $"alpha layers={alphaLayers}, layer references={layers?.Length}, tree prototypes={treePrototypes?.Length}, " +
                    $"trees={trees?.Length}, detail prototypes={detailPrototypes?.Length}, detail={detailResolution}, " +
                    $"detail patch={detailPatchResolution}, base map={baseResolution}, scatter mode={scatterMode}.");
        }

        internal void ValidatePayload()
        {
            ValidatePayloadMetadata();
            ValidateGrids(heights, holes, alphamaps, details);
        }

        private void ValidateGrids(float[] heightSamples, bool[] holeSamples, float[] alphaSamples, DetailGrid[] detailSamples)
        {
            if (heightSamples == null || heightSamples.LongLength != (long)heightResolution * heightResolution ||
                holeSamples == null || holeSamples.LongLength != (long)(heightResolution - 1) * (heightResolution - 1) ||
                alphaSamples == null || alphaSamples.LongLength != (long)alphaResolution * alphaResolution * alphaLayers ||
                detailSamples == null || detailSamples.Length != detailPrototypes.Length)
                throw new InvalidOperationException("Dormant terrain grids have missing samples or invalid dimensions.");
            foreach (var detail in detailSamples)
                if (detail?.Samples == null || detail.Samples.LongLength != (long)detailResolution * detailResolution)
                    throw new InvalidOperationException("Dormant detail samples do not match the saved native grid.");
        }

        private static bool FinitePositive(float value) => !float.IsNaN(value) && !float.IsInfinity(value) && value > 0;

        // UC-T09-04: distant rendering borrows the same saved geometry, without publishing another ground/collision authority.
        internal long FarNativeBytes => checked(8192L + (long)heightResolution * heightResolution * 8 +
            (long)(heightResolution - 1) * (heightResolution - 1) * 2 +
            (long)Math.Min(128, alphaResolution) * Math.Min(128, alphaResolution) * Math.Max(1, alphaLayers) * 8 + 128L * 128 * 8);

        internal IEnumerable<ChunkCommitStep> RestoreStages(TerrainData target) =>
            RestoreStages(target, false, heights, holes, alphamaps, details);

        internal IEnumerable<ChunkCommitStep> RestoreFarStages(TerrainData target) =>
            RestoreStages(target, true, heights, holes, alphamaps, details);

#if UNITY_EDITOR
        internal bool MatchesRebuildLayout(Vector3 size, int resolution) => terrainSize == size && heightResolution == resolution;

        // UC-T09-04: expansion compares dormant readback to the accepted baseline without restoring native data.
        internal int SavedHeightResolution => heightResolution;
        internal float[] SavedHeightSamples => heights;

        // UC-T09-04: a protected seam follows the current sculpted readback, not the earlier applied baseline.
        internal void CaptureSavedHeightEdges(EdgeSet edges)
        {
            int resolution = heightResolution;
            int last = resolution - 1;
            edges.west = new float[resolution];
            edges.east = new float[resolution];
            edges.south = new float[resolution];
            edges.north = new float[resolution];
            for (int i = 0; i < resolution; i++)
            {
                edges.west[i] = heights[i * resolution];
                edges.east[i] = heights[i * resolution + last];
                edges.south[i] = heights[i];
                edges.north[i] = heights[last * resolution + i];
            }
            edges.resolution = resolution;
            edges.ready = true;
        }

        // UC repair 37: the caller keeps the decoded grids and upload reservation across yields.
        // Feeding them directly to the native uploader keeps the scene holder metadata-only.
        internal IEnumerable<ChunkCommitStep> RestoreRebuildStages(TerrainData target, RebuildGrids grids)
        {
            var restoredLayers = (TerrainLayer[])layers.Clone();
            for (int i = 0; i < restoredLayers.Length; i++)
                if (restoredLayers[i] == null)
                {
                    var recipe = rebuildLayerRecipes != null && i < rebuildLayerRecipes.Length ? rebuildLayerRecipes[i] : default;
                    restoredLayers[i] = TerrainBuilder.RestoreArchivedLayer(recipe, i);
                }
            return RestoreStages(target, false, grids.Heights, grids.Holes, grids.Alphas, grids.Details, restoredLayers);
        }
#endif

        private IEnumerable<ChunkCommitStep> RestoreStages(TerrainData target, bool far,
            float[] heightSamples, bool[] holeSamples, float[] alphaSamples, DetailGrid[] detailSamples, TerrainLayer[] restoredLayers = null)
        {
            ValidatePayloadMetadata();
            ValidateGrids(heightSamples, holeSamples, alphaSamples, detailSamples);
            target.heightmapResolution = heightResolution; target.size = terrainSize;
            target.alphamapResolution = far ? Math.Min(128, alphaResolution) : alphaResolution;
            target.baseMapResolution = far ? Math.Min(128, baseResolution) : baseResolution;
            target.terrainLayers = restoredLayers ?? layers; target.enableHolesTextureCompression = compressHoles;
            target.SetDetailResolution(far ? 0 : detailResolution, detailPatchResolution); target.SetDetailScatterMode(scatterMode);
            target.detailPrototypes = far ? Array.Empty<DetailPrototype>() : Array.ConvertAll(detailPrototypes, p => p.Restore());
            target.treePrototypes = far ? Array.Empty<TreePrototype>() : Array.ConvertAll(treePrototypes, p => p.Restore());
            target.wavingGrassAmount = grassAmount; target.wavingGrassSpeed = grassSpeed;
            target.wavingGrassStrength = grassStrength; target.wavingGrassTint = grassTint;
            yield return new ChunkCommitStep(ChunkCommitStage.AllocateTerrain);
            foreach (var step in UploadGrid(target, heightSamples, heightResolution, heightResolution, false)) yield return step;
            int holeSide = heightResolution - 1;
            for (int z = 0; z < holeSide; z += 32)
            {
                int rows = Math.Min(32, holeSide - z); var strip = new bool[rows, holeSide];
                Buffer.BlockCopy(holeSamples, z * holeSide, strip, 0, rows * holeSide); target.SetHoles(0, z, strip);
                yield return new ChunkCommitStep(ChunkCommitStage.UploadHoles, (long)rows * holeSide);
            }
            if (alphaLayers > 0)
            {
                if (far && alphaResolution > 128)
                { foreach (var step in UploadFarAlphas(target, alphaSamples)) yield return step; }
                else
                { foreach (var step in UploadGrid(target, alphaSamples, alphaResolution, alphaResolution, true)) yield return step; }
            }
            int detailRows = Math.Max(1, Math.Min(32, 256 * 1024 / Math.Max(4, detailResolution * 4)));
            for (int layer = 0; !far && layer < detailSamples.Length; layer++)
                for (int z = 0; z < detailResolution; z += detailRows)
                {
                    int rows = Math.Min(detailRows, detailResolution - z); var strip = new int[rows, detailResolution];
                    Buffer.BlockCopy(detailSamples[layer].Samples, z * detailResolution * 4, strip, 0, rows * detailResolution * 4);
                    target.SetDetailLayer(0, z, layer, strip);
                    yield return new ChunkCommitStep(ChunkCommitStage.Rescatter, (long)rows * detailResolution * 4);
                }
            target.SyncHeightmap();
            yield return new ChunkCommitStep(ChunkCommitStage.SyncHeightmap);
            // UC-T09-04: SyncHeightmap resnaps existing trees, so restore authored transforms AFTER it.
            if (!far)
            {
                target.SetTreeInstances(Array.ConvertAll(trees, t => t.Restore()), false);
                yield return new ChunkCommitStep(ChunkCommitStage.Rescatter);
            }
        }

        private IEnumerable<ChunkCommitStep> UploadFarAlphas(TerrainData target, float[] alphaSamples)
        {
            // UC repair 37: use the full source area, including partial texels at noninteger size ratios.
            int size = target.alphamapResolution;
            int reads = 0;
            double area = (double)alphaResolution * alphaResolution;
            int rowsPerStrip = Math.Max(1, Math.Min(32, 256 * 1024 / (size * alphaLayers * 4)));
            for (int z = 0; z < size; z += rowsPerStrip)
            {
                int rows = Math.Min(rowsPerStrip, size - z); var strip = new float[rows, size, alphaLayers];
                for (int row = 0; row < rows; row++) for (int x = 0; x < size; x++)
                {
                    // Express each axis in integer units of 1/size of a source texel.
                    int left = x * alphaResolution, right = left + alphaResolution;
                    int top = (z + row) * alphaResolution, bottom = top + alphaResolution;
                    for (int layer = 0; layer < alphaLayers; layer++)
                    {
                        double total = 0;
                        for (int sourceZ = top / size; sourceZ * size < bottom; sourceZ++)
                        {
                            int overlapZ = Math.Min(bottom, (sourceZ + 1) * size) - Math.Max(top, sourceZ * size);
                            for (int sourceX = left / size; sourceX * size < right; sourceX++)
                            {
                                int overlapX = Math.Min(right, (sourceX + 1) * size) - Math.Max(left, sourceX * size);
                                total += (double)alphaSamples[(sourceZ * alphaResolution + sourceX) * alphaLayers + layer] * overlapX * overlapZ;
                                if (++reads == 65536)
                                { yield return new ChunkCommitStep(ChunkCommitStage.PrepareTextures, reads * 4L); reads = 0; }
                            }
                        }
                        strip[row, x, layer] = (float)(total / area);
                    }
                }
                target.SetAlphamaps(0, z, strip);
                yield return new ChunkCommitStep(ChunkCommitStage.UploadTextures, (long)rows * size * alphaLayers * 4);
            }
        }

        private IEnumerable<ChunkCommitStep> UploadGrid(TerrainData target, float[] samples, int width, int height, bool alpha)
        {
            int channels = alpha ? alphaLayers : 1;
            int rowBytes = checked(width * channels * 4), rowsPerStrip = Math.Max(1, Math.Min(32, 256 * 1024 / rowBytes));
            for (int z = 0; z < height; z += rowsPerStrip)
            {
                int rows = Math.Min(rowsPerStrip, height - z);
                if (alpha)
                {
                    var strip = new float[rows, width, channels]; Buffer.BlockCopy(samples, z * rowBytes, strip, 0, rows * rowBytes);
                    target.SetAlphamaps(0, z, strip);
                }
                else
                {
                    var strip = new float[rows, width]; Buffer.BlockCopy(samples, z * rowBytes, strip, 0, rows * rowBytes);
                    target.SetHeightsDelayLOD(0, z, strip);
                }
                yield return new ChunkCommitStep(alpha ? ChunkCommitStage.UploadTextures : ChunkCommitStage.UploadHeights, (long)rows * rowBytes);
            }
        }

        internal static void DestroyState(UCTerrainDormantState state)
        {
            if (state == null) return;
            // Drop serialized arrays before deferred component destruction; the memory reservation can then retire honestly.
            state.heights = null; state.holes = null; state.alphamaps = null; state.details = null; state.trees = null;
            if (Application.isPlaying) Destroy(state); else DestroyImmediate(state);
        }
    }
}
