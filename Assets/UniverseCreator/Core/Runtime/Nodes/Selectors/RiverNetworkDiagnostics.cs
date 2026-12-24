// -----------------------------------------------------------------------------
//  Universe Creator - Module 1: Terrain Core
//
//  File:    RiverNetworkDiagnostics.cs
//  Purpose: 2026-12-05 owner request - a console block that only names numbers
//           cannot show WHERE the network formed. The last bake's channel mask
//           is kept here in world space so the Editor tool window
//           (Tools > Universe Creator > River Network Overlay) can draw it in
//           the Scene view and fly the camera to it.
//
//  Pure data, no Unity calls beyond Vector3; written once per bake by
//  RiverNetworkNode.ReportNetwork. Nothing reads it in a Player build.
// -----------------------------------------------------------------------------

using UnityEngine;

namespace UniverseCreator.Nodes.Selectors
{
    public static class RiverNetworkDiagnostics
    {
        /// <summary>One bake's river-network footprint, in world metres.</summary>
        public sealed class Snapshot
        {
            public string nodeId;
            public System.DateTime utc;
            public int resX, resZ;
            public float cellSize;        // metres per solve cell
            public int reachCount;
            public int maxOrder;
            public int maskCells;
            public int carvedCells;
            public int carvedReaches;
            public float deepestCutM;
            public float widestM;
            public Bounds maskBounds;     // world AABB of the channel mask
            public Vector3 deepestCut;    // world position of the deepest carved cell
            /// <summary>World x,y,z triples of the channel mask cells (may be empty).</summary>
            public float[] channelWorld = System.Array.Empty<float>();
            // GWTS D41: continuous carved courses (one polyline per reach) for the Scene-view overlay.
            public float[] reachWorld = System.Array.Empty<float>();   // x,y,z per station (bed elevation)
            public float[] reachHalfWidth = System.Array.Empty<float>(); // metres per station
            public float[] reachDepth = System.Array.Empty<float>();     // metres per station
            public int[] reachStarts = System.Array.Empty<int>();        // rc+1 offsets into the arrays
            public int[] reachRoles = System.Array.Empty<int>();         // 1 trunk, 2 long main river, 3 side, 4 stream, 5 delta, 6 stray
            public int[] reachLengths = System.Array.Empty<int>();
            public int longRivers, strayRivers, sideRivers, streamCount, deltaCount;
            public float longTargetM;
            /// <summary>
            /// D20 (2026-12-19): the pre-carve ground the network was solved on - the node's Height
            /// input sampled at solve resolution, normalised, row-major z*resX+x. Lets Editor tools
            /// sample real terrain heights (world metres = groundOriginY + value * groundWorldHeight)
            /// when authoring river courses. Editor diagnostics only.
            /// </summary>
            public float[] ground;
            public float groundOriginX, groundOriginY, groundOriginZ;
            public float groundWorldHeight;
            public float groundCellX, groundCellZ;
        }

        /// <summary>The most recent bake's footprint, or null before the first bake.</summary>
        public static Snapshot Last;

        // GWTS 2026-12-23: the overlay must draw after the Editor is closed and reopened without a
        // regenerate. The snapshot is written to Library/UniverseCreator/RiverOverlaySnapshot.bin
        // whenever a bake reports it, and EnsureLoaded() rehydrates Last on demand (Editor only).
        private static bool loadTried;
        private static string SnapshotPath
        {
            get
            {
                string root = System.IO.Path.GetFullPath(System.IO.Path.Combine(Application.dataPath, ".."));
                return System.IO.Path.Combine(root, "Library", "UniverseCreator", "RiverOverlaySnapshot.bin");
            }
        }

        /// <summary>Returns Last, loading the persisted snapshot from disk if this session has none yet.</summary>
        public static Snapshot EnsureLoaded()
        {
            if (Last != null) return Last;
            if (loadTried) return null;
            loadTried = true;
            try
            {
                string path = SnapshotPath;
                if (System.IO.File.Exists(path))
                {
                    Snapshot s = ReadSnapshot(path);
                    if (s != null && s.nodeId != null) Last = s;
                }
            }
            catch (System.Exception) { Last = null; }
            return Last;
        }

        /// <summary>Writes the snapshot to Library so a later Editor session can draw it again.</summary>
        public static void Persist(Snapshot s)
        {
            if (s == null) return;
            try
            {
                string path = SnapshotPath;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                WriteSnapshot(tmp, s);
                if (System.IO.File.Exists(path)) System.IO.File.Delete(path);
                System.IO.File.Move(tmp, path);
            }
            catch (System.Exception) { }
        }

        private static void WriteSnapshot(string path, Snapshot s)
        {
            using (System.IO.BinaryWriter w = new System.IO.BinaryWriter(System.IO.File.Create(path)))
            {
                w.Write(1); // version
                w.Write(s.nodeId ?? "");
                w.Write(s.utc.Ticks);
                w.Write(s.resX); w.Write(s.resZ); w.Write(s.cellSize);
                w.Write(s.reachCount); w.Write(s.maxOrder);
                w.Write(s.maskCells); w.Write(s.carvedCells); w.Write(s.carvedReaches);
                w.Write(s.deepestCutM); w.Write(s.widestM);
                w.Write(s.maskBounds.center.x); w.Write(s.maskBounds.center.y); w.Write(s.maskBounds.center.z);
                w.Write(s.maskBounds.size.x); w.Write(s.maskBounds.size.y); w.Write(s.maskBounds.size.z);
                w.Write(s.deepestCut.x); w.Write(s.deepestCut.y); w.Write(s.deepestCut.z);
                WriteFloatArray(w, s.channelWorld);
                WriteFloatArray(w, s.reachWorld);
                WriteFloatArray(w, s.reachHalfWidth);
                WriteFloatArray(w, s.reachDepth);
                WriteIntArray(w, s.reachStarts);
                WriteIntArray(w, s.reachRoles);
                WriteIntArray(w, s.reachLengths);
                w.Write(s.longRivers); w.Write(s.strayRivers); w.Write(s.sideRivers);
                w.Write(s.streamCount); w.Write(s.deltaCount);
                w.Write(s.longTargetM);
                WriteFloatArray(w, s.ground);
                w.Write(s.groundOriginX); w.Write(s.groundOriginY); w.Write(s.groundOriginZ);
                w.Write(s.groundWorldHeight); w.Write(s.groundCellX); w.Write(s.groundCellZ);
            }
        }

        private static Snapshot ReadSnapshot(string path)
        {
            using (System.IO.BinaryReader r = new System.IO.BinaryReader(System.IO.File.OpenRead(path)))
            {
                if (r.ReadInt32() != 1) return null;
                Snapshot s = new Snapshot();
                s.nodeId = r.ReadString();
                s.utc = new System.DateTime(r.ReadInt64());
                s.resX = r.ReadInt32(); s.resZ = r.ReadInt32(); s.cellSize = r.ReadSingle();
                s.reachCount = r.ReadInt32(); s.maxOrder = r.ReadInt32();
                s.maskCells = r.ReadInt32(); s.carvedCells = r.ReadInt32(); s.carvedReaches = r.ReadInt32();
                s.deepestCutM = r.ReadSingle(); s.widestM = r.ReadSingle();
                Vector3 bc = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                Vector3 bs = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                s.maskBounds = new Bounds(bc, bs);
                s.deepestCut = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                s.channelWorld = ReadFloatArray(r);
                s.reachWorld = ReadFloatArray(r);
                s.reachHalfWidth = ReadFloatArray(r);
                s.reachDepth = ReadFloatArray(r);
                s.reachStarts = ReadIntArray(r);
                s.reachRoles = ReadIntArray(r);
                s.reachLengths = ReadIntArray(r);
                s.longRivers = r.ReadInt32(); s.strayRivers = r.ReadInt32(); s.sideRivers = r.ReadInt32();
                s.streamCount = r.ReadInt32(); s.deltaCount = r.ReadInt32();
                s.longTargetM = r.ReadSingle();
                s.ground = ReadFloatArray(r);
                s.groundOriginX = r.ReadSingle(); s.groundOriginY = r.ReadSingle(); s.groundOriginZ = r.ReadSingle();
                s.groundWorldHeight = r.ReadSingle(); s.groundCellX = r.ReadSingle(); s.groundCellZ = r.ReadSingle();
                return s;
            }
        }

        private static void WriteFloatArray(System.IO.BinaryWriter w, float[] a)
        {
            w.Write(a != null ? a.Length : 0);
            if (a != null) for (int i = 0; i < a.Length; i++) w.Write(a[i]);
        }

        private static float[] ReadFloatArray(System.IO.BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > 64 * 1024 * 1024) throw new System.IO.InvalidDataException("snapshot float array too large");
            float[] a = new float[n];
            for (int i = 0; i < n; i++) a[i] = r.ReadSingle();
            return a;
        }

        private static void WriteIntArray(System.IO.BinaryWriter w, int[] a)
        {
            w.Write(a != null ? a.Length : 0);
            if (a != null) for (int i = 0; i < a.Length; i++) w.Write(a[i]);
        }

        private static int[] ReadIntArray(System.IO.BinaryReader r)
        {
            int n = r.ReadInt32();
            if (n < 0 || n > 16 * 1024 * 1024) throw new System.IO.InvalidDataException("snapshot int array too large");
            int[] a = new int[n];
            for (int i = 0; i < n; i++) a[i] = r.ReadInt32();
            return a;
        }
    }
}
