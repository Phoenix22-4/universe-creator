using UnityEngine;

namespace UniverseCreator.TerrainSystem
{
    /// <summary>
    /// Re-links terrain neighbours after a scene is reopened. Unity saves groupingID and
    /// allowAutoConnect, but a fresh Editor does not rebuild Terrain.leftNeighbor and
    /// friends from them until the terrain system runs, so anything that reads neighbours
    /// right after load (LOD stitching, border fade) saw null. Runs in Edit and Play mode.
    /// </summary>
    [ExecuteAlways]
    [DisallowMultipleComponent]
    public sealed class UCTerrainNeighborLink : MonoBehaviour
    {
        private void OnEnable() => Relink();
        private void Start() => Relink();
#if UNITY_EDITOR
        private void OnValidate() => Relink();
#endif

        /// <summary>Link every terrain under this root to the neighbours of the same group.</summary>
        public void Relink()
        {
            Terrain[] all = GetComponentsInChildren<Terrain>(true);
            if (all == null || all.Length < 2) return;
            for (int i = 0; i < all.Length; i++)
            {
                Terrain a = all[i];
                if (a == null) continue;
                Vector3 pa = a.transform.position;
                Vector3 sa = a.terrainData != null ? a.terrainData.size : Vector3.zero;
                if (sa.x <= 0f || sa.z <= 0f) continue;
                Terrain left = null, right = null, bottom = null, top = null;
                for (int j = 0; j < all.Length; j++)
                {
                    if (j == i) continue;
                    Terrain b = all[j];
                    if (b == null) continue;
                    if (a.groupingID != 0 && b.groupingID != a.groupingID) continue;
                    Vector3 pb = b.transform.position;
                    Vector3 sb = b.terrainData != null ? b.terrainData.size : Vector3.zero;
                    float eps = 0.01f;
                    bool sameRow = Mathf.Abs(pa.z - pb.z) < eps;
                    bool sameCol = Mathf.Abs(pa.x - pb.x) < eps;
                    if (sameRow && Mathf.Abs(pb.x + sb.x - pa.x) < eps) left = b;
                    if (sameRow && Mathf.Abs(pa.x + sa.x - pb.x) < eps) right = b;
                    if (sameCol && Mathf.Abs(pb.z + sb.z - pa.z) < eps) bottom = b;
                    if (sameCol && Mathf.Abs(pa.z + sa.z - pb.z) < eps) top = b;
                }
                a.SetNeighbors(left, top, right, bottom);
            }
        }
    }
}
