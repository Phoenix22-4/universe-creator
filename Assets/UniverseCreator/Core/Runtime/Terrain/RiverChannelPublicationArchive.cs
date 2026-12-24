// GWTS D49 (2026-12-24): the solved river channel grid lives only in the in-memory
// RiverChannelRegistry, which a domain reload wipes. After a reopen the terrain still has
// its carved trenches, but the registry is empty, so river water bodies read NoChannel and
// companion ground was republished without channels. This archive persists the accepted
// ChannelGraphPublication grids under Library/UniverseCreator so Editor restore can
// republish per-cell ground snapshots WITH the solved channels - no re-solve, no terrain
// rewrite. Editor only; nothing is read in a Player build.
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UniverseCreator.Nodes;

namespace UniverseCreator.TerrainSystem
{
    internal static class RiverChannelPublicationArchive
    {
        private const int Version = 1;
        private static readonly object Gate = new object();
        private static readonly List<ChannelGraphPublication> cached = new List<ChannelGraphPublication>();
        private static string cachedStamp;

        // Graph content hash + world fallback identity: an edit to the graph makes the archive stale.
        private static string WorldStamp(UniverseCreatorObject world)
        {
            ulong facts = world != null ? world.ComputeWorldFactsHash() : 0UL;
            return (world != null ? world.name : "") + "|" + (world != null && world.graph != null ? world.graph.name : "") + "|" + facts.ToString("X16");
        }

        internal static string ArchivePath
        {
            get
            {
                string root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                return Path.Combine(root, "Library", "UniverseCreator", "RiverChannelPublication.bin");
            }
        }

        internal static void Clear()
        {
            lock (Gate) { cached.Clear(); cachedStamp = null; }
            try { string path = ArchivePath; if (File.Exists(path)) File.Delete(path); }
            catch (Exception) { }
        }

        // Writes the accepted channel publications once per world revision. Called by the
        // Editor rehydrate commit and elsewhere; the file is keyed on the world's graph content
        // hash so an edited graph never restores a stale solved channel grid.
        internal static void Save(UniverseCreatorObject world, ChannelGraphPublication[] channels)
        {
            if (world == null || world.graph == null || channels == null) return;
            bool any = false;
            for (int i = 0; i < channels.Length; i++)
                if (channels[i] != null && channels[i].HasChannelCoverage && channels[i].ReferenceGround != null) { any = true; break; }
            if (!any) return;
            string stamp = WorldStamp(world);
            try
            {
                string path = ArchivePath;
                // Already persisted for this world identity: skip rewriting the ~20 MB grid on every chunk commit.
                if (File.Exists(path) && FileStamp(path) == stamp) return;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                using (BinaryWriter w = new BinaryWriter(File.Create(tmp)))
                {
                    w.Write(Version);
                    w.Write(stamp);
                    w.Write(world.name ?? "");
                    w.Write(world.graph.name ?? "");
                    int count = 0;
                    for (int i = 0; i < channels.Length; i++)
                        if (channels[i] != null && channels[i].HasChannelCoverage && channels[i].ReferenceGround != null) count++;
                    w.Write(count);
                    for (int i = 0; i < channels.Length; i++)
                    {
                        ChannelGraphPublication c = channels[i];
                        if (c == null || !c.HasChannelCoverage || c.ReferenceGround == null) continue;
                        w.Write(c.Key ?? "");
                        w.Write(c.ResolutionX); w.Write(c.ResolutionZ);
                        w.Write(c.OriginX); w.Write(c.OriginZ); w.Write(c.CellX); w.Write(c.CellZ);
                        w.Write(c.ReferenceOriginY); w.Write(c.ReferenceHeight);
                        WriteFloats(w, c.HalfWidth); WriteFloats(w, c.Depth); WriteFloats(w, c.ReferenceGround);
                        WriteInts(w, c.Downstream);
                        bool hasReach = c.ReachIds != null;
                        w.Write(hasReach);
                        if (hasReach) for (int k = 0; k < c.ReachIds.Length; k++) w.Write(c.ReachIds[k] ?? "");
                        bool hasFixed = c.FixedSurface != null;
                        w.Write(hasFixed);
                        if (hasFixed) WriteFloats(w, c.FixedSurface);
                    }
                }
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                lock (Gate)
                {
                    cached.Clear(); cached.AddRange(channels);
                    cachedStamp = stamp;
                }
            }
            catch (Exception error) { Debug.LogWarning("[UC] channel publication archive save skipped: " + error.Message); }
        }

        // Returns the persisted channels for this world, or null when none match or the archive is stale.
        internal static ChannelGraphPublication[] TryGet(UniverseCreatorObject world)
        {
            if (world == null || world.graph == null) return null;
            string stamp = WorldStamp(world);
            lock (Gate)
            {
                if (cached.Count > 0 && cachedStamp == stamp)
                    return cached.ToArray();
            }
            try
            {
                string path = ArchivePath;
                if (!File.Exists(path)) return null;
                List<ChannelGraphPublication> loaded;
                using (BinaryReader r = new BinaryReader(File.OpenRead(path)))
                {
                    if (r.ReadInt32() != Version) return null;
                    string fileStamp = r.ReadString();
                    string worldName = r.ReadString();
                    string graphName = r.ReadString();
                    if (fileStamp != stamp || worldName != world.name || graphName != world.graph.name) return null;
                    int count = r.ReadInt32();
                    if (count <= 0 || count > 64) return null;
                    loaded = new List<ChannelGraphPublication>(count);
                    for (int i = 0; i < count; i++)
                    {
                        string key = r.ReadString();
                        int resX = r.ReadInt32(), resZ = r.ReadInt32();
                        float ox = r.ReadSingle(), oz = r.ReadSingle(), cx = r.ReadSingle(), cz = r.ReadSingle();
                        float refOy = r.ReadSingle(), refH = r.ReadSingle();
                        float[] halfWidth = ReadFloats(r), depth = ReadFloats(r), reference = ReadFloats(r);
                        int[] downstream = ReadInts(r);
                        bool hasReach = r.ReadBoolean();
                        string[] reachIds = hasReach ? new string[halfWidth.Length] : null;
                        if (hasReach) for (int k = 0; k < reachIds.Length; k++) reachIds[k] = r.ReadString();
                        bool hasFixed = r.ReadBoolean();
                        float[] fixedSurface = hasFixed ? ReadFloats(r) : null;
                        loaded.Add(new ChannelGraphPublication(key, halfWidth, depth, resX, resZ, ox, oz, cx, cz,
                            null, null, downstream, reachIds, reference, refOy, refH, fixedSurface));
                    }
                }
                lock (Gate)
                {
                    cached.Clear(); cached.AddRange(loaded);
                    cachedStamp = stamp;
                }
                return loaded.ToArray();
            }
            catch (Exception error)
            {
                Debug.LogWarning("[UC] channel publication archive ignored: " + error.Message);
                return null;
            }
        }

        // Same normalization as the world build: surviving cut metres / maxHeight, row-major [z,x].
        internal static float[,] BuildCellTrenchRelief(ChannelGraphPublication channel, Rect cellBounds, float baseY, float height,
            float[,] cellHeights, int res, float maxHeight)
        {
            if (channel == null || channel.ReferenceGround == null || cellHeights == null || res < 2) return null;
            float[,] relief = new float[res, res];
            float scale = 1f / Mathf.Max(1f, maxHeight);
            bool any = false;
            for (int zi = 0; zi < res; zi++)
            {
                float z = cellBounds.yMin + cellBounds.height * zi / (res - 1);
                for (int xi = 0; xi < res; xi++)
                {
                    float x = cellBounds.xMin + cellBounds.width * xi / (res - 1);
                    float gx = (x - channel.OriginX) / Mathf.Max(1e-6f, channel.CellX), gz = (z - channel.OriginZ) / Mathf.Max(1e-6f, channel.CellZ);
                    int ix = Mathf.Clamp(Mathf.RoundToInt(gx), 0, channel.ResolutionX - 1), iz = Mathf.Clamp(Mathf.RoundToInt(gz), 0, channel.ResolutionZ - 1);
                    int c = iz * channel.ResolutionX + ix;
                    float reference = channel.ReferenceOriginY + channel.ReferenceGround[c] * channel.ReferenceHeight;
                    float ground = baseY + cellHeights[zi, xi] * height;
                    float cut = reference - ground;
                    if (cut > 0.25f) { relief[zi, xi] = Mathf.Clamp01(cut * scale); any = true; }
                }
            }
            return any ? relief : null;
        }

        private static string FileStamp(string path)
        {
            try
            {
                using (BinaryReader r = new BinaryReader(File.OpenRead(path)))
                {
                    if (r.ReadInt32() != Version) return null;
                    return r.ReadString();
                }
            }
            catch (Exception) { return null; }
        }

        private static void WriteFloats(BinaryWriter w, float[] a)
        {
            w.Write(a != null ? a.Length : 0);
            if (a != null) for (int i = 0; i < a.Length; i++) w.Write(a[i]);
        }

        private static float[] ReadFloats(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > 64 * 1024 * 1024) throw new InvalidDataException("channel archive float array too large");
            float[] a = new float[n];
            for (int i = 0; i < n; i++) a[i] = r.ReadSingle();
            return a;
        }

        private static void WriteInts(BinaryWriter w, int[] a)
        {
            w.Write(a != null ? a.Length : 0);
            if (a != null) for (int i = 0; i < a.Length; i++) w.Write(a[i]);
        }

        private static int[] ReadInts(BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > 16 * 1024 * 1024) throw new InvalidDataException("channel archive int array too large");
            int[] a = new int[n];
            for (int i = 0; i < n; i++) a[i] = r.ReadInt32();
            return a;
        }
    }
}
