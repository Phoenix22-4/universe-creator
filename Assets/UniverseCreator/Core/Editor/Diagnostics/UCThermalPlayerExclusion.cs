using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace UniverseCreator.Editor.Diagnostics
{
    // Task 37: guard the retained legacy import as well as the manually loaded kernel.
    internal sealed class UCThermalPlayerExclusion : IPreprocessBuildWithReport
    {
        internal const string LegacyPath = "Assets/UniverseCreator/Core/Editor/x86_64/UCTerrainGeneration.dll";
        internal const string SourcePath = "Assets/UniverseCreator/Core/Editor/Native~/UCThermalEditor.dll";

        /// <summary>Checks thermal plug-in inclusion before collecting Player assets.</summary>
        public int callbackOrder => 0;

        /// <summary>Rejects a build if a known thermal DLL can be collected for its target.</summary>
        /// <param name="report">Unity build report containing the target platform.</param>
        /// <exception cref="BuildFailedException">A known thermal DLL is configured for the Player.</exception>
        public void OnPreprocessBuild(BuildReport report)
        {
            string problem = ImportProblem(report.summary.platform);
            if (problem != null) throw new BuildFailedException(problem);
        }

        internal static string ImportProblem(BuildTarget target)
        {
            if (AssetImporter.GetAtPath(SourcePath) != null)
                return "The manually loaded UC thermal DLL is imported as a Unity Asset.";
            var legacy = AssetImporter.GetAtPath(LegacyPath) as PluginImporter;
            if (legacy != null && (legacy.GetCompatibleWithAnyPlatform() || legacy.GetCompatibleWithPlatform(target)))
                return "The legacy UC thermal DLL is configured for " + target + ". Disable its Player compatibility.";
            return null;
        }
    }
}
