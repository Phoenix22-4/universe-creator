// -----------------------------------------------------------------------------
//  Universe Creator - Module 3: Living World
//
//  File:    WeatherBiasNode.cs
//  Purpose: 2026-12-05 owner request - the Lighting Graph should let an author
//           enter the weather side of the output too, not only the lighting look.
//           Weather Output has eight bias ports (precipitation, temperature, wind,
//           fog, cloud, snow, storm, turbidity) and before this node each one needed
//           a separate Constant node with the author guessing which unit applied.
//           This node authors all eight offsets in one inspector and wires straight
//           into Weather Output ports 0-7.
//
//  BIASES, NOT OVERRIDES (the same contract as WeatherOutputNode)
//  ---------------------------------------------------------------
//  Each value is ADDED to the weather the manager computed from the climate
//  baseline, regional fields and live simulation. Zero is "leave the weather
//  alone", which is why every field defaults to zero and the node is inert until
//  the author moves one. Precipitation, fog and cloud are clamped again by the
//  existing weather owner, so a negative bias can only reduce, never invert, them.
// -----------------------------------------------------------------------------

using System;
using UnityEngine;
using UniverseCreator.Weather;

namespace UniverseCreator.Nodes.Biome
{
    /// <summary>Authors all eight Weather Output biases as flat fields from one inspector.</summary>
    [Serializable]
    public sealed class WeatherBiasNode : Generator
    {
        // Port order is the Weather Output bias-port order - connect each index straight across.
        private static readonly Port[] Outs =
        {
            new Port("Precip Bias",      PortType.Matrix, PortDirection.Output),
            new Port("Temperature Bias", PortType.Matrix, PortDirection.Output),
            new Port("Wind Bias",        PortType.Matrix, PortDirection.Output),
            new Port("Fog Bias",         PortType.Matrix, PortDirection.Output),
            new Port("Cloud Bias",       PortType.Matrix, PortDirection.Output),
            new Port("Snow Bias",        PortType.Matrix, PortDirection.Output),
            new Port("Storm Bias",       PortType.Matrix, PortDirection.Output),
            new Port("Turbidity Bias",   PortType.Matrix, PortDirection.Output)
        };

        public override string NodeName => "Weather Bias";
        public override NodeCategory Category => NodeCategory.Biome;
        public override UCGraphDomainMask GraphDomains => UCGraphDomainMask.LightingClimateWeather;
        public override string Tooltip =>
            "One node for the whole weather offset: precipitation, temperature, wind, fog, cloud, " +
            "snow, storm and turbidity. Wire ports 0-7 straight into Weather Output. Zero leaves " +
            "the authored weather untouched; use Weather Region for different weather, not this node.";

        public override Port[] GetInputs() => SharedPorts.None;
        public override Port[] GetOutputs() => Outs;

        [Header("Water")]
        [Tooltip("Millimetres per hour added to the weather precipitation. 0 keeps the authored " +
                 "rain/snow; values above 0 create the rain that reaches the hydrology and effects. " +
                 "Range 0..100.")]
        [Range(0f, 100f)] public float precipitationBiasMmPerHour;

        [Header("Air")]
        [Tooltip("Degrees Celsius added to the sampled temperature. A negative value cools a " +
                 "region without editing its Weather Region; the manager clamps the result to " +
                 "-100..70 C. Range -50..50.")]
        [Range(-50f, 50f)] public float temperatureBiasC;

        [Tooltip("Metres per second added to the sampled wind speed. The manager clamps the " +
                 "result to 0..100 m/s. Range -50..50.")]
        [Range(-50f, 50f)] public float windBiasMetresPerSecond;

        [Tooltip("Added to the normalized fog density. +0.2 is a visible haze increase; -0.2 " +
                 "clears it. The owner clamps the result to 0..1. Range -1..1.")]
        [Range(-1f, 1f)] public float fogBias01;

        [Tooltip("Added to the weather cloud cover. Negative opens blue sky even inside a " +
                 "cloudy region; positive thickens the deck. This does not author rain - raise " +
                 "precipitation or use a Weather Region for that. Range -1..1.")]
        [Range(-1f, 1f)] public float cloudBias01;

        [Tooltip("Metres of snow depth added to the surface response. 0 keeps the existing " +
                 "snow simulation; a positive value seats a visible snow layer without waiting " +
                 "for accumulation. Range 0..10 m.")]
        [Range(0f, 10f)] public float snowDepthBiasMetres;

        [Tooltip("Added to the normalized storm activity that darkens and roughens the sky. " +
                 "0 keeps the authored weather. Range -1..1.")]
        [Range(-1f, 1f)] public float stormBias01;

        [Tooltip("Haze bias added to the physical turbidity. +0.5 whiter horizon; -0.5 " +
                 "crisper alpine air. Range -2..2.")]
        [Range(-2f, 2f)] public float turbidityBias;

        public override string SettingsDiagnostic =>
            !ClimateBaselineProduct.Finite(precipitationBiasMmPerHour) || !ClimateBaselineProduct.Finite(temperatureBiasC) ||
            !ClimateBaselineProduct.Finite(windBiasMetresPerSecond) || !ClimateBaselineProduct.Finite(fogBias01) ||
            !ClimateBaselineProduct.Finite(cloudBias01) || !ClimateBaselineProduct.Finite(snowDepthBiasMetres) ||
            !ClimateBaselineProduct.Finite(stormBias01) || !ClimateBaselineProduct.Finite(turbidityBias)
                ? "Weather Bias values must be finite numbers."
                : null;

        /// <summary>Fills the requested output with this node's authored scalar as a flat field.</summary>
        /// <param name="outputIndex">Precip, temperature, wind, fog, cloud, snow, storm or turbidity, zero through seven.</param>
        /// <param name="tile">Evaluation tile; the field spans the tile exactly.</param>
        /// <param name="stop">Optional cooperative cancellation, checked each row.</param>
        /// <returns>A new Matrix, or null when cancelled.</returns>
        public override object Generate(int outputIndex, TileData tile, StopToken stop)
        {
            if (outputIndex < 0 || outputIndex >= Outs.Length) throw new ArgumentOutOfRangeException(nameof(outputIndex));
            Matrix m = tile.CreateMatrix();
            float value = outputIndex == 0 ? precipitationBiasMmPerHour :
                          outputIndex == 1 ? temperatureBiasC :
                          outputIndex == 2 ? windBiasMetresPerSecond :
                          outputIndex == 3 ? fogBias01 :
                          outputIndex == 4 ? cloudBias01 :
                          outputIndex == 5 ? snowDepthBiasMetres :
                          outputIndex == 6 ? stormBias01 : turbidityBias;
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
