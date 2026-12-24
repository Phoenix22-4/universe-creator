// -----------------------------------------------------------------------------
//  Universe Creator - Module 3: Living World
//
//  File:    LightingBiasNode.cs
//  Purpose: 2026-12-05 owner request - "in the lighting graph add nodes to enter
//           the lighting output". Before this node the only way to feed the five
//           Lighting Output ports was a generic Constant or Noise node, one per
//           port, with the author guessing which value was a bias and which an
//           absolute. This node authors the whole lighting look in one place and
//           wires straight into Lighting Output ports 0-4.
//
//  BIASES, NOT OVERRIDES (the same contract as LightingOutputNode)
//  ---------------------------------------------------------------
//  Sky Tint, Ambient Scale, Turbidity, Cloud Cover and Exposure are offsets the
//  lighting driver adds to the physical atmosphere it computed from the sun,
//  air mass and day cycle. Zero is "leave the physics alone", which is why every
//  field defaults to zero and the node is inert until the author moves one.
// -----------------------------------------------------------------------------

using System;
using UnityEngine;
using UniverseCreator.Weather;

namespace UniverseCreator.Nodes.Biome
{
    /// <summary>Authors all five Lighting Output biases as flat fields from one inspector.</summary>
    [Serializable]
    public sealed class LightingBiasNode : Generator
    {
        // Port order is the Lighting Output port order - connect each index straight across.
        private static readonly Port[] Outs =
        {
            new Port("Sky Tint",        PortType.Matrix, PortDirection.Output),
            new Port("Ambient Scale",   PortType.Matrix, PortDirection.Output),
            new Port("Turbidity",       PortType.Matrix, PortDirection.Output),
            new Port("Cloud Cover",     PortType.Matrix, PortDirection.Output),
            new Port("Exposure (EV)",   PortType.Matrix, PortDirection.Output)
        };

        public override string NodeName => "Lighting Bias";
        public override NodeCategory Category => NodeCategory.Biome;
        public override UCGraphDomainMask GraphDomains => UCGraphDomainMask.LightingClimateWeather;
        public override string Tooltip =>
            "One node for the whole lighting look: sky tint, ambient scale, turbidity, cloud " +
            "cover and exposure. Wire ports 0-4 straight into Lighting Output. Zero leaves the " +
            "physical atmosphere untouched; positive/negative values nudge it.";

        public override Port[] GetInputs() => SharedPorts.None;
        public override Port[] GetOutputs() => Outs;

        [Header("Sky")]
        [Tooltip("Warm (+) or cool (-) tint applied to the sun and sky colour. 0 keeps the " +
                 "physical solar spectrum. Range -1..1; past about +/-0.4 reads as a stylised sky.")]
        [Range(-1f, 1f)] public float skyTint;

        [Tooltip("Scales the sky-derived ambient light. +0.25 is about a quarter brighter " +
                 "bounce under the clouds; -0.25 darkens the shaded side. Range -1..1.")]
        [Range(-1f, 1f)] public float ambientScale;

        [Header("Air")]
        [Tooltip("Haze bias added to the physics turbidity (default 2.2). +0.5 is a hazy, " +
                 "whiter horizon; -0.5 is a crisp alpine sky. Range -2..2.")]
        [Range(-2f, 2f)] public float turbidityBias;

        [Tooltip("Added to the weather cloud cover. Negative opens blue sky even when the " +
                 "weather says overcast; positive thickens it. This does NOT author rain - " +
                 "use a Weather Region for that. Range -1..1.")]
        [Range(-1f, 1f)] public float cloudCoverBias;

        [Header("Camera")]
        [Tooltip("Exposure bias in stops. +1 doubles the metered brightness, -1 halves it. " +
                 "Range -6..6; the driver clamps the applied bias to +/-16 stops.")]
        [Range(-6f, 6f)] public float exposureBiasEv;

        public override string SettingsDiagnostic =>
            !ClimateBaselineProduct.Finite(skyTint) || !ClimateBaselineProduct.Finite(ambientScale) ||
            !ClimateBaselineProduct.Finite(turbidityBias) || !ClimateBaselineProduct.Finite(cloudCoverBias) ||
            !ClimateBaselineProduct.Finite(exposureBiasEv)
                ? "Lighting Bias values must be finite numbers."
                : null;

        /// <summary>Fills the requested output with this node's authored scalar as a flat field.</summary>
        /// <param name="outputIndex">Sky tint, ambient scale, turbidity, cloud cover or exposure, zero through four.</param>
        /// <param name="tile">Evaluation tile; the field spans the tile exactly.</param>
        /// <param name="stop">Optional cooperative cancellation, checked each row.</param>
        /// <returns>A new Matrix, or null when cancelled.</returns>
        public override object Generate(int outputIndex, TileData tile, StopToken stop)
        {
            if (outputIndex < 0 || outputIndex >= Outs.Length) throw new ArgumentOutOfRangeException(nameof(outputIndex));
            Matrix m = tile.CreateMatrix();
            float value = outputIndex == 0 ? skyTint :
                          outputIndex == 1 ? ambientScale :
                          outputIndex == 2 ? turbidityBias :
                          outputIndex == 3 ? cloudCoverBias : exposureBiasEv;
            if (!ClimateBaselineProduct.Finite(value)) value = 0f;
            int w = m.rect.size.x, h = m.rect.size.z;
            for (int z = 0; z < h; z++)
            {
                if (stop != null && stop.StopRequested) return null;
                int row = z * w;
                for (int x = 0; x < w; x++) m.arr[row + x] = value;
            }
            return m;
        }
    }
}
