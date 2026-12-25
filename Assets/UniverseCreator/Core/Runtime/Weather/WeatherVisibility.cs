// -----------------------------------------------------------------------------
//  Universe Creator - Procedural Content Generation Toolkit
//  Module 3: Living World
//
//  File:    WeatherVisibility.cs
//  Purpose: How far the eye can see, in metres, set by the two things that take
//           the distance away: fog and falling precipitation. They are combined
//           by adding their extinctions, not by multiplying them - two veils in
//           front of you are a little worse than the worse one alone, never their
//           product, which is what would turn light rain in light haze into an
//           absurd fifty-metre whiteout.
//
//  WHY EXTINCTIONS ADD
//  -------------------
//  Visibility is the reciprocal of how fast light is scattered out of the line of
//  sight - the extinction. Two scatterers in the same air scatter independently,
//  so their extinctions add; the combined visibility is therefore the smooth,
//  physical form of "whichever is worse" - it tracks the murkier of the two and
//  eases through the crossover instead of cornering, and it can never collapse
//  below what a real double veil would do.
//
//  DEPENDENCY DIRECTION
//  --------------------
//  Weather only. Fog density, precipitation rate and the snow fraction arrive as
//  plain scalars; it computes none of them and reaches into no other layer.
// -----------------------------------------------------------------------------

using UnityEngine;

namespace UniverseCreator.Weather
{
    /// <summary>
    /// Visibility distance in metres from fog and precipitation. Every method is a
    /// pure function of its arguments.
    /// </summary>
    public static class WeatherVisibility
    {
        /// <summary>
        /// Visibility through fog alone, in metres. Inverse in the fog density, so
        /// the thickest fog sits at its reference floor and thinner fog opens up
        /// from there; no fog returns the clear-air ceiling.
        /// </summary>
        public static float FogVisibilityMetres(float fogDensity01)
        {
            float density = Mathf.Clamp01(fogDensity01);
            if (density <= 1e-4f) return AtmoConstants.VisibilityClearMetres;

            float v = AtmoConstants.FogVisibilityAtFullDensityMetres / density;
            return Mathf.Min(v, AtmoConstants.VisibilityClearMetres);
        }

        /// <summary>
        /// Visibility through falling precipitation alone, in metres. A power law in
        /// the rate, anchored at the reference heavy rate, and interpolated between
        /// the rain and snow references by the snow fraction - snow scatters far
        /// harder than rain, so the same rate as snow sees much less far. No
        /// precipitation returns the clear-air ceiling.
        /// </summary>
        public static float PrecipVisibilityMetres(float precipMmPerHour, float snowFraction01)
        {
            float rate = Mathf.Max(0f, precipMmPerHour);
            if (rate <= 1e-4f) return AtmoConstants.VisibilityClearMetres;

            float snow = Mathf.Clamp01(snowFraction01);
            float atReference = Mathf.Lerp(AtmoConstants.RainVisibilityAtReferenceMetres,
                                           AtmoConstants.SnowVisibilityAtReferenceMetres, snow);

            float ratio = AtmoConstants.PrecipVisibilityReferenceMmPerH / rate;
            float v = atReference * Mathf.Pow(ratio, AtmoConstants.PrecipVisibilityRateExponent);
            return Mathf.Min(v, AtmoConstants.VisibilityClearMetres);
        }

        /// <summary>
        /// The two combined, in metres, by adding their extinctions above the clear-air
        /// baseline: the murkier one dominates, both together are a little worse, and an
        /// absent veil adds nothing so two clear-air terms stay at the clear ceiling.
        /// </summary>
        public static float CombineMetres(float fogVisibilityMetres, float precipVisibilityMetres)
        {
            float clearExtinction = 1f / AtmoConstants.VisibilityClearMetres;

            float fogExtinction = Mathf.Max(0f,
                1f / Mathf.Max(1e-4f, fogVisibilityMetres) - clearExtinction);
            float precipExtinction = Mathf.Max(0f,
                1f / Mathf.Max(1e-4f, precipVisibilityMetres) - clearExtinction);

            float total = clearExtinction + fogExtinction + precipExtinction;
            return Mathf.Min(1f / total, AtmoConstants.VisibilityClearMetres);
        }

        /// <summary>
        /// Visibility from the world's fog and precipitation together, in metres - the
        /// two component visibilities combined. The single call the driver publishes as
        /// the shipped <c>visibility</c>.
        /// </summary>
        public static float VisibilityMetres(float fogDensity01, float precipMmPerHour,
                                             float snowFraction01)
        {
            float fog = FogVisibilityMetres(fogDensity01);
            float precip = PrecipVisibilityMetres(precipMmPerHour, snowFraction01);
            return CombineMetres(fog, precip);
        }
    }

    /// <summary>The six GWTS L-02 weather conditions the lighting and sky preview can show.</summary>
    public enum WeatherCondition
    {
        Clear = 0,
        PartlyCloudy = 1,
        Overcast = 2,
        Rain = 3,
        Thunderstorm = 4,
        Fog = 5
    }

    /// <summary>Target cloud, rain, fog, wind and humidity values for one weather condition.</summary>
    public struct WeatherConditionTargets
    {
        public float cloudCover;       // 0..1 combined sky cover
        public float rainRateMmH;      // mm/h
        public float fogDensity;       // Unity ExponentialSquared density
        public float windSpeed;        // m/s
        public float windAzimuth;      // degrees clockwise from north
        public float relativeHumidity; // 0..1
    }

    /// <summary>
    /// GWTS L-02 weather-condition table: Koschmieder visibility, ExponentialSquared fog
    /// density, cloud cover, rain rate, wind and humidity for each condition. This is the
    /// one home for the condition targets; the lighting controller and the day-cycle
    /// preview read them and own no second table.
    /// </summary>
    public static class WeatherConditions
    {
        /// <summary>Koschmieder visibility in km from a Unity ExponentialSquared fog density (d = 0.0019778 / V).</summary>
        public static float VisibilityFromFogKm(float fogDensity)
        {
            return fogDensity <= 1e-9f ? 1000f : AtmoConstants.KoschmiederConstant / fogDensity;
        }

        /// <summary>Unity ExponentialSquared fog density from Koschmieder visibility in km.</summary>
        public static float FogFromVisibilityKm(float visibilityKm)
        {
            return visibilityKm <= 1e-4f ? 1f : AtmoConstants.KoschmiederConstant / visibilityKm;
        }

        /// <summary>Beaufort force 0..12 from wind speed in m/s.</summary>
        public static int BeaufortForce(float speedMs)
        {
            float v = Mathf.Max(0f, speedMs);
            if (v < 0.3f) return 0;
            if (v < 1.6f) return 1;
            if (v < 3.4f) return 2;
            if (v < 5.5f) return 3;
            if (v < 8.0f) return 4;
            if (v < 10.8f) return 5;
            if (v < 13.9f) return 6;
            if (v < 17.2f) return 7;
            if (v < 20.8f) return 8;
            if (v < 24.5f) return 9;
            if (v < 28.5f) return 10;
            if (v < 32.7f) return 11;
            return 12;
        }

        /// <summary>
        /// Targets for one condition. Koschmieder visibility per condition, converted to
        /// Unity ExponentialSquared density d = 0.0019778 / V(km): clear 45 km, partly
        /// cloudy 28 km, overcast 16 km, rain 8 km, thunderstorm 3 km, fog 0.5 km.
        /// </summary>
        public static WeatherConditionTargets Targets(WeatherCondition state)
        {
            WeatherConditionTargets t = new WeatherConditionTargets();
            switch (state)
            {
                case WeatherCondition.Clear: t.cloudCover = 0.05f; t.rainRateMmH = 0f; t.fogDensity = 0.000044f; t.windSpeed = 3f; t.windAzimuth = 45f; t.relativeHumidity = 0.55f; break;
                case WeatherCondition.PartlyCloudy: t.cloudCover = 0.35f; t.rainRateMmH = 0f; t.fogDensity = 0.000071f; t.windSpeed = 5f; t.windAzimuth = 45f; t.relativeHumidity = 0.65f; break;
                case WeatherCondition.Overcast: t.cloudCover = 0.85f; t.rainRateMmH = 0f; t.fogDensity = 0.000124f; t.windSpeed = 7f; t.windAzimuth = 60f; t.relativeHumidity = 0.75f; break;
                case WeatherCondition.Rain: t.cloudCover = 0.92f; t.rainRateMmH = 3f; t.fogDensity = 0.000247f; t.windSpeed = 9f; t.windAzimuth = 70f; t.relativeHumidity = 0.98f; break;
                case WeatherCondition.Thunderstorm: t.cloudCover = 1.0f; t.rainRateMmH = 25f; t.fogDensity = 0.00066f; t.windSpeed = 16f; t.windAzimuth = 80f; t.relativeHumidity = 1.0f; break;
                case WeatherCondition.Fog: t.cloudCover = 0.25f; t.rainRateMmH = 0f; t.fogDensity = 0.00396f; t.windSpeed = 1.2f; t.windAzimuth = 45f; t.relativeHumidity = 1.0f; break;
            }
            return t;
        }

        /// <summary>Display name of a condition.</summary>
        public static string Label(WeatherCondition state)
        {
            switch (state)
            {
                case WeatherCondition.Clear: return "Clear";
                case WeatherCondition.PartlyCloudy: return "Partly cloudy";
                case WeatherCondition.Overcast: return "Overcast";
                case WeatherCondition.Rain: return "Rain";
                case WeatherCondition.Thunderstorm: return "Thunderstorm";
                case WeatherCondition.Fog: return "Fog";
            }
            return state.ToString();
        }

        /// <summary>Nearest condition for the current resolved weather, used by the preview and HUD.</summary>
        public static WeatherCondition Classify(in WeatherState w)
        {
            float rain = Mathf.Max(0f, w.precipitationMmPerHour);
            if (w.lightningActivity > 0.25f || rain >= 12f) return WeatherCondition.Thunderstorm;
            if (rain >= 0.8f) return WeatherCondition.Rain;
            if (w.fogDensity >= 0.0015f) return WeatherCondition.Fog;
            if (w.cloudCover >= 0.7f) return WeatherCondition.Overcast;
            if (w.cloudCover >= 0.2f) return WeatherCondition.PartlyCloudy;
            return WeatherCondition.Clear;
        }
    }
}
