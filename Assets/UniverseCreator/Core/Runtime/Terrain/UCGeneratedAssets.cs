using UnityEngine;

namespace UniverseCreator.TerrainSystem
{
    /// <summary>
    /// Saves the terrain layers and colour textures made in code as project assets. Objects that
    /// only live in memory are lost when Unity closes, which left saved worlds plain brown.
    /// </summary>
    internal static class UCGeneratedAssets
    {
        private const string Folder = "Assets/UniverseCreatorGenerated/Layers";

        /// <summary>Replaces every unsaved layer in the array with a saved asset.</summary>
        internal static void Persist(TerrainLayer[] layers)
        {
#if UNITY_EDITOR
            if (layers == null) return;
            for (int i = 0; i < layers.Length; i++)
            {
                TerrainLayer layer = layers[i];
                if (layer == null || UnityEditor.AssetDatabase.Contains(layer)) continue;

                layer.diffuseTexture = SaveTexture(layer.diffuseTexture);
                if (layer.normalMapTexture != null) layer.normalMapTexture = SaveTexture(layer.normalMapTexture);
                if (layer.maskMapTexture != null) layer.maskMapTexture = SaveTexture(layer.maskMapTexture);

                string key = Id(layer.diffuseTexture) + "|" + Id(layer.normalMapTexture) + "|" +
                             Id(layer.maskMapTexture) + "|" + layer.tileSize.x + "x" + layer.tileSize.y + "|" +
                             layer.smoothness + "|" + layer.normalScale;
                string path = Folder + "/" + layer.name + "_" + Hash128.Compute(key) + ".terrainlayer";
                var saved = UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainLayer>(path);
                if (saved != null) { layers[i] = saved; continue; }

                EnsureFolder(Folder);
                layer.hideFlags = HideFlags.None;
                UnityEditor.AssetDatabase.CreateAsset(layer, path);
            }
#endif
        }

#if UNITY_EDITOR
        internal static void EnsureFolder(string folder)
        {
            if (UnityEditor.AssetDatabase.IsValidFolder(folder)) return;
            int slash = folder.LastIndexOf('/');
            string parent = folder.Substring(0, slash);
            EnsureFolder(parent);
            UnityEditor.AssetDatabase.CreateFolder(parent, folder.Substring(slash + 1));
        }

        private static Texture2D SaveTexture(Texture2D texture)
        {
            if (texture == null || UnityEditor.AssetDatabase.Contains(texture)) return texture;
            string path = Folder + "/Texture_" + Hash128.Compute(texture.GetRawTextureData()) + "_" +
                          texture.width + "x" + texture.height + ".asset";
            var saved = UnityEditor.AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (saved != null) return saved;
            EnsureFolder(Folder);
            texture.hideFlags = HideFlags.None;
            UnityEditor.AssetDatabase.CreateAsset(texture, path);
            return texture;
        }

        private static string Id(Object asset)
            => asset == null ? "-" : UnityEditor.AssetDatabase.AssetPathToGUID(UnityEditor.AssetDatabase.GetAssetPath(asset));
#endif
    }
}
