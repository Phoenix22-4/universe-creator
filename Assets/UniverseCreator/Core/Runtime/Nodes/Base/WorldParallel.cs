using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace UniverseCreator.Nodes
{
    /// <summary>Spreads Build World First work over the CPU. The result never depends on thread timing.</summary>
    internal static class WorldParallel
    {
        private const int Rounds = 8; // Rain arrives in turns, so no block is finished before its neighbours.

        private static ParallelOptions Options()
            => new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 2) };

        /// <summary>Runs one independent row at a time; in parallel only when asked.</summary>
        internal static void Rows(bool parallel, int rows, Func<bool> stopped, Action<int> body)
        {
            Action<int> row = z => { if (!stopped()) body(z); };
            if (parallel) Parallel.For(0, rows, Options(), row);
            else for (int z = 0; z < rows; z++) row(z);
        }

        /// <summary>
        /// Runs raindrops in four passes of blocks. Two blocks running together are a whole block apart,
        /// which is more than two drops can reach, so they never touch the same height sample.
        /// </summary>
        /// <param name="start">Start position of a drop, in samples.</param>
        /// <param name="reach">Furthest sample a drop can change, counted from its start.</param>
        internal static void Drops(int count, int width, int height, int reach,
            Func<int, (float x, float z)> start, Action<int> drop, Func<bool> stopped)
        {
            int block = 2 * reach + 2;
            int across = (width + block - 1) / block, down = (height + block - 1) / block;
            var bins = new List<int>[across * down];
            for (int i = 0; i < bins.Length; i++) bins[i] = new List<int>();
            for (int d = 0; d < count; d++)
            {
                var p = start(d);
                int bx = Math.Max(0, Math.Min(across - 1, (int)p.x / block));
                int bz = Math.Max(0, Math.Min(down - 1, (int)p.z / block));
                bins[bz * across + bx].Add(d);
            }

            var pass = new List<List<int>>();
            for (int round = 0; round < Rounds; round++)
                for (int colour = 0; colour < 4; colour++)
                {
                    pass.Clear();
                    for (int bz = colour / 2; bz < down; bz += 2)
                        for (int bx = colour % 2; bx < across; bx += 2)
                            pass.Add(bins[bz * across + bx]);
                    if (stopped()) return;
                    int turn = round;
                    Parallel.For(0, pass.Count, Options(), b =>
                    {
                        List<int> list = pass[b];
                        int from = (int)((long)list.Count * turn / Rounds);
                        int to = (int)((long)list.Count * (turn + 1) / Rounds);
                        for (int i = from; i < to; i++)
                        {
                            if ((i & 511) == 0 && stopped()) return;
                            drop(list[i]);
                        }
                    });
                }
        }
    }
}
