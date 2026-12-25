namespace UniverseCreator.Nodes
{
    /// <summary>
    /// Set only while Build World First runs. Settings written per chunk (such as raindrops)
    /// must be scaled up when one evaluation covers many chunks.
    /// </summary>
    internal static class WorldFirstContext
    {
        /// <summary>Metres between height samples of the build; 0 when no build is running.</summary>
        internal static float Spacing;

        /// <summary>Samples per side of one normal chunk.</summary>
        internal static int ChunkSamples;

        /// <summary>True for a window on the build's own sample grid, not a coarse drainage view.</summary>
        internal static bool IsBuildWindow(float spacing)
            => Spacing > 0f && System.Math.Abs(spacing - Spacing) < Spacing * 0.001f;
    }
}
