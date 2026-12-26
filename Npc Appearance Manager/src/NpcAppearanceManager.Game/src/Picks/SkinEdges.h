#pragma once

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <map>
#include <optional>
#include <span>
#include <string>
#include <unordered_map>
#include <vector>

namespace NAM::SkinEdges
{
    /// Where the skin in a worn mesh ends. The skin of a body is cut open at the neck, wrists and ankles, and the skin built
    /// into clothes is cut to meet one body there, point on point. So the ends say which body clothes were made for, whoever
    /// made them: no name, plugin or list of races does (with RS Children on, kids count as able to wear grown-ups' clothes).
    struct Point
    {
        struct Seen
        {
            std::uint32_t        bone = 0;  // its name, hashed
            std::array<float, 3> at{};      // the point as that bone has it: the same for meshes laid out elsewhere
        };
        std::vector<Seen> on;  // the bones that move it
    };

    struct Mesh
    {
        bool               skin = false;         // has any
        bool               modelSpace = false;   // its skin is lit by a model-space normal map
        std::vector<Point> ends;
    };

    namespace detail
    {
        struct Reader
        {
            std::span<const std::uint8_t> data;
            std::size_t                   at = 0;
            bool                          ok = true;

            template <class T>
            T Get()
            {
                T value{};
                if (!ok || at + sizeof(T) > data.size()) {
                    ok = false;
                    return value;
                }
                std::memcpy(&value, data.data() + at, sizeof(T));
                at += sizeof(T);
                return value;
            }
            void Skip(std::uint64_t a_bytes)
            {
                if (!ok || a_bytes > data.size() - at) ok = false;
                else at += static_cast<std::size_t>(a_bytes);
            }
            std::string Text(std::size_t a_length)
            {
                const auto start = at;
                Skip(a_length);
                return ok ? std::string(reinterpret_cast<const char*>(data.data()) + start, a_length) : std::string{};
            }
        };

        inline float Half(std::uint16_t a_half)
        {
            const int   exponent = (a_half >> 10) & 31;
            const float part = static_cast<float>(a_half & 1023);
            const float value = exponent == 0 ? std::ldexp(part, -24) : std::ldexp(part + 1024.0f, exponent - 25);
            return a_half & 0x8000 ? -value : value;
        }

        inline std::uint32_t Hash(const std::string& a_name)
        {
            std::uint32_t hash = 2166136261u;
            for (const char c : a_name) hash = (hash ^ static_cast<std::uint8_t>(c >= 'A' && c <= 'Z' ? c + 32 : c)) * 16777619u;
            return hash;
        }
    }

    /// Reads a mesh of Skyrim SE's; nullopt for one it can't (another kind of file, or cut short).
    inline std::optional<Mesh> Read(std::span<const std::uint8_t> a_data)
    {
        using detail::Reader;
        const auto lineEnd = std::ranges::find(a_data.first((std::min)(a_data.size(), std::size_t{ 128 })), std::uint8_t{ '\n' });
        Reader     in{ a_data, static_cast<std::size_t>(lineEnd - a_data.begin()) + 1 };
        if (in.Get<std::uint32_t>() != 0x14020007 || in.Get<std::uint8_t>() != 1) return std::nullopt;
        in.Skip(4);
        const auto count = in.Get<std::uint32_t>();
        if (in.Get<std::uint32_t>() != 100) return std::nullopt;
        for (int i = 0; i < 3; ++i) in.Skip(in.Get<std::uint8_t>());
        std::vector<std::string> types(in.Get<std::uint16_t>());
        for (auto& type : types) type = in.Text(in.Get<std::uint32_t>());
        if (!in.ok || count > a_data.size() / 6) return std::nullopt;
        std::vector<std::uint16_t> kind(count);
        for (auto& k : kind) k = in.Get<std::uint16_t>() & 0x7FFF;
        std::vector<std::uint32_t> size(count);
        for (auto& s : size) s = in.Get<std::uint32_t>();
        const auto nameCount = in.Get<std::uint32_t>();
        in.Skip(4);
        if (!in.ok || nameCount > a_data.size() / 4) return std::nullopt;
        std::vector<std::string> names(nameCount);
        for (auto& name : names) name = in.Text(in.Get<std::uint32_t>());
        in.Skip(4ull * in.Get<std::uint32_t>());
        std::vector<std::size_t> start(count);
        for (std::uint32_t i = 0; i < count; ++i) {
            start[i] = in.at;
            in.Skip(size[i]);
        }
        if (!in.ok) return std::nullopt;

        const auto block = [&](std::int32_t a_index, std::initializer_list<std::string_view> a_types) {
            Reader part{ {}, 0, false };
            if (a_index >= 0 && static_cast<std::uint32_t>(a_index) < count && kind[a_index] < types.size() && std::ranges::find(a_types, types[kind[a_index]]) != a_types.end()) {
                part = Reader{ a_data.subspan(start[a_index], size[a_index]) };
            }
            return part;
        };

        Mesh mesh;
        for (std::uint32_t i = 0; i < count; ++i) {
            auto shape = block(static_cast<std::int32_t>(i), { "BSTriShape", "BSDynamicTriShape", "BSSubIndexTriShape" });
            if (!shape.ok) continue;
            shape.Skip(4);
            shape.Skip(4ull * shape.Get<std::uint32_t>());
            shape.Skip(4 + 4 + 52 + 4 + 16);  // controller, flags, place, collision, bounds
            const auto skinned = shape.Get<std::int32_t>();
            auto       shader = block(shape.Get<std::int32_t>(), { "BSLightingShaderProperty" });
            if (!shape.ok || shader.Get<std::uint32_t>() != 5 || !shader.ok) continue;  // 5: skin in its owner's tone
            shader.Skip(4);
            shader.Skip(4ull * shader.Get<std::uint32_t>());
            shader.Skip(4);
            mesh.skin = true;
            mesh.modelSpace |= (shader.Get<std::uint32_t>() & 0x1000) != 0;

            auto instance = block(skinned, { "BSDismemberSkinInstance", "NiSkinInstance" });
            auto data = block(instance.Get<std::int32_t>(), { "NiSkinData" });
            auto points = block(instance.Get<std::int32_t>(), { "NiSkinPartition" });
            instance.Skip(4);
            struct Bone
            {
                std::uint32_t         name = 0;
                std::array<float, 13> place{};  // turn, move, size
            };
            const auto boneCount = instance.Get<std::uint32_t>();
            data.Skip(52);
            const bool sameCount = data.Get<std::uint32_t>() == boneCount;
            const bool weighted = data.Get<std::uint8_t>() != 0;
            if (!instance.ok || !data.ok || !points.ok || !sameCount || boneCount > 1024) return std::nullopt;
            std::vector<Bone> bones(boneCount);
            for (auto& bone : bones) {
                const auto node = instance.Get<std::int32_t>();
                if (node >= 0 && static_cast<std::uint32_t>(node) < count) {
                    const auto name = Reader{ a_data.subspan(start[node], size[node]) }.Get<std::uint32_t>();
                    if (name < names.size()) bone.name = detail::Hash(names[name]);
                }
                for (auto& value : bone.place) value = data.Get<float>();
                data.Skip(16);
                const auto own = data.Get<std::uint16_t>();
                if (weighted) data.Skip(6ull * own);
            }

            const auto  parts = points.Get<std::uint32_t>();
            const auto  bytes = points.Get<std::uint32_t>();
            const auto  stride = points.Get<std::uint32_t>();
            const auto  layout = points.Get<std::uint64_t>();
            const auto  first = points.at;
            const auto  skinAt = static_cast<std::size_t>((layout >> 28) & 15) * 4;
            points.Skip(bytes);
            if (!instance.ok || !data.ok || !points.ok || stride < 12 || skinAt == 0 || skinAt + 12 > stride) return std::nullopt;
            const auto pointCount = bytes / stride;
            // Points at the same place are one (a mesh has a point twice where its texture is cut).
            std::map<std::array<std::int32_t, 3>, std::uint32_t> places;
            std::vector<std::uint32_t>                           place(pointCount), from;
            for (std::uint32_t p = 0; p < pointCount; ++p) {
                std::array<float, 3> at;
                std::memcpy(at.data(), points.data.data() + first + std::size_t{ p } * stride, 12);
                std::array<std::int32_t, 3> key;
                for (int c = 0; c < 3; ++c) key[c] = static_cast<std::int32_t>(std::lround((std::clamp)(at[c], -1e6f, 1e6f) * 100.0f));
                const auto [it, added] = places.try_emplace(key, static_cast<std::uint32_t>(from.size()));
                if (added) from.push_back(p);
                place[p] = it->second;
            }
            // An edge only one triangle has is where the skin ends.
            std::unordered_map<std::uint64_t, int> edges;
            for (std::uint32_t part = 0; part < parts; ++part) {
                const auto n = points.Get<std::uint16_t>(), triangles = points.Get<std::uint16_t>(), itsBones = points.Get<std::uint16_t>(),
                           strips = points.Get<std::uint16_t>(), perPoint = points.Get<std::uint16_t>();
                points.Skip(2ull * itsBones);
                if (points.Get<std::uint8_t>()) points.Skip(2ull * n);
                if (points.Get<std::uint8_t>()) points.Skip(4ull * n * perPoint);
                points.Skip(2ull * strips);
                if (points.Get<std::uint8_t>()) points.Skip(6ull * triangles);
                if (points.Get<std::uint8_t>()) points.Skip(1ull * n * perPoint);
                points.Skip(2 + 8);
                for (std::uint32_t t = 0; t < triangles; ++t) {
                    std::array<std::uint32_t, 3> corner;
                    for (auto& c : corner) {
                        const auto index = points.Get<std::uint16_t>();
                        if (!points.ok || index >= pointCount) return std::nullopt;
                        c = place[index];
                    }
                    for (int c = 0; c < 3; ++c) {
                        const auto a = (std::min)(corner[c], corner[(c + 1) % 3]), b = (std::max)(corner[c], corner[(c + 1) % 3]);
                        if (a != b) ++edges[(std::uint64_t{ a } << 32) | b];
                    }
                }
            }
            std::vector<bool> ends(from.size());
            for (const auto& [edge, times] : edges) {
                if (times == 1) ends[edge >> 32] = ends[edge & 0xFFFFFFFF] = true;
            }
            for (std::size_t p = 0; p < from.size(); ++p) {
                if (!ends[p]) continue;
                const auto*          raw = points.data.data() + first + std::size_t{ from[p] } * stride;
                std::array<float, 3> at;
                std::memcpy(at.data(), raw, 12);
                Point point;
                for (int w = 0; w < 4; ++w) {
                    std::uint16_t half;
                    std::memcpy(&half, raw + skinAt + 2 * w, 2);
                    const auto bone = raw[skinAt + 8 + w];
                    if (detail::Half(half) < 0.1f || bone >= bones.size()) continue;
                    const auto& t = bones[bone].place;
                    Point::Seen seen{ bones[bone].name };
                    for (int r = 0; r < 3; ++r) seen.at[r] = (t[r * 3] * at[0] + t[r * 3 + 1] * at[1] + t[r * 3 + 2] * at[2]) * t[12] + t[9 + r];
                    point.on.push_back(seen);
                }
                if (!point.on.empty()) mesh.ends.push_back(std::move(point));
            }
        }
        return mesh;
    }

    /// How far a point is from the nearest end of a body, on a bone both have.
    inline float Distance(const Point& a_point, const std::vector<Point>& a_body)
    {
        float nearest = 1e9f;
        for (const auto& other : a_body) {
            for (const auto& a : a_point.on) {
                for (const auto& b : other.on) {
                    if (a.bone != b.bone) continue;
                    const float x = a.at[0] - b.at[0], y = a.at[1] - b.at[1], z = a.at[2] - b.at[2];
                    nearest = (std::min)(nearest, x * x + y * y + z * z);
                }
            }
        }
        return std::sqrt(nearest);
    }
}
