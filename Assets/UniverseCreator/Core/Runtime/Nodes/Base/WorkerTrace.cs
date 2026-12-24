// GWTS D21: tiny per-thread progress trace for diagnosing stuck / spinning worker threads.
// Enter/Exit keep a per-thread node path; Set replaces it with a plain stage mark.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace UniverseCreator.Nodes
{
    public static class WorkerTrace
    {
        private static readonly ConcurrentDictionary<int, string> marks = new ConcurrentDictionary<int, string>();
        private static readonly ConcurrentDictionary<int, long> stamps = new ConcurrentDictionary<int, long>();
        [ThreadStatic] private static List<string> path;

        private static void Publish(string mark)
        {
            int id = Thread.CurrentThread.ManagedThreadId;
            marks[id] = mark ?? string.Empty;
            stamps[id] = DateTime.UtcNow.Ticks;
        }

        public static void Set(string mark) { Publish(mark); }

        public static void Enter(string mark)
        {
            if (path == null) path = new List<string>(8);
            path.Add(mark ?? string.Empty);
            Publish(string.Join(" > ", path));
        }

        public static void Exit()
        {
            if (path == null || path.Count == 0) return;
            path.RemoveAt(path.Count - 1);
            Publish(path.Count == 0 ? "idle (returned)" : string.Join(" > ", path));
        }

        // D27: lightweight counters so a profile can show which window rects a hot node is asked for.
        private static readonly ConcurrentDictionary<string, long> counts = new ConcurrentDictionary<string, long>();

        public static void Count(string key)
        {
            if (key == null) return;
            counts.AddOrUpdate(key, 1L, (k, v) => v + 1L);
        }

        public static void ResetCounts() { counts.Clear(); }

        public static string CountsDump()
        {
            var sb = new StringBuilder();
            sb.AppendLine("[WorkerTrace.Counts] keys=" + counts.Count);
            foreach (var kv in counts) sb.AppendLine("  " + kv.Value + " x " + kv.Key);
            return sb.ToString();
        }

        public static void Clear()
        {
            string ignored; long ignoredTicks;
            int id = Thread.CurrentThread.ManagedThreadId;
            marks.TryRemove(id, out ignored);
            stamps.TryRemove(id, out ignoredTicks);
            if (path != null) path.Clear();
        }

        public static string Dump()
        {
            var sb = new StringBuilder();
            long now = DateTime.UtcNow.Ticks;
            sb.AppendLine("[WorkerTrace] threads=" + marks.Count);
            foreach (var kv in marks)
            {
                long t; stamps.TryGetValue(kv.Key, out t);
                double age = t == 0 ? 0 : (now - t) / 1e7;
                sb.AppendLine("  thread " + kv.Key + " ageS=" + age.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " mark=" + kv.Value);
            }
            return sb.ToString();
        }
    }
}
