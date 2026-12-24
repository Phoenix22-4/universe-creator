#if UNITY_EDITOR_WIN
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UniverseCreator.TerrainSystem;

namespace UniverseCreator.Editor.Diagnostics
{
    public static partial class UCSelfTest
    {
        private const string ThermalLifecycleKey = "UniverseCreator.ThermalSuite.";
        private static bool thermalSuiteRunning;

        /// <summary>Runs the Windows Editor thermal accelerator suite and writes its report beneath the project root.</summary>
        [MenuItem("Tools/Universe Creator/Diagnostics/Run Thermal Accelerator Suite")]
        public static void RunNativeThermalMenu() => StartThermalSuite();

        /// <summary>Runs the full thermal suite, including asynchronous Editor checks. Use batch mode without -quit.</summary>
        /// <exception cref="InvalidOperationException">The Editor was launched without batch mode.</exception>
        public static void RunNativeThermalBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("Use the menu outside batch mode.");
            StartThermalSuite();
        }

        // Task 37: Check the post-acceptance default through the production settings snapshot.
        private static void RunThermalDefaultBatch()
        {
            if (!Application.isBatchMode) throw new InvalidOperationException("The thermal default check is batch-only.");
            checks = 0;
            failures.Clear();
            var fixture = new GameObject("UC thermal default fixture");
            fixture.SetActive(false);
            try
            {
                var world = fixture.AddComponent<UniverseCreatorObject>();
                Check(world.useNativeThermalErosion, "A new Windows Editor world enables native thermal erosion.");
                Check(world.BuildSettings().nativeThermal != null,
                    "The default reaches the admitted native session in generation settings. " + ThermalErosionNative.Status);

                world.useNativeThermalErosion = false;
                string savedOptOut = EditorJsonUtility.ToJson(world);
                world.useNativeThermalErosion = true;
                EditorJsonUtility.FromJsonOverwrite(savedOptOut, world);
                Check(!world.useNativeThermalErosion, "A serialized opt-out overrides the new default.");
                Check(world.BuildSettings().nativeThermal == null, "An opted-out world captures managed-only settings.");
            }
            catch (Exception error) { Check(false, "Thermal default fixture exception: " + error); }
            finally { UnityEngine.Object.DestroyImmediate(fixture); }

            bool ok = failures.Count == 0;
            Console.WriteLine(Report(ok));
            EditorApplication.Exit(ok ? 0 : 1);
        }

        private static async void StartThermalSuite()
        {
            if (thermalSuiteRunning || SessionState.GetString(ThermalLifecycleKey + "stage", "") != "") return;
            thermalSuiteRunning = true;
            var suite = new ThermalSuite();
            try
            {
                suite.Write("UC thermal accelerator suite, " + DateTime.UtcNow.ToString("O"));
                suite.PrepareIsolatedBatchScene();
                await suite.Run("S1 Native safety", suite.NativeSafety);
                await suite.Run("S2 Editor parity", () => suite.Sync(() =>
                    TestNativeThermal(suite.Source, suite.Copies, suite.Write)));
                await suite.Run("S3 Fallback and manual unload", suite.Fallback);
                await suite.Run("S4 Disabled-path equivalence", () => suite.Sync(suite.DisabledEquivalence));
                await suite.Run("S5 Green Coast whole-world parity and timing", suite.WorldParity);
                await suite.Run("S7 Existing terrain, erosion and memory regressions", suite.Regressions);
                await suite.Run("S8 Device source audit and shared register", suite.AuditDeviceAdaptability);
                // Keep the player build after asynchronous checks because Unity can reset its
                // synchronization context during the build's script reload.
                await suite.Run("S6 Windows player exclusion", () => suite.Sync(suite.PlayerExclusion));
                if (suite.BeginLifecycle()) return;
            }
            catch (Exception error)
            {
                suite.Write("FAIL suite orchestration " + error);
                suite.Bad++;
            }
            finally { thermalSuiteRunning = false; }
            FinishThermalSuite(suite.Report, suite.Bad);
        }

        private static void FinishThermalSuite(string report, int bad)
        {
            File.AppendAllText(report, "MEASURED failing or blocked groups=" + bad + Environment.NewLine);
            UnityEngine.Debug.Log("UC thermal suite report " + report);
            if (Application.isBatchMode) EditorApplication.Exit(bad == 0 ? 0 : 1);
        }

        private sealed partial class ThermalSuite
        {
            internal readonly string Project = Path.GetDirectoryName(Application.dataPath);
            internal readonly string Work;
            internal readonly string Report;
            internal string Source => Path.Combine(Project, ThermalErosionNative.SourceAssetPath);
            internal string Copies => Path.Combine(Work, "copies");
            private string NativeSources => Path.GetDirectoryName(Source);
            internal int Bad;

            internal ThermalSuite()
            {
                string id = Guid.NewGuid().ToString("N");
                Work = Directory.CreateDirectory(Path.Combine(Project, "Temp", "UCThermalSuite-" + id)).FullName;
                string logs = Directory.CreateDirectory(Path.Combine(Project, "Logs")).FullName;
                Report = Path.Combine(logs, "UC_ThermalSuite_" + id + ".log");
            }

            internal void Write(string message)
            {
                File.AppendAllText(Report, message + Environment.NewLine);
                Console.WriteLine(message);
            }

            internal async Task Run(string label, Func<Task> action)
            {
                checks = 0;
                failures.Clear();
                Write("\n" + label);
                bool blocked = false;
                try { await action(); }
                catch (ThermalCheckBlocked error)
                {
                    blocked = true;
                    Write("BLOCKED " + error.Message);
                }
                catch (Exception error) { Check(false, error.ToString()); }
                foreach (string failure in failures) Write("FAIL " + failure);
                if (blocked || failures.Count > 0) Bad++;
                Write($"MEASURED {label}: {(failures.Count > 0 ? "FAIL" : blocked ? "BLOCKED" : "PASS")}, assertions={checks}, failures={failures.Count}");
            }

            internal Task Sync(Action action)
            {
                action();
                return Task.CompletedTask;
            }

            private async Task<int> Command(string executable, params string[] arguments)
            {
                string command = executable + " " + string.Join(" ", arguments.Select(value => "\"" + value + "\""));
                Write("COMMAND " + command);
                var info = new ProcessStartInfo(executable)
                {
                    Arguments = string.Join(" ", arguments.Select(value => "\"" + value + "\"")),
                    WorkingDirectory = Work,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                info.EnvironmentVariables["TEMP"] = Work;
                info.EnvironmentVariables["TMP"] = Work;
                using var process = Process.Start(info);
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!await Task.Run(() => process.WaitForExit(120000)))
                {
                    process.Kill();
                    await Task.Run(() => process.WaitForExit());
                    Write(await stdout);
                    Write(await stderr);
                    throw new TimeoutException(command);
                }
                Write(await stdout);
                Write(await stderr);
                Write("MEASURED process exit=" + process.ExitCode);
                return process.ExitCode;
            }

            internal async Task NativeSafety()
            {
                string compiler = Environment.GetEnvironmentVariable("UC_THERMAL_CXX") ?? "g++.exe";
                string program = Path.Combine(Work, "thermal_safety.exe");
                string kernel = Path.Combine(NativeSources, "thermal_erosion.cpp");
                string tests = Path.Combine(NativeSources, "thermal_erosion_test.cpp");
                bool instrumentationAvailable = true;
                int result;
                try
                {
                    result = await Command(compiler, "-std=c++17", "-O1", "-g", "-fno-fast-math",
                        "-ffp-contract=off", "-fsanitize=address,undefined", "-fno-omit-frame-pointer",
                        kernel, tests, "-o", program);
                }
                catch (System.ComponentModel.Win32Exception error)
                {
                    throw new ThermalCheckBlocked("Native C++ compiler could not start: " + error.Message);
                }
                if (result != 0)
                {
                    Write("ASan/UBSan runtime build failed above. Trying GCC's undefined-behavior traps with Windows guard pages and canaries.");
                    result = await Command(compiler, "-std=c++17", "-O1", "-D_GLIBCXX_ASSERTIONS",
                        "-fstack-protector-strong", "-fno-fast-math", "-ffp-contract=off", "-static",
                        "-fsanitize=undefined", "-fsanitize-undefined-trap-on-error",
                        kernel, tests, "-o", program);
                    if (result != 0)
                    {
                        instrumentationAvailable = false;
                        Write("Undefined-behavior trap build failed above. Trying Windows guard pages and canaries alone.");
                        result = await Command(compiler, "-std=c++17", "-O1", "-D_GLIBCXX_ASSERTIONS",
                            "-fstack-protector-strong", "-fno-fast-math", "-ffp-contract=off", "-static",
                            kernel, tests, "-o", program);
                    }
                }
                Check(result == 0, "Native safety harness builds.");
                if (result != 0) return;
                Check(await Command(program) == 0, "Native harness reports all contract and buffer checks clean.");
                if (!instrumentationAvailable)
                    throw new ThermalCheckBlocked("Sanitizer runtime and undefined-behavior trap builds failed. Guard page and canary results are recorded above.");
            }

            internal async Task Fallback()
            {
                var input = new Matrix(33, 19);
                for (int i = 0; i < input.arr.Length; i++) input.arr[i] = ((i * 419) & 1023) / 1023f;
                var settings = Erosion.ThermalSettings.Default;
                var managed = input.Copy();
                Erosion.Thermal(managed, settings);

                void RequireFallback(string name, string dll, string reason)
                {
                    using var session = new ThermalErosionNative.Session();
                    Check(!session.Open(dll, Copies), name + " load is refused.");
                    Write(name + " fallback reason " + session.Failure);
                    Check(session.Failure?.Contains(reason) == true, name + " reports the specific load failure.");
                    Check(!session.Open(Source, Copies), name + " session refuses a subsequent valid file.");
                    var actual = input.Copy();
                    Erosion.Thermal(actual, settings, null, null, session);
                    RequireSameHeights(managed, actual, name, Write);
                }

                RequireFallback("Missing DLL", Path.Combine(Work, "missing.dll"), "missing");
                if (!File.Exists(Source)) throw new ThermalCheckBlocked("Thermal DLL missing at " + Source);
                string loadSource = Path.Combine(Work, "load-source.dll");
                string renamed = Path.Combine(Work, "renamed.dll");
                const string digestSuffix = ThermalErosionNative.DigestSuffix;
                File.Copy(Source, loadSource);
                RequireFallback("Missing SHA-256 file", loadSource, "SHA-256 file is missing");
                File.Move(loadSource, renamed);
                RequireFallback("Renamed DLL", loadSource, "missing");
                File.Copy(Source + digestSuffix, renamed + digestSuffix);
                string changed = Path.Combine(Work, "modified.dll");
                File.Copy(Source, changed);
                File.Copy(Source + digestSuffix, changed + digestSuffix);
                using (var modified = new FileStream(changed, FileMode.Append, FileAccess.Write))
                    modified.WriteByte(1);
                RequireFallback("SHA-256 mismatch", changed, "digest does not match");

                using (var session = new ThermalErosionNative.Session())
                {
                    bool opened = session.Open(renamed, Copies);
                    Check(opened, "Manual loader admits a real kernel: " + session.Failure);
                    if (opened)
                    {
                        string copy = Directory.GetFiles(Copies, "*.dll").Single();
                        string compilerPath = Environment.GetEnvironmentVariable("UC_THERMAL_CXX") ?? "g++.exe";
                        string replacement = Path.Combine(Work, "replacement.dll");
                        try
                        {
                            int rebuilt = await Command(compilerPath, "-std=c++17", "-O3", "-fno-fast-math",
                                "-ffp-contract=off", "-fstack-protector-strong", "-shared", "-static",
                                "-Wl,--dynamicbase,--nxcompat,--high-entropy-va",
                                Path.Combine(NativeSources, "thermal_erosion.cpp"), "-o", replacement);
                            Check(rebuilt == 0, "Compiler rebuilds the DLL while the first copy is held open.");
                            if (rebuilt == 0)
                            {
                                File.Copy(replacement, renamed, true);
                                File.WriteAllText(renamed + digestSuffix, FileHash(renamed));
                            }
                        }
                        catch (System.ComponentModel.Win32Exception error)
                        {
                            Check(false, "Manual load rebuild compiler could not start: " + error.Message);
                        }
                        session.Close();
                        Check(!File.Exists(copy) && session.Failure == null, "FreeLibrary releases the versioned copy.");
                        Check(session.Open(renamed, Copies), "A replacement DLL can be opened without restarting the Editor.");
                        Check(Directory.GetFiles(Copies, "*.dll").Any(path => path != copy),
                            "Replacement uses a new versioned copy.");

                        var actual = input.Copy();
                        bool refused = false;
                        Erosion.Thermal(actual, settings, _ =>
                        {
                            if (refused) return;
                            refused = !session.TryComputeDelta(input.arr, new float[input.arr.Length],
                                2, 2, 0.012f, 0.017f, 0.58f);
                        }, null, session);
                        Write("Mid-run circuit breaker reason " + session.Failure);
                        Check(refused && session.Failure?.Contains("-2") == true && session.AcceptedPasses == 1,
                            "The native C ABI returned an invalid-shape error after the first real pass and later passes stayed managed.");
                        RequireSameHeights(managed, actual, "Native error and mid-run fallback", Write);
                    }
                }

                string wrong = Path.Combine(Work, "wrong-abi.dll");
                string shim = Path.Combine(Work, "wrong-abi.cpp");
                File.WriteAllText(shim, "extern \"C\" __declspec(dllexport) int UC_TerrainAbiVersion() { return -1; }\n");
                string compiler = Environment.GetEnvironmentVariable("UC_THERMAL_CXX") ?? "g++.exe";
                int result;
                try { result = await Command(compiler, "-shared", "-static", shim, "-o", wrong); }
                catch (System.ComponentModel.Win32Exception error)
                {
                    throw new ThermalCheckBlocked("Wrong-ABI fixture could not be built: " + error.Message);
                }
                Check(result == 0, "Wrong-ABI fixture builds.");
                if (result == 0)
                {
                    File.WriteAllText(wrong + digestSuffix, FileHash(wrong));
                    RequireFallback("Wrong ABI", wrong, "ABI mismatch");
                }
            }
        }

        private sealed class ThermalCheckBlocked : Exception
        {
            internal ThermalCheckBlocked(string message) : base(message) { }
        }
    }
}
#endif
