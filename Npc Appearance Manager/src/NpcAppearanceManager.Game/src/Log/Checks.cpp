#include "PCH.h"

#include "Log/Checks.h"
#include "Log/MeshFile.h"

#include <DirectXPackedVector.h>
#include <DirectXTex.h>

#include <condition_variable>
#include <deque>
#include <map>
#include <set>
#include <thread>

namespace NAM::Checks
{
    namespace
    {
        using Done = std::function<void(std::vector<std::string>, std::vector<std::string>)>;

        std::string Lower(std::string a_text)
        {
            std::ranges::transform(a_text, a_text.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
            return a_text;
        }

        // A file as the game reads it (through its archives, loose files and NAM's), or nothing when it has none.
        std::optional<std::vector<std::uint8_t>> GameFile(const std::string& a_path)
        {
            RE::BSResourceNiBinaryStream stream(a_path);
            if (!stream.good()) return std::nullopt;
            const auto size = stream.stream ? stream.stream->totalSize : 0u;
            std::vector<std::uint8_t> data(size);
            if (size > 0 && !stream.read(reinterpret_cast<char*>(data.data()), size)) return std::nullopt;
            return data;
        }

        std::uint32_t U32(const std::vector<std::uint8_t>& a_data, std::size_t a_at)
        {
            std::uint32_t value = 0;
            std::memcpy(&value, a_data.data() + a_at, 4);
            return value;
        }

        // Why the game can't use a texture (empty: it can): it isn't one, its header is broken, its format isn't one the
        // game reads, or it's cut short (the biggest picture alone must be all there).
        std::string TextureProblem(const std::vector<std::uint8_t>& a_data)
        {
            if (a_data.size() < 128 || std::memcmp(a_data.data(), "DDS ", 4) != 0) return "it isn't a texture the game reads (not a DDS file)";
            const auto height = U32(a_data, 12);
            const auto width = U32(a_data, 16);
            if (U32(a_data, 4) != 124 || width == 0 || height == 0 || width > 65536 || height > 65536) return "its texture header is broken";
            const auto        flags = U32(a_data, 80);
            const std::string fourCc(reinterpret_cast<const char*>(a_data.data() + 84), 4);
            std::uint64_t     start = 128, blockBytes = 0, pixelBytes = 0;
            if (flags & 0x4) {
                if (fourCc == "DXT1" || fourCc == "ATI1" || fourCc == "BC4U" || fourCc == "BC4S") {
                    blockBytes = 8;
                } else if (fourCc == "DXT2" || fourCc == "DXT3" || fourCc == "DXT4" || fourCc == "DXT5" || fourCc == "ATI2" || fourCc == "BC5U" || fourCc == "BC5S") {
                    blockBytes = 16;
                } else if (fourCc == "DX10") {
                    if (a_data.size() < 148) return "its texture header is broken";
                    start = 148;
                    switch (U32(a_data, 128)) {
                    case 70: case 71: case 72: case 79: case 80: case 81:
                        blockBytes = 8;
                        break;
                    case 73: case 74: case 75: case 76: case 77: case 78: case 82: case 83: case 84:
                    case 94: case 95: case 96: case 97: case 98: case 99:
                        blockBytes = 16;
                        break;
                    case 27: case 28: case 29: case 87: case 88: case 90: case 91:
                        pixelBytes = 4;
                        break;
                    case 61: case 65:
                        pixelBytes = 1;
                        break;
                    default:
                        return std::format("its texture format ({}) isn't one the game reads", U32(a_data, 128));
                    }
                } else {
                    std::string name = fourCc;
                    std::erase(name, '\0');
                    return std::format("its texture format ({}) isn't one the game reads", name);
                }
            } else {
                const auto bits = U32(a_data, 88);
                if (bits != 8 && bits != 16 && bits != 24 && bits != 32) return "its texture format isn't one the game reads";
                if (U32(a_data, 92) == 0 && U32(a_data, 96) == 0 && U32(a_data, 100) == 0 && (!(flags & 0x1) || U32(a_data, 104) == 0)) {
                    return "its texture format isn't one the game reads";
                }
                pixelBytes = bits / 8;
            }
            const auto size = blockBytes ? static_cast<std::uint64_t>(std::max(1u, (width + 3) / 4)) * std::max(1u, (height + 3) / 4) * blockBytes
                                         : static_cast<std::uint64_t>(width) * height * pixelBytes;
            return a_data.size() < start + size ? "the texture file is cut short (broken or not fully downloaded)" : std::string{};
        }

        // A texture's picture at about 512 pixels across (one of the smaller copies a texture keeps), as red, green, blue,
        // alpha bytes.
        struct Picture
        {
            std::size_t               width = 0;
            std::size_t               height = 0;
            std::vector<std::uint8_t> pixels;

            // The colour around a place on it (the 5 x 5 pixels there, for a texture's fine detail not to count).
            std::array<double, 3> At(float a_u, float a_v) const
            {
                const auto wrap = [](float a_value) { return a_value - std::floor(a_value); };
                const auto w = static_cast<long long>(width), h = static_cast<long long>(height);
                const auto x = static_cast<long long>(std::floor(wrap(a_u) * w));
                const auto y = static_cast<long long>(std::floor(wrap(a_v) * h));
                std::array<double, 3> sum{};
                for (long long dy = -2; dy <= 2; ++dy) {
                    for (long long dx = -2; dx <= 2; ++dx) {
                        const auto at = static_cast<std::size_t>((((y + dy) % h + h) % h * w + ((x + dx) % w + w) % w) * 4);
                        for (int c = 0; c < 3; ++c) sum[c] += pixels[at + c];
                    }
                }
                for (auto& c : sum) c /= 25;
                return sum;
            }
        };

        std::optional<Picture> Decode(const std::vector<std::uint8_t>& a_data)
        {
            DirectX::TexMetadata  meta{};
            DirectX::ScratchImage image;
            if (FAILED(DirectX::LoadFromDDSMemory(a_data.data(), a_data.size(), DirectX::DDS_FLAGS_NONE, &meta, image))) return std::nullopt;
            std::size_t level = 0;
            while (level + 1 < meta.mipLevels && std::max(image.GetImage(level, 0, 0)->width, image.GetImage(level, 0, 0)->height) > 512) ++level;
            const auto* picked = image.GetImage(level, 0, 0);
            if (!picked) return std::nullopt;
            DirectX::ScratchImage plain;
            const DirectX::Image* rgba = picked;
            if (DirectX::IsCompressed(picked->format)) {
                if (FAILED(DirectX::Decompress(*picked, DXGI_FORMAT_R8G8B8A8_UNORM, plain))) return std::nullopt;
                rgba = plain.GetImage(0, 0, 0);
            } else if (picked->format != DXGI_FORMAT_R8G8B8A8_UNORM) {
                if (FAILED(DirectX::Convert(*picked, DXGI_FORMAT_R8G8B8A8_UNORM, DirectX::TEX_FILTER_DEFAULT, DirectX::TEX_THRESHOLD_DEFAULT, plain))) return std::nullopt;
                rgba = plain.GetImage(0, 0, 0);
            }
            if (!rgba || rgba->width == 0 || rgba->height == 0) return std::nullopt;
            Picture out{ rgba->width, rgba->height, {} };
            out.pixels.resize(rgba->width * rgba->height * 4);
            for (std::size_t y = 0; y < rgba->height; ++y) {
                std::memcpy(out.pixels.data() + y * rgba->width * 4, rgba->pixels + y * rgba->rowPitch, rgba->width * 4);
            }
            return out;
        }

        // Each file read once while the game runs (checks thread only): whether the game has it, why it can't be used,
        // its picture, and how many points an expression file moves.
        struct Known
        {
            bool                        there = false;
            std::string                 problem;
            std::optional<Picture>      picture;
            std::optional<std::int32_t> triPoints;
        };
        std::map<std::string, Known> g_files;

        const Known& FileOf(const std::string& a_path)
        {
            const auto key = Lower(a_path);
            if (const auto it = g_files.find(key); it != g_files.end()) return it->second;
            Known known;
            if (auto data = GameFile(a_path)) {
                known.there = true;
                if (key.ends_with(".dds")) {
                    known.problem = TextureProblem(*data);
                    if (known.problem.empty()) {
                        known.picture = Decode(*data);
                        if (!known.picture) known.problem = "it can't be read";
                    }
                } else if (key.ends_with(".tri")) {
                    if (data->size() >= 12 && std::memcmp(data->data(), "FRTRI", 5) == 0) {
                        std::int32_t points = 0;
                        std::memcpy(&points, data->data() + 8, 4);
                        known.triPoints = points;
                    } else {
                        known.problem = "it isn't an expression file the game reads (broken)";
                    }
                }
            }
            return g_files.emplace(key, std::move(known)).first->second;
        }

        float Distance(const RE::NiPoint3& a, const RE::NiPoint3& b)
        {
            return std::sqrt((a.x - b.x) * (a.x - b.x) + (a.y - b.y) * (a.y - b.y) + (a.z - b.z) * (a.z - b.z));
        }

        // The points on a shape's open edges (an edge of only one triangle): where it ends, and meets another piece or
        // nothing. Points at the same spot count as one (a mesh splits a point where its texture is cut).
        std::vector<std::uint32_t> Border(const Shape& a_shape)
        {
            std::map<std::array<long, 3>, std::uint32_t> same;
            std::vector<std::uint32_t>                   one(a_shape.points.size());
            for (std::uint32_t i = 0; i < a_shape.points.size(); ++i) {
                const auto&               p = a_shape.points[i];
                const std::array<long, 3> key{ std::lround(p.x * 1000), std::lround(p.y * 1000), std::lround(p.z * 1000) };
                one[i] = same.try_emplace(key, i).first->second;
            }
            std::map<std::pair<std::uint32_t, std::uint32_t>, int> edges;
            const auto add = [&](std::uint32_t a, std::uint32_t b) {
                a = one[a];
                b = one[b];
                if (a != b) ++edges[{ std::min(a, b), std::max(a, b) }];
            };
            for (const auto& t : a_shape.triangles) {
                add(t[0], t[1]);
                add(t[1], t[2]);
                add(t[2], t[0]);
            }
            std::set<std::uint32_t> border;
            for (const auto& [edge, count] : edges) {
                if (count == 1) {
                    border.insert(edge.first);
                    border.insert(edge.second);
                }
            }
            return { border.begin(), border.end() };
        }

        // Where shape a meets shape b: its points that sit on one of b's (each pair: a's point, b's point).
        std::vector<std::pair<std::uint32_t, std::uint32_t>> Meeting(const Shape& a, const Shape& b)
        {
            constexpr float Near = 0.05f;  // game units; meshes made to meet put their points on the same spots
            const auto      cell = [](const RE::NiPoint3& p) {
                return std::array<long, 3>{ static_cast<long>(std::floor(p.x / Near)), static_cast<long>(std::floor(p.y / Near)), static_cast<long>(std::floor(p.z / Near)) };
            };
            std::map<std::array<long, 3>, std::vector<std::uint32_t>> grid;
            for (std::uint32_t i = 0; i < b.points.size(); ++i) grid[cell(b.points[i])].push_back(i);
            std::vector<std::pair<std::uint32_t, std::uint32_t>> pairs;
            for (std::uint32_t i = 0; i < a.points.size(); ++i) {
                const auto c = cell(a.points[i]);
                long       best = -1;
                float      bestDistance = Near;
                for (long dx = -1; dx <= 1; ++dx) {
                    for (long dy = -1; dy <= 1; ++dy) {
                        for (long dz = -1; dz <= 1; ++dz) {
                            const auto it = grid.find({ c[0] + dx, c[1] + dy, c[2] + dz });
                            if (it == grid.end()) continue;
                            for (const auto j : it->second) {
                                if (const auto d = Distance(a.points[i], b.points[j]); d <= bestDistance) {
                                    best = static_cast<long>(j);
                                    bestDistance = d;
                                }
                            }
                        }
                    }
                }
                if (best >= 0) pairs.emplace_back(i, static_cast<std::uint32_t>(best));
            }
            return pairs;
        }

        std::array<double, 3> Average(const Picture& a_picture, const Shape& a_shape, const std::vector<std::uint32_t>& a_points)
        {
            std::array<double, 3> sum{};
            std::size_t           n = 0;
            for (const auto i : a_points) {
                if (i >= a_shape.places.size()) continue;
                const auto c = a_picture.At(a_shape.places[i].first, a_shape.places[i].second);
                for (int k = 0; k < 3; ++k) sum[k] += c[k];
                ++n;
            }
            if (n) {
                for (auto& c : sum) c /= static_cast<double>(n);
            }
            return sum;
        }

        std::string Where(const std::string& a, const std::string& b)
        {
            if (a == "head" || b == "head") return " at the neck";
            if (a == "hands" || b == "hands") return " at the wrists";
            if (a == "feet" || b == "feet") return " at the ankles";
            return "";
        }

        std::string Rgb(const std::array<double, 3>& a_colour)
        {
            return std::format("{}, {}, {}", std::lround(a_colour[0]), std::lround(a_colour[1]), std::lround(a_colour[2]));
        }

        double Apart(const std::array<double, 3>& a, const std::array<double, 3>& b)
        {
            return std::max({ std::abs(a[0] - b[0]), std::abs(a[1] - b[1]), std::abs(a[2] - b[2]) });
        }

        // How far apart (out of 255, in any of red, green, blue) two sides' colours can be before the join shows.
        constexpr double kApart = 8;
        // How far from another mesh's open edge an open edge counts as next to it (game units). Measured on real NPCs:
        // where pieces meet their edges touch; a body at the wrong weight leaves gaps up to 1; edges that aren't joins
        // are over 3 apart.
        constexpr float kNextTo = 3;
        constexpr float kTouch = 0.05f;

        std::string Broken(const std::string& a_path, const std::string& a_from, const std::string& a_why)
        {
            return std::format("a file NAM gives it can't be used by the game: {} from {}: {}", a_path, a_from, a_why);
        }

        // The face file's own resting shape of each part: what NAM gives, before anything in game reshapes it.
        std::map<std::string, std::vector<RE::NiPoint3>> FaceFileShapes(const std::string& a_faceMesh)
        {
            std::map<std::string, std::vector<RE::NiPoint3>> shapes;
            auto path = a_faceMesh;
            if (Lower(path).starts_with("meshes\\")) path = path.substr(7);
            RE::NiPointer<RE::NiNode> root;
            if (RE::BSModelDB::Demand(path.c_str(), root, RE::BSModelDB::DBTraits::ArgsType{}) != RE::BSResource::ErrorCode::kNone || !root) return shapes;
            std::function<void(RE::NiAVObject*)> walk = [&](RE::NiAVObject* a_object) {
                if (!a_object) return;
                if (auto* geometry = a_object->AsGeometry(); geometry && !a_object->name.empty()) {
                    for (std::uint16_t i = 0; i < geometry->GetExtraDataSize(); ++i) {
                        auto* resting = netimmerse_cast<RE::BSFaceGenBaseMorphExtraData*>(geometry->GetExtraDataAt(i));
                        if (resting && resting->vertexData) {
                            shapes[Lower(a_object->name.c_str())].assign(resting->vertexData, resting->vertexData + resting->modelVertexCount);
                            break;
                        }
                    }
                }
                if (auto* node = a_object->AsNode()) {
                    for (auto& child : node->GetChildren()) walk(child.get());
                }
            };
            walk(root.get());
            return shapes;
        }

        void Check(const Job& a_job, std::vector<std::string>& a_problems, std::vector<std::string>& a_drawn)
        {
            const auto add = [&](std::string a_line) {
                if (std::ranges::find(a_problems, a_line) == a_problems.end()) a_problems.push_back(std::move(a_line));
            };
            // Every texture and expression file NAM gives it: one the game can't use is drawn wrong (black, purple,
            // flat), and an expression file must move as many points as its face part has.
            for (const auto& file : a_job.files) {
                const auto& known = FileOf(file.path);
                if (!known.there) continue;  // no mod has it: named as missing by the other checks
                if (!known.problem.empty()) {
                    add(Broken(file.path, file.from, known.problem));
                } else if (known.triPoints && file.points && static_cast<std::uint32_t>(*known.triPoints) != file.points) {
                    add(Broken(file.path, file.from, std::format("it moves {} points, but its face part {} has {}, so the face goes wrong when it talks or blinks",
                        *known.triPoints, file.shape, file.points)));
                }
            }
            // Each face part's resting shape against the face file NAM gives: a part reshaped after NAM gave it (a sculpt,
            // a script, a face morph mod) is a face that looks wrong.
            if (!a_job.resting.empty() && !a_job.faceMesh.empty()) {
                const auto file = FaceFileShapes(a_job.faceMesh);
                for (const auto& part : a_job.resting) {
                    const auto it = file.find(part.shape);
                    if (it == file.end()) continue;
                    double moved = 0;
                    if (it->second.size() == part.points.size()) {
                        for (std::size_t i = 0; i < part.points.size(); ++i) moved += Distance(part.points[i], it->second[i]);
                        moved /= static_cast<double>(std::max<std::size_t>(1, part.points.size()));
                    }
                    a_drawn.push_back(std::format("resting shape of {}: {} points (NAM's face: {}), moved {:.4f}", part.shape, part.points.size(), it->second.size(), moved));
                    if (it->second.size() != part.points.size()) {
                        add(std::format("its {} {} has {} points in game, but the face NAM gives it has {}: something replaced its shape after NAM gave it",
                            part.kind, part.shape, part.points.size(), it->second.size()));
                    } else if (moved > 0.01) {
                        add(std::format("its {} {} is reshaped in game (its points moved about {:.3f} on average from the face NAM gives it): something reshaped its face after NAM gave it (a RaceMenu sculpt, a script or a face morph mod)",
                            part.kind, part.shape, moved));
                    }
                }
            }
            // Where two of its skin meshes' open edges are next to each other but neither side touches anything: a gap
            // the body shows through (a face made for another weight or race than its body, say).
            {
                struct Edge
                {
                    std::size_t  shape;
                    RE::NiPoint3 point;
                };
                std::vector<Edge> edges;
                for (std::size_t s = 0; s < a_job.shapes.size(); ++s) {
                    for (const auto i : Border(a_job.shapes[s])) edges.push_back({ s, a_job.shapes[s].points[i] });
                }
                const auto same = [&](std::size_t a, std::size_t b) { return a_job.shapes[a].part == a_job.shapes[b].part; };
                std::vector<std::size_t> loose;
                for (std::size_t i = 0; i < edges.size(); ++i) {
                    bool touches = false;
                    for (std::size_t j = 0; j < edges.size() && !touches; ++j) {
                        touches = !same(edges[j].shape, edges[i].shape) && Distance(edges[i].point, edges[j].point) < kTouch;
                    }
                    if (!touches) loose.push_back(i);
                }
                std::map<std::pair<std::string, std::string>, std::tuple<std::size_t, std::size_t, int, double>> gaps;
                for (const auto i : loose) {
                    double      best = 1e30;
                    std::size_t other = SIZE_MAX;
                    for (const auto j : loose) {
                        if (same(edges[j].shape, edges[i].shape)) continue;
                        if (const double d = Distance(edges[i].point, edges[j].point); d < best) {
                            best = d;
                            other = edges[j].shape;
                        }
                    }
                    if (other == SIZE_MAX || best >= kNextTo) continue;
                    auto a = edges[i].shape, b = other;
                    if (a_job.shapes[a].part > a_job.shapes[b].part) std::swap(a, b);
                    auto [it, added] = gaps.try_emplace({ a_job.shapes[a].part, a_job.shapes[b].part }, a, b, 0, 0.0);
                    ++std::get<2>(it->second);
                    std::get<3>(it->second) = std::max(std::get<3>(it->second), best);
                }
                for (const auto& [names, gap] : gaps) {
                    const auto& [ia, ib, points, widest] = gap;
                    const auto& a = a_job.shapes[ia];
                    const auto& b = a_job.shapes[ib];
                    add(std::format("seam: its {} and its {} don't meet{}: a gap up to {:.2f} wide along {} points ({} mesh {} from {}, {} mesh {} from {}, drawn at its weight {:g})",
                        a.part, b.part, Where(a.part, b.part), widest, points, a.part, a.mesh, a.meshFrom, b.part, b.mesh, b.meshFrom, a_job.weight));
                }
            }
            // Where they meet, the colours on each side must match, or the game draws a seam there.
            const auto picture = [&](const std::string& a_path, const std::string& a_from) -> const Picture* {
                if (a_path.empty()) return nullptr;
                const auto& known = FileOf(a_path);
                if (!known.there) return nullptr;  // no mod has it: named as missing
                if (!known.picture) {
                    add(Broken(a_path, a_from, known.problem.empty() ? "it can't be read" : known.problem));
                    return nullptr;
                }
                return &*known.picture;
            };
            for (std::size_t i = 0; i < a_job.shapes.size(); ++i) {
                for (std::size_t j = i + 1; j < a_job.shapes.size(); ++j) {
                    const auto& a = a_job.shapes[i];
                    const auto& b = a_job.shapes[j];
                    if (a.part == b.part) continue;
                    const auto meeting = Meeting(a, b);
                    if (meeting.size() < 8) continue;
                    std::vector<std::uint32_t> onA, onB;
                    for (const auto& [p, q] : meeting) {
                        onA.push_back(p);
                        onB.push_back(q);
                    }
                    const auto* pa = picture(a.skin, a.skinFrom);
                    const auto* pb = picture(b.skin, b.skinFrom);
                    if (pa && pb) {
                        const auto ca = Average(*pa, a, onA);
                        const auto cb = Average(*pb, b, onB);
                        if (Apart(ca, cb) >= kApart) {
                            add(std::format("seam: its {} and its {} don't match where they meet{}: {} skin {} from {} is {} there, {} skin {} from {} is {}",
                                a.part, b.part, Where(a.part, b.part), a.part, a.skin, a.skinFrom, Rgb(ca), b.part, b.skin, b.skinFrom, Rgb(cb)));
                        }
                    }
                    // The face tint laid on its head, where the head meets the body, against the skin tone painted on the body.
                    const Shape* head = a.part == "head" ? &a : b.part == "head" ? &b : nullptr;
                    if (head && a_job.tone && !head->tint.empty()) {
                        if (const auto* pt = picture(head->tint, head->tintFrom)) {
                            const auto                  ct = Average(*pt, *head, head == &a ? onA : onB);
                            const std::array<double, 3> tone{ static_cast<double>(a_job.tone->red), static_cast<double>(a_job.tone->green), static_cast<double>(a_job.tone->blue) };
                            if (Apart(ct, tone) >= kApart) {
                                add(std::format("seam: its face tint {} from {} is {} where its head meets its body at the neck, but the skin tone painted on its body is {}",
                                    head->tint, head->tintFrom, Rgb(ct), Rgb(tone)));
                            }
                        }
                    }
                }
            }
        }

        // One thread for every NPC's checks: the one nearest the player next, so whoever you stand by doesn't wait behind
        // everyone you walked past. All of them get their turn.
        std::mutex                            g_lock;
        std::condition_variable               g_wake;
        std::deque<std::pair<Job, Done>>      g_queue;
    }

    bool Read(RE::BSGeometry* a_shape, Shape& a_out)
    {
        if (!a_shape) return false;
        auto&                      data = a_shape->GetGeometryRuntimeData();
        RE::BSGraphics::VertexDesc desc = data.vertexDesc;
        const std::uint8_t*        raw = nullptr;
        std::uint32_t              count = 0;
        a_out.triangles.clear();
        auto* skin = data.skinInstance.get();
        auto* partition = skin ? skin->skinPartition.get() : nullptr;
        if (partition && partition->numPartitions > 0 && partition->partitions[0].buffData && partition->partitions[0].buffData->rawVertexData) {
            raw = partition->partitions[0].buffData->rawVertexData;
            desc = partition->partitions[0].buffData->vertexDesc;
            count = partition->vertexCount;
            for (std::uint32_t p = 0; p < partition->numPartitions; ++p) {
                const auto& part = partition->partitions[p];
                if (!part.triList) continue;
                for (std::uint32_t t = 0; t < part.triangles; ++t) {
                    a_out.triangles.push_back({ part.triList[t * 3], part.triList[t * 3 + 1], part.triList[t * 3 + 2] });
                }
            }
        } else if (data.rendererData && data.rendererData->rawVertexData && a_shape->AsTriShape()) {
            raw = data.rendererData->rawVertexData;
            desc = data.rendererData->vertexDesc;
            const auto& shape = a_shape->AsTriShape()->GetTrishapeRuntimeData();
            count = shape.vertexCount;
            if (data.rendererData->rawIndexData) {
                for (std::uint32_t t = 0; t < shape.triangleCount; ++t) {
                    const auto* index = data.rendererData->rawIndexData + t * 3;
                    a_out.triangles.push_back({ index[0], index[1], index[2] });
                }
            }
        }
        if (!raw || count == 0 || !desc.HasFlag(RE::BSGraphics::Vertex::VF_VERTEX)) return false;
        // The size of one point as the game stores it (its first 4 bits, in 4-byte steps).
        std::uint64_t bits;
        std::memcpy(&bits, &desc, sizeof bits);
        const auto stride = static_cast<std::uint32_t>(bits & 0xF) * 4;
        const auto position = desc.GetAttributeOffset(RE::BSGraphics::Vertex::VA_POSITION);
        // Whether a point's place is full precision, from the room the game gives it: GetSize() counts it as 16 bytes
        // (full), half precision takes 8. Not the full-precision flag: the game keeps a skinned body piece at full
        // precision while its flag still says half (as its mesh file does), and reading it as half gives nonsense.
        const bool full = stride >= desc.GetSize();
        const bool hasUv = desc.HasFlag(RE::BSGraphics::Vertex::VF_UV);
        const auto uv = desc.GetAttributeOffset(RE::BSGraphics::Vertex::VA_TEXCOORD0);
        // A head part's points move as it talks and blinks: the game keeps where they are now apart from the rest.
        const float* moving = nullptr;
        if (auto* dynamic = a_shape->AsDynamicTriShape()) {
            const auto& d = dynamic->GetDynamicTrishapeRuntimeData();
            if (d.dynamicData && d.dataSize >= count * 16) moving = static_cast<const float*>(d.dynamicData);
        }
        const auto half = [](const std::uint8_t* a_at) {
            std::uint16_t value;
            std::memcpy(&value, a_at, 2);
            return DirectX::PackedVector::XMConvertHalfToFloat(value);
        };
        a_out.points.resize(count);
        a_out.places.assign(count, { 0.0f, 0.0f });
        for (std::uint32_t i = 0; i < count; ++i) {
            const auto*  vertex = raw + static_cast<std::size_t>(i) * stride;
            RE::NiPoint3 p;
            if (moving) {
                p = { moving[i * 4], moving[i * 4 + 1], moving[i * 4 + 2] };
            } else if (full) {
                std::memcpy(&p, vertex + position, 12);
            } else {
                p = { half(vertex + position), half(vertex + position + 2), half(vertex + position + 4) };
            }
            a_out.points[i] = a_shape->local * p;
            if (hasUv) a_out.places[i] = { half(vertex + uv), half(vertex + uv + 2) };
        }
        std::erase_if(a_out.triangles, [&](const auto& t) { return t[0] >= count || t[1] >= count || t[2] >= count; });
        return true;
    }

    std::string Problem(const std::string& a_path)
    {
        const auto path = Lower(a_path);
        const auto data = GameFile(path);
        if (!data) return {};
        return path.ends_with(".dds") ? TextureProblem(*data) : path.ends_with(".nif") ? MeshFile::Problem(*data) : std::string{};
    }

    void Run(Job a_job, Done a_done)
    {
        static std::once_flag started;
        std::call_once(started, [] {
            std::thread([] {
                for (;;) {
                    std::pair<Job, Done> next;
                    {
                        std::unique_lock held(g_lock);
                        g_wake.wait(held, [] { return !g_queue.empty(); });
                        auto nearest = g_queue.begin();
                        if (const auto* player = RE::PlayerCharacter::GetSingleton(); player && g_queue.size() > 1) {
                            const auto here = player->GetPosition();
                            nearest = std::ranges::min_element(g_queue, {}, [&](const auto& a_one) { return a_one.first.place.GetSquaredDistance(here); });
                        }
                        next = std::move(*nearest);
                        g_queue.erase(nearest);
                    }
                    std::vector<std::string> problems, drawn;
                    try {
                        Check(next.first, problems, drawn);
                    } catch (const std::exception& e) {
                        SKSE::log::error("NAM's checks of an NPC failed: {}", e.what());
                    }
                    SKSE::GetTaskInterface()->AddTask([done = std::move(next.second), problems = std::move(problems), drawn = std::move(drawn)]() mutable {
                        done(std::move(problems), std::move(drawn));
                    });
                }
            }).detach();
        });
        {
            std::scoped_lock held(g_lock);
            g_queue.emplace_back(std::move(a_job), std::move(a_done));
        }
        g_wake.notify_one();
    }
}
