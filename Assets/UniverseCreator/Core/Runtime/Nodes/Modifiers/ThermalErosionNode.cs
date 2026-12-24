// -----------------------------------------------------------------------------
//  Universe Creator - Module 1: Terrain Core
//  File:    ThermalErosionNode.cs
//  Purpose: Thermal weathering / talus relaxation (Musgrave). Slopes steeper than
//           the angle of repose shed material downhill until they relax back to
//           that angle, which is what builds scree fans below cliffs.
// -----------------------------------------------------------------------------

using UnityEngine;

namespace UniverseCreator.Nodes.Modifiers
{
    [System.Serializable]
    public class ThermalErosionNode : ModifierNode
    {
        public override string NodeName { get { return "Thermal Erosion"; } }
        public override NodeCategory Category { get { return NodeCategory.Modifier; } }
        public override string Tooltip { get { return "Talus relaxation. Builds scree fans below cliffs."; } }

        public int iterations = 8;

        /// <summary>Angle of repose in degrees. Sand sits near 34, most scree 30-45.</summary>
        public float talusAngle = 35f;

        /// <summary>0-1. Fraction of the excess moved per pass.</summary>
        public float amount = 0.5f;

        /// <summary>
        /// Post-pass blur sigma, in pixels. Rounds the creases between talus facets so a
        /// high iteration count stops reading as flat plates ("joined stones"). 0 keeps
        /// the hard-faceted output. Mirrors Hydraulic Erosion's relax.
        /// </summary>
        public float relax = 0.5f;

        // D26: each talus pass reads the 8-neighbourhood, so the true reach is the iteration count
        // (clamped as in Modify). Reporting it keeps the result seam-identical without the legacy 16-pixel
        // ring when the node is configured with fewer passes.
        protected override int RequiredMargin(TileData tile) => Mathf.Clamp(iterations, 1, 16);

        protected override void Modify(Matrix m, TileData tile, StopToken stop)
        {
            Erosion.ThermalSettings settings = new Erosion.ThermalSettings
            {
                iterations = Mathf.Clamp(iterations, 1, 128),
                talusAngle = Mathf.Clamp(talusAngle, 1f, 89f),
                amount = Mathf.Clamp01(amount),
                relax = Mathf.Max(0f, relax)
            };

            System.Func<bool> isCancelled = stop != null ? (System.Func<bool>)(() => stop.StopRequested) : null;
#if UNITY_EDITOR && UNITY_EDITOR_WIN
            Erosion.Thermal(m, settings, null, isCancelled, tile.nativeThermal);
#else
            Erosion.Thermal(m, settings, null, isCancelled);
#endif
        }
    }
}
