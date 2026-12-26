#include "PCH.h"

#include "Picks/KidBodies.h"
#include "Log/Hooks.h"
#include "Log/Record.h"
#include "Picks/SkinEdges.h"

#include <array>
#include <atomic>
#include <bit>
#include <chrono>
#include <detours/detours.h>
#include <mutex>
#include <shared_mutex>

namespace NAM::KidBodies
{
    namespace
    {
        // Body piece -> its skin texture for each sex. The hook runs on the game's loading threads too.
        std::unordered_map<const RE::TESObjectARMA*, std::array<RE::BGSTextureSet*, 2>> g_pieces;
        std::shared_mutex                                                               g_lock;
        std::unordered_set<const RE::BGSTextureSet*>                                    g_textures;  // those

        // Kid -> the pieces of the outfit its face was made for. Filled once, before any NPC is in the world.
        std::unordered_map<const RE::TESNPC*, std::vector<RE::TESObjectARMA*>> g_kids;
        std::atomic<bool>                                                      g_ready = false;

        // Where the skin in each mesh ends, read once each (null: a mesh NAM can't read).
        using Ends = std::shared_ptr<const SkinEdges::Mesh>;
        std::unordered_map<std::string, Ends> g_meshes;
        std::mutex                            g_meshLock;

        std::string MeshOf(const RE::TESObjectARMA* a_piece, RE::SEX a_sex)
        {
            const char* path = a_piece->bipedModels[a_sex].model.c_str();
            if ((!path || !*path) && a_sex == RE::SEXES::kFemale) path = a_piece->bipedModels[RE::SEXES::kMale].model.c_str();  // as the game does
            std::string mesh = path ? path : "";
            for (auto& c : mesh) c = c == '/' ? '\\' : static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
            if (mesh.empty()) return mesh;
            // One blended by weight is two meshes: every one is compared as its heavy one.
            if (mesh.ends_with("_0.nif")) mesh[mesh.size() - 5] = '1';
            return mesh.starts_with("meshes\\") ? mesh : "meshes\\" + mesh;
        }

        Ends Read(const std::string& a_mesh)
        {
            if (a_mesh.empty()) return nullptr;
            {
                const std::scoped_lock lock(g_meshLock);
                if (const auto it = g_meshes.find(a_mesh); it != g_meshes.end()) return it->second;
            }
            Ends ends;
            if (RE::BSResourceNiBinaryStream stream(a_mesh); stream.good() && stream.stream) {
                std::vector<std::uint8_t> bytes(stream.stream->totalSize);
                if (stream.read(reinterpret_cast<char*>(bytes.data()), static_cast<std::uint32_t>(bytes.size()))) {
                    if (auto mesh = SkinEdges::Read(bytes)) ends = std::make_shared<const SkinEdges::Mesh>(std::move(*mesh));
                }
            }
            const std::scoped_lock lock(g_meshLock);
            return g_meshes.try_emplace(a_mesh, std::move(ends)).first->second;
        }

        enum class Meets
        {
            kUnknown,  // no skin, none near an end of the body, or a mesh NAM can't read
            kYes,
            kNo,
        };

        // Whether the skin in a piece meets a kid's body (its body, hands and feet), point on point.
        Meets MeetsBody(const RE::TESObjectARMA* a_piece, const RE::TESObjectARMO* a_body, RE::SEX a_sex)
        {
            static std::map<std::tuple<std::string, const RE::TESObjectARMO*, RE::SEX>, Meets> known;
            static std::mutex                                                                  lock;
            const auto                                                                         mesh = MeshOf(a_piece, a_sex);
            const std::tuple                                                                   key{ mesh, a_body, a_sex };
            {
                const std::scoped_lock held(lock);
                if (const auto it = known.find(key); it != known.end()) return it->second;
            }
            auto meets = Meets::kUnknown;
            if (const auto worn = Read(mesh); worn && !worn->ends.empty()) {
                constexpr float kSame = 0.1f, kNear = 4.0f;  // the game's units: a kid's wrist is about 4 wide
                constexpr int   kEnough = 3;
                int             same = 0, close = 0;
                std::vector<Ends> body;
                for (const auto* piece : a_body->armorAddons) {
                    if (auto part = piece ? Read(MeshOf(piece, a_sex)) : nullptr) body.push_back(std::move(part));
                }
                for (const auto& point : worn->ends) {
                    float distance = 1e9f;
                    for (const auto& part : body) distance = (std::min)(distance, SkinEdges::Distance(point, part->ends));
                    same += distance < kSame;
                    close += distance < kNear;
                }
                meets = same >= kEnough ? Meets::kYes : close >= kEnough ? Meets::kNo : Meets::kUnknown;
            }
            const std::scoped_lock held(lock);
            return known.try_emplace(key, meets).first->second;
        }

        std::uint32_t Slots(const RE::TESObjectARMA* a_piece) { return a_piece->bipedModelData.bipedObjectSlots.underlying(); }

        // The one of these pieces that goes where this one does: a shirt also takes the calves, as shoes do, so most of the
        // slots must be the same.
        template <class Pieces, class Usable>
        RE::TESObjectARMA* SamePlace(const Pieces& a_pieces, const RE::TESObjectARMA* a_piece, Usable&& a_usable)
        {
            RE::TESObjectARMA* best = nullptr;
            int                most = 0;
            for (auto* other : a_pieces) {
                if (!other) continue;
                const int both = std::popcount(Slots(other) & Slots(a_piece));
                if (both > most && both * 2 > (std::min)(std::popcount(Slots(other)), std::popcount(Slots(a_piece))) && a_usable(other)) {
                    best = other;
                    most = both;
                }
            }
            return best;
        }

        struct Kid
        {
            RE::TESNPC*                                   listed = nullptr;  // the picked one
            RE::TESObjectARMO*                            body = nullptr;
            const std::vector<RE::TESObjectARMA*>* outfit = nullptr;
        };

        Kid KidOf(const RE::BipedAnim* a_body)
        {
            if (!g_ready.load(std::memory_order_acquire)) return {};
            const auto  ref = a_body->actorRef.get();
            auto*       base = ref ? ref->GetBaseObject() : nullptr;
            auto*       npc = base ? base->As<RE::TESNPC>() : nullptr;
            const auto* self = npc;
            // One the game spawned (a copy made while it runs) is the NPC whose face it wears.
            for (int depth = 0; npc && depth < 16; ++depth) {
                if (const auto it = g_kids.find(npc); it != g_kids.end()) return { npc, self->skin ? self->skin : npc->skin, &it->second };
                npc = npc->faceNPC != npc ? npc->faceNPC : nullptr;
            }
            return {};
        }

        // Once for each kid and piece, on the main thread: the hook runs on others too.
        void Say(RE::TESNPC* a_kid, const RE::TESObjectARMO* a_armor, const RE::TESObjectARMA* a_piece, bool a_swapped)
        {
            static std::set<std::pair<const void*, const void*>> said;
            static std::mutex                                    lock;
            {
                const std::scoped_lock held(lock);
                if (!said.emplace(a_kid, a_piece).second) return;
            }
            SKSE::GetTaskInterface()->AddTask([a_kid, a_armor, a_swapped] {
                Record::Note(a_kid, a_swapped ? std::format("Wears {} ({:08X}), made for another kids' body: shown in the outfit its face was made for.", a_armor->GetName(), a_armor->GetFormID())
                                              : std::format("Wears {} ({:08X}), made for another kids' body, and the outfit its face was made for has nothing for that place: shown as it is.",
                                                    a_armor->GetName(), a_armor->GetFormID()));
            });
        }

        // A worn piece takes its slots on the body; the textures of what was there stay when it has none of its own.
        using PutOn = void (*)(RE::TESObjectARMA*, RE::TESObjectARMO*, RE::BSTSmartPointer<RE::BipedAnim>*, RE::SEX);
        PutOn g_putOn = nullptr;

        void HookPutOn(RE::TESObjectARMA* a_piece, RE::TESObjectARMO* a_armor, RE::BSTSmartPointer<RE::BipedAnim>* a_body, RE::SEX a_sex)
        {
            auto*      body = a_body ? a_body->get() : nullptr;
            const auto kid = body ? KidOf(body) : Kid{};
            if (!kid.body || !a_piece) {
                g_putOn(a_piece, a_armor, a_body, a_sex);
                return;
            }
            bool ours = false;
            {
                const std::shared_lock lock(g_lock);
                ours = g_pieces.contains(a_piece);
            }
            bool takesSkin = false;  // clothes that get the kid's own skin
            if (!ours && a_armor != kid.body) {
                auto meets = MeetsBody(a_piece, kid.body, a_sex);
                if (meets == Meets::kNo) {
                    auto* its = SamePlace(*kid.outfit, a_piece, [&](const auto* a_other) { return !MeshOf(a_other, a_sex).empty() && MeetsBody(a_other, kid.body, a_sex) != Meets::kNo; });
                    Say(kid.listed, a_armor, a_piece, its != nullptr);
                    if (its) {
                        a_piece = its;
                        meets = MeetsBody(a_piece, kid.body, a_sex);
                    }
                }
                if (meets == Meets::kYes) {
                    // The same kind of skin: lit by a model-space normal map, both or neither.
                    const auto             worn = Read(MeshOf(a_piece, a_sex));
                    const std::shared_lock lock(g_lock);
                    const auto             it = g_pieces.find(SamePlace(kid.body->armorAddons, a_piece, [](const auto*) { return true; }));
                    const auto*            skin = it != g_pieces.end() ? it->second[a_sex] : nullptr;
                    takesSkin = worn && skin && skin->flags.any(RE::BGSTextureSet::Flag::kHasModelSpaceNormalMap) == worn->modelSpace;
                }
            }
            constexpr std::size_t kSlots = 32;  // the ones worn pieces take
            struct Had
            {
                RE::TESObjectARMA* piece = nullptr;
                RE::BGSTextureSet* texture = nullptr;
            };
            std::array<Had, kSlots> had;
            if (!takesSkin) {
                const std::shared_lock lock(g_lock);
                for (std::size_t i = 0; i < kSlots; ++i) {
                    auto& slot = body->objects[i];
                    if (slot.skinTexture && g_textures.contains(slot.skinTexture)) {
                        had[i] = { slot.addon, slot.skinTexture };
                        slot.skinTexture = nullptr;  // what goes on over it doesn't get it
                    }
                }
            }
            g_putOn(a_piece, a_armor, a_body, a_sex);
            const std::shared_lock lock(g_lock);
            for (std::size_t i = 0; i < kSlots; ++i) {
                auto& slot = body->objects[i];
                if (!slot.addon) {
                    continue;
                }
                if (slot.addon == had[i].piece && had[i].texture) {
                    slot.skinTexture = had[i].texture;  // it stayed on
                } else if (const auto it = g_pieces.find(slot.addon); it != g_pieces.end() && !slot.skinTexture) {
                    const auto* piece = slot.addon;
                    const bool  female = slot.part == &piece->bipedModels[1] || slot.part == &piece->bipedModel1stPersons[1];
                    slot.skinTexture = it->second[female ? 1 : 0];
                }
            }
        }
    }

    void Install()
    {
        g_putOn = reinterpret_cast<PutOn>(REL::Relocation<std::uintptr_t>{ RELOCATION_ID(17361, 17759) }.address());
        Hooks::Watch("the game's putting on of worn pieces", Hooks::Kind::kFunctionStart, reinterpret_cast<const void*>(g_putOn), reinterpret_cast<const void* const*>(&g_putOn));
        DetourTransactionBegin();
        DetourUpdateThread(GetCurrentThread());
        DetourAttach(reinterpret_cast<PVOID*>(&g_putOn), reinterpret_cast<PVOID>(&HookPutOn));
        const auto result = DetourTransactionCommit();
        SKSE::log::info("Kids' bodies hooked (result {}).", result);
    }

    void KeepToItself(RE::TESObjectARMA* a_piece)
    {
        const std::unique_lock lock(g_lock);
        g_pieces[a_piece] = { a_piece->skinTextures[0], a_piece->skinTextures[1] };
        g_textures.insert(a_piece->skinTextures[0]);
        g_textures.insert(a_piece->skinTextures[1]);
        // RaceMenu reads them from the piece itself, for clothes too.
        a_piece->skinTextures[0] = nullptr;
        a_piece->skinTextures[1] = nullptr;
    }

    void Set(const std::vector<Looks::Look>& a_looks)
    {
        const auto  start = std::chrono::steady_clock::now();
        std::size_t outfits = 0;
        for (const auto& look : a_looks) {
            auto* race = look.npc ? look.npc->race : nullptr;
            if (!race || !race->IsChildRace() || !look.npc->skin) {
                continue;
            }
            g_kids[look.npc] = look.outfit;
            outfits += !look.outfit.empty();
            // Its body and outfit are read now, not when it comes into view.
            const auto sex = look.npc->IsFemale() ? RE::SEXES::kFemale : RE::SEXES::kMale;
            for (const auto* piece : look.outfit) MeetsBody(piece, look.npc->skin, sex);
        }
        const auto took = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - start).count();
        SKSE::log::info("Kids with a picked face: {}, with the outfit it was made for: {} (read in {:.0f} ms).", g_kids.size(), outfits, took);
        if (!g_kids.empty()) g_ready.store(true, std::memory_order_release);
    }
}
