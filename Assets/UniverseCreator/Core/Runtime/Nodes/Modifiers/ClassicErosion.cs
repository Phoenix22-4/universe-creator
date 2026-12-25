namespace UniverseCreator.Nodes.Modifiers
{
    /// <summary>Set UC_CLASSIC_EROSION=1 before starting Unity to compare with the earlier erosion.</summary>
    internal static class ClassicErosion
    {
        internal static readonly bool Enabled =
            System.Environment.GetEnvironmentVariable("UC_CLASSIC_EROSION") == "1";
    }
}
