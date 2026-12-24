using System;
#if UNITY_EDITOR && UNITY_EDITOR_WIN
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using UnityEditor;
using UnityEngine;
#endif

namespace UniverseCreator
{
#if UNITY_EDITOR && UNITY_EDITOR_WIN
    // Task 37: load from a private copy outside Assets. Workers only see a captured session.
    internal static class ThermalErosionNative
    {
        private const int AbiVersion = 2;
        private const int Success = 1;
        private const string FailureKey = "UniverseCreator.ThermalErosion.SessionFailure";
        internal const string SourceAssetPath = "Assets/UniverseCreator/Core/Editor/Native~/UCThermalEditor.dll";
        internal const string DigestSuffix = ".sha256";
        internal const string LegacyAssetPath = "Assets/UniverseCreator/Core/Editor/x86_64/UCTerrainGeneration.dll";
        private static readonly Session editorSession = new Session();
        private static bool warningLogged;

        internal static string Status => editorSession.Status;
        internal static long AcceptedPasses => editorSession.AcceptedPasses;

        [InitializeOnLoadMethod]
        private static void RegisterEditorLifetime()
        {
            string reason = SessionState.GetString(FailureKey, string.Empty);
            if (reason.Length != 0)
            {
                editorSession.Disable(reason);
                warningLogged = true;
            }
            AssemblyReloadEvents.beforeAssemblyReload += Release;
            EditorApplication.quitting += Release;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        private static void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode) Release();
        }

        private static void Release()
        {
            EditorApplication.update -= ReportFailure;
            editorSession.Close();
            ReportFailure();
        }

        private static void ReportFailure()
        {
            string reason = editorSession.Failure;
            if (reason == null || warningLogged) return;
            warningLogged = true;
            SessionState.SetString(FailureKey, reason);
            UnityEngine.Debug.LogWarning("UC thermal erosion is using C# for this Editor session. " + reason);
        }

        internal static Session Prepare()
        {
            if (Application.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode) return null;
            string project = Path.GetDirectoryName(Application.dataPath);
            EditorApplication.update -= ReportFailure;
            EditorApplication.update += ReportFailure;
            return editorSession.Open(Path.Combine(project, SourceAssetPath),
                Path.Combine(project, "Temp", "UCThermalNative")) ? editorSession : null;
        }

        // The standalone diagnostic entry point uses the same bridge and admission check.
        internal static bool TryComputeCandidateDelta(float[] heights, float[] delta, int width, int height,
            float straight, float diagonal, float amount)
        {
            return editorSession.TryComputeDelta(heights, delta, width, height, straight, diagonal, amount);
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Version();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Pass(int abi, IntPtr heights, IntPtr delta, int count, int width, int height,
            float straight, float diagonal, float amount);

        [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", ExactSpelling = true,
            CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string path, IntPtr reserved, uint flags);
        [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string entryPoint);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr module);

        internal sealed class Session : IDisposable
        {
            // Release waits for the current native pass in each worker, while workers
            // can run concurrently. No callback or Unity call runs under this gate.
            private readonly ReaderWriterLockSlim lifetime = new ReaderWriterLockSlim();
            private string failure;
            private string loadedCopy;
            private IntPtr module;
            private Pass pass;
            private long acceptedPasses;

            internal string Failure => Volatile.Read(ref failure);
            internal string Status => Failure ?? (Volatile.Read(ref pass) != null
                ? "Active for opted-in Editor builds" : "Managed until the next opted-in rebuild");
            internal long AcceptedPasses => Interlocked.Read(ref acceptedPasses);

            internal void Disable(string reason)
            {
                Interlocked.CompareExchange(ref failure, reason, null);
            }

            internal bool Open(string source, string copyDirectory)
            {
                lifetime.EnterWriteLock();
                try
                {
                    if (Failure != null) return false;
                    if (pass != null) return true;
                    if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
                        throw new PlatformNotSupportedException("The thermal DLL requires Windows x64.");
                    if (!File.Exists(source))
                        throw new FileNotFoundException("The optional thermal DLL is missing.", source);
                    string digestPath = source + DigestSuffix;
                    if (!File.Exists(digestPath))
                        throw new FileNotFoundException("The thermal DLL SHA-256 file is missing.", digestPath);
                    string expectedDigest = File.ReadAllText(digestPath).Trim();

                    Directory.CreateDirectory(copyDirectory);
                    string copy;
                    using (var input = File.OpenRead(source))
                    using (var hash = SHA256.Create())
                    {
                        string version = BitConverter.ToString(hash.ComputeHash(input)).Replace("-", string.Empty);
                        if (!string.Equals(version, expectedDigest, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The thermal DLL SHA-256 digest does not match.");
                        // A short fingerprint leaves room for nested project paths. The GUID keeps each copy unique.
                        copy = Path.Combine(copyDirectory, "UCThermal-" + version.Substring(0, 12) + "-" + Guid.NewGuid().ToString("N") + ".dll");
                        input.Position = 0;
                        using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            loadedCopy = copy;
                            input.CopyTo(output);
                        }
                    }
                    const uint SearchDllDirectoryAndSystem32 = 0x00000900;
                    module = LoadLibraryEx(copy, IntPtr.Zero, SearchDllDirectoryAndSystem32);
                    if (module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                    var versionExport = Export<Version>("UC_TerrainAbiVersion");
                    int actual = versionExport();
                    if (actual != AbiVersion)
                        throw new InvalidOperationException($"Thermal ABI mismatch. Expected {AbiVersion}, got {actual}.");
                    var candidate = Export<Pass>("UC_ThermalDeltaV2");
                    string mismatch = Probe(candidate);
                    if (mismatch != null) throw new InvalidOperationException(mismatch);
                    Volatile.Write(ref pass, candidate);
                    return true;
                }
                catch (Exception error)
                {
                    Disable(error.Message);
                    CloseLocked();
                    return false;
                }
                finally { lifetime.ExitWriteLock(); }
            }

            private T Export<T>(string name) where T : Delegate
            {
                IntPtr address = GetProcAddress(module, name);
                if (address == IntPtr.Zero) throw new EntryPointNotFoundException(name);
                return Marshal.GetDelegateForFunctionPointer<T>(address);
            }

            internal bool TryComputeDelta(float[] heights, float[] delta, int width, int height,
                float straight, float diagonal, float amount)
            {
                if (Failure != null) return false;
                lifetime.EnterReadLock();
                try
                {
                    if (Failure != null || pass == null) return false;
                    int result = Invoke(pass, heights, delta, width, height, straight, diagonal, amount);
                    if (result != Success)
                    {
                        Disable($"Native thermal pass returned {result}.");
                        return false;
                    }
                    Interlocked.Increment(ref acceptedPasses);
                    return true;
                }
                catch (Exception error)
                {
                    Disable(error.Message);
                    return false;
                }
                finally { lifetime.ExitReadLock(); }
            }

            internal void Close()
            {
                lifetime.EnterWriteLock();
                try { CloseLocked(); }
                finally { lifetime.ExitWriteLock(); }
            }

            private void CloseLocked()
            {
                Volatile.Write(ref pass, null);
                if (module != IntPtr.Zero)
                {
                    if (!FreeLibrary(module))
                    {
                        Disable("FreeLibrary failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
                        return;
                    }
                    module = IntPtr.Zero;
                }
                if (loadedCopy == null) return;
                try
                {
                    File.Delete(loadedCopy);
                    loadedCopy = null;
                }
                catch (IOException error) { Disable(error.Message); }
                catch (UnauthorizedAccessException error) { Disable(error.Message); }
            }

            public void Dispose()
            {
                Close();
                lifetime.Dispose();
            }
        }

        private static string Probe(Pass candidate)
        {
            const int width = 19, height = 13;
            const float straight = 0.012f, diagonal = 0.017f, amount = 0.58f;
            var heights = new float[width * height];
            for (int i = 0; i < heights.Length; i++)
                heights[i] = ((i * 419 + i / width * 1361) & 1023) / 1023f;
            var reference = new float[heights.Length];
            var delta = new float[heights.Length];
            Erosion.ThermalDeltaManaged(heights, reference, width, height, straight, diagonal, amount,
                new[] { -1, 0, 1, -1, 1, -1, 0, 1 }, new[] { -1, -1, -1, 0, 0, 1, 1, 1 },
                new[] { true, false, true, false, false, true, false, true }, new float[8]);
            int result = Invoke(candidate, heights, delta, width, height, straight, diagonal, amount);
            if (result != Success) return $"Native thermal admission returned {result}.";
            for (int i = 0; i < reference.Length; i++)
            {
                int expected = BitConverter.SingleToInt32Bits(reference[i]);
                int actual = BitConverter.SingleToInt32Bits(delta[i]);
                if (expected != actual)
                    return $"Native thermal admission differed at delta {i}: C# 0x{expected:X8}, DLL 0x{actual:X8}.";
            }
            return null;
        }

        private static int Invoke(Pass candidate, float[] heights, float[] delta, int width, int height,
            float straight, float diagonal, float amount)
        {
            if (heights == null || delta == null || heights.Length != delta.Length || ReferenceEquals(heights, delta))
                return -2;
            GCHandle input = default;
            GCHandle scratch = default;
            try
            {
                input = GCHandle.Alloc(heights, GCHandleType.Pinned);
                scratch = GCHandle.Alloc(delta, GCHandleType.Pinned);
                return candidate(AbiVersion, input.AddrOfPinnedObject(), scratch.AddrOfPinnedObject(),
                    heights.Length, width, height, straight, diagonal, amount);
            }
            finally
            {
                if (scratch.IsAllocated) scratch.Free();
                if (input.IsAllocated) input.Free();
            }
        }
    }
#endif
}
