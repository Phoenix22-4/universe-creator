#if UNITY_EDITOR_WIN
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Unity.Profiling;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        // Short batch-only calibration for the duration collector before a full world run.
        private static async void RunThermalGcCalibrationBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("GC calibration is batch-only.");
            int exit = 1;
            try
            {
                string problem = await ThermalSuite.CalibrateThermalGc(Console.WriteLine);
                if (problem == null) exit = 0;
                else Console.WriteLine("FAIL GC calibration " + problem);
            }
            catch (Exception error) { Console.WriteLine("FAIL GC calibration " + error); }
            finally { EditorApplication.delayCall += () => EditorApplication.Exit(exit); }
        }

        private sealed partial class ThermalSuite
        {
            internal void DisabledEquivalence()
            {
                const string relative = "Assets/UniverseCreator/Core/Runtime/Math/Erosion.cs";
                string baselineRoot = Environment.GetEnvironmentVariable("UC_THERMAL_REFERENCE_ROOT") ?? Project;
                string backup = Path.Combine(baselineRoot, "UC_hybrid_backup", relative);
                if (!File.Exists(backup)) throw new ThermalCheckBlocked("Managed reference missing at " + backup);
                string old = ManagedThermalSource(File.ReadAllText(backup));
                string current = ManagedThermalSource(File.ReadAllText(Path.Combine(Project, relative)));
                bool equal = old == current;
                Write("MEASURED managed-only source comparison " + (equal ? "empty diff" : "different")
                    + " backupSHA256=" + FileHash(backup));
                Check(equal, "Backup and working source have the same managed-only thermal implementation.");

                var source = new Matrix(513, 513);
                for (int i = 0; i < source.arr.Length; i++)
                    source.arr[i] = ((i * 419 + i / 513 * 1361) & 1023) / 1023f;
                var reference = source.Copy();
                var actual = source.Copy();
                long accepted = ThermalErosionNative.AcceptedPasses;
                RunBackupManagedThermal(reference, Erosion.ThermalSettings.Default);
                Erosion.Thermal(actual, Erosion.ThermalSettings.Default);
                Check(ThermalErosionNative.AcceptedPasses == accepted, "Thermal with the accelerator off makes no accepted native calls.");
                RequireSameHeights(reference, actual, "Backed-up managed reference versus accelerator off", Write);
            }

            private static string ManagedThermalSource(string text)
            {
                const string start = "public static void Thermal(Matrix heights";
                const string end = "//  WIND EROSION";
                int offset = text.IndexOf(start, StringComparison.Ordinal);
                if (offset < 0) throw new InvalidDataException("Thermal method missing from source.");
                int limit = text.IndexOf(end, offset, StringComparison.Ordinal);
                if (limit < 0) throw new InvalidDataException("Thermal method end missing from source.");
                string thermal = text.Substring(offset, limit - offset);
                // The Windows guards surround only dispatch and the overload, so removing
                // guarded regions recovers the portable path from both revisions.
                thermal = Regex.Replace(thermal, @"(?ms)^#if UNITY_EDITOR && UNITY_EDITOR_WIN.*?^#endif\r?\n", "");
                // The older Windows prototype could try native before entering the same managed body.
                thermal = Regex.Replace(thermal, @"(?m)^[ \t]*if \(!ThermalErosionNative\.TryComputeDelta\(heights\.arr, delta, sizeX, sizeZ,\r?\n[ \t]*maxDeltaStraight, maxDeltaDiagonal, amount\)\)\r?\n", "");
                thermal = Regex.Replace(thermal, @"(?m)^\s*//.*$", "");
                return Regex.Replace(thermal, @"\s+", "");
            }

            internal async Task WorldParity()
            {
                string referenceRoot = Environment.GetEnvironmentVariable("UC_THERMAL_REFERENCE_ROOT") ?? Project;
                string earlier = Path.Combine(referenceRoot, "UC_hybrid_ref", "reference_hashes.txt");
                if (!File.Exists(earlier)) earlier = Path.Combine(Project, "UC_hybrid_ref", "reference_hashes.txt");
                string[] earlierHashes = File.Exists(earlier) ? File.ReadAllLines(earlier) : null;
                var reference = new SortedDictionary<string, string>(StringComparer.Ordinal);
                var hybrid = new SortedDictionary<string, string>(StringComparer.Ordinal);
                var blocked = new List<string>();
                string power = PowerState();
                if (!power.StartsWith("AC ", StringComparison.Ordinal))
                    throw new ThermalCheckBlocked("Whole-world fixture requires AC power. " + power);
                Write("MEASURED Editor incremental GC=" + UnityEngine.Scripting.GarbageCollector.isIncremental);
                string gcProblem = await CalibrateThermalGc(Write);
                Write(gcProblem == null ? "MEASURED GC.Collect calibration captured forced collections on the main and worker threads."
                    : "UNVERIFIED GC.Collect calibration: " + gcProblem);
                foreach (bool enabled in new[] { false, true })
                {
                    string mode = enabled ? "ON" : "OFF";
                    try
                    {
                        string state = PowerState();
                        if (state != power) throw new ThermalCheckBlocked("Power conditions changed before " + mode + ": " + state);
                        Write($"MEASURED {mode} power before rebuild: {state}");
                        var allowedEditors = new HashSet<int>();
                        ObserveUnityProcesses(id => allowedEditors.Add(id));
                        await RequireExclusiveThermalEditor();
                        await MeasureThermalWorld(enabled, enabled ? hybrid : reference, power, allowedEditors, gcProblem);
                    }
                    catch (ThermalCheckBlocked error) { blocked.Add(mode + " " + error.Message); }
                    catch (Exception error) { Check(false, mode + " world rebuild " + error); }
                }

                if (reference.Count > 0)
                {
                    string folder = Directory.CreateDirectory(Path.Combine(Project, "UC_hybrid_ref")).FullName;
                    string destination = Path.Combine(folder, "reference_hashes.txt");
                    if (File.Exists(destination))
                        destination = Path.Combine(folder, "reference_hashes_" + Path.GetFileNameWithoutExtension(Report) + ".txt");
                    using var stream = new FileStream(destination, FileMode.CreateNew);
                    using var writer = new StreamWriter(stream);
                    writer.WriteLine("# MEASURED Green Coast seed=12345 side=6 heightSamples=513 drainage=512 concurrency=1");
                    foreach (var entry in reference) writer.WriteLine(entry.Key + " " + entry.Value);
                    Write("Reference hashes " + destination);
                    if (earlierHashes != null)
                    {
                        var prior = new HashSet<string>(earlierHashes, StringComparer.Ordinal);
                        int matches = reference.Count(entry => prior.Contains(entry.Key + " " + entry.Value));
                        Write($"MEASURED earlier reference same-format matches={matches}/{reference.Count} evidence={earlier}");
                        if (matches != reference.Count)
                            Write("UNVERIFIED comparability of any differently formatted earlier reference.");
                    }
                    else Write("No earlier reference at " + earlier);
                }
                foreach (string cell in reference.Keys.Union(hybrid.Keys))
                    Check(reference.TryGetValue(cell, out string a) && hybrid.TryGetValue(cell, out string b) && a == b,
                        "Settled TerrainData SHA-256 comparison for " + cell);
                int equal = reference.Count(entry => hybrid.TryGetValue(entry.Key, out string hash) && entry.Value == hash);
                Write($"MEASURED Green Coast reference chunks={reference.Count}, hybrid chunks={hybrid.Count}, matching hashes={equal}");
                if (blocked.Count > 0) throw new ThermalCheckBlocked(string.Join(" | ", blocked));
                Check(reference.Count == 36 && hybrid.Count == 36, "Both full-detail world fixtures settled every cell.");
            }

            private async Task RequireExclusiveThermalEditor()
            {
                // The Editor itself spawns Unity.exe asset-import workers. Only its own workers are permitted.
                int editorId = Process.GetCurrentProcess().Id;
                string shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                string script = "$ErrorActionPreference = 'Stop'; " +
                    "$other = @(Get-CimInstance Win32_Process -Filter 'Name = ''Unity.exe''' -OperationTimeoutSec 10 | " +
                    "Where-Object { $_.ProcessId -ne " + editorId + " -and ($_.ParentProcessId -ne " + editorId +
                    @" -or $_.CommandLine -notmatch '(?:^|\s)(?:-adb2|\x22-adb2\x22)(?:\s|$)') }); " +
                    "if ($other.Count -gt 0) { $other.ProcessId; exit 2 }";
                int exit = await Command(shell, "-NoProfile", "-NonInteractive", "-Command", script);
                if (exit == 2) throw new ThermalCheckBlocked("Another Unity Editor or its workers are running. See the process IDs above.");
                if (exit != 0) throw new ThermalCheckBlocked("Could not check Unity process ownership. See the process output above.");
            }

            private static void ObserveUnityProcesses(Action<int> observe)
            {
                foreach (Process unity in Process.GetProcessesByName("Unity"))
                {
                    using (unity) observe(unity.Id);
                }
            }

            private static string PowerState()
            {
                if (!GetSystemPowerStatus(out PowerStatus value)) return "UNVERIFIED power status";
                uint code = PowerGetActiveScheme(IntPtr.Zero, out IntPtr address);
                try
                {
                    if (code != 0 || address == IntPtr.Zero) return "UNVERIFIED active power scheme";
                    string supply = value.Ac == 1 ? "AC" : value.Ac == 0 ? "Battery" : "UNVERIFIED";
                    return supply + " scheme=" + Marshal.PtrToStructure<Guid>(address) + " batterySaver=" + value.SystemStatus;
                }
                finally { if (address != IntPtr.Zero) LocalFree(address); }
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct PowerStatus
            {
                internal byte Ac, BatteryFlag, BatteryPercent, SystemStatus;
                internal uint BatteryTime, BatteryFullTime;
            }

            [DllImport("kernel32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool GetSystemPowerStatus(out PowerStatus value);

            [DllImport("powrprof.dll")]
            private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);

            [DllImport("kernel32.dll")]
            private static extern IntPtr LocalFree(IntPtr memory);

            [StructLayout(LayoutKind.Sequential)]
            private struct WorkingSetCounters
            {
                internal uint Size, PageFaultCount;
                internal UIntPtr PeakWorkingSet, WorkingSet, PeakPagedPool, PagedPool;
                internal UIntPtr PeakNonPagedPool, NonPagedPool, Pagefile, PeakPagefile;
            }

            [DllImport("kernel32.dll")]
            private static extern IntPtr GetCurrentProcess();

            [DllImport("kernel32.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            private static extern bool K32GetProcessMemoryInfo(IntPtr process, ref WorkingSetCounters counters, uint size);

            // Task 37: raw samples retain the collection duration when the frame aggregate has no value.
            private sealed class ThermalGcSamples : IDisposable
            {
                private const string BeginName = "UC Thermal Suite GC Begin";
                private const string EndName = "UC Thermal Suite GC End";
                private const string CollectName = "GC.Collect";
                private static readonly ProfilerMarker BeginMarker = new ProfilerMarker(BeginName);
                private static readonly ProfilerMarker EndMarker = new ProfilerMarker(EndName);
                private readonly List<(ulong Start, ulong Duration, bool MainThread)> samples = new();
                private readonly bool previousEnabled = ProfilerDriver.enabled;
                private readonly bool previousProfileEditor = ProfilerDriver.profileEditor;
                private int nextFrame;
                private bool began, ended, restored;
                private long scanTicks;

                internal int Frames { get; private set; }
                internal int MainCollections { get; private set; }
                internal int WorkerCollections { get; private set; }
                internal int Occurrences => MainCollections + WorkerCollections;
                internal ulong Nanoseconds { get; private set; }
                internal double ScanMilliseconds => scanTicks * 1000d / Stopwatch.Frequency;
                internal string Problem { get; private set; }

                internal ThermalGcSamples()
                {
                    ProfilerDriver.profileEditor = true;
                    ProfilerDriver.enabled = true;
                }

                internal void Begin()
                {
                    nextFrame = Math.Max(0, ProfilerDriver.lastFrameIndex + 1);
                    using (BeginMarker.Auto()) { }
                }

                internal void End()
                {
                    using (EndMarker.Auto()) { }
                }

                internal void ReadCompletedFrames()
                {
                    if (ended || Problem != null) return;
                    long start = Stopwatch.GetTimestamp();
                    try
                    {
                        int first = ProfilerDriver.firstFrameIndex;
                        if (first > nextFrame)
                        {
                            Problem = $"Profiler evicted frames {nextFrame} through {first - 1} before they were read.";
                            return;
                        }
                        // Leave the latest published frame time to receive any remaining thread data.
                        int end = Math.Min(ProfilerDriver.lastFrameIndex - 1, nextFrame + 127);
                        while (nextFrame <= end && !ended && Problem == null) ReadFrame(nextFrame++);
                    }
                    catch (Exception error) { Problem = "Raw profiler frame read failed: " + error.Message; }
                    finally { scanTicks += Stopwatch.GetTimestamp() - start; }
                }

                private void ReadFrame(int frame)
                {
                    ulong? begin = null, end = null;
                    samples.Clear();
                    for (int thread = 0; ; thread++)
                    {
                        using var view = ProfilerDriver.GetRawFrameDataView(frame, thread);
                        if (!view.valid)
                        {
                            if (thread == 0) Problem = $"Profiler frame {frame} was missing.";
                            break;
                        }
                        int beginId = !began ? view.GetMarkerId(BeginName) : -1;
                        int endId = view.GetMarkerId(EndName);
                        int collectId = view.GetMarkerId(CollectName);
                        if (beginId < 0 && endId < 0 && collectId < 0) continue;
                        int count = view.sampleCount;
                        for (int i = 0; i < count; i++)
                        {
                            int id = view.GetSampleMarkerId(i);
                            if (id < 0) continue;
                            if (id == beginId) begin = view.GetSampleStartTimeNs(i);
                            else if (id == endId) end = view.GetSampleStartTimeNs(i);
                            else if (id == collectId) samples.Add((view.GetSampleStartTimeNs(i),
                                view.GetSampleTimeNs(i), view.threadName == "Main Thread"));
                        }
                    }
                    if (!began && !begin.HasValue)
                    {
                        if (end.HasValue) Problem = "Profiler recorded the end marker before finding the begin marker.";
                        return;
                    }
                    began = true;
                    Frames++;
                    foreach (var sample in samples)
                    {
                        if ((begin.HasValue && sample.Start < begin.Value) || (end.HasValue && sample.Start >= end.Value)) continue;
                        if (sample.Duration == 0 || sample.Duration >= (ulong)long.MaxValue - Nanoseconds)
                        {
                            Problem = $"Invalid GC.Collect duration in profiler frame {frame}: {sample.Duration} ns.";
                            return;
                        }
                        Nanoseconds += sample.Duration;
                        if (sample.MainThread) MainCollections++;
                        else WorkerCollections++;
                    }
                    ended = end.HasValue;
                }

                internal async Task Finish(int collectionCount)
                {
                    var wait = Stopwatch.StartNew();
                    while (!ended && Problem == null && wait.ElapsedMilliseconds < 5000)
                    {
                        ReadCompletedFrames();
                        if (!ended && Problem == null) await Task.Yield();
                    }
                    if (!ended) Problem ??= "Profiler did not publish both rebuild boundary markers.";
                    if (Occurrences < collectionCount)
                        Problem ??= $"Profiler captured {Occurrences} GC.Collect markers for {collectionCount} completed Mono collections.";
                }

                public void Dispose()
                {
                    if (restored) return;
                    restored = true;
                    ProfilerDriver.enabled = previousEnabled;
                    ProfilerDriver.profileEditor = previousProfileEditor;
                }
            }

            internal static async Task<string> CalibrateThermalGc(Action<string> write)
            {
                for (int cycle = 0; cycle < 2; cycle++)
                {
                    bool main = cycle == 0;
                    using var raw = new ThermalGcSamples();
                    await Task.Yield();
                    await Task.Yield();
                    int before = GC.CollectionCount(0);
                    raw.Begin();
                    if (main) GC.Collect();
                    else await Task.Run(() => GC.Collect());
                    raw.End();
                    int completed = GC.CollectionCount(0) - before;
                    await raw.Finish(completed);
                    write(FormattableString.Invariant(
                        $"MEASURED raw GC.Collect request={(main ? "main" : "worker")}, collections={completed}, frames={raw.Frames}, mainSamples={raw.MainCollections}, workerSamples={raw.WorkerCollections}, nanoseconds={raw.Nanoseconds}, scanMs={raw.ScanMilliseconds:F3}"));
                    if (raw.Problem != null) return raw.Problem;
                    if (completed <= 0 || (main ? raw.MainCollections : raw.WorkerCollections) <= 0)
                        return "Profiler did not capture a forced collection on the requested thread.";
                }
                return null;
            }

            private async Task MeasureThermalWorld(bool enabled, SortedDictionary<string, string> hashes, string expectedPower,
                HashSet<int> allowedEditors, string gcProblem)
            {
                long initialPasses = 0;
                var watch = new Stopwatch();
                double lastUpdate = 0;
                double gap = 0;
                ulong peak = 0;
                int workingSetSamples = 0;
                string workingSetProblem = null;
                int initialCollections = 0;
                int collections = 0;
                string powerChange = null;
                int otherEditor = 0;
                string processCheckProblem = null;
                double nextSample = 0;
                double nextGcScan = 0;
                long wall = -1;
                IntPtr process = GetCurrentProcess();
                uint counterSize = (uint)Marshal.SizeOf<WorkingSetCounters>();
                using var gcSamples = gcProblem == null ? new ThermalGcSamples() : null;

                Action<int> observeEditor = id =>
                {
                    if (!allowedEditors.Contains(id)) otherEditor = id;
                };

                void SampleWorkingSet()
                {
                    var counters = new WorkingSetCounters { Size = counterSize };
                    if (!K32GetProcessMemoryInfo(process, ref counters, counterSize))
                    {
                        workingSetProblem ??= "GetProcessMemoryInfo returned Windows error " + Marshal.GetLastWin32Error();
                        return;
                    }
                    ulong bytes = counters.WorkingSet.ToUInt64();
                    if (bytes == 0)
                    {
                        workingSetProblem ??= "GetProcessMemoryInfo returned a zero working set.";
                        return;
                    }
                    workingSetSamples++;
                    peak = Math.Max(peak, bytes);
                }

                void Observe(bool forceSample)
                {
                    double now = watch.Elapsed.TotalMilliseconds;
                    gap = Math.Max(gap, now - lastUpdate);
                    lastUpdate = now;
                    if (!forceSample && now < nextSample) return;
                    nextSample = now + 1000;
                    SampleWorkingSet();
                    string state = PowerState();
                    if (state != expectedPower) powerChange = state;
                    if (otherEditor == 0 && processCheckProblem == null)
                    {
                        try { ObserveUnityProcesses(observeEditor); }
                        catch (Exception error) { processCheckProblem = error.Message; }
                    }
                }

                void Monitor()
                {
                    Observe(false);
                    if (gcSamples == null || lastUpdate < nextGcScan) return;
                    nextGcScan = lastUpdate + 100;
                    gcSamples.ReadCompletedFrames();
                }

                void Begin()
                {
                    initialPasses = ThermalErosionNative.AcceptedPasses;
                    initialCollections = GC.CollectionCount(0);
                    gcSamples?.Begin();
                    watch.Start();
                    Observe(true);
                    EditorApplication.update += Monitor;
                }

                try
                {
                    if (gcSamples != null)
                    {
                        await Task.Yield();
                        await Task.Yield();
                    }
                    await CheckGuideNativeMemory(6, 513, thermalAcceleration: enabled, captureThermalWorld: (terrain, wallMs) =>
                    {
                        wall = wallMs;
                        gcSamples?.End();
                        collections = GC.CollectionCount(0) - initialCollections;
                        Observe(true);
                        EditorApplication.update -= Monitor;
                        using var hash = SHA256.Create();
                        foreach (Terrain ground in terrain)
                        {
                            var data = ground.terrainData;
                            if (data == null || data.heightmapResolution != 513) continue;
                            if (!Regex.IsMatch(ground.name, @"\ATerrain_\d+_\d+\z"))
                                throw new InvalidDataException("Unexpected Green Coast cell identifier " + ground.name);
                            float[,] values = data.GetHeights(0, 0, 513, 513);
                            var bytes = new byte[values.Length * sizeof(float)];
                            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
                            string digest = BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
                            hashes.Add(ground.name, digest);
                            string raw = Path.Combine(Work, ground.name + ".heights");
                            if (!enabled)
                            {
                                using var reference = new FileStream(raw, FileMode.CreateNew);
                                reference.Write(bytes, 0, bytes.Length);
                            }
                            else if (File.Exists(raw))
                            {
                                byte[] reference = File.ReadAllBytes(raw);
                                if (!reference.SequenceEqual(bytes))
                                {
                                    var before = new float[values.Length];
                                    var after = new float[values.Length];
                                    Buffer.BlockCopy(reference, 0, before, 0, reference.Length);
                                    Buffer.BlockCopy(bytes, 0, after, 0, bytes.Length);
                                    var difference = new ThermalDifferences();
                                    difference.Compare(before, after, 1);
                                    Write($"MEASURED settled cell {ground.name}: {difference}");
                                }
                                File.Delete(raw);
                            }
                        }
                    }, beginThermalWorld: Begin);
                }
                finally { EditorApplication.update -= Monitor; }
                long passes = ThermalErosionNative.AcceptedPasses - initialPasses;
                Check(enabled ? passes > 0 : passes == 0, "The requested thermal backend was used. " + ThermalErosionNative.Status);
                string gcTime = "UNVERIFIED";
                if (gcSamples != null && wall >= 0)
                {
                    await gcSamples.Finish(collections);
                    gcSamples.Dispose();
                    gcProblem = gcSamples.Problem;
                    if (gcProblem == null)
                        gcTime = FormattableString.Invariant($"MEASURED {gcSamples.Nanoseconds / 1e6:F3} ms");
                }
                string workingSet = workingSetProblem == null && workingSetSamples > 0 ? "MEASURED " + peak : "UNVERIFIED";
                Write(FormattableString.Invariant(
                    $"MEASURED mode={(enabled ? "ON" : "OFF")} mainThreadUpdateGapMs={gap:F3}, sampledPeakWorkingSetBytes={workingSet}, workingSetSamples={workingSetSamples}, nativeAcceptedPasses={passes}, GC.Collect={gcTime}, gcFrames={gcSamples?.Frames ?? 0}, gcMainSamples={gcSamples?.MainCollections ?? 0}, gcWorkerSamples={gcSamples?.WorkerCollections ?? 0}, monoGen0Collections={collections}, profilerScanMs={gcSamples?.ScanMilliseconds ?? 0:F3}; wallMs={(wall >= 0 ? "MEASURED " + wall : "UNVERIFIED")}"));
                if (powerChange != null)
                    throw new ThermalCheckBlocked("Power changed during the timed run: " + powerChange);
                if (otherEditor != 0)
                    throw new ThermalCheckBlocked("A Unity process outside the prechecked Editor and workers appeared during timing. PID=" + otherEditor);
                if (processCheckProblem != null)
                    throw new ThermalCheckBlocked("Could not monitor Unity process ownership during timing: " + processCheckProblem);
                if (workingSet == "UNVERIFIED" || gcTime == "UNVERIFIED")
                    throw new ThermalCheckBlocked(string.Join(" | ", new[]
                    {
                        workingSet == "UNVERIFIED" ? workingSetProblem ?? "No valid working-set samples." : null,
                        gcTime == "UNVERIFIED" ? gcProblem ?? "GC.Collect recorder did not start." : null
                    }.Where(problem => problem != null)));
            }

            private bool ownsBatchScene;

            internal void PrepareIsolatedBatchScene()
            {
                string workspace = Environment.GetEnvironmentVariable("UC_THERMAL_REFERENCE_ROOT");
                if (!Application.isBatchMode || string.IsNullOrEmpty(workspace)) return;
                string parent = Path.GetDirectoryName(Path.GetFullPath(Project));
                if (!string.Equals(parent, Path.Combine(Path.GetFullPath(workspace), ".work"), StringComparison.OrdinalIgnoreCase) ||
                    !Path.GetFileName(Project).StartsWith("UC_validation_project_", StringComparison.OrdinalIgnoreCase)) return;

                // The isolated launcher owns this scene. Tests may mark it dirty while creating and destroying fixtures.
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                ownsBatchScene = true;
            }

            internal void PlayerExclusion()
            {
                const BuildTarget target = BuildTarget.StandaloneWindows64;
                Write("Android measurement deferred: see AM-01 in ANDROID_MEASUREMENT.md.");
                var legacy = AssetImporter.GetAtPath(UCThermalPlayerExclusion.LegacyPath) as PluginImporter;
                Write($"MEASURED legacy importer present={legacy != null}, editor={legacy?.GetCompatibleWithEditor()}, " +
                    $"any={legacy?.GetCompatibleWithAnyPlatform()}, Windows={legacy?.GetCompatibleWithPlatform(target)}");
                string invalid = UCThermalPlayerExclusion.ImportProblem(target);
                Check(invalid == null, target + " excludes known thermal DLLs at import. " + invalid);
                {
                    string output = Path.Combine(Work, target.ToString());
                    string asset = "Assets/UCThermalPlayerCheck_" + Guid.NewGuid().ToString("N") + ".unity";
                    var graphicsPipeline = GraphicsSettings.defaultRenderPipeline;
                    int qualityLevel = QualitySettings.GetQualityLevel();
                    var qualityPipelines = Enumerable.Range(0, QualitySettings.names.Length)
                        .Select(QualitySettings.GetRenderPipelineAssetAt).ToArray();
                    var temporaryPipelines = new Dictionary<RenderPipelineAsset, string>();
                    var changedQualityLevels = new List<int>();
                    bool changedGraphicsPipeline = false;
                    Scene scene = default;
                    Scene active = SceneManager.GetActiveScene();
                    bool replaceEmpty = ownsBatchScene || (SceneManager.sceneCount == 1 && active.IsValid() && string.IsNullOrEmpty(active.path) &&
                        !active.isDirty && active.rootCount == 0);

                    RenderPipelineAsset CopyPipeline(RenderPipelineAsset pipeline)
                    {
                        if (!temporaryPipelines.TryGetValue(pipeline, out string copy))
                        {
                            copy = Path.ChangeExtension(asset, null) + "_Pipeline_" + temporaryPipelines.Count + ".asset";
                            if (!AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(pipeline), copy))
                                throw new IOException("Could not copy the render pipeline for the test build.");
                            temporaryPipelines.Add(pipeline, copy);
                        }
                        return AssetDatabase.LoadAssetAtPath<RenderPipelineAsset>(copy)
                            ?? throw new IOException("Could not load the test copy of the render pipeline.");
                    }

                    try
                    {
                        if (ownsBatchScene)
                            Check(SceneManager.sceneCount == 1 && active.IsValid() && active.rootCount == 0,
                                "Previous tests released all scene objects in the isolated batch fixture.");
                        long bytes = new DriveInfo(Path.GetPathRoot(Project)).AvailableFreeSpace;
                        Write($"MEASURED {target} free disk before build bytes={bytes}");
                        var group = BuildPipeline.GetBuildTargetGroup(target);
                        if (!BuildPipeline.IsBuildTargetSupported(group, target))
                            throw new ThermalCheckBlocked("Unity build module unavailable for " + target);
                        if (EditorUserBuildSettings.activeBuildTarget != target)
                            throw new ThermalCheckBlocked("Set the isolated launch target to " + target + " to build it without interrupting the suite.");
                        scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, replaceEmpty ? NewSceneMode.Single : NewSceneMode.Additive);
                        if (!EditorSceneManager.SaveScene(scene, asset))
                            throw new IOException("Could not save the temporary test scene.");
                        // URP writes shader prefiltering settings to each configured asset during BuildPlayer.
                        // Use disposable pipeline assets so the build does not rewrite the project's source.
                        if (graphicsPipeline != null)
                        {
                            GraphicsSettings.defaultRenderPipeline = CopyPipeline(graphicsPipeline);
                            changedGraphicsPipeline = true;
                        }
                        for (int i = 0; i < qualityPipelines.Length; i++)
                        {
                            if (qualityPipelines[i] == null) continue;
                            var copy = CopyPipeline(qualityPipelines[i]);
                            QualitySettings.SetQualityLevel(i, false);
                            QualitySettings.renderPipeline = copy;
                            changedQualityLevels.Add(i);
                        }
                        QualitySettings.SetQualityLevel(qualityLevel, false);
                        Directory.CreateDirectory(output);
                        string product = Path.Combine(output, "UCThermal.exe");
                        BuildReport result = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                        {
                            scenes = new[] { asset },
                            target = target,
                            locationPathName = product,
                            options = BuildOptions.None
                        });
                        Write($"MEASURED {target} result={result.summary.result}, errors={result.summary.totalErrors}, bytes={result.summary.totalSize}");
                        Check(result.summary.result == BuildResult.Succeeded && File.Exists(product), target + " player exists after a successful build.");
                        if (result.summary.result != BuildResult.Succeeded || !File.Exists(product)) return;
                        var paths = Directory.GetFiles(output, "*", SearchOption.AllDirectories).ToList();
                        paths.AddRange(result.GetFiles().Select(file => file.path));
                        Write($"MEASURED {target} output and build-report file entries inspected={paths.Count}");
                        Check(paths.All(path => !IsThermalBinary(path)), target + " inspected player output excludes both native thermal DLL names and the versioned loader copies.");
                    }
                    catch (ThermalCheckBlocked) { throw; }
                    catch (Exception error) { Check(false, target + " build or inspection " + error); }
                    finally
                    {
                        foreach (int i in changedQualityLevels)
                        {
                            QualitySettings.SetQualityLevel(i, false);
                            QualitySettings.renderPipeline = qualityPipelines[i];
                        }
                        QualitySettings.SetQualityLevel(qualityLevel, false);
                        if (changedGraphicsPipeline) GraphicsSettings.defaultRenderPipeline = graphicsPipeline;
                        if (ownsBatchScene || (scene.IsValid() && replaceEmpty))
                            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                        else if (scene.IsValid())
                        {
                            EditorSceneManager.CloseScene(scene, true);
                        }
                        if (File.Exists(Path.Combine(Project, asset))) AssetDatabase.DeleteAsset(asset);
                        foreach (string copy in temporaryPipelines.Values) AssetDatabase.DeleteAsset(copy);
                        if (Directory.Exists(output)) Directory.Delete(output, true);
                    }
                }
            }

            private static bool IsThermalBinary(string path)
            {
                string name = Path.GetFileName(path);
                return name.IndexOf("UCThermalEditor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("UCTerrainGeneration", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.StartsWith("UCThermal-", StringComparison.OrdinalIgnoreCase);
            }

            internal Task Regressions()
            {
                foreach (Action check in new Action[]
                {
                    TestFinalGroundComposition, TestErosionSeaLevelGuards, TestDropletErosion,
                    TestDropletErosionGPUGuards, TestTerrainResidency, TestChunkReadiness,
                    TestProductMemoryBudget, TestSharedRiverWorldMemory, TestCompletedDrainageViewMemory,
                    TestCompletedHaloViewMemory, TestRiverMemoryOutputCoexistence, TestGeneratedTextureMemory
                })
                {
                    int before = checks;
                    int failed = failures.Count;
                    try { check(); }
                    catch (Exception error) { Check(false, check.Method.Name + ": " + error); }
                    Write($"MEASURED {check.Method.Name} checks={checks - before}, failures={failures.Count - failed}");
                }
                return Task.CompletedTask;
            }

            private static string FileHash(string path)
            {
                using var file = File.OpenRead(path);
                using var sha = SHA256.Create();
                return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
            }
        }
    }
}
#endif
