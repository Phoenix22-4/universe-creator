// -----------------------------------------------------------------------------
//  UCWorldBuildDriver.Generate.cs - lighting runs with status file, terrain
//  rebuild start / cancel / completion monitor, status, daytime, save.
// -----------------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UniverseCreator;
using UniverseCreator.Nodes;
using UniverseCreator.Nodes.Selectors;
using UniverseCreator.TerrainSystem;
using UniverseCreator.Weather;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCWorldBuildDriver
    {
        private static bool monitorInstalled;
        private static Task<bool> pendingLightingTask;
        private static UCWorldGraphBindings pendingBindings;
        private static string pendingLabel;
        private static double pendingStart;
        private static bool pendingGenerate;
        private static double pendingGenerateStart;
        private static double genLastLog;
        private static string pendingGenerateLabel;
        private static long genMemStart;
        private static long genMemPeak;

        /// <summary>True while a terrain rebuild or lighting run this driver started is in progress (the bridge stays quiet).</summary>
        public static bool Busy
        {
            get { return pendingGenerate || pendingLightingTask != null || PlacementBusy || EditorApplication.isCompiling || EditorApplication.isUpdating; }
        }

        private static void EnsureMonitor()
        {
            if (monitorInstalled) { return; }
            monitorInstalled = true;
            EditorApplication.update += WorldMonitorTick;
        }

        // ------------------------------------------------------------------
        //  Lighting graph runs (baseline climate / dynamic lighting+weather)
        // ------------------------------------------------------------------

        private static void StartLighting(bool baseline)
        {
            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator == null) { Debug.LogError("[GWTS] world: no world in scene."); return; }
            UCWorldGraphBindings bindings = root.GetComponent<UCWorldGraphBindings>();
            if (bindings == null) { Debug.LogError("[GWTS] world: no UCWorldGraphBindings on root."); return; }
            if (bindings.IsLightingRunning) { Debug.LogWarning("[GWTS] world: lighting run already in progress."); return; }
            pendingBindings = bindings;
            pendingLabel = baseline ? "baseline-climate" : "lighting-weather";
            pendingStart = EditorApplication.timeSinceStartup;
            pendingLightingTask = bindings.RunLightingAsync(baseline);
            EnsureMonitor();
            WriteStatus("running " + pendingLabel + " status=" + bindings.LightingStatus);
            Debug.Log("[GWTS] world: started " + pendingLabel + " task; check " + StatusFile);
        }

        public static void WorldBaseline() { StartLighting(true); }
        public static void WorldLighting() { StartLighting(false); }

        private static void WorldMonitorTick()
        {
            if (pendingGenerate) { TickGenerate(); }
            if (PlacementBusy) { PlacementTick(); }
            if (pendingLightingTask != null)
            {
                double t = EditorApplication.timeSinceStartup - pendingStart;
                if (pendingLightingTask.IsCompleted)
                {
                    Task<bool> task = pendingLightingTask;
                    pendingLightingTask = null;
                    string result = "ERROR";
                    if (task.IsFaulted) { result = "FAULTED " + (task.Exception != null ? task.Exception.GetBaseException().ToString() : ""); }
                    else if (task.IsCanceled) { result = "CANCELED"; }
                    else { result = task.Result ? "SUCCESS" : "RETURNED FALSE"; }
                    string msg = "[GWTS] world: " + pendingLabel + " finished result=" + result + " elapsed=" + N((float)t) + "s status=" + (pendingBindings != null ? pendingBindings.LightingStatus : "") +
                                 " lightingRev=" + (pendingBindings != null ? pendingBindings.LightingRevision : 0) + " baselineRev=" + (pendingBindings != null ? pendingBindings.BaselineClimateRevision : 0);
                    if (result == "SUCCESS") { Debug.Log(msg); } else { Debug.LogError(msg); }
                    WriteStatus("done " + pendingLabel + " " + result + "\n" + msg);
                }
                else
                {
                    WriteStatus("running " + pendingLabel + " elapsed=" + N((float)t) + "s status=" + (pendingBindings != null ? pendingBindings.LightingStatus : ""));
                }
            }
        }

        // ------------------------------------------------------------------
        //  world_generate - start the terrain rebuild; the Editor pumps the chunks
        // ------------------------------------------------------------------

        private static long WorkingSetMb() { return System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024L * 1024L); }

        private static readonly StringBuilder genWarnLog = new StringBuilder();
        private static int genWarnCount;
        private static bool genHookInstalled;

        private static void GenLogHook(string message, string stackTrace, LogType type)
        {
            if (type != LogType.Warning && type != LogType.Error && type != LogType.Exception) { return; }
            if (message != null && message.StartsWith("[GWTS]")) { return; }
            genWarnCount++;
            if (genWarnCount > 40) { return; }
            genWarnLog.AppendLine("  [" + type + "] " + (message != null ? message.Replace("\n", " | ") : ""));
        }

        private static void InstallGenHook()
        {
            if (genHookInstalled) { return; }
            genHookInstalled = true;
            Application.logMessageReceived += GenLogHook;
        }

        private static void RemoveGenHook()
        {
            if (!genHookInstalled) { return; }
            genHookInstalled = false;
            Application.logMessageReceived -= GenLogHook;
        }

#if UNITY_EDITOR_WIN
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCounters
        {
            public uint cb;
            public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize;
            public UIntPtr WorkingSetSize;
            public UIntPtr QuotaPeakPagedPoolUsage;
            public UIntPtr QuotaPagedPoolUsage;
            public UIntPtr QuotaPeakNonPagedPoolUsage;
            public UIntPtr QuotaNonPagedPoolUsage;
            public UIntPtr PagefileUsage;
            public UIntPtr PeakPagefileUsage;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetProcessMemoryInfo(IntPtr hProcess, out ProcessMemoryCounters counters, uint cb);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();
#endif

        private static long ProcPeakMb()
        {
#if UNITY_EDITOR_WIN
            try
            {
                ProcessMemoryCounters counters = new ProcessMemoryCounters();
                counters.cb = (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters));
                if (GetProcessMemoryInfo(GetCurrentProcess(), out counters, counters.cb))
                    return (long)(counters.PeakWorkingSetSize.ToUInt64() / (1024UL * 1024UL));
            }
            catch (Exception) { }
#endif
            return 0;
        }

        private static long ManagedMb() { return GC.GetTotalMemory(false) / (1024L * 1024L); }

        public static void WorldGenerate()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) { Debug.LogWarning("[GWTS] world: refused, Editor is in Play mode."); return; }
            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator == null) { Debug.LogError("[GWTS] world: no world in active scene."); return; }
            ChunkManager cm = creator.Chunks;
            if (cm == null) { Debug.LogError("[GWTS] world: no ChunkManager on world."); return; }
            if (pendingGenerate) { Debug.LogWarning("[GWTS] world: generation already running."); return; }
            if (creator.IsGenerating || cm.IsGenerating)
            {
                Debug.Log("[GWTS] world: cancelling leftover generation/restore before an explicit generate.");
                WorldCancel();
            }
            if (creator.graph == null) { Debug.LogError("[GWTS] world: no terrain graph bound."); return; }
            // Validate the bound graph BEFORE starting so a bad wire is reported here, not mid-build.
            GraphValidationReport report = null;
            try { report = GraphValidationReport.Analyze(creator.graph, NodeExecutionDomain.Worker | NodeExecutionDomain.MainThread | NodeExecutionDomain.MainThreadGpu); }
            catch (Exception e) { Debug.LogWarning("[GWTS] world: graph validation threw: " + e.Message); }
            if (report != null && !report.IsValid)
            {
                var gsb = new StringBuilder("[GWTS] world: terrain graph INVALID - generation refused:\n");
                foreach (GraphDiagnostic d in report.Diagnostics) { gsb.AppendLine("  [" + d.Severity + "] " + d.Code + " " + d.Message); }
                Debug.LogError(gsb.ToString());
                WriteStatus("done generate INVALID\n" + gsb);
                return;
            }
            genMemStart = ManagedMb();
            genMemPeak = genMemStart;
            pendingGenerateStart = EditorApplication.timeSinceStartup;
            pendingGenerateLabel = "generate " + N(creator.worldSizeKm) + "km";
            WorkerTrace.ResetCounts();
            bool ok = creator.RebuildChunks();
            if (!ok)
            {
                string diag = string.IsNullOrEmpty(cm.ReadinessDiagnostic) ? "(no diagnostic)" : cm.ReadinessDiagnostic;
                Debug.LogError("[GWTS] world: RebuildChunks returned false. " + diag);
                WriteStatus("done generate RETURNED FALSE\n" + diag);
                return;
            }
            pendingGenerate = true;
            EnsureMonitor();
            genWarnLog.Length = 0; genWarnCount = 0;
            InstallGenHook();
            Debug.Log("[GWTS] world: generation started " + pendingGenerateLabel + " chunksPerSide=" + creator.chunkCountPerSide + " chunkSizeM=" + N(creator.chunkSizeMeters) +
                      " chunkRes=" + creator.GetChunkResolution() + " managedStartMiB=" + genMemStart);
            WriteStatus("running " + pendingGenerateLabel + " elapsed=0s progress=0");
        }

        public static void WorldCancel()
        {
            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator == null) { Debug.LogError("[GWTS] world: no world in active scene."); return; }
            ChunkManager cm = creator.Chunks;
            double t = EditorApplication.timeSinceStartup - pendingGenerateStart;
            bool wasPending = pendingGenerate;
            pendingGenerate = false;
            RemoveGenHook();
            if (cm != null)
            {
                try { cm.CancelAndDrain(2000); } catch (Exception e) { Debug.LogWarning("[GWTS] world: cancel: " + e.Message); }
                try { Debug.Log("[GWTS] world: cancel state before reset: " + ResetBusyFlags(cm)); }
                catch (Exception e) { Debug.LogWarning("[GWTS] world: cancel reset: " + e.Message); }
            }
            string label = pendingGenerateLabel ?? "generate";
            string msg = "[GWTS] world: " + label + " cancelled wasPending=" + wasPending + " elapsed=" + N((float)t) + "s isGenerating=" + (cm != null && cm.IsGenerating);
            Debug.Log(msg);
            pendingGenerateLabel = null;
            WriteStatus("done " + label + " CANCELLED\n" + msg);
        }

        private static string ResetBusyFlags(ChunkManager cm)
        {
            Type cmType = typeof(ChunkManager);
            string before = "activeWorkers=" + ReadPrivate(cm, cmType, "activeWorkers") + " setupDepth=" + ReadPrivate(cm, cmType, "setupDepth") +
                            " settlePhase=" + ReadPrivate(cm, cmType, "settlePhase") + " rebuild=" + ReadPrivate(cm, cmType, "IsRebuildingAll", true);
            PropertyInfo p = cmType.GetProperty("IsRebuildingAll", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (p != null && p.GetSetMethod(true) != null) { p.GetSetMethod(true).Invoke(cm, new object[] { false }); }
            SetPrivateInt(cm, cmType, "activeWorkers", 0);
            SetPrivateInt(cm, cmType, "setupDepth", 0);
            SetPrivateInt(cm, cmType, "settlePhase", 0);
            return "before[" + before + "] after[isGenerating=" + cm.IsGenerating + " hasWork=" + cm.HasWork + "]";
        }

        private static object ReadPrivate(object target, Type t, string name, bool isProperty = false)
        {
            if (isProperty)
            {
                PropertyInfo p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return p != null ? (object)Convert.ToString(p.GetValue(target, null)) : "?";
            }
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return f != null ? (object)Convert.ToString(f.GetValue(target)) : "?";
        }

        private static void SetPrivateInt(object target, Type t, string name, int value)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null && f.FieldType == typeof(int)) { f.SetValue(target, value); }
        }

        private static void ClearCollection(Type ownerType, object target, string name, BindingFlags flags)
        {
            FieldInfo f = ownerType.GetField(name, flags);
            if (f == null) { return; }
            object value = f.GetValue(target);
            if (value == null) { return; }
            MethodInfo clear = value.GetType().GetMethod("Clear", Type.EmptyTypes);
            if (clear != null) { clear.Invoke(value, null); }
        }

        private static void TickGenerate()
        {
            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator == null) { pendingGenerate = false; return; }
            ChunkManager cm = creator.Chunks;
            double t = EditorApplication.timeSinceStartup - pendingGenerateStart;
            long mem = ManagedMb();
            if (mem > genMemPeak) { genMemPeak = mem; }
            bool busy = cm != null && (cm.IsGenerating || cm.HasWork || creator.IsGenerating);
            float progress = cm != null ? cm.GetProgress() : 0f;
            string label = cm != null ? cm.GetProgressLabel() : "";
            if (busy)
            {
                string line = "running " + pendingGenerateLabel + " elapsed=" + N((float)t) + "s progress=" + N(progress) + " label=" + label + " workingSetMiB=" + mem + " peakMiB=" + genMemPeak;
                WriteStatus(line);
                if (EditorApplication.timeSinceStartup - genLastLog >= 5.0)
                {
                    genLastLog = EditorApplication.timeSinceStartup;
                    Debug.Log("[GWTS] world: " + line);
                }
                return;
            }
            pendingGenerate = false;
            RemoveGenHook();
            string diag = cm != null ? cm.ReadinessDiagnostic : "";
            string result = string.IsNullOrEmpty(diag) ? "SUCCESS" : "FAILED";
            Terrain[] allTerrains = root.GetComponentsInChildren<Terrain>(true);
            int activeTerrains = 0;
            foreach (Terrain tt in allTerrains) { if (tt.gameObject.activeSelf) { activeTerrains++; } }
            string msg = "[GWTS] world: " + pendingGenerateLabel + " finished result=" + result + " elapsed=" + N((float)t) + "s terrains=" + allTerrains.Length + " active=" + activeTerrains +
                         " managedStartMiB=" + genMemStart + " managedPeakMiB=" + genMemPeak + " processPeakMiB=" + ProcPeakMb() + " warnings=" + genWarnCount +
                         (string.IsNullOrEmpty(diag) ? "" : " diagnostic=" + diag);
            if (result == "SUCCESS") { Debug.Log(msg); } else { Debug.LogError(msg); }
            if (genWarnCount > 0) { Debug.Log("[GWTS] world: warnings during generation (" + genWarnCount + "):\n" + genWarnLog); }
            WriteStatus("done " + pendingGenerateLabel + " " + result + "\n" + msg + (genWarnCount > 0 ? "\n" + genWarnLog : ""));
            pendingGenerateLabel = null;
        }

        // ------------------------------------------------------------------
        //  Status / clock / daytime / save
        // ------------------------------------------------------------------

        public static void WorldStatus()
        {
            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator == null) { Debug.Log("[GWTS] world status: no world in active scene."); return; }
            ChunkManager cm = creator.Chunks;
            UCWorldGraphBindings b = root.GetComponent<UCWorldGraphBindings>();
            var sb = new StringBuilder();
            sb.AppendLine("scene=" + SceneManager.GetActiveScene().path);
            sb.AppendLine("root=" + root.name + " sizeKm=" + N(creator.worldSizeKm) + " seed=" + creator.seed + " maxHeight=" + N(creator.maxHeightMeters) + " resolution=" + creator.resolution + " chunkRes=" + creator.GetChunkResolution() + " chunkSizeM=" + N(creator.chunkSizeMeters));
            PropertyInfo cellsProp = typeof(UniverseCreatorObject).GetProperty("TerrainCells", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            string cellsText = "?";
            if (cellsProp != null) { object cr = cellsProp.GetValue(creator, null); PropertyInfo cnt = cr.GetType().GetProperty("Count"); if (cnt != null) { cellsText = Convert.ToString(cnt.GetValue(cr, null)); } }
            PropertyInfo archiveProp = typeof(UniverseCreatorObject).GetProperty("UsesFullDetailArchive", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            bool archive = archiveProp != null && (bool)archiveProp.GetValue(creator, null);
            sb.AppendLine("chunksPerSide=" + creator.chunkCountPerSide + " chunks=" + cellsText + " streaming=" + creator.streamingEnabled + " wholeWorld=" + creator.ShouldRenderWholeWorld() + " fullDetailArchive=" + archive);
            sb.AppendLine("graph=" + (creator.graph != null ? creator.graph.name + " nodes=" + creator.graph.nodes.Count + " wires=" + creator.graph.connections.Count : "null"));
            if (b != null)
            {
                sb.AppendLine("bindings lighting=" + (b.LightingGraph != null ? b.LightingGraph.name : "null") + " texture=" + (b.TextureGraph != null ? b.TextureGraph.name : "null") + " vegetation=" + (b.VegetationGraph != null ? b.VegetationGraph.name : "null"));
                sb.AppendLine("lightingStatus=" + b.LightingStatus + " lightRev=" + b.LightingRevision + " baselineRev=" + b.BaselineClimateRevision);
                sb.AppendLine("textureStatus=" + b.TextureStatus + " texRev=" + b.TextureRevision);
            }
            if (cm != null) sb.AppendLine("chunkManager generating=" + cm.IsGenerating + " hasWork=" + cm.HasWork + " progress=" + N(cm.GetProgress()) + " label=" + cm.GetProgressLabel());
            sb.AppendLine("worldGenerating=" + creator.IsGenerating + " driverBusy=" + Busy);
            Terrain[] terrains = root.GetComponentsInChildren<Terrain>(true);
            int withData = 0, liveCount = 0, activeCount = 0;
            float minY = float.MaxValue, maxY = float.MinValue;
            foreach (Terrain t in terrains)
            {
                if (t.gameObject.activeSelf) { activeCount++; }
                if (t.terrainData == null) { continue; }
                withData++;
                if (!t.gameObject.activeSelf) { continue; }
                liveCount++;
                minY = Mathf.Min(minY, t.transform.position.y);
                maxY = Mathf.Max(maxY, t.transform.position.y + t.terrainData.size.y);
            }
            sb.AppendLine("terrains=" + terrains.Length + " activeSelf=" + activeCount + " live=" + liveCount + " withData=" + withData + (liveCount > 0 ? " yBaseMin=" + N(minY) + " yTopMax=" + N(maxY) : ""));
            sb.AppendLine(ClockReport(root));
            Debug.Log("[GWTS] world status:\n" + sb);
            WriteStatus(sb.ToString());
        }

        public static string ClockReport(GameObject root)
        {
            UCWeatherSystemManager weather = root.GetComponentInChildren<UCWeatherSystemManager>(true);
            UCLightingSystemManager light = root.GetComponentInChildren<UCLightingSystemManager>(true);
            var sb = new StringBuilder("clock ");
            if (weather != null)
            {
                ClockState cs = weather.ResolveClock();
                sb.Append("weather Year=" + weather.Year + " Day=" + weather.DayOfYear + " Hour=" + N(weather.LocalHour) + " elapsedSim=" + N((float)weather.ElapsedSimSeconds) +
                          " pause=" + weather.pauseTime + " timeScale=" + N(weather.timeScale) + " running=" + weather.ClockIsRunning + " elevationDeg=" + N(cs.elevationDeg) + " azimuthDeg=" + N(cs.azimuthDeg));
                try
                {
                    WeatherState ws = weather.ResolveWeather(); // D44: cloud cover diagnostic (regional at lat 8 read 100% = night)
                    sb.Append(" cloud low/mid/high=" + N(ws.cloudCoverLow) + "/" + N(ws.cloudCoverMid) + "/" + N(ws.cloudCoverHigh) + " regional=" + weather.enableRegionalWeather);
                }
                catch (Exception) { }
            }
            else { sb.Append("weather=NULL"); }
            if (light != null)
            {
                Light sun = light.sun;
                sb.Append(" | light TimeOfDay=" + N(light.TimeOfDayHours) + " enabled=" + light.lightingEnabled + " sun=" + (sun != null ? (sun.name + " enabled=" + sun.enabled + " intensity=" + N(sun.intensity) + " rot=" + N(sun.transform.eulerAngles.x) + "/" + N(sun.transform.eulerAngles.y)) : "NULL") +
                          " RenderSettings.sun=" + (RenderSettings.sun != null ? RenderSettings.sun.name : "NULL") + " ambientMode=" + RenderSettings.ambientMode);
            }
            else { sb.Append(" | light=NULL"); }
            return sb.ToString();
        }

        public static void WorldDaytime(string[] parts)
        {
            GameObject root;
            UniverseCreatorObject creator = FindWorld(out root);
            if (creator == null) { Debug.Log("[GWTS] world daytime: no world in active scene."); return; }
            int day = (int)F(parts, 1, 100f);
            float hour = F(parts, 2, 10f);
            UCWeatherSystemManager weather = root.GetComponentInChildren<UCWeatherSystemManager>(true);
            if (weather != null)
            {
                weather.pauseTime = false;
                weather.startDayOfYear = day;
                weather.startHourOfDay = hour;
                weather.SetCalendarTime(1, day, hour);
                weather.pauseTime = true; // D43: hold the requested hour (timeScale 120 rolled 10:00 into night within minutes)
                // D44: regional cloud at lat 8 resolved to 100% cover and zeroed the sun beam; a daytime
                // seek must show daylight, so hold the authored sky (partly cloudy) instead.
                if (weather.enableRegionalWeather) { weather.enableRegionalWeather = false; Debug.Log("[GWTS] world daytime: regional weather disabled (D44: it resolved 100% cloud cover = night look)."); }
                EditorUtility.SetDirty(weather);
            }
            UCLightingSystemManager light = root.GetComponentInChildren<UCLightingSystemManager>(true);
            if (light != null)
            {
                MethodInfo apply = typeof(UCLightingSystemManager).GetMethod("ApplyLightingNow", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (apply != null) { apply.Invoke(light, null); }
                else { Debug.LogWarning("[GWTS] world daytime: ApplyLightingNow not found."); }
            }
            Debug.Log("[GWTS] world daytime: " + ClockReport(root));
            WriteStatus(ClockReport(root));
        }

        public static void WorldSave()
        {
            Scene scene = SceneManager.GetActiveScene();
            // GWTS 2026-12-23: pin every standing ocean/lake ("Ocean N", "Lake N") into the saved
            // scene so a later regenerate or reopen can never sweep them away.
            int pinned = 0;
            UniverseCreatorObject creator = FindWorld(out GameObject root);
            if (creator != null)
            {
                pinned = UniverseCreator.TerrainSystem.HydrologyGenerator.PinExistingLevelSurfaces(creator);
                if (pinned > 0) EditorUtility.SetDirty(creator);
            }
            AssetDatabase.SaveAssets();
            // Keep the river overlay snapshot on disk with the save so the next Editor session
            // draws the last baked network without regenerating.
            if (UniverseCreator.Nodes.Selectors.RiverNetworkDiagnostics.Last != null)
                UniverseCreator.Nodes.Selectors.RiverNetworkDiagnostics.Persist(UniverseCreator.Nodes.Selectors.RiverNetworkDiagnostics.Last);
            bool ok = EditorSceneManager.SaveScene(scene);
            Debug.Log("[GWTS] world: saved scene=" + ok + " dirty=" + scene.isDirty + " pinnedWater=" + pinned + " path=" + scene.path);
        }
    }
}
