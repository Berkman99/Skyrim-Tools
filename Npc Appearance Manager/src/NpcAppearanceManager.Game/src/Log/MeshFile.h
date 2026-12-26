#pragma once

#include <cstdint>
#include <cstring>
#include <span>
#include <string>

namespace NAM::MeshFile
{
    /// Why the game can't read a mesh file: it isn't one, or it's cut short (a mesh says how long each of its parts is).
    /// Empty when neither is so, or when the file is of a kind that doesn't say.
    inline std::string Problem(std::span<const std::uint8_t> a_data)
    {
        const std::string cut = "the mesh file is cut short (broken or not fully downloaded)";
        std::size_t       at = 0;
        bool              ended = false;
        const auto        take = [&](std::size_t a_size) {
            if (ended || a_size > a_data.size() - at) {
                ended = true;
                return std::uint32_t{ 0 };
            }
            std::uint32_t value = 0;
            std::memcpy(&value, a_data.data() + at, a_size < 4 ? a_size : 4);
            at += a_size;
            return value;
        };
        constexpr char kGamebryo[] = "Gamebryo File Format";
        if (a_data.size() < sizeof(kGamebryo) - 1 || std::memcmp(a_data.data(), kGamebryo, sizeof(kGamebryo) - 1) != 0) return "it isn't a mesh the game reads";
        while (at < a_data.size() && a_data[at] != '\n') ++at;
        take(1);
        if (take(4) != 0x14020007) return ended ? cut : std::string{};
        take(1);  // byte order
        take(4);
        const auto blocks = take(4);
        const auto stream = take(4);
        if (!ended && stream != 83 && stream != 100) return {};
        for (int i = 0; i < 3; ++i) take(take(1));  // who made it, with what
        const auto kinds = take(2);
        for (std::uint32_t i = 0; i < kinds && !ended; ++i) take(take(4));
        take(std::size_t{ blocks } * 2);
        std::uint64_t all = 0;
        for (std::uint32_t i = 0; i < blocks && !ended; ++i) all += take(4);
        const auto names = take(4);
        take(4);
        for (std::uint32_t i = 0; i < names && !ended; ++i) take(take(4));
        take(std::size_t{ take(4) } * 4);
        // After the parts, at least how many of them are at the top, and one.
        return ended || at + all + 8 > a_data.size() ? cut : std::string{};
    }
}
