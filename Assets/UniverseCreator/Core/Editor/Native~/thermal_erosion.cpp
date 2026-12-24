#include <algorithm>
#include <cmath>
#include <cstdint>
#include <limits>

namespace
{
    constexpr std::int32_t abiVersion = 2;
    constexpr float safeMagnitude = std::numeric_limits<float>::max() / 64.0f;

    // Check ranges before converting their size to bytes or touching either buffer.
    bool disjoint(const float* heights, const float* delta, std::uint64_t count) noexcept
    {
        const auto input = reinterpret_cast<std::uintptr_t>(heights);
        const auto output = reinterpret_cast<std::uintptr_t>(delta);
        constexpr auto maxAddress = std::numeric_limits<std::uintptr_t>::max();
        if (count > maxAddress / sizeof(float) ||
            input % alignof(float) != 0 || output % alignof(float) != 0)
            return false;
        const auto bytes = static_cast<std::uintptr_t>(count * sizeof(float));
        if (input > maxAddress - bytes || output > maxAddress - bytes)
            return false;
        return input + bytes <= output || output + bytes <= input;
    }

    bool validMagnitude(float value) noexcept
    {
        return std::isfinite(value) && std::fabs(value) <= safeMagnitude;
    }
}

#if defined(_WIN32)
#define UC_EXPORT extern "C" __declspec(dllexport)
#else
#define UC_EXPORT extern "C"
#endif

/// Returns the ABI revision expected by UC_ThermalDeltaV2.
UC_EXPORT std::int32_t UC_TerrainAbiVersion() noexcept
{
    return abiVersion;
}

/// Computes one thermal delta on a row-major grid. Both arrays must contain count
/// floats and stay valid and exclusive for the call. Allowances use normalized
/// height units and amount is in [0,1]. Heights are read-only. Result codes are
/// 1 for success, -1 for ABI mismatch, -2 for invalid buffers or shape and
/// -3 for non-finite or unsafe inputs. C# applies the completed scratch delta.
UC_EXPORT std::int32_t UC_ThermalDeltaV2(
    std::int32_t abi, const float* heights, float* delta, std::int32_t count,
    std::int32_t width, std::int32_t height, float straight, float diagonal, float amount) noexcept
{
    if (abi != abiVersion) return -1;
    if (!heights || !delta || width < 3 || height < 3 ||
        static_cast<std::int64_t>(width) * height != count || !disjoint(heights, delta, count))
        return -2;
    if (!validMagnitude(straight) || !validMagnitude(diagonal) || straight < 0 || diagonal < 0 ||
        !std::isfinite(amount) || amount < 0 || amount > 1)
        return -3;
    for (std::int32_t i = 0; i < count; ++i)
        if (!validMagnitude(heights[i]))
            return -3;

    std::fill_n(delta, count, 0.0f);
    const std::int32_t offsets[] = {-width - 1, -width, -width + 1, -1, 1,
                                     width - 1,  width,  width + 1};
    const float allowances[] = {diagonal, straight, diagonal, straight, straight,
                                diagonal, straight, diagonal};
    for (std::int32_t z = 1; z < height - 1; ++z)
    {
        const std::int32_t row = z * width;
        for (std::int32_t x = 1; x < width - 1; ++x)
        {
            const std::int32_t pos = row + x;
            const float centre = heights[pos];
            float excess[8] = {};
            float total = 0.0f;
            float steepest = 0.0f;
            for (int n = 0; n < 8; ++n)
            {
                const float drop = centre - heights[pos + offsets[n]];
                if (drop <= 0.0f) continue;
                const float over = drop - allowances[n];
                if (over <= 0.0f) continue;
                excess[n] = over * 0.5f;
                total += excess[n];
                if (excess[n] > steepest) steepest = excess[n];
            }

            if (total <= 1e-7f) continue;
            // The Windows Editor Mono result keeps the product wide through the
            // division and rounds when scale is stored. Admission checks the
            // running Editor before any terrain can use this rounding.
            const double move = static_cast<double>(steepest) * amount;
            const float scale = static_cast<float>(move / total);
            for (int n = 0; n < 8; ++n)
            {
                if (excess[n] <= 0.0f) continue;
                const float transfer = excess[n] * scale;
                delta[pos] -= transfer;
                delta[pos + offsets[n]] += transfer;
            }
        }
    }
    return 1;
}
