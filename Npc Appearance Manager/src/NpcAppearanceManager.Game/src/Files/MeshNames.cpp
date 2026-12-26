#include "Files/MeshNames.h"

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <stdexcept>
#include <string_view>

namespace NAM::Files::MeshNames
{
    namespace
    {
        using namespace std::literals;

        // Reads through a mesh, never past its end.
        struct Reader
        {
            const std::vector<char>& data;
            std::size_t              at = 0;

            const char* Take(std::size_t a_size)
            {
                if (a_size > data.size() - at) throw std::out_of_range("mesh");
                const auto* from = data.data() + at;
                at += a_size;
                return from;
            }

            template <class T>
            T Get()
            {
                T value;
                std::memcpy(&value, Take(sizeof(T)), sizeof(T));
                return value;
            }

            std::string_view Text()
            {
                const auto size = Get<std::uint32_t>();
                return { Take(size), size };
            }
        };

        void Put(std::vector<char>& a_to, std::uint32_t a_value)
        {
            const auto* bytes = reinterpret_cast<const char*>(&a_value);
            a_to.insert(a_to.end(), bytes, bytes + sizeof(a_value));
        }

        void PutText(std::vector<char>& a_to, std::string_view a_text)
        {
            Put(a_to, static_cast<std::uint32_t>(a_text.size()));
            a_to.insert(a_to.end(), a_text.begin(), a_text.end());
        }

        // A file as a mesh names it -> its path under Data, in lower case ("C:\...\Data\Textures\x.dds" -> "textures\x.dds").
        std::string UnderData(std::string_view a_named, std::string_view a_folder)
        {
            while (!a_named.empty() && a_named.back() == '\0') a_named.remove_suffix(1);
            std::string path{ a_named };
            for (auto& c : path) {
                if (c == '/') c = '\\';
                else if (c >= 'A' && c <= 'Z') c += 'a' - 'A';
            }
            path.erase(0, path.find_first_not_of('\\'));
            if (const auto data = path.find("data\\"); data != std::string::npos && (data == 0 || path[data - 1] == '\\')) path.erase(0, data + 5);
            return path.starts_with(a_folder) ? path : std::string{ a_folder } + path;
        }

        std::string_view NameFor(std::string_view a_named, bool a_texture, const Names& a_names)
        {
            auto end = a_named;
            while (!end.empty() && end.back() == '\0') end.remove_suffix(1);
            if (end.empty()) return a_named;
            const auto is = [&](std::string_view a_extension) {
                return end.size() > a_extension.size() && _strnicmp(end.data() + end.size() - a_extension.size(), a_extension.data(), a_extension.size()) == 0;
            };
            // A body shape file is named from the meshes folder.
            const bool shape = !a_texture && is(".tri"sv);
            if (!a_texture && !shape && !is(".xml"sv)) return a_named;
            const auto path = UnderData(end, a_texture ? "textures\\"sv : shape ? "meshes\\"sv : ""sv);
            for (const auto& [was, now] : a_names) {
                if (was == path) return shape ? std::string_view{ now }.substr("meshes\\"sv.size()) : std::string_view{ now };
            }
            return a_named;
        }
    }

    std::optional<std::vector<char>> Rename(const std::vector<char>& a_mesh, const Names& a_names)
    {
        try {
            Reader in{ a_mesh };
            while (in.at < 128 && in.Get<char>() != '\n') {}
            if (in.at >= 128 || in.Get<std::uint32_t>() != 0x14020007 || in.Get<std::uint8_t>() != 1) return std::nullopt;
            in.Get<std::uint32_t>();  // user version
            const auto blocks = in.Get<std::uint32_t>();
            if (const auto stream = in.Get<std::uint32_t>(); stream != 83 && stream != 100) return std::nullopt;  // Skyrim's, old and Special Edition's
            for (int i = 0; i < 3; ++i) in.Take(in.Get<std::uint8_t>());                                            // author and export notes
            std::vector<bool> isTextureSet(in.Get<std::uint16_t>());
            for (std::size_t i = 0; i < isTextureSet.size(); ++i) isTextureSet[i] = in.Text() == "BSShaderTextureSet"sv;
            const auto* types = in.Take(std::size_t{ blocks } * 2);
            const auto  sizesAt = in.at;
            const auto* sizes = in.Take(std::size_t{ blocks } * 4);

            std::vector<char> out;
            out.reserve(a_mesh.size() + 4096);
            out.assign(a_mesh.begin(), a_mesh.begin() + static_cast<std::ptrdiff_t>(in.at));
            // The list of texts: how many, the longest one's length, and each.
            const auto texts = in.Get<std::uint32_t>();
            in.Get<std::uint32_t>();
            Put(out, texts);
            const auto    longestAt = out.size();
            std::uint32_t longest = 0;
            Put(out, 0);
            for (std::uint32_t i = 0; i < texts; ++i) {
                const auto text = NameFor(in.Text(), false, a_names);
                longest = std::max(longest, static_cast<std::uint32_t>(text.size()));
                PutText(out, text);
            }
            std::memcpy(out.data() + longestAt, &longest, sizeof(longest));

            // Everything between two texture sets is copied in one go.
            auto copiedTo = in.at;
            in.Take(std::size_t{ in.Get<std::uint32_t>() } * 4);  // groups
            const auto copyUpTo = [&](std::size_t a_end) {
                out.insert(out.end(), a_mesh.begin() + static_cast<std::ptrdiff_t>(copiedTo), a_mesh.begin() + static_cast<std::ptrdiff_t>(a_end));
            };
            for (std::uint32_t i = 0; i < blocks; ++i) {
                std::uint16_t type;
                std::uint32_t size;
                std::memcpy(&type, types + std::size_t{ i } * 2, sizeof(type));
                std::memcpy(&size, sizes + std::size_t{ i } * 4, sizeof(size));
                if (!isTextureSet.at(type & 0x7FFF)) {
                    in.Take(size);
                    continue;
                }
                copyUpTo(in.at);
                const auto end = in.at + size;
                const auto start = out.size();
                const auto count = in.Get<std::uint32_t>();
                Put(out, count);
                for (std::uint32_t t = 0; t < count; ++t) PutText(out, NameFor(in.Text(), true, a_names));
                if (in.at != end) return std::nullopt;
                copiedTo = end;
                const auto now = static_cast<std::uint32_t>(out.size() - start);
                std::memcpy(out.data() + sizesAt + std::size_t{ i } * 4, &now, sizeof(now));
            }
            copyUpTo(a_mesh.size());
            return out;
        } catch (const std::out_of_range&) {
            return std::nullopt;  // expected: cut short, or not a mesh; the caller writes it in NAM.log
        }
    }
}
