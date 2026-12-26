#include "PCH.h"

#include "Picks/Skeletons.h"
#include "Log/Hooks.h"

#include <atomic>
#include <detours/detours.h>

namespace NAM::Skeletons
{
    namespace
    {
        struct Own
        {
            RE::TESRace*  race;   // the race it goes with: turned into another (a beast, say), the NPC has that one's
            RE::TESModel* model;  // the game keeps pointers to it, so it's never freed
        };
        // Filled once, before any NPC is in the world. The hook runs on the game's loading threads too, and reads it only
        // after g_ready.
        std::unordered_map<const RE::TESNPC*, Own> g_own;
        std::atomic<bool>                          g_ready = false;

        // The model something in the world is made from: an NPC's is its race's skeleton for its sex.
        using ModelOf = RE::TESModel* (*)(RE::TESObjectREFR*);
        ModelOf g_modelOf = nullptr;

        RE::TESModel* HookModelOf(RE::TESObjectREFR* a_ref)
        {
            auto* model = g_modelOf(a_ref);
            if (!model || !g_ready.load(std::memory_order_acquire)) {
                return model;
            }
            auto*       base = a_ref->GetBaseObject();
            const auto* npc = base && base->Is(RE::FormType::NPC) ? static_cast<RE::TESNPC*>(base) : nullptr;
            // One the game spawned (a copy made while it runs) has the skeleton of the NPC whose face it wears.
            for (int depth = 0; npc && depth < 16; ++depth) {
                if (const auto it = g_own.find(npc); it != g_own.end()) {
                    // Something else than its race's skeleton (this one in the world was given another model) stays.
                    const auto* race = static_cast<RE::TESNPC*>(base)->race;
                    return race == it->second.race && (model == &race->skeletonModels[0] || model == &race->skeletonModels[1]) ? it->second.model : model;
                }
                npc = npc->faceNPC != npc ? npc->faceNPC : nullptr;
            }
            return model;
        }

        // A model as a race has it, with another path.
        RE::TESModel* Make(const RE::TESModel& a_like, const std::string& a_path)
        {
            auto* model = RE::calloc<RE::TESModel>(1);
            std::memcpy(static_cast<void*>(model), &a_like, sizeof(void*));  // what kind of thing it is; the rest stays empty
            model->model = a_path;
            return model;
        }
    }

    void Install()
    {
        g_modelOf = reinterpret_cast<ModelOf>(REL::Relocation<std::uintptr_t>{ RELOCATION_ID(19322, 19749) }.address());
        Hooks::Watch("the game's model lookup", Hooks::Kind::kFunctionStart, reinterpret_cast<const void*>(g_modelOf), reinterpret_cast<const void* const*>(&g_modelOf));
        DetourTransactionBegin();
        DetourUpdateThread(GetCurrentThread());
        DetourAttach(reinterpret_cast<PVOID*>(&g_modelOf), reinterpret_cast<PVOID>(&HookModelOf));
        const auto result = DetourTransactionCommit();
        SKSE::log::info("Skeletons hooked (result {}).", result);
    }

    void Set(const std::vector<Looks::Look>& a_looks)
    {
        std::map<std::string, RE::TESModel*> models;  // one for each skeleton
        for (const auto& look : a_looks) {
            auto* race = look.npc ? look.npc->race : nullptr;
            if (look.skeleton.empty() || !race) {
                continue;
            }
            const auto& its = race->skeletonModels[look.npc->IsFemale() ? 1 : 0];
            if (const char* path = its.model.c_str(); path && _stricmp(path, look.skeleton.c_str()) == 0) {
                continue;  // its race has that one
            }
            auto*& model = models[look.skeleton];
            if (!model) model = Make(its, look.skeleton);
            g_own[look.npc] = { race, model };
        }
        SKSE::log::info("Kids with the skeleton their face was made with, instead of their race's: {}.", g_own.size());
        if (!g_own.empty()) g_ready.store(true, std::memory_order_release);
    }
}
