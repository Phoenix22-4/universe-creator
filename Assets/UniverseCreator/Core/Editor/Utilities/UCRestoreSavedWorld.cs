using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Outputs;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Utilities
{
    /// <summary>Puts colours and water back on an already built world. Terrain heights are not regenerated.</summary>
    internal static class UCRestoreSavedWorld
    {
        [MenuItem("Window/Universe Creator/Restore Saved World Look")]
        private static void Restore()
        {
            int terrains = 0, waters = 0;
            foreach (var world in Object.FindObjectsByType<UniverseCreatorObject>(FindObjectsInactive.Exclude))
            {
                if (world.graph == null) continue;
                List<SplatLayerTexture> described = null;
                foreach (var node in world.graph.nodes)
                    if (node is BiomeSplatOutputNode splat) described = splat.DescribeLayers();
                foreach (var terrain in world.GetComponentsInChildren<Terrain>(true))
                {
                    if (terrain.terrainData == null) continue;
                    TerrainBuilder.RestoreLayers(terrain.terrainData, world, described);
                    EditorUtility.SetDirty(terrain.terrainData);
                    terrains++;
                }
                EditorSceneManager.MarkSceneDirty(world.gameObject.scene);
            }
            foreach (var body in Object.FindObjectsByType<UCWaterBody>(FindObjectsInactive.Exclude))
            {
                body.RebuildSurface();
                waters++;
            }
            AssetDatabase.SaveAssets();
            Debug.Log("[UC Restore] colours reapplied to " + terrains + " terrain(s), " + waters +
                      " water surface(s) rebuilt. Save the scene to keep it.");
        }
    }
}
