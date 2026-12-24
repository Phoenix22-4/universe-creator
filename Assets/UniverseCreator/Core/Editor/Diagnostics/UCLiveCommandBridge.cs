// -----------------------------------------------------------------------------
//  Universe Creator - Editor command bridge (GWTS live driver)
//
//  Purpose: lets the helper scripts outside Unity (C:\Users\Admin\GrandWorldTransit_AI)
//  drive the OPEN Editor without batch mode and without a second Unity instance.
//  Write one command to Temp/gwts_ai_request.txt; within ~1 s the command runs, its
//  Console lines are copied to Temp/gwts_ai_result.txt and the request file is deleted.
//
//  This file is written in Universe Builder (the source of truth) and synced into GWTS
//  with Sync-ToolFromUniverseBuilder.ps1. It is Editor-only and only touches the
//  Universe Creator world that is already open: it never edits project assets by hand.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UniverseCreator.Editor.Diagnostics
{
    [InitializeOnLoad]
    public static class UCLiveCommandBridge
    {
        private const string RequestFile = "Temp/gwts_ai_request.txt";
        private const string ResultFile = "Temp/gwts_ai_result.txt";
        private static double nextCheck;

        static UCLiveCommandBridge()
        {
            EditorApplication.update += Tick;
        }

        private static void Tick()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < nextCheck) { return; }
            nextCheck = now + 0.5;
            // D35: never race a compile, an import, a Play transition or a running world build.
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode) { return; }
            if (UCWorldBuildDriver.Busy) { return; }
            if (!File.Exists(RequestFile)) { return; }

            string command;
            try
            {
                command = File.ReadAllText(RequestFile).Trim();
                File.Delete(RequestFile);
            }
            catch (Exception)
            {
                return;
            }
            if (string.IsNullOrEmpty(command)) { return; }
            Run(command);
        }

        private static void Run(string command)
        {
            var captured = new StringBuilder();
            Application.LogCallback handler = (condition, stackTrace, type) =>
            {
                if (condition == null) { return; }
                captured.Append('[').Append(type).Append("] ").AppendLine(condition);
            };

            Application.logMessageReceived += handler;
            bool executed = true;
            string[] parts = command.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string verb = parts.Length > 0 ? parts[0] : command;
            try
            {
                switch (verb)
                {
                    case "ping":
                        Debug.Log("[UC live] bridge loaded and ticking (Unity " + Application.unityVersion + ", scene '" + SceneManager.GetActiveScene().path +
                                  "', compiling=" + EditorApplication.isCompiling + ", building=" + UCWorldBuildDriver.Busy + ")");
                        break;
                    case "refresh":
                        AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
                        UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
                        Debug.Log("[UC live] refresh requested");
                        break;
                    case "world_create":
                        UCWorldBuildDriver.WorldCreate(parts);
                        break;
                    case "world_baseline":
                        UCWorldBuildDriver.WorldBaseline();
                        break;
                    case "world_lighting":
                        UCWorldBuildDriver.WorldLighting();
                        break;
                    case "world_generate":
                        UCWorldBuildDriver.WorldGenerate();
                        break;
                    case "world_cancel":
                        UCWorldBuildDriver.WorldCancel();
                        break;
                    case "world_status":
                        UCWorldBuildDriver.WorldStatus();
                        break;
                    case "world_save":
                        UCWorldBuildDriver.WorldSave();
                        break;
                    case "world_daytime":
                        UCWorldBuildDriver.WorldDaytime(parts);
                        break;
                    case "world_river_report":
                        UCWorldBuildDriver.WorldRiverReport();
                        break;
                    case "world_overlay":
                        UCWorldBuildDriver.WorldOverlay(parts);
                        break;
                    case "world_terrain_stats":
                        UCWorldBuildDriver.WorldTerrainStats();
                        break;
                    case "world_clear":
                        UCWorldBuildDriver.WorldClear();
                        break;
                    case "world_dump_nodes":
                        UCWorldBuildDriver.DumpNodes();
                        break;
                    case "world_selftest":
                        UCWorldBuildDriver.WorldSelfTest();
                        break;
                    case "world_vegetation":
                        UCWorldBuildDriver.WorldVegetation(parts);
                        break;
                    case "world_texture":
                        UCWorldBuildDriver.WorldTexture(parts);
                        break;
                    case "world_rehydrate_rivers":
                        UCWorldBuildDriver.WorldRehydrateRivers();
                        break;
                    case "world_reveal":
                        UCWorldBuildDriver.WorldReveal();
                        break;
                    case "world_place_lakes":
                        UCWorldBuildDriver.WorldPlaceLakes(parts);
                        break;
                    case "world_place_rivers":
                        UCWorldBuildDriver.WorldPlaceRivers(parts);
                        break;
                    case "world_trench_probe":
                        UCWorldBuildDriver.WorldTrenchProbe(parts);
                        break;
                    default:
                        Debug.LogWarning("[UC live] Unknown request: " + command);
                        executed = false;
                        break;
                }
            }
            catch (Exception e)
            {
                Debug.LogError("[UC live] Request '" + command + "' threw: " + e);
            }
            finally
            {
                Application.logMessageReceived -= handler;
            }

            var result = new StringBuilder();
            result.AppendLine("[UC live] request '" + command + "' at " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " executed=" + executed);
            result.Append(captured);
            try { File.WriteAllText(ResultFile, result.ToString()); }
            catch (Exception e) { Debug.LogError("[UC live] Could not write result: " + e.Message); }
        }
    }
}
