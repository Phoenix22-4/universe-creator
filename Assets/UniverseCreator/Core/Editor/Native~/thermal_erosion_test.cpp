#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <iostream>
#include <limits>
#include <memory>
#include <vector>
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>

extern "C" std::int32_t UC_TerrainAbiVersion() noexcept;
extern "C" std::int32_t UC_ThermalDeltaV2(std::int32_t, const float*, float*, std::int32_t,
    std::int32_t, std::int32_t, float, float, float) noexcept;

namespace
{
    int failures = 0;
    int checks = 0;
    constexpr float canary = -756.25f;

    void check(bool condition, const char* label)
    {
        ++checks;
        if (!condition) ++failures;
        std::cout << (condition ? "PASS " : "FAIL ") << label << '\n';
    }

    void grid(int width, int height, bool flat)
    {
        const int count = width * height;
        std::vector<float> heights(count + 2, canary);
        std::vector<float> delta(count + 2, canary);
        for (int i = 0; i < count; ++i)
            heights[i + 1] = flat ? 0.5f : ((i * 419 + i / width * 1361) & 1023) / 1023.0f;
        const auto original = heights;
        const int status = UC_ThermalDeltaV2(2, heights.data() + 1, delta.data() + 1,
            count, width, height, 0.012f, 0.017f, 0.58f);
        check(status == 1 && original == heights && delta.front() == canary && delta.back() == canary,
            "valid grid succeeds, height buffer stays read-only and both delta guards stay intact");
        bool expected = true;
        for (int i = 1; i <= count; ++i)
            expected &= std::isfinite(delta[i]) && (!flat || delta[i] == 0.0f);
        check(expected, "delta is finite, with zero transport on flat terrain");
        std::cout << "MEASURED fixture width=" << width << " height=" << height << '\n';
    }

    // Put one buffer edge flush against a protected page per run. Exercise both edges.
    class GuardedBuffer
    {
        void* reservation;
        float* data;

    public:
        GuardedBuffer(std::size_t count, bool guardEnd)
        {
            SYSTEM_INFO system;
            GetSystemInfo(&system);
            const auto page = static_cast<std::size_t>(system.dwPageSize);
            const auto bytes = count * sizeof(float);
            const auto accessible = (bytes + page - 1) / page * page;
            reservation = VirtualAlloc(nullptr, accessible + 2 * page, MEM_RESERVE, PAGE_NOACCESS);
            if (!reservation)
            {
                std::cerr << "Cannot reserve test buffer, Windows error " << GetLastError() << '\n';
                std::exit(EXIT_FAILURE);
            }
            auto* start = static_cast<unsigned char*>(reservation) + page;
            if (!VirtualAlloc(start, accessible, MEM_COMMIT, PAGE_READWRITE))
            {
                std::cerr << "Cannot commit test buffer, Windows error " << GetLastError() << '\n';
                std::exit(EXIT_FAILURE);
            }
            data = reinterpret_cast<float*>(guardEnd ? start + accessible - bytes : start);
            std::uninitialized_value_construct_n(data, count);
        }

        ~GuardedBuffer() { VirtualFree(reservation, 0, MEM_RELEASE); }
        GuardedBuffer(const GuardedBuffer&) = delete;
        GuardedBuffer& operator=(const GuardedBuffer&) = delete;
        float* get() const { return data; }
    };

    void guardedGrid(int side, bool guardEnd)
    {
        const int count = side * side;
        GuardedBuffer input(count, guardEnd);
        GuardedBuffer output(count, guardEnd);
        for (int i = 0; i < count; ++i)
        {
            input.get()[i] = (i & 511) / 511.0f;
            output.get()[i] = canary;
        }
        const int result = UC_ThermalDeltaV2(2, input.get(), output.get(), count, side, side,
            0.012f, 0.017f, 0.58f);
        bool preserved = result == 1;
        for (int i = 0; i < count; ++i)
            preserved &= input.get()[i] == (i & 511) / 511.0f && std::isfinite(output.get()[i]) &&
                output.get()[i] != canary;
        check(preserved, guardEnd ? "guard pages bound both buffers at the upper edge"
            : "guard pages bound both buffers at the lower edge");
    }
}

int main()
{
    check(UC_TerrainAbiVersion() == 2, "ABI export");
    grid(3, 3, false);
    grid(31, 13, true);
    grid(513, 513, false);
    grid(1025, 1025, false);
    guardedGrid(3, false);
    guardedGrid(3, true);
    guardedGrid(513, false);
    guardedGrid(513, true);

    std::vector<float> heights(11, canary), delta(11, canary);
    auto call = [&](int abi, const float* input, float* output, int count, int width, int height,
                    float amount = 0.58f)
    {
        return UC_ThermalDeltaV2(abi, input, output, count, width, height, 0.012f, 0.017f, amount);
    };
    const auto untouched = delta;
    auto invalid = [&](int result, int expected, const char* label)
    {
        check(result == expected && delta == untouched && heights.front() == canary &&
            heights.back() == canary, label);
    };
    float* input = heights.data() + 1;
    float* output = delta.data() + 1;
    invalid(call(1, input, output, 9, 3, 3), -1, "ABI mismatch leaves both guards and scratch untouched");
    invalid(call(2, nullptr, output, 9, 3, 3), -2, "null heights rejected");
    invalid(call(2, input, nullptr, 9, 3, 3), -2, "null scratch rejected");
    invalid(call(2, input, output, 6, 2, 3), -2, "undersized grid rejected");
    invalid(call(2, input, output, 8, 3, 3), -2, "malformed count rejected");
    invalid(call(2, input, output, 9, INT32_MAX, INT32_MAX), -2, "overflowing dimensions rejected");
    const auto original = heights;
    invalid(call(2, input, input, 9, 3, 3), -2, "same buffer rejected");
    invalid(call(2, input, input + 1, 9, 3, 3), -2, "partial overlap rejected");
    check(heights == original, "overlap rejections preserve the full height buffer");
    const float nan = std::numeric_limits<float>::quiet_NaN();
    invalid(call(2, input, output, 9, 3, 3, nan), -3, "non-finite amount rejected");
    input[4] = nan;
    invalid(call(2, input, output, 9, 3, 3), -3, "NaN height rejected");
    input[4] = std::numeric_limits<float>::infinity();
    invalid(call(2, input, output, 9, 3, 3), -3, "infinite height rejected");
    input[4] = std::numeric_limits<float>::max();
    invalid(call(2, input, output, 9, 3, 3), -3, "finite height above the safe arithmetic range rejected");
    std::cout << "MEASURED nativeSafetyChecks=" << checks << " failures=" << failures << '\n';
    return failures == 0 ? EXIT_SUCCESS : EXIT_FAILURE;
}
