#if UNITY_EDITOR_WIN
using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        private sealed partial class ThermalSuite
        {
            internal bool BeginLifecycle()
            {
                Write("\nS3 Editor script and idle Play mode lifecycle");
                for (int i = 0; i < SceneManager.sceneCount; i++)
                {
                    Scene scene = SceneManager.GetSceneAt(i);
                    if (!scene.isLoaded || (!scene.isDirty && scene.rootCount == 0)) continue;
                    Write("BLOCKED The lifecycle check requires an empty, saved or unmodified scene.");
                    Bad++;
                    return false;
                }

                SetLifecycle("report", Report);
                SessionState.SetInt(ThermalLifecycleKey + "failures", Bad);
                SetLifecycle("copy", LoadEditorThermalCopy());
                SetLifecycle("stage", "awaiting-script-reload");
                SetLifecycleDeadline();
                EditorApplication.update += MonitorThermalLifecycle;
                Write("Requested Editor script compilation using CompilationPipeline.RequestScriptCompilation.");
                CompilationPipeline.RequestScriptCompilation();
                return true;
            }
        }

        [InitializeOnLoadMethod]
        private static void ResumeThermalLifecycle()
        {
            if (GetLifecycle("stage") == "") return;
            EditorApplication.delayCall += ThermalLifecycleAfterDomainReload;
        }

        private static void ThermalLifecycleAfterDomainReload()
        {
            if (GetLifecycle("stage") == "awaiting-script-reload")
            {
                ObserveThermalCopyRelease("script recompilation and assembly reload");
                SetLifecycle("copy", LoadEditorThermalCopy());
                SetLifecycle("stage", "awaiting-play");
                SetLifecycleDeadline();
                EditorApplication.update += MonitorThermalLifecycle;
                EditorApplication.playModeStateChanged += OnThermalTestPlayMode;
                EditorApplication.EnterPlaymode();
                return;
            }
            EditorApplication.update += MonitorThermalLifecycle;
            EditorApplication.playModeStateChanged += OnThermalTestPlayMode;
            if (GetLifecycle("stage") == "awaiting-play" && EditorApplication.isPlaying)
                OnThermalTestPlayMode(PlayModeStateChange.EnteredPlayMode);
            if (GetLifecycle("stage") == "awaiting-edit" && !EditorApplication.isPlayingOrWillChangePlaymode)
                OnThermalTestPlayMode(PlayModeStateChange.EnteredEditMode);
        }

        private static void OnThermalTestPlayMode(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredPlayMode && GetLifecycle("stage") == "awaiting-play")
            {
                ObserveThermalCopyRelease("idle Play mode entry");
                SetLifecycle("stage", "awaiting-edit");
                SetLifecycleDeadline();
                EditorApplication.ExitPlaymode();
            }
            if (state == PlayModeStateChange.EnteredEditMode && GetLifecycle("stage") == "awaiting-edit")
                FinishThermalLifecycle();
        }

        private static string LoadEditorThermalCopy()
        {
            string copyDirectory = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Temp", "UCThermalNative");
            if (ThermalErosionNative.Prepare() == null || !Directory.Exists(copyDirectory)) return "";
            string[] copies = Directory.GetFiles(copyDirectory, "UCThermal-*.dll");
            return copies.Length == 1 ? copies[0] : "";
        }

        private static void ObserveThermalCopyRelease(string action)
        {
            string copy = GetLifecycle("copy");
            bool released = copy.Length != 0 && !File.Exists(copy);
            string result = released ? "PASS removed loaded copy after " + action :
                "FAIL " + action + " did not demonstrate loaded-copy release. Before=" + copy;
            WriteThermalLifecycle(result, !released);
        }

        private static void MonitorThermalLifecycle()
        {
            if (!long.TryParse(GetLifecycle("deadline"), out long deadline) || DateTime.UtcNow.Ticks <= deadline) return;
            WriteThermalLifecycle("BLOCKED Editor did not complete " + GetLifecycle("stage") + " within the time limit.", true);
            if (EditorApplication.isPlaying) EditorApplication.ExitPlaymode();
            FinishThermalLifecycle();
        }

        private static void FinishThermalLifecycle()
        {
            EditorApplication.update -= MonitorThermalLifecycle;
            EditorApplication.playModeStateChanged -= OnThermalTestPlayMode;
            string report = GetLifecycle("report");
            int bad = SessionState.GetInt(ThermalLifecycleKey + "failures", 0);
            foreach (string key in new[] { "stage", "report", "copy", "deadline" })
                SessionState.EraseString(ThermalLifecycleKey + key);
            SessionState.EraseInt(ThermalLifecycleKey + "failures");
            if (report.Length != 0) FinishThermalSuite(report, bad);
        }

        private static void WriteThermalLifecycle(string message, bool failed)
        {
            string report = GetLifecycle("report");
            File.AppendAllText(report, "MEASURED " + message + Environment.NewLine);
            if (failed) SessionState.SetInt(ThermalLifecycleKey + "failures", SessionState.GetInt(ThermalLifecycleKey + "failures", 0) + 1);
        }

        private static string GetLifecycle(string key) => SessionState.GetString(ThermalLifecycleKey + key, "");
        private static void SetLifecycle(string key, string value) => SessionState.SetString(ThermalLifecycleKey + key, value);
        private static void SetLifecycleDeadline() => SetLifecycle("deadline", DateTime.UtcNow.AddMinutes(4).Ticks.ToString());
    }
}
#endif
