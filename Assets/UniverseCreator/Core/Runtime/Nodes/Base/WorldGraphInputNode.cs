// UC-T05-03: companion graphs sample accepted immutable ground; they never pull the main graph's generator chain.
using System;
using UnityEngine;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Nodes
{
    /// <summary>Reads accepted ground, normals, water, climate biases and material descriptors without executing another graph.</summary>
    [Serializable]
    public sealed class WorldGraphInputNode : Generator
    {
        /// <summary>Optional explicit TerrainWater asset; null selects the bound world's main graph.</summary>
        [Tooltip("Accepted main Node Graph for the bound world. Empty uses that world's main graph; a foreign or unbuilt graph cannot create another world.")]
        public Graph mainGraph;
        /// <summary>UC-T07-03: category selected by the appended accepted-biome membership output; encoded IDs never become blend weights.</summary>
        [Tooltip("Biome whose accepted source membership is sampled. Requires a Biome Splat output in the main graph.")]
        public Biome.BiomeType selectedBiome = Biome.BiomeType.TemperateForest;
        /// <summary>UC-T07-11: real accepted water category selected by the membership output; unrelated categories have zero membership.</summary>
        [Tooltip("Accepted water category for the water membership output. Categories are decoded before sampling; they are never interpolated as IDs.")]
        public WaterBodyKind selectedWaterKind = WaterBodyKind.River;
        /// <summary>UC-T07-11: signed shore distance is clamped beyond this positive search envelope, in metres, at most 256.</summary>
        [Tooltip("Shore search envelope in horizontal world metres, 0…256. Choose at least the widest authored shore band. Beyond it the output is clamped; it is not an unbounded distance transform.")]
        public float shoreSearchMetres = 32;
        /// <summary>Exact Unity TerrainLayer asset name for the optional vegetation weight output. An absent layer contributes zero in that cell.</summary>
        [Tooltip("Exact name of a Terrain Layer on the accepted terrain. The vegetation weight output reads its final control-map channel. Leave unwired to use the existing placement rules.")]
        public string terrainLayerName;
        internal const int TerrainLayerCoveragePort = 18;
        public override string NodeName => "World Graph Input";
        public override NodeCategory Category => NodeCategory.Utility;
        public override string Tooltip => "Reuses accepted world ground and surface coverage; pending ground never triggers terrain generation.";
        private static readonly Port[] Out =
        {
            new Port("Final Ground (normalized height)", PortType.Matrix, PortDirection.Output),
            new Port("Native Surface Coverage (0..1)", PortType.Matrix, PortDirection.Output),
            new Port("Surface Normal X (-1..1)", PortType.Matrix, PortDirection.Output),
            new Port("Surface Normal Y (0..1)", PortType.Matrix, PortDirection.Output),
            new Port("Surface Normal Z (-1..1)", PortType.Matrix, PortDirection.Output),
            new Port("Accepted Water Coverage (0..1)", PortType.Matrix, PortDirection.Output),
            new Port("Accepted Temperature Bias (Celsius)", PortType.Matrix, PortDirection.Output),
            new Port("Accepted Precipitation Bias (mm/hour)", PortType.Matrix, PortDirection.Output),
            new Port("Accepted Wind Bias (m/second)", PortType.Matrix, PortDirection.Output),
            new Port("Accepted Material", PortType.Surface, PortDirection.Output),
            new Port("Accepted Biome Membership (0..1)", PortType.Matrix, PortDirection.Output), // UC-T07-03: append to preserve every saved port index.
            new Port("Ground Elevation (world metres)", PortType.Matrix, PortDirection.Output),
            new Port("Ground Slope (degrees)", PortType.Matrix, PortDirection.Output),
            new Port("Selected Water Membership (0..1)", PortType.Matrix, PortDirection.Output),
            new Port("Water Bed Depth (metres)", PortType.Matrix, PortDirection.Output),
            new Port("Water Current X (m/second)", PortType.Matrix, PortDirection.Output),
            new Port("Water Current Z (m/second)", PortType.Matrix, PortDirection.Output), // UC-T07-11: physical observations from this same accepted revision.
            new Port("Selected Shore Distance (signed metres)", PortType.Matrix, PortDirection.Output),
            new Port("Named Terrain Layer Weight (0..1)", PortType.Matrix, PortDirection.Output) // Task 39: append to preserve saved ports.
        };
        public override Port[] GetInputs() => SharedPorts.None;
        public override Port[] GetOutputs() => Out;

        /// <summary>Samples a typed immutable accepted region into the requested tile lattice.</summary>
        /// <param name="outputIndex">0: normalized height; 1: native coverage; 2–4: unit normal XYZ; 5: water coverage; 6–8: climate biases; 9: immutable surface; 10: biome membership; 11: world elevation metres; 12: slope degrees; 13: water-category membership; 14: bed depth metres; 15–16: current XZ m/second; 17: selected-category horizontal shore distance, negative wet, positive dry, clamped to shoreSearchMetres; 18: named terrain layer weight for a bound Vegetation Graph.</param>
        /// <param name="tile">Bound companion tile with owned accepted-ground input and positive world height.</param>
        /// <param name="stop">Optional cooperative cancellation token checked each row.</param>
        /// <returns>Matrix with world geometry or a borrowed immutable surface descriptor; null when cancelled.</returns>
        /// <exception cref="InvalidOperationException">Accepted input is absent, belongs to another world/revision or selects a foreign graph.</exception>
        public override object Generate(int outputIndex, TileData tile, StopToken stop)
        {
            if (tile == null || tile.worldGraphGround == null || !tile.worldGraphGround.Run.Equals(tile.RunId) ||
                (!ReferenceEquals(mainGraph, null) && !ReferenceEquals(mainGraph, tile.worldGraphGround.SourceGraph)))
                throw new InvalidOperationException("World Graph Input is pending: build accepted ground for the bound world's selected main graph.");
            if (outputIndex < 0 || outputIndex >= Out.Length || !RiverChannelSnapshot.Finite(tile.worldHeight) || tile.worldHeight <= 0)
                throw new ArgumentOutOfRangeException(nameof(outputIndex));
            if (outputIndex == TerrainLayerCoveragePort)
                return tile.worldGraphGround.SampleLayer(tile, terrainLayerName, stop);
            if (outputIndex >= 13 && !Enum.IsDefined(typeof(WaterBodyKind), selectedWaterKind))
                throw new ArgumentException("Select a supported accepted water category.", nameof(selectedWaterKind));
            if (outputIndex == 9) // UC-T05-06: material consumers use the prior committed descriptor; writers already copy at their boundary.
            {
                var surface = tile.worldGraphGround.Surface;
                if (surface == null || !surface.TryGet(tile.RunId, GraphProductUnits.SurfaceDescription, out var value))
                    throw new InvalidOperationException("Pending: Apply a Texture Graph material for this accepted region first.");
                return value;
            }
            Matrix result = tile.CreateMatrix();
            for (int z = 0; z < result.rect.size.z; z++)
            {
                if (stop != null && stop.StopRequested) return null;
                for (int x = 0; x < result.rect.size.x; x++)
                {
                    Vector3 p = result.PixelToWorld(x + result.rect.offset.x, z + result.rect.offset.z);
                    bool covered = tile.worldGraphGround.TrySample(p.x, p.z, out float y);
                    float value = covered ? (y - tile.worldPos.y) / tile.worldHeight : 0;
                    if (outputIndex == 1) value = covered ? 1 : 0;
                    else if (outputIndex >= 2 && outputIndex <= 4)
                    { Vector3 normal = tile.worldGraphGround.Snapshot.GroundNormal(p.x, p.z); value = outputIndex == 2 ? normal.x : outputIndex == 3 ? normal.y : normal.z; }
                    else if (outputIndex == 5) value = tile.worldGraphGround.Water != null ? tile.worldGraphGround.Water.Coverage(p.x, p.z) :
                        throw new InvalidOperationException("Accepted water input was not captured for this companion revision.");
                    else if (outputIndex == 10) // UC-T07-03: accepted labels become independent coverage, never interpolated category IDs.
                    {
                        var snapshot = tile.worldGraphGround.Snapshot;
                        if (!snapshot.TryBiomeMembership(p.x, p.z, (int)selectedBiome, out value))
                            throw new InvalidOperationException(snapshot.Covers(p.x, p.z)
                                ? "Pending: accepted ground has no biome classifier field. Build the main graph with a Biome Splat output."
                                : $"Pending: accepted biome coverage {snapshot.Bounds} does not include ({p.x:R}, {p.z:R}) m."); // UC-T39.6a: distinguish missing data from a mismatched region.
                    }
                    else if (outputIndex == 11 || outputIndex == 12)
                    {
                        if (!covered) throw new InvalidOperationException("Pending: accepted final ground does not cover the requested surface position.");
                        value = outputIndex == 11 ? y : Mathf.Acos(Mathf.Clamp(tile.worldGraphGround.Snapshot.GroundNormal(p.x, p.z).y, -1, 1)) * Mathf.Rad2Deg;
                    }
                    else if (outputIndex >= 13)
                    {
                        // UC-T07-11: dry positions are zero; unavailable captured dependencies fail instead of becoming guessed observations.
                        var water = tile.worldGraphGround.Water ?? throw new InvalidOperationException("Pending: capture accepted water for this companion revision before reading water category, bed depth or current.");
                        bool wet = water.TryStillObservation(p.x, p.z, out float level, out Vector2 flow, out WaterBodyKind kind);
                        if (outputIndex == 17) value = water.SignedShoreDistance(p.x, p.z, shoreSearchMetres, selectedWaterKind);
                        else if (outputIndex == 13) value = wet && kind == selectedWaterKind ? 1 : 0;
                        else if (outputIndex == 14)
                        {
                            if (wet && !covered) throw new InvalidOperationException("Pending: bed depth requires accepted final ground beneath the accepted water.");
                            value = wet ? Mathf.Max(0, level - y) : 0;
                        }
                        else value = wet ? (outputIndex == 15 ? flow.x : flow.y) : 0;
                    }
                    else if (outputIndex >= 6 && outputIndex <= 8) value = tile.worldGraphGround.Environment != null ?
                        tile.worldGraphGround.Environment.Sample(outputIndex, p.x, p.z) :
                        throw new InvalidOperationException("Pending: Run baseline climate or dynamic environment before reading accepted climate biases.");
                    result.arr[z * result.rect.size.x + x] = value;
                }
            }
            return result;
        }
    }

    // One region borrows an immutable accepted snapshot under the evaluating tile's ProductMemory pin.
    // No mutable world registry, native TerrainData or authored generator is read by a worker.
    internal sealed class WorldGraphGround
    {
        internal readonly Graph SourceGraph;
        internal readonly RiverChannelSnapshot Snapshot;
        internal readonly WorldGraphWaterInput Water;
        internal readonly WorldGraphEnvironmentInput Environment;
        internal GraphProductHandle<SurfaceProduct> Surface;
        private string[] layerNames;
        private float[,,] layerWeights;
        private int capturedNative; // Task 39.6a: identity of the TerrainData the capture actually read.
        internal GenerationRunId Run => Snapshot.Run;
        internal WorldGraphGround(Graph sourceGraph, RiverChannelSnapshot snapshot, WorldGraphWaterInput water = null,
            WorldGraphEnvironmentInput environment = null)
        { SourceGraph = sourceGraph; Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot)); Water = water; Environment = environment; }
        internal bool TrySample(float x, float z, out float y) => Snapshot.TryGround(x, z, out y);

        // Task 39: capture only for wired consumers. The worker sees the exact final CPU-side Unity control map and immutable layer names.
        internal void CaptureTerrainLayers(TileData tile, TerrainData native)
        {
            GraphExecutionGuard.RequireMainThread("Vegetation terrain-layer capture");
            if (native == null) throw new InvalidOperationException("Load the accepted terrain before reading its named layer weights.");
            var layers = native.terrainLayers;
            int width = native.alphamapWidth, height = native.alphamapHeight;
            long bytes = 192L + 8L * layers.Length + (long)width * height * native.alphamapLayers * sizeof(float);
            if (bytes > 64L * 1024 * 1024)
                throw new InvalidOperationException("Named terrain-layer weights exceed the 64 MiB readback limit. Lower the cell alphamap resolution.");
            tile.OwnGraphInput(tile.ReserveProductMemory(bytes));
            capturedNative = native.GetEntityId().GetHashCode(); // Unity 6.5: GetInstanceID is obsolete-as-error.
            layerNames = new string[layers.Length];
            for (int i = 0; i < layers.Length; i++) layerNames[i] = layers[i] != null ? layers[i].name : null;
            if (layers.Length > 0) layerWeights = native.GetAlphamaps(0, 0, width, height);
        }

        // Task 39.6a: read-only capture summary for preview/status diagnostics; never changes sampling.
        internal string CapturedLayerSummary => layerNames == null
            ? "not captured"
            : layerNames.Length + " layers [" + string.Join("|", layerNames) + "]" +
              (layerWeights == null ? ", no weights" : ", weights " + layerWeights.GetLength(0) + "x" + layerWeights.GetLength(1) + "x" + layerWeights.GetLength(2)) +
              " terrain#" + capturedNative;

        private string lastSample;
        // Task 39.6a: what the last named-weight pull actually produced, for preview diagnostics only.
        internal string SampleSummary => lastSample ?? "no named-layer pull";

        // Task 39.5: species surface preferences read the same captured control map on the worker thread.
        // Names and the CPU-side alphamap are managed data; no Unity object is touched here.
        internal bool HasTerrainLayers => layerNames != null && layerWeights != null;

        /// <summary>Task 39.5: exact-name lookup with the same duplicate rejection the named-weight port uses.</summary>
        internal int FindTerrainLayer(string name, out bool ambiguous)
        {
            ambiguous = false;
            if (layerNames == null || string.IsNullOrEmpty(name)) return -1;
            int slot = Array.FindIndex(layerNames, candidate => string.Equals(candidate, name, StringComparison.Ordinal));
            if (slot >= 0 && Array.FindLastIndex(layerNames, candidate => string.Equals(candidate, name, StringComparison.Ordinal)) != slot)
                ambiguous = true;
            return slot;
        }

        /// <summary>Task 39.5: bilinear weights for every captured slot at a world position, reused per candidate.</summary>
        internal void SampleLayerWeights(float x, float z, float[] destination, out int slots)
        {
            slots = 0;
            if (!HasTerrainLayers || destination == null) return;
            int layers = layerWeights.GetLength(2);
            slots = Math.Min(destination.Length, layers);
            Rect bounds = Snapshot.Bounds;
            int lastX = layerWeights.GetLength(1) - 1, lastZ = layerWeights.GetLength(0) - 1;
            float u = Mathf.Clamp01((x - bounds.xMin) / bounds.width) * lastX;
            float v = Mathf.Clamp01((z - bounds.yMin) / bounds.height) * lastZ;
            int x0 = (int)u, z0 = (int)v;
            int x1 = Math.Min(x0 + 1, lastX), z1 = Math.Min(z0 + 1, lastZ);
            for (int slot = 0; slot < slots; slot++)
            {
                float south = Mathf.Lerp(layerWeights[z0, x0, slot], layerWeights[z0, x1, slot], u - x0);
                float north = Mathf.Lerp(layerWeights[z1, x0, slot], layerWeights[z1, x1, slot], u - x0);
                destination[slot] = Mathf.Lerp(south, north, v - z0);
            }
        }

        internal Matrix SampleLayer(TileData tile, string name, StopToken stop)
        {
            if (layerNames == null)
                throw new InvalidOperationException("Named Terrain Layer Weight requires a bound Vegetation Graph on accepted terrain.");
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("Set Terrain Layer Name on World Graph Input before using its named weight.");
            int slot = Array.FindIndex(layerNames, candidate => string.Equals(candidate, name, StringComparison.Ordinal));
            if (slot >= 0 && Array.FindLastIndex(layerNames, candidate => string.Equals(candidate, name, StringComparison.Ordinal)) != slot)
                throw new InvalidOperationException("Terrain Layer Name '" + name + "' matches multiple layers in this cell. Give the layers distinct names.");

            Matrix result = tile.CreateMatrix();
            if (slot < 0 || slot >= layerWeights.GetLength(2))
            {
                lastSample = "'" + name + "' slot " + slot + " of " + (layerWeights == null ? 0 : layerWeights.GetLength(2)) +
                             " in " + Snapshot.Bounds + ": all zero";
                return result;
            }
            Rect bounds = Snapshot.Bounds;
            int lastX = layerWeights.GetLength(1) - 1, lastZ = layerWeights.GetLength(0) - 1;
            for (int z = 0; z < result.rect.size.z; z++)
            {
                if (stop != null && stop.StopRequested) return null;
                for (int x = 0; x < result.rect.size.x; x++)
                {
                    Vector3 position = result.PixelToWorld(x + result.rect.offset.x, z + result.rect.offset.z);
                    if (!Snapshot.TryGround(position.x, position.z, out _)) continue;
                    float u = Mathf.Clamp01((position.x - bounds.xMin) / bounds.width) * lastX;
                    float v = Mathf.Clamp01((position.z - bounds.yMin) / bounds.height) * lastZ;
                    int x0 = (int)u, z0 = (int)v;
                    int x1 = Math.Min(x0 + 1, lastX), z1 = Math.Min(z0 + 1, lastZ);
                    float south = Mathf.Lerp(layerWeights[z0, x0, slot], layerWeights[z0, x1, slot], u - x0);
                    float north = Mathf.Lerp(layerWeights[z1, x0, slot], layerWeights[z1, x1, slot], u - x0);
                    result.arr[z * result.rect.size.x + x] = Mathf.Lerp(south, north, v - z0);
                }
            }
            float min = float.MaxValue, max = float.MinValue; int positive = 0;
            foreach (float value in result.arr) { min = Mathf.Min(min, value); max = Mathf.Max(max, value); if (value > 0f) positive++; }
            lastSample = "'" + name + "' slot " + slot + " in " + Snapshot.Bounds + ": " + positive + "/" + result.arr.Length +
                         " positive" + (result.arr.Length == 0 ? "." : ", " + min.ToString("0.000") + ".." + max.ToString("0.000"));
            return result;
        }
    }
}
