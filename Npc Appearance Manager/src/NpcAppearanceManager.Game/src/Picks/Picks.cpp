#include "PCH.h"

#include "Picks/Picks.h"
#include "Log/Record.h"
#include "Log/Checks.h"
#include "Log/FaceParts.h"
#include "Log/Hooks.h"
#include "Log/Watch.h"

#include "Files/PatchFiles.h"
#include "Files/Redirect.h"
#include "Picks/Forms.h"
#include "Picks/List.h"
#include "Picks/Looks.h"
#include "Picks/KidBodies.h"
#include "Picks/Skeletons.h"
#include "Picks/Voices.h"

#include <condition_variable>
#include <deque>
#include <fstream>
#include <map>
#include <set>

namespace NAM::Picks
{
    namespace
    {
        // Read once when the game has loaded its plugins; the main thread only uses them afterwards.
        std::vector<Looks::Look>                               g_looks;
        std::unordered_map<RE::TESNPC*, const Looks::Look*> g_byNpc;

        // The look NAM gives an NPC in the world: its own, or, for one the game spawned from a list (a bandit, a Dawnguard:
        // a copy made while the game runs, or an NPC drawn with its template's face), the look of the NPC whose face it wears.
        const Looks::Look* LookFor(const RE::Actor* a_actor)
        {
            auto* npc = a_actor ? const_cast<RE::Actor*>(a_actor)->GetActorBase() : nullptr;
            if (const auto own = npc ? g_byNpc.find(npc) : g_byNpc.end(); own != g_byNpc.end()) {
                return own->second;
            }
            for (int depth = 0; npc && depth < 16; ++depth) {
                auto* wears = npc->faceNPC;
                if (!wears || wears == npc) break;
                npc = wears;
                if (const auto found = g_byNpc.find(npc); found != g_byNpc.end()) {
                    const auto& look = *found->second;
                    return look.setHeadParts || !look.faceMesh.empty() ? &look : nullptr;  // a rename alone isn't a face
                }
            }
            return nullptr;
        }

        // A picked NPC's record that no longer has what NAM gave it, in NAM.log: when (a save loaded, it came into view,
        // right after NAM gave it) and which values. Each different finding once per game start.
        void LogChanged(const Looks::Look& a_look, std::string_view a_when)
        {
            const Record::Scope working(a_look.npc);
            const auto changed = Looks::Changed(a_look);
            if (changed.empty()) {
                return;
            }
            std::string list;
            for (const auto& item : changed) list += (list.empty() ? "" : "; ") + item;
            static std::unordered_set<std::string> logged;
            const auto line = std::format("{} ({:08X}) {}: its record had {}. Something changed it after NAM gave its look",
                a_look.npc->GetName(), a_look.npc->GetFormID(), a_when, list);
            if (logged.insert(line).second) {
                SKSE::log::warn("{}.", line);
            }

            for (const auto& item : changed) {
                Watch::Unnamed(a_look.npc, item);
            }
        }

        // a_when: what just happened, for NAM.log when a record lost what NAM gave it (nothing the first time: the records
        // are still the plugins').
        void ApplyAll(std::string_view a_when = {})
        {
            for (const auto& look : g_looks) {
                if (!a_when.empty()) LogChanged(look, a_when);
                Looks::Apply(look, a_when.empty());
            }
        }

        // The body an NPC wears: its skin, and for each piece whether it covers the NPC's race and has a model for its sex.
        void LogBody(RE::Actor* a_actor)
        {
            const auto* base = a_actor->GetActorBase();
            auto*       race = a_actor->GetRace();
            const auto* skin = a_actor->GetSkin();
            if (!base || !skin) {
                SKSE::log::info("{:08X}: no skin.", base ? base->GetFormID() : 0);
                return;
            }
            const auto sex = base->IsFemale() ? RE::SEX::kFemale : RE::SEX::kMale;
            std::string pieces;
            for (auto* arma : skin->armorAddons) {
                if (!arma) {
                    continue;
                }
                const auto* model = arma->bipedModels[sex].GetModel();
                pieces += std::format(" [{:08X} race {} model {}]", arma->GetFormID(), Looks::Fits(arma, race) ? "ok" : "NO", model && *model ? "yes" : "NO");
            }
            SKSE::log::info("{:08X}: wears skin {:08X} (race {:08X}, base race {:08X}, opposite-gender animations {}):{}", base->GetFormID(),
                skin->GetFormID(), race ? race->GetFormID() : 0, base->race ? base->race->GetFormID() : 0,
                base->UsesOppositeGenderAnims() ? "on" : "off", pieces);
        }

        // An NPC the pick made the other sex gets its whole 3D rebuilt (body, skeleton, animations); the others a redraw.
        void Redraw(RE::Actor* a_actor)
        {
            if (!a_actor || !a_actor->Get3D()) {
                return;
            }
            const auto* look = LookFor(a_actor);
            if (!look || !look->sexChanged) {
                a_actor->Update3DModel();
                return;
            }
            const auto start = std::chrono::steady_clock::now();
            a_actor->DoReset3D(true);
            const auto took = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - start).count();
            const auto* base = a_actor->GetActorBase();
            // Once per NPC, not each time it comes into view (main thread only).
            static std::unordered_set<RE::FormID> logged;
            if (logged.insert(base->GetFormID()).second) {
                SKSE::log::info("{:08X} changed sex: rebuilt in {:.2f} ms ({}).", base->GetFormID(), took, base->IsFemale() ? "female" : "male");
                LogBody(a_actor);
            }
        }

        // How many frames NAM waits for an NPC coming into view to be drawn, to paint it.
        constexpr int kMaxPaintWaits = 60;

        bool CallNiOverride(std::string_view a_function, RE::BSScript::IFunctionArguments* a_args,
            RE::BSTSmartPointer<RE::BSScript::IStackCallbackFunctor> a_callback = {})
        {
            std::unique_ptr<RE::BSScript::IFunctionArguments> args{ a_args };
            auto* vm = RE::BSScript::Internal::VirtualMachine::GetSingleton();
            return vm && vm->DispatchStaticCall(RE::BSFixedString{ "NiOverride" }, RE::BSFixedString{ a_function }, args.get(), a_callback);
        }

        // An overlay a Recast entry NAM left out painted in an earlier game (RaceMenu keeps it in the save): cleared from
        // the slot when the slot still holds that texture, so another mod's or your own paint there stays.
        class ClearIfStill : public RE::BSScript::IStackCallbackFunctor
        {
        public:
            ClearIfStill(RE::ActorHandle a_actor, bool a_female, std::string a_node, std::string a_texture) :
                _actor(a_actor), _female(a_female), _node(std::move(a_node)), _texture(std::move(a_texture)) {}

            void operator()(RE::BSScript::Variable a_result) override
            {
                if (!a_result.IsString() || _stricmp(std::string(a_result.GetString()).c_str(), _texture.c_str()) != 0) {
                    return;
                }
                SKSE::GetTaskInterface()->AddTask([actor = _actor, female = _female, node = _node] {
                    auto shown = actor.get();
                    if (!shown) {
                        return;
                    }
                    auto* ref = static_cast<RE::TESObjectREFR*>(shown.get());
                    const Record::Scope working(shown->GetActorBase());
                    CallNiOverride("RemoveAllNodeNameOverrides"sv, RE::MakeFunctionArguments(static_cast<RE::TESObjectREFR*>(ref), bool{ female }, RE::BSFixedString{ node }));
                    CallNiOverride("ApplyNodeOverrides"sv, RE::MakeFunctionArguments(static_cast<RE::TESObjectREFR*>(ref)));
                    SKSE::log::info("{}: cleared {} a Recast mod painted in an earlier game.", shown->GetName(), node);
                });
            }

            void SetObject(const RE::BSTSmartPointer<RE::BSScript::Object>&) override {}

        private:
            RE::ActorHandle _actor;
            bool            _female;
            std::string     _node;
            std::string     _texture;
        };

        // NPCs whose left-out Recast overlays were checked since the last game was loaded (main thread only).
        std::unordered_set<RE::FormID> g_leftOutChecked;
        // Overlay slots NAM painted on NPCs before (by NPC form ID), kept in its saved-files folder: RaceMenu keeps paint in
        // each save, so a face no longer picked still has it there until NAM clears it. Main thread only after loading.
        std::unordered_map<RE::FormID, std::set<std::string>> g_paintedBefore;
        std::unordered_map<RE::FormID, std::set<std::string>> g_staleOverlays;

        std::filesystem::path PaintedFile() { return SavedFolder() / "Painted overlays.txt"; }

        void WritePainted()
        {
            std::ofstream out(PaintedFile(), std::ios::trunc);
            for (const auto& look : g_looks) {
                for (const auto& layer : look.paintOverlays) {
                    out << std::format("{:08X}|{}\n", look.npc->GetFormID(), layer.node);
                }
            }
            for (const auto& [id, slots] : g_staleOverlays) {
                for (const auto& slot : slots) {
                    out << std::format("{:08X}|{}\n", id, slot);
                }
            }
        }

        // What NAM painted last time and doesn't paint now: cleared when those NPCs come into view.
        void ReadPainted()
        {
            std::ifstream in(PaintedFile());
            std::string   line;
            while (std::getline(in, line)) {
                const auto bar = line.find('|');
                if (bar == std::string::npos) {
                    continue;
                }
                try {
                    g_paintedBefore[static_cast<RE::FormID>(std::stoul(line.substr(0, bar), nullptr, 16))].insert(line.substr(bar + 1));
                } catch (...) {
                    SKSE::log::warn("{}: line \"{}\" isn't one NAM writes: left out.", PaintedFile().filename().string(), line);
                }
            }
            for (const auto& [id, slots] : g_paintedBefore) {
                auto*                 npc = RE::TESForm::LookupByID<RE::TESNPC>(id);
                const auto            it = npc ? g_byNpc.find(npc) : g_byNpc.end();
                std::set<std::string> now;
                if (it != g_byNpc.end()) {
                    for (const auto& layer : it->second->paintOverlays) now.insert(layer.node);
                }
                for (const auto& slot : slots) {
                    if (!now.contains(slot)) g_staleOverlays[id].insert(slot);
                }
            }
            WritePainted();
        }

        // RaceMenu overlays for an NPC in view: the picked face's own painted (a Recast face's), and paint NAM gave a face no
        // longer picked cleared, both sexes' (the NPC's sex may have changed since). Paint needs the NPC drawn: NAM checks
        // each frame until it is, as Recast does.
        void Overlays(RE::ActorHandle a_handle, int a_wait = 1)
        {
            static const bool raceMenu = GetModuleHandleW(L"skee64.dll") != nullptr;
            if (!raceMenu) {
                return;
            }
            SKSE::GetTaskInterface()->AddTask([a_handle, a_wait] {
                auto        actor = a_handle.get();
                auto*       npc = actor ? actor->GetActorBase() : nullptr;
                const auto* given = LookFor(actor.get());
                const bool  picked = given && !given->paintOverlays.empty();
                const auto  leftOut = npc && !g_leftOutChecked.contains(npc->GetFormID()) ? Files::PatchFiles::LeftOutOverlays(npc->GetFormID()) : std::vector<Files::Trim::Overlay>{};
                if (!npc || (!picked && leftOut.empty() && !g_staleOverlays.contains(npc->GetFormID()))) {
                    return;
                }
                const Record::Scope working(npc);
                if (!actor->Get3D()) {
                    if (a_wait < kMaxPaintWaits) {
                        Overlays(a_handle, a_wait + 1);
                    }
                    return;
                }
                {
                    auto& shown = actor;
                    auto* base = npc;
                    if (!base) {
                        return;
                    }
                    const auto ref = [&] { return static_cast<RE::TESObjectREFR*>(shown.get()); };
                    const auto clear = [&](const std::string& a_slot) {
                        for (const bool female : { false, true }) {
                            CallNiOverride("RemoveAllNodeNameOverrides"sv, RE::MakeFunctionArguments(ref(), bool{ female }, RE::BSFixedString{ a_slot }));
                        }
                    };
                    if (const auto stale = g_staleOverlays.find(base->GetFormID()); stale != g_staleOverlays.end()) {
                        for (const auto& slot : stale->second) clear(slot);
                        SKSE::log::info("{}: cleared {} overlay slot(s) NAM painted with a face no longer picked.", shown->GetName(), stale->second.size());
                        g_staleOverlays.erase(stale);
                        WritePainted();
                    }
                    // Slots NAM paints itself get NAM's texture anyway; the others are checked.
                    if (!leftOut.empty()) {
                        g_leftOutChecked.insert(base->GetFormID());
                        std::set<std::string> painted;
                        if (given) {
                            for (const auto& layer : given->paintOverlays) painted.insert(layer.node);
                        }
                        for (const auto& overlay : leftOut) {
                            if (painted.contains(overlay.node)) continue;
                            for (const bool female : { false, true }) {
                                RE::BSTSmartPointer<RE::BSScript::IStackCallbackFunctor> check{ new ClearIfStill(a_handle, female, overlay.node, overlay.texture) };
                                CallNiOverride("GetNodeOverrideString"sv, RE::MakeFunctionArguments(ref(), bool{ female }, RE::BSFixedString{ overlay.node },
                                    std::int32_t{ 9 }, std::int32_t{ 0 }), check);
                            }
                        }
                    }
                    if (given) {
                        const auto& look = *given;
                        if (!look.paintOverlays.empty()) {
                            const bool female = base->IsFemale();
                            CallNiOverride("AddOverlays"sv, RE::MakeFunctionArguments(ref()));
                            for (const auto& layer : look.paintOverlays) {
                                clear(layer.node);
                                // Kept by RaceMenu (in the save, and on each redraw), as Recast paints them.
                                CallNiOverride("AddNodeOverrideString"sv, RE::MakeFunctionArguments(ref(), bool{ female }, RE::BSFixedString{ layer.node },
                                    std::int32_t{ 9 }, std::int32_t{ 0 }, RE::BSFixedString{ layer.texture }, bool{ true }));
                                if (layer.tint) {
                                    CallNiOverride("AddNodeOverrideInt"sv, RE::MakeFunctionArguments(ref(), bool{ female }, RE::BSFixedString{ layer.node },
                                        std::int32_t{ 7 }, std::int32_t{ -1 }, std::int32_t{ *layer.tint }, bool{ true }));
                                }
                                CallNiOverride("AddNodeOverrideFloat"sv, RE::MakeFunctionArguments(ref(), bool{ female }, RE::BSFixedString{ layer.node },
                                    std::int32_t{ 8 }, std::int32_t{ -1 }, float{ layer.alpha }, bool{ true }));
                            }
                            SKSE::log::info("{}: painted the picked face's {} overlay(s).", shown->GetName(), look.paintOverlays.size());
                        }
                    }
                    CallNiOverride("ApplyNodeOverrides"sv, RE::MakeFunctionArguments(ref()));
                }
            });
        }

        // NPCs already in view keep the 3D they were drawn with until they're redrawn.
        void RedrawLoaded()
        {
            auto* lists = RE::ProcessLists::GetSingleton();
            if (!lists) {
                return;
            }
            for (const auto& handle : lists->highActorHandles) {
                auto actor = handle.get();
                if (actor && g_byNpc.contains(actor->GetActorBase())) {
                    Redraw(actor.get());
                }
                if (actor) {
                    Overlays(handle);
                }
            }
        }

        std::string LowerText(std::string a_text)
        {
            std::ranges::transform(a_text, a_text.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
            return a_text;
        }

        // The shapes drawn as the actor's head (its face node: head, hair, brows, eyes...), by name in lower case.
        std::map<std::string, RE::BSGeometry*> HeadShapes(RE::Actor* a_actor)
        {
            std::map<std::string, RE::BSGeometry*> shapes;
            std::function<void(RE::NiAVObject*)> walk = [&](RE::NiAVObject* a_object) {
                if (!a_object) {
                    return;
                }
                if (auto* geometry = a_object->AsGeometry(); geometry && !a_object->name.empty()) {
                    shapes.emplace(LowerText(a_object->name.c_str()), geometry);
                }
                if (auto* node = a_object->AsNode()) {
                    for (auto& child : node->GetChildren()) {
                        walk(child.get());
                    }
                }
            };
            walk(a_actor->GetFaceNodeSkinned());
            return shapes;
        }

        std::string WideToUtf8(const std::wstring& a_text)
        {
            if (a_text.empty()) return {};
            const int size = WideCharToMultiByte(CP_UTF8, 0, a_text.data(), static_cast<int>(a_text.size()), nullptr, 0, nullptr, nullptr);
            std::string out(static_cast<std::size_t>(size), '\0');
            WideCharToMultiByte(CP_UTF8, 0, a_text.data(), static_cast<int>(a_text.size()), out.data(), size, nullptr, nullptr);
            return out;
        }

        // Which mod a file on disk is in ("Serana - standalone COTR replacer"), from its path; the path when it's in none.
        std::string ModOfFile(std::wstring a_file)
        {
            if (const auto bar = a_file.find(L'|'); bar != std::wstring::npos) a_file.resize(bar);
            std::string path = WideToUtf8(a_file);
            std::string lower = LowerText(path);
            if (const auto at = lower.find("\\mods\\"); at != std::string::npos) {
                const auto start = at + 6;
                return path.substr(start, path.find('\\', start) - start);
            }
            if (lower.find("\\data\\") != std::string::npos) return "Skyrim's Data folder";
            return path;
        }

        // In lower case: the game asks for the same file with different capitals at different times (Windows doesn't
        // care), and NAM.log would take each spelling for a change.
        std::string GamePath(std::string a_path, std::string_view a_folder)
        {
            std::ranges::transform(a_path, a_path.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
            if (a_path.starts_with("data\\")) a_path = a_path.substr(5);
            if (!a_path.starts_with(a_folder)) a_path = std::string(a_folder) + a_path;
            return a_path;
        }

        // Where the game gets a file it draws (Data-relative): from NAM (and which mod), a mod's loose file, the
        // game's archives, or nowhere. Main thread only.
        std::string Where(const std::string& a_gamePath)
        {
            static std::unordered_map<std::string, std::string> known;
            const auto key = LowerText(a_gamePath);
            if (const auto it = known.find(key); it != known.end()) return it->second;
            std::string where;
            if (const auto served = Files::Redirect::ServedFrom(a_gamePath); !served.empty() && Files::Redirect::WasServed(a_gamePath)) {
                const auto mod = Files::Redirect::ServedFromMod(a_gamePath);  // a mesh NAM changed is in NAM's own folder
                where = "NAM, from " + (mod.empty() ? ModOfFile(served) : mod);
            } else {
                const auto wide = L"Data\\" + std::wstring(a_gamePath.begin(), a_gamePath.end());
                const auto handle = CreateFileW(wide.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr);
                if (handle != INVALID_HANDLE_VALUE) {
                    wchar_t real[MAX_PATH * 2]{};
                    const auto size = GetFinalPathNameByHandleW(handle, real, static_cast<DWORD>(std::size(real)), FILE_NAME_NORMALIZED);
                    CloseHandle(handle);
                    where = size > 0 && size < std::size(real) ? ModOfFile(real) : "a loose file";
                } else if (RE::BSResourceNiBinaryStream stream(a_gamePath); stream.good()) {
                    where = "the game's archives";
                } else {
                    where = "nowhere: no mod or archive has it";
                }
            }
            return known.emplace(key, where).first->second;
        }

        // Every file a shape is drawn with (Data-relative), by what it's for.
        std::vector<std::pair<std::string, std::string>> FilesOf(RE::BSGeometry* a_shape)
        {
            std::vector<std::pair<std::string, std::string>> files;
            auto* lit = netimmerse_cast<RE::BSLightingShaderProperty*>(a_shape->GetGeometryRuntimeData().shaderProperty.get());
            auto* material = lit ? static_cast<RE::BSLightingShaderMaterialBase*>(lit->material) : nullptr;
            if (!material) {
                return files;
            }
            static constexpr std::array<const char*, 8> kSlots{ "colour", "normal", "skin/environment mask", "glow/detail", "height", "environment", "tint/inner layer", "specular/back light" };
            std::set<std::string> seen;
            const auto add = [&](const char* a_for, const char* a_path) {
                if (!a_path || !*a_path) return;
                auto path = GamePath(a_path, "textures\\");
                if (seen.insert(LowerText(path)).second) files.emplace_back(a_for, std::move(path));
            };
            if (material->textureSet) {
                for (std::size_t i = 0; i < kSlots.size(); ++i) add(kSlots[i], material->textureSet->GetTexturePath(static_cast<RE::BSTextureSet::Texture>(i)));
            }
            if (material->GetFeature() == RE::BSShaderMaterial::Feature::kFaceGen) {
                auto* face = static_cast<RE::BSLightingShaderMaterialFacegen*>(material);
                if (face->tintTexture) add("face tint", face->tintTexture->name.c_str());
                if (face->detailTexture) add("face detail", face->detailTexture->name.c_str());
                if (face->subsurfaceTexture) add("face subsurface", face->subsurfaceTexture->name.c_str());
            }
            return files;
        }

        // How a shape is drawn besides its files: hidden or shown, the colour the game paints on it (hair colour on hair,
        // skin tone on a head or body), and how see-through it is.
        std::string LookOf(RE::BSGeometry* a_shape)
        {
            std::string text = a_shape->GetFlags().any(RE::NiAVObject::Flag::kHidden) ? "hidden" : "shown";
            auto* lit = netimmerse_cast<RE::BSLightingShaderProperty*>(a_shape->GetGeometryRuntimeData().shaderProperty.get());
            auto* material = lit ? static_cast<RE::BSLightingShaderMaterialBase*>(lit->material) : nullptr;
            if (!material) {
                return text;
            }
            const auto rgb = [](const RE::NiColor& c) { return std::format("{}, {}, {}", std::lround(c.red * 255), std::lround(c.green * 255), std::lround(c.blue * 255)); };
            if (material->GetFeature() == RE::BSShaderMaterial::Feature::kHairTint) {
                text += "; painted hair colour " + rgb(static_cast<RE::BSLightingShaderMaterialHairTint*>(material)->tintColor);
            } else if (material->GetFeature() == RE::BSShaderMaterial::Feature::kFaceGenRGBTint) {
                text += "; painted skin tone " + rgb(static_cast<RE::BSLightingShaderMaterialFacegenTint*>(material)->tintColor);
            }
            if (material->materialAlpha < 0.999f) text += std::format("; see-through {:.0f}%", (1.0f - material->materialAlpha) * 100.0f);
            return text;
        }

        // RaceMenu's body morphs on an actor (body sliders set by scripts or RaceMenu), written to NAM.log once per change.
        struct Morphs
        {
            std::recursive_mutex               lock;  // a callback may come back on the thread that asked
            std::string                        who;
            std::size_t                        waiting = 0;
            std::map<std::string, float>       values;
        };

        // Called with the lock held once nothing is waiting any more: the list, once per change.
        void WriteMorphs(Morphs& a_morphs)
        {
            std::vector<std::string> lines;
            for (const auto& [name, value] : a_morphs.values) {
                if (value != 0.0f) lines.push_back(std::format("{} {:.2f}", name, value));
            }
            static std::mutex                                   writtenLock;
            static std::unordered_map<std::string, std::string> written;  // this game: once per change
            std::string all = "|";  // never empty, so "none" is written too
            for (const auto& line : lines) all += line + "\n";
            std::scoped_lock w(writtenLock);
            if (auto& last = written[a_morphs.who]; last != all) {
                last = all;
                Record::Group(std::format("In game, {} body morphs (RaceMenu)", a_morphs.who), lines.empty() ? std::vector<std::string>{ "none" } : lines);
            }
        }

        // One morph's value from one mod (RaceMenu keeps each mod's part of a morph under its own key).
        class MorphValue : public RE::BSScript::IStackCallbackFunctor
        {
        public:
            MorphValue(std::shared_ptr<Morphs> a_morphs, std::string a_name) : _morphs(std::move(a_morphs)), _name(std::move(a_name)) {}
            void operator()(RE::BSScript::Variable a_result) override
            {
                std::scoped_lock held(_morphs->lock);
                if (a_result.IsFloat()) _morphs->values[_name] = a_result.GetFloat();
                if (--_morphs->waiting == 0) WriteMorphs(*_morphs);
            }
            void SetObject(const RE::BSTSmartPointer<RE::BSScript::Object>&) override {}

        private:
            std::shared_ptr<Morphs> _morphs;
            std::string             _name;
        };

        std::vector<std::string> Strings(const RE::BSScript::Variable& a_result)
        {
            std::vector<std::string> out;
            if (a_result.IsLiteralArray()) {
                if (const auto array = a_result.GetArray()) {
                    for (std::uint32_t i = 0; i < array->size(); ++i) {
                        if ((*array)[i].IsString()) out.emplace_back((*array)[i].GetString());
                    }
                }
            }
            return out;
        }

        // The mods (keys) that set one morph: each one's value is asked for.
        class MorphKeys : public RE::BSScript::IStackCallbackFunctor
        {
        public:
            MorphKeys(RE::ActorHandle a_actor, std::shared_ptr<Morphs> a_morphs, std::string a_name) : _actor(a_actor), _morphs(std::move(a_morphs)), _name(std::move(a_name)) {}
            void operator()(RE::BSScript::Variable a_result) override;
            void SetObject(const RE::BSTSmartPointer<RE::BSScript::Object>&) override {}

        private:
            RE::ActorHandle         _actor;
            std::shared_ptr<Morphs> _morphs;
            std::string             _name;
        };

        class MorphNames : public RE::BSScript::IStackCallbackFunctor
        {
        public:
            MorphNames(RE::ActorHandle a_actor, std::string a_who) : _actor(a_actor), _who(std::move(a_who)) {}
            void operator()(RE::BSScript::Variable a_result) override;
            void SetObject(const RE::BSTSmartPointer<RE::BSScript::Object>&) override {}

        private:
            RE::ActorHandle _actor;
            std::string     _who;
        };

        // Everything drawn on the actor (head, body, what it wears): shape -> geometry.
        std::map<std::string, RE::BSGeometry*> AllShapes(RE::NiAVObject* a_root)
        {
            std::map<std::string, RE::BSGeometry*> shapes;
            std::function<void(RE::NiAVObject*)> walk = [&](RE::NiAVObject* a_object) {
                if (!a_object) return;
                if (auto* geometry = a_object->AsGeometry()) shapes.emplace(LowerText(a_object->name.empty() ? std::format("{}", static_cast<void*>(geometry)) : a_object->name.c_str()), geometry);
                if (auto* node = a_object->AsNode()) {
                    for (auto& child : node->GetChildren()) walk(child.get());
                }
            };
            walk(a_root);
            return shapes;
        }

        // A shape's colour texture when the game can't find it (it draws the shape purple then); empty when it's there.
        std::string MissingColourTexture(RE::BSGeometry* a_shape)
        {
            auto* lit = netimmerse_cast<RE::BSLightingShaderProperty*>(a_shape->GetGeometryRuntimeData().shaderProperty.get());
            auto* material = lit ? static_cast<RE::BSLightingShaderMaterialBase*>(lit->material) : nullptr;
            const char* texture = material && material->textureSet ? material->textureSet->GetTexturePath(RE::BSTextureSet::Texture::kDiffuse) : nullptr;
            if (!texture || !*texture) {
                return {};
            }
            std::string path = texture;
            if (_strnicmp(path.c_str(), "textures\\", 9) != 0) {
                path = "textures\\" + path;
            }
            static std::unordered_map<std::string, bool> there;  // main thread only
            auto [it, added] = there.try_emplace(LowerText(path), true);
            if (added) {
                RE::BSResourceNiBinaryStream stream(path);
                it->second = stream.good();
            }
            return it->second ? std::string{} : path;
        }

        // The textures an NPC is drawn with that no mod or archive has, and the parts of it that shows on: one problem for all.
        struct LostTextures
        {
            std::vector<std::string> purple, wrong, files;  // each in the order found, once
            bool                     onlyFace = true;

            void Add(const std::string& a_part, const std::string& a_path, bool a_colour)
            {
                const auto once = [](std::vector<std::string>& a_list, const std::string& a_text) {
                    if (std::ranges::none_of(a_list, [&](const auto& a_has) { return _stricmp(a_has.c_str(), a_text.c_str()) == 0; })) a_list.push_back(a_text);
                };
                once(a_colour ? purple : wrong, a_part);
                once(files, a_path.substr(a_path.find_last_of("\\/") + 1));
            }

            // a_face: the mod its face is from.
            std::string Say(const std::string& a_face) const
            {
                const auto list = FaceParts::List;
                auto rest = wrong;
                std::erase_if(rest, [&](const auto& a_part) { return std::ranges::find(purple, a_part) != purple.end(); });
                std::string seen;
                if (!purple.empty()) seen = std::format("its {} {} purple", list(purple), purple.size() == 1 ? "shows" : "show");
                if (!rest.empty()) seen += std::format("{}its {} {} a texture", seen.empty() ? "" : ", and ", list(rest), rest.size() == 1 ? "lacks" : "lack");
                std::string all;
                for (const auto& file : files) all += (all.empty() ? "" : ", ") + file;
                return std::format("{}. Cause: {} needs {} that no mod or archive has: {}", seen, !onlyFace ? "its look" : a_face.empty() ? "its face" : "its face from " + a_face,
                    files.size() == 1 ? "a texture" : "textures", all);
            }
        };

        // Head parts by editor ID in lower case.
        using PartNames = std::unordered_map<std::string, RE::BGSHeadPart*>;

        // The head part a shape is named after (shapes are named after their head parts): the NPC's own (a_own) first, as
        // many mods name theirs alike ("0Hair2", and the game's "FemaleMouthHumanoidDefault").
        RE::BGSHeadPart* HeadPartNamed(const PartNames& a_own, const std::string& a_shape)
        {
            if (const auto own = a_own.find(a_shape); own != a_own.end()) return own->second;
            static PartNames parts;  // main thread only
            if (parts.empty()) {
                if (auto* data = RE::TESDataHandler::GetSingleton()) {
                    for (auto* part : data->GetFormArray<RE::BGSHeadPart>()) {
                        if (part && !part->formEditorID.empty()) {
                            parts.emplace(LowerText(part->formEditorID.c_str()), part);
                        }
                    }
                }
            }
            const auto it = parts.find(a_shape);
            return it != parts.end() ? it->second : nullptr;
        }

        std::string KindOf(const RE::BGSHeadPart* a_part)
        {
            using Type = RE::BGSHeadPart::HeadPartType;
            if (!a_part) {
                return "part";
            }
            switch (a_part->type.get()) {
            case Type::kHair: return "hair";
            case Type::kEyebrows: return "brows";
            case Type::kEyes: return "eyes";
            case Type::kFace: return "head";
            case Type::kFacialHair: return "beard";
            case Type::kScar: return "scar";
            default: break;
            }
            // Mouths, lashes and hairlines are all of the game's kind for anything else: told apart by name.
            const auto name = LowerText(a_part->formEditorID.c_str());
            return name.find("mouth") != std::string::npos ? "mouth" : name.find("lash") != std::string::npos ? "lashes" : "head part";
        }

        std::string ShapeKind(const PartNames& a_own, const std::string& a_shape) { return KindOf(HeadPartNamed(a_own, a_shape)); }

        // The mod a record comes from, and the mod that changed it last when that's another one.
        std::string FromMod(const RE::TESForm* a_form)
        {
            const auto* first = a_form ? a_form->GetFile(0) : nullptr;
            const auto* last = a_form ? a_form->GetFile(-1) : nullptr;
            if (!first) {
                const auto plugin = a_form ? Forms::MadeFrom(Looks::OriginalOf(a_form)) : std::string{};
                if (Forms::IsCopy(Looks::OriginalOf(a_form))) return std::format("NAM's copy of the one from {}, for the picked NPCs only", plugin);
                return plugin.empty() ? "made while the game runs (in no plugin)" : std::format("made by NAM from {}, which is off", plugin);
            }
            if (last && last != first) {
                return std::format("from {}, changed last by {}", first->GetFilename(), last->GetFilename());
            }
            return std::format("from {}", first->GetFilename());
        }

        std::string NameOf(RE::TESForm* a_form)
        {
            const char* name = a_form->GetName();
            return std::format("\"{}\" ({:08X})", name && *name ? name : a_form->GetFormEditorID(), a_form->GetFormID());
        }

        // Whether any shape under an object is drawn.
        bool AnyShapeShown(RE::NiAVObject* a_object)
        {
            if (!a_object || a_object->GetAppCulled()) {
                return false;
            }
            if (a_object->AsGeometry()) {
                return true;
            }
            if (auto* node = a_object->AsNode()) {
                for (auto& child : node->GetChildren()) {
                    if (AnyShapeShown(child.get())) return true;
                }
            }
            return false;
        }

        // What the actor wears where hair goes (hats, hoods, helmets hide the hair), each with its mod, and whether it's
        // drawn: worn but not drawn is something the player can't see taking the hair away.
        std::vector<std::string> WornOnHair(RE::Actor* a_actor)
        {
            std::vector<std::string> worn;
            const auto& biped = a_actor->GetBiped(false);
            if (!biped) {
                return worn;
            }
            std::set<RE::TESForm*> seen;
            for (const auto slot : { RE::BIPED_OBJECT::kHead, RE::BIPED_OBJECT::kHair, RE::BIPED_OBJECT::kLongHair }) {
                auto& object = biped->objects[slot];
                if (!object.item || !seen.insert(object.item).second || !object.item->Is(RE::FormType::Armor)) {
                    continue;
                }
                worn.push_back(std::format("{} {}{}", NameOf(object.item), FromMod(object.item),
                    AnyShapeShown(object.partClone.get()) ? "" : ", which isn't drawn (nothing of it shows)"));
            }
            return worn;
        }

        // Whether the actor wears something the player sees where hair goes.
        bool WearsShownOnHair(RE::Actor* a_actor)
        {
            const auto& biped = a_actor->GetBiped(false);
            if (!biped) {
                return false;
            }
            for (const auto slot : { RE::BIPED_OBJECT::kHead, RE::BIPED_OBJECT::kHair, RE::BIPED_OBJECT::kLongHair }) {
                const auto& object = biped->objects[slot];
                if (object.item && object.item->Is(RE::FormType::Armor) && AnyShapeShown(object.partClone.get())) {
                    return true;
                }
            }
            return false;
        }

        std::string Join(const std::vector<std::string>& a_list, std::string_view a_between = ", ")
        {
            std::string text;
            for (const auto& item : a_list) text += (text.empty() ? "" : std::string(a_between)) + item;
            return text;
        }

        // Whose problem it is that the NPC hasn't the face NAM gives it, when nothing else explains it: whatever changed what
        // picks its face on its record after NAM, else NAM.
        std::string Whose(const Looks::Look& a_look)
        {
            auto changed = Looks::Changed(a_look);
            std::erase_if(changed, [](const std::string& a_what) {
                return std::ranges::none_of(std::initializer_list<const char*>{ "race ", "sex ", "head parts ", "drawn with the face", "looks from its template" },
                    [&](const char* a_of) { return a_what.starts_with(a_of); });
            });
            return changed.empty() ? "This is NAM's problem" : "Its record was changed after NAM gave it its look: it has " + Join(changed);
        }

        // A file NAM gives the game that the game got from somewhere else; empty when it's as the picks list has it. The list
        // is what the game uses, so it's the only word on where a file should come from.
        std::string NotAsGiven(const std::string& a_path, const std::string& a_where)
        {
            if (a_where.starts_with("NAM, from ") || !Files::Redirect::Gives(a_path)) return {};
            return std::format("from {}, but NAM gives the game that file ({}){}", a_where, Files::Redirect::Outcome(a_path),
                Files::Redirect::IsMissing(a_path) ? "" : ". This is NAM's problem");
        }

        // Why a shape of the face NAM gives isn't shown, the game having used its face file: the first step from the plugin to
        // the screen that went wrong. Only what was checked is said, never who may have done it.
        std::string WhyNotShown(RE::Actor* a_actor, const Looks::Look& a_look, const PartNames& a_own, const std::string& a_shape, bool a_hidden)
        {
            auto* npc = a_look.npc;
            if (!a_look.faceMesh.empty() && !Files::Redirect::WasServed(a_look.faceMesh)) {
                return "the game didn't load the face file NAM gives it. " + Whose(a_look);
            }
            const auto own = a_own.find(a_shape);
            auto*      expected = own != a_own.end() ? own->second : nullptr;
            if (expected) {
                bool has = false;
                std::vector<std::string> instead;
                for (std::int8_t i = 0; npc->headParts && i < npc->numHeadParts; ++i) {
                    auto* part = npc->headParts[i];
                    if (!part) continue;
                    if (part == expected) has = true;
                    else if (KindOf(part) == KindOf(expected) && std::ranges::none_of(a_own, [&](const auto& a_part) { return a_part.second == part; })) {
                        instead.push_back(std::format("{} {}", part->formEditorID.c_str(), FromMod(part)));
                    }
                }
                if (!has) {
                    return instead.empty() ? std::format("NAM gave it that {}, and it was taken off its record afterwards", KindOf(expected))
                                           : std::format("NAM gave it that {}, and its record was changed to {} afterwards", KindOf(expected), Join(instead));
                }
            }
            if (KindOf(HeadPartNamed(a_own, a_shape)) == "hair") {
                if (const auto worn = WornOnHair(a_actor); !worn.empty()) {
                    return "it wears on its hair " + Join(worn, " and ");
                }
            }
            if (!expected && a_look.setHeadParts) {
                return "its face file has it, but the plugin its face goes with doesn't give it that part";
            }
            return a_hidden ? "the game drew it from the face file, and it was hidden on the drawn head afterwards (its record wasn't changed)"
                            : "the game loaded the face file that has it, and it was taken off the drawn head afterwards (its record wasn't changed)";
        }

        // Adds to a problem said once for every part it's true of.
        using Grouped = std::vector<std::pair<std::string, std::vector<std::string>>>;
        void Add(Grouped& a_groups, const std::string& a_cause, std::string a_part)
        {
            const auto it = std::ranges::find(a_groups, a_cause, &std::pair<std::string, std::vector<std::string>>::first);
            if (it != a_groups.end()) it->second.push_back(std::move(a_part));
            else a_groups.push_back({ a_cause, { std::move(a_part) } });
        }

        // Why the NPC has head parts its face file wasn't made with: where each came from, its plugin or its race. (One another
        // mod put on its record is told from what NAM gives it: see WhyNotShown.)
        std::string WhyNotInFile(const Looks::Look& a_look, const PartNames& a_own, const std::set<std::string>& a_inFile, const std::vector<RE::BGSHeadPart*>& a_notInFile)
        {
            const auto raceParts = Looks::FromRace(a_look);
            // The face file's own parts the NPC isn't given, by kind.
            std::vector<std::string> made;
            std::set<std::string>    kinds;  // every kind the file has
            for (const auto& shape : a_inFile) {
                const auto kind = ShapeKind(a_own, shape);
                kinds.insert(kind);
                if (!a_own.contains(shape)) made.push_back(std::format("{} {}", kind, shape));
            }
            // The parts attached to another (a hairline) are named only when nothing else doesn't match.
            const bool onlyAttached = std::ranges::all_of(a_notInFile, [](auto* a_part) { return a_part->flags.any(RE::BGSHeadPart::Flag::kIsExtraPart); });
            std::vector<std::string> plugin, race, lacks;
            for (auto* part : a_notInFile) {
                if (part == a_look.raceMouth || (!onlyAttached && part->flags.any(RE::BGSHeadPart::Flag::kIsExtraPart))) continue;
                const auto kind = KindOf(part);
                const auto named = std::format("{} {} ({})", kind, part->formEditorID.c_str(), FromMod(part));
                if (std::ranges::find(raceParts, part) == raceParts.end()) plugin.push_back(named);
                else if (kinds.contains(kind)) race.push_back(named);
                else lacks.push_back(named);
            }
            const auto mod = Record::SaveFace(a_look.npc);
            const auto file = std::format("its face file{}", mod.empty() ? "" : " from " + mod);
            std::vector<std::string> causes;
            // The face mod has that part and NAM didn't give it, whatever the race has instead: NAM's to give.
            if (!race.empty()) {
                causes.push_back(std::format("NAM {}didn't give it all {} was made with ({}), so its race gave it {} instead. This is NAM's problem",
                    a_look.movedRace ? "put its face on another race and " : "", file, Join(made), Join(race)));
            }
            // The face mod's file hasn't that kind of part at all.
            if (!lacks.empty()) causes.push_back(std::format("its race gives it {}, and {} has none", Join(lacks), file));
            if (!plugin.empty()) causes.push_back(std::format("its plugin gives it {}, but {} was made with{}", Join(plugin), file, made.empty() ? "out it" : " " + Join(made)));
            return Join(causes, ". Also, ");
        }

        // The head the game made without the face file: it does that when the file lacks a part the NPC's plugin gives it, and
        // puts the head together from each part's own mesh. What didn't match, then what it's drawn without and why.
        void CheckMadeFromParts(const Looks::Look& a_look, const PartNames& a_own, const std::set<std::string>& a_inFile,
            const std::map<std::string, RE::BSGeometry*>& a_drawn, const std::vector<RE::BGSHeadPart*>& a_given,
            const std::vector<RE::BGSHeadPart*>& a_notInFile, bool a_hairCovered, std::vector<std::string>& a_problems)
        {
            std::string why;
            for (const auto& decided : Record::SaveDecisions(a_look.npc)) {
                static constexpr std::string_view kSaid = "face file and plugin don't match: ";
                if (why.empty() && decided.starts_with(kSaid)) why = decided.substr(kSaid.size());
            }
            if (why.empty()) {
                why = WhyNotInFile(a_look, a_own, a_inFile, a_notInFile);
            }
            // Each part not drawn, by what's wrong with it.
            const auto  leftOut = Looks::LeftOut(a_look);
            Grouped     groups;
            for (auto* part : a_given) {
                const char* model = part->GetModel();
                if (!model || !*model || part->formEditorID.empty() || a_drawn.contains(LowerText(part->formEditorID.c_str()))) continue;
                if (a_hairCovered && part->type == RE::BGSHeadPart::HeadPartType::kHair) continue;  // what it wears covers it
                const auto mesh = GamePath(model, "meshes\\");
                const bool noMesh = Files::Redirect::ServedFrom(mesh).empty() && Where(mesh).starts_with("nowhere");
                const auto name = std::format("{} {}", KindOf(part), part->formEditorID.c_str());
                // Its race's own part NAM left out for this one: NAM's doing, said on its own.
                const auto own = std::ranges::find_if(leftOut, [&](auto* a_part) {
                    return a_part->type == RE::BGSHeadPart::HeadPartType::kMisc && KindOf(a_part) == KindOf(part) && !a_drawn.contains(LowerText(a_part->formEditorID.c_str()));
                });
                if (noMesh && own != leftOut.end()) {
                    a_problems.push_back(std::format("it's drawn without its {}. Cause: NAM gave it {} ({}), whose mesh {} no mod or archive has, and left out its race's own {} ({}). This is NAM's problem",
                        KindOf(part), part->formEditorID.c_str(), FromMod(part), mesh, (*own)->formEditorID.c_str(), FromMod(*own)));
                    continue;
                }
                Add(groups, noMesh ? "no mod or archive has their meshes" : "their meshes are there, but the game didn't draw them", noMesh ? std::format("{} ({})", name, mesh) : name);
            }
            std::string without;
            for (const auto& [cause, parts] : groups) without += std::format("{}{} ({})", without.empty() ? "" : "; ", Join(parts), cause);
            // What the player sees of it, first: every part of the picked face against what's drawn.
            const auto part = [&](const std::string& a_shape) {
                const auto* form = HeadPartNamed(a_own, a_shape);
                return FaceParts::Part{ a_shape, KindOf(form), form && form->flags.any(RE::BGSHeadPart::Flag::kIsExtraPart) };
            };
            std::vector<FaceParts::Part> face, shown;
            bool                         tinted = false;
            for (const auto& shape : a_inFile) face.push_back(part(shape));
            for (const auto& [shape, geometry] : a_drawn) {
                if (!AnyShapeShown(geometry)) continue;
                shown.push_back(part(shape));
                tinted = tinted || std::ranges::any_of(FilesOf(geometry), [](const auto& a_file) { return a_file.first == std::string("face tint"); });
            }
            auto seen = FaceParts::Wrong(face, shown, a_hairCovered);
            // The face tint gives a head its skin tone, as its body is painted with.
            if (!tinted && a_look.bodyTint && !seen.empty()) seen += ", and its head has no face tint, so its colour may not match its body's";
            a_problems.insert(a_problems.begin(), std::format("{}the game didn't use its face file, and made its head from separate parts instead. Cause: {}{}", seen.empty() ? "" : seen + ": ", why,
                !without.empty() ? ". Not drawn: " + without : seen.empty() ? ". Every part is drawn, but not as its face file has it" : ""));
        }

        void MorphNames::operator()(RE::BSScript::Variable a_result)
        {
            auto actor = _actor.get();
            const auto names = Strings(a_result);
            auto morphs = std::make_shared<Morphs>();
            morphs->who = _who;
            std::scoped_lock held(morphs->lock);
            if (!actor || names.empty()) {
                WriteMorphs(*morphs);
                return;
            }
            morphs->waiting = names.size();
            for (const auto& name : names) {
                CallNiOverride("GetMorphKeys"sv, RE::MakeFunctionArguments(static_cast<RE::TESObjectREFR*>(actor.get()), RE::BSFixedString{ name }),
                    RE::BSTSmartPointer<RE::BSScript::IStackCallbackFunctor>{ new MorphKeys(_actor, morphs, name) });
            }
        }

        void MorphKeys::operator()(RE::BSScript::Variable a_result)
        {
            auto actor = _actor.get();
            const auto keys = actor ? Strings(a_result) : std::vector<std::string>{};
            std::scoped_lock held(_morphs->lock);
            _morphs->waiting += keys.size();
            for (const auto& key : keys) {
                CallNiOverride("GetBodyMorph"sv, RE::MakeFunctionArguments(static_cast<RE::TESObjectREFR*>(actor.get()), RE::BSFixedString{ _name }, RE::BSFixedString{ key }),
                    RE::BSTSmartPointer<RE::BSScript::IStackCallbackFunctor>{ new MorphValue(_morphs, std::format("{} (from {})", _name, key)) });
            }
            if (--_morphs->waiting == 0) WriteMorphs(*_morphs);
        }

        // What a body slot is for, as modders call them (30 head ... 43 ears); others by number.
        std::string SlotName(int a_slot)
        {
            static constexpr std::array<const char*, 14> kNames{ "head", "hair", "body", "hands", "forearms", "amulet", "ring", "feet", "calves", "shield", "tail",
                "long hair", "circlet", "ears" };
            return a_slot >= 30 && a_slot < 44 ? kNames[a_slot - 30] : std::format("slot {} piece", a_slot);
        }

        // "meshes\actors\character\character assets\femalebody_1.nif" -> "...femalebody.nif": the game draws a body piece
        // from both weights (_0 thin, _1 heavy), a record names one.
        std::string WithoutWeight(std::string a_mesh)
        {
            a_mesh = LowerText(a_mesh);
            if (a_mesh.size() > 6 && a_mesh.ends_with(".nif") && a_mesh[a_mesh.size() - 6] == '_' && (a_mesh[a_mesh.size() - 5] == '0' || a_mesh[a_mesh.size() - 5] == '1')) {
                a_mesh.erase(a_mesh.size() - 6, 2);
            }
            return a_mesh;
        }

        // Why a part of an NPC's body (its body, hands, feet...) isn't drawn: what the game needs to draw it, in order, and the
        // first of those that isn't there. a_drawn: what the game put in that slot (null when nothing).
        std::string WhyPartNotDrawn(RE::TESForm* a_skin, RE::TESRace* a_race, bool a_female, int a_slot, RE::NiAVObject* a_drawn)
        {
            const auto kind = SlotName(a_slot);
            auto*      skin = a_skin ? a_skin->As<RE::TESObjectARMO>() : nullptr;
            if (!skin) return "it has no body skin";
            if (a_drawn) return "the game made it, and it was hidden afterwards, while the game runs";
            const auto skinName = std::format("its body skin {} {}", NameOf(skin), FromMod(skin));
            bool        any = false;      // a piece for that slot, whoever it's made for
            bool        noModel = false;  // one made for its race, with no mesh for its sex
            std::string there, gone;      // the meshes of those made for its race
            for (auto* piece : skin->armorAddons) {
                if (!piece || (piece->bipedModelData.bipedObjectSlots.underlying() & (1u << (a_slot - 30))) == 0) continue;
                any = true;
                if (!Looks::Fits(piece, a_race)) continue;
                const char* model = piece->bipedModels[a_female ? RE::SEXES::kFemale : RE::SEXES::kMale].GetModel();
                if (!model || !*model) {
                    noModel = true;
                    continue;
                }
                const auto mesh = GamePath(model, "meshes\\");
                const auto where = Where(mesh);
                auto&      list = where.starts_with("nowhere") ? gone : there;
                list += std::format("{}{}{}", list.empty() ? "" : ", ", mesh, where.starts_with("nowhere") ? "" : std::format(" ({})", where));
            }
            if (!there.empty()) {
                return std::format("{} has it for its race, and its mesh is there ({}), but it isn't on the NPC: the game couldn't load that mesh, or something took it off while the game runs",
                    skinName, there);
            }
            if (!gone.empty()) return std::format("no mod or archive has its mesh {}, which {} uses", gone, skinName);
            if (noModel) return std::format("{} has no {} mesh for a {}", skinName, kind, a_female ? "woman" : "man");
            if (any) return std::format("{} has no {} made for its race {} {}", skinName, kind, a_race ? NameOf(a_race) : "(none)", a_race ? FromMod(a_race) : "");
            return std::format("{} has no {}", skinName, kind);
        }

        // Whether a form in game is the one Save names ("000E79:Mod.esp"): that plugin's, or the one NAM made from it
        // when its mod is off.
        bool IsSaved(const RE::TESForm* a_form, const std::string& a_saved)
        {
            if (!a_form || a_saved.empty()) return a_form == nullptr && a_saved.empty();
            a_form = Looks::OriginalOf(a_form);  // a piece NAM made to fit its race is the one Save planned
            if (Record::Same(Record::Key(a_form), a_saved)) return true;
            const auto colon = a_saved.find(':');
            return colon != std::string::npos && Forms::Lookup(std::format("0x{}~{}", a_saved.substr(0, colon), a_saved.substr(colon + 1))) == a_form;
        }

        // Every shape under an object.
        std::vector<RE::BSGeometry*> ShapesUnder(RE::NiAVObject* a_root)
        {
            std::vector<RE::BSGeometry*> shapes;
            std::function<void(RE::NiAVObject*)> walk = [&](RE::NiAVObject* a_object) {
                if (!a_object) return;
                if (auto* geometry = a_object->AsGeometry()) shapes.push_back(geometry);
                if (auto* node = a_object->AsNode()) {
                    for (auto& child : node->GetChildren()) walk(child.get());
                }
            };
            walk(a_root);
            return shapes;
        }

        // Whether the game paints a shape with the NPC's skin (body skin, or the skin parts of what it wears).
        bool SkinPainted(RE::BSGeometry* a_shape)
        {
            auto* lit = netimmerse_cast<RE::BSLightingShaderProperty*>(a_shape->GetGeometryRuntimeData().shaderProperty.get());
            return lit && lit->material && lit->material->GetFeature() == RE::BSShaderMaterial::Feature::kFaceGenRGBTint;
        }

        // RaceMenu's overlay layers ("Body [Ovl0]", "Face [SOvl1]"): NAM's own overlays are checked on their own.
        bool IsOverlayLayer(const std::string& a_shape) { return a_shape.find("[ovl") != std::string::npos || a_shape.find("[sovl") != std::string::npos; }

        // Whether a picked NPC in view shows the face NAM gives it: the game loaded that face file, and the head drawn in game
        // is made of that face file's shapes (hair, brows, eyes, the head...). What differs is what the player sees: a shape
        // missing is a part the NPC shows without (no hair, say); shapes the face file doesn't have mean the head was made
        // some other way; a shape whose colour texture the game can't find is drawn purple. Each problem is logged once per NPC
        // (main thread only).
        void Check(RE::Actor* a_actor, const Looks::Look& a_look)
        {
            auto*       npc = a_look.npc;
            // The NPC in the world: itself, or a copy the game spawned, whose skin and weight are its own.
            const auto* self = a_actor->GetActorBase() ? a_actor->GetActorBase() : npc;
            const Record::Scope working(npc);
            const auto  who = std::format("{} ({:08X})", npc->GetName(), npc->GetFormID());
            std::vector<std::string> problems;
            // The ones something does to its body the same way it may do to every NPC (paints a piece one colour, gives a
            // piece its own texture): the problem -> what makes it the same one on another NPC, and the piece.
            std::map<std::string, std::pair<std::string, std::string>> shared;
            if (!a_look.faceMesh.empty() && !Files::Redirect::WasServed(a_look.faceMesh)) {
                problems.push_back(std::format("the game didn't load the face file NAM gives it ({}). {}", a_look.faceMesh, Whose(a_look)));
            }
            const auto drawn = HeadShapes(a_actor);
            // The head parts it has when it has all NAM gives it (its record's own when NAM gives none), by name.
            std::vector<RE::BGSHeadPart*> given;
            if (a_look.setHeadParts) {
                given = Looks::GivenParts(a_look);
            } else {
                for (std::int8_t i = 0; npc->headParts && i < npc->numHeadParts; ++i) {
                    if (npc->headParts[i]) given.push_back(npc->headParts[i]);
                }
            }
            PartNames own;
            for (auto* part : given) {
                if (!part->formEditorID.empty()) own.emplace(LowerText(part->formEditorID.c_str()), part);
            }
            bool madeFromParts = false;
            LostTextures lost;
            for (const auto& [shape, geometry] : drawn) {
                if (const auto texture = MissingColourTexture(geometry); !texture.empty()) {
                    lost.Add(ShapeKind(own, shape), texture, true);
                }
            }
            // Nothing of its head drawn (a missing head) is every part of it missing.
            if (!a_look.faceShapes.empty()) {
                std::set<std::string> expected;
                for (const auto& shape : a_look.faceShapes) {
                    expected.insert(LowerText(shape));
                }
                // Every part it's given must be in the face file: with one missing there, the game may not use the file at all.
                // It didn't when a part that isn't in the file is drawn, or when the head itself isn't.
                std::vector<RE::BGSHeadPart*> notInFile;
                bool noHead = false;
                for (auto* part : given) {
                    const char* model = part->GetModel();
                    if (!model || !*model || part->formEditorID.empty()) continue;
                    const auto name = LowerText(part->formEditorID.c_str());
                    if (!expected.contains(name)) notInFile.push_back(part);
                    if (part->type == RE::BGSHeadPart::HeadPartType::kFace && !drawn.contains(name)) noHead = true;
                }
                madeFromParts = !notInFile.empty() && (noHead || std::ranges::any_of(notInFile, [&](auto* a_part) { return drawn.contains(LowerText(a_part->formEditorID.c_str())); }));
                if (madeFromParts) {
                    CheckMadeFromParts(a_look, own, expected, drawn, given, notInFile, WearsShownOnHair(a_actor), problems);
                } else {
                    // Once for each cause, with every part it's true of.
                    Grouped missing, hidden;
                    for (const auto& shape : expected) {
                        const auto kind = ShapeKind(own, shape);
                        if (kind == "hair" && WearsShownOnHair(a_actor)) {
                            continue;  // a hat, hood or helmet the player sees covers it: nothing wrong
                        }
                        const auto found = drawn.find(shape);
                        if (found == drawn.end()) Add(missing, WhyNotShown(a_actor, a_look, own, shape, false), std::format("{} {}", kind, shape));
                        else if (!AnyShapeShown(found->second)) Add(hidden, WhyNotShown(a_actor, a_look, own, shape, true), std::format("{} {}", kind, shape));
                    }
                    for (const auto& [cause, parts] : missing) problems.push_back(std::format("it's drawn without its {}. Cause: {}", Join(parts), cause));
                    for (const auto& [cause, parts] : hidden) problems.push_back(std::format("its {} is on its head but hidden. Cause: {}", Join(parts), cause));
                    if (!notInFile.empty()) {
                        std::vector<std::string> parts;
                        for (auto* part : notInFile) parts.push_back(std::format("{} {}", KindOf(part), part->formEditorID.c_str()));
                        problems.push_back(std::format("it's drawn without its {}. Cause: {}", Join(parts), WhyNotInFile(a_look, own, expected, notInFile)));
                    }
                }
                std::vector<std::string> other;
                for (const auto& [shape, _] : drawn) {
                    if (expected.contains(shape) || (madeFromParts && own.contains(shape))) continue;
                    auto* part = HeadPartNamed(own, shape);
                    other.push_back(part ? std::format("{} {} ({})", KindOf(part), shape, FromMod(part)) : shape);
                }
                if (!other.empty()) {
                    problems.push_back(std::format("its head in game has parts neither its face file nor its plugin has: {}", Join(other)));
                }
            }
            // Every file drawn on it, and where the game got it. A head file drawn from somewhere other than where NAM's
            // Save planned isn't the face NAM gives; a file no mod or archive has is drawn wrong (purple, flat or see-through).
            // Each face part's resting shape (its points before talking and blinking move them) against the face mesh NAM
            // gives: a part reshaped after NAM gave it (a sculpt, a script, a face morph mod) is a face that looks wrong.
            Checks::Job job;
            job.faceMesh = a_look.faceMesh;
            job.place = a_actor->GetPosition();
            for (const auto& [shape, geometry] : drawn) {
                const RE::BSFaceGenBaseMorphExtraData* resting = nullptr;
                for (std::uint16_t i = 0; i < geometry->GetExtraDataSize() && !resting; ++i) {
                    resting = netimmerse_cast<RE::BSFaceGenBaseMorphExtraData*>(geometry->GetExtraDataAt(i));
                }
                if (!resting || !resting->vertexData) continue;  // a part the game doesn't reshape (no resting shape kept)
                job.resting.push_back({ shape, ShapeKind(own, shape), { resting->vertexData, resting->vertexData + resting->modelVertexCount } });
            }
            const auto plan = Record::SavePlan(npc);
            const auto saveDrawn = Record::SaveDrawn(npc);
            // The skin tone every body piece should be painted with: what NAM gives it, or its record's own.
            const auto tone = a_look.bodyTint ? *a_look.bodyTint : self->bodyTintColor;
            std::set<std::string> drawnFiles;  // sorted, once each: the same NPC drawn the same way gives the same list
            const auto all = AllShapes(a_actor->Get3D(false));
            // What it wears (clothes, armour, weapons) isn't NAM's: left out, but for the skin in it (the parts the game
            // paints with its skin, which is its body skin). Its body skin's own pieces are checked against Save's plan.
            auto* race = a_actor->GetRace();
            RE::TESForm* skinForm = self->skin ? static_cast<RE::TESForm*>(self->skin) : race ? static_cast<RE::TESForm*>(race->skin) : nullptr;
            const auto& biped = a_actor->GetBiped(false);
            const auto  body = a_look.plannedBody ? Record::SaveBody(npc) : decltype(Record::SaveBody(npc)){};
            std::unordered_map<const RE::BSGeometry*, RE::TESForm*>         wornBy;  // a shape of something it wears -> that
            std::unordered_map<const RE::BSGeometry*, const Record::BodyPiece*> pieceOf;  // a shape of its body skin -> its piece in Save's plan
            std::unordered_map<const RE::BSGeometry*, std::pair<int, std::string>> slotOf;  // a shape of its body skin -> its slot and mesh
            std::set<std::string> bodyTextures;  // every texture of its body skin, as Save planned
            for (const auto& piece : body.pieces) bodyTextures.insert(piece.textures.begin(), piece.textures.end());
            // A kid's clothes that don't get its skin keep their own, as they should (see KidBodies).
            std::unordered_set<const RE::BSGeometry*> ownClothesSkin;
            const bool kid = race && race->IsChildRace();
            if (biped) {
                for (std::size_t i = 0; i < std::size(biped->objects); ++i) {
                    const auto& object = biped->objects[i];
                    if (!object.item || !object.partClone) continue;
                    const auto slot = static_cast<int>(i) + 30;
                    const auto* piece = [&]() -> const Record::BodyPiece* {
                        for (const auto& p : body.pieces) {
                            if (std::ranges::find(p.slots, slot) != p.slots.end()) return &p;
                        }
                        return nullptr;
                    }();
                    const char* model = object.part ? object.part->GetModel() : nullptr;
                    for (auto* shape : ShapesUnder(object.partClone.get())) {
                        if (object.item == skinForm) {
                            pieceOf.emplace(shape, piece);
                            slotOf.emplace(shape, std::pair{ slot, model && *model ? GamePath(model, "meshes\\") : std::string{} });
                        } else {
                            wornBy.emplace(shape, object.item);
                            if (kid && !object.skinTexture) ownClothesSkin.insert(shape);
                        }
                    }
                }
            }
            const auto beforeBody = static_cast<std::ptrdiff_t>(problems.size());
            for (const auto& [shape, geometry] : all) {
                const bool head = drawn.contains(shape);
                const auto worn = wornBy.find(geometry);
                const auto ofPiece = pieceOf.find(geometry);
                // Only what NAM gives: its face, its body skin's pieces, and the skin in what it wears. What it wears or
                // holds (clothes, weapons, a broom) isn't NAM's.
                if (!head && ofPiece == pieceOf.end() && !(worn != wornBy.end() && SkinPainted(geometry))) {
                    continue;
                }
                const auto* piece = ofPiece != pieceOf.end() ? ofPiece->second : nullptr;
                // The colours the game paints on it, against what they should be: hair colour as the face mesh stores it
                // (the game draws that one, shape by shape), skin tone as its record has it (or NAM gives it).
                if (auto* lit = netimmerse_cast<RE::BSLightingShaderProperty*>(geometry->GetGeometryRuntimeData().shaderProperty.get());
                    lit && lit->material && !geometry->GetFlags().any(RE::NiAVObject::Flag::kHidden)) {
                    auto*      material = static_cast<RE::BSLightingShaderMaterialBase*>(lit->material);
                    const auto rgb = [](const RE::NiColor& c) { return std::array<long, 3>{ std::lround(c.red * 255), std::lround(c.green * 255), std::lround(c.blue * 255) }; };
                    const auto text = [](const std::array<long, 3>& c) { return std::format("{}, {}, {}", c[0], c[1], c[2]); };
                    const auto alike = [](const std::array<long, 3>& a, const std::array<long, 3>& b) {
                        return std::abs(a[0] - b[0]) <= 1 && std::abs(a[1] - b[1]) <= 1 && std::abs(a[2] - b[2]) <= 1;
                    };
                    if (material->GetFeature() == RE::BSShaderMaterial::Feature::kHairTint && head) {
                        const auto has = rgb(static_cast<RE::BSLightingShaderMaterialHairTint*>(material)->tintColor);
                        if (const auto it = saveDrawn.find(shape); !madeFromParts && it != saveDrawn.end()) {
                            std::array<long, 3> want{};
                            std::sscanf(it->second.c_str(), "%ld, %ld, %ld", &want[0], &want[1], &want[2]);
                            if (!alike(has, want)) {
                                problems.push_back(std::format("its {} {} is painted hair colour {}, but its face mesh has {} (something painted it over after the game made its head)",
                                    ShapeKind(own, shape), shape, text(has), it->second));
                            }
                        }
                    } else if (material->GetFeature() == RE::BSShaderMaterial::Feature::kFaceGenRGBTint && !head) {
                        const auto has = rgb(static_cast<RE::BSLightingShaderMaterialFacegenTint*>(material)->tintColor);
                        const std::array<long, 3> want{ tone.red, tone.green, tone.blue };
                        if (!alike(has, want)) {
                            const auto label = shape.find('(') != std::string::npos || shape.find("0x") == 0 ? std::string("worn piece") : shape;
                            problems.push_back(std::format("its body piece {} is painted skin tone {}, but its skin tone is {} ({}), so it doesn't match the rest of its skin",
                                label, text(has), text(want), a_look.bodyTint ? "what NAM gives it" : "its record's"));
                            shared.emplace(problems.back(), std::pair{ std::format("{} painted {}", label, text(has)), label });
                        }
                    }
                }
                std::string list;
                for (const auto& [use, path] : FilesOf(geometry)) {
                    const auto where = Where(path);
                    // The game's own built-in textures (no file): nothing to find.
                    const bool builtIn = path.find('.') == std::string::npos;
                    list += std::format("{}{} {} ({})", list.empty() ? "" : "; ", use, path, builtIn ? "the game's built-in texture" : where);
                    if (where.starts_with("nowhere") && !builtIn) {
                        if (!head) lost.onlyFace = false;
                        lost.Add(head ? ShapeKind(own, shape) : worn != wornBy.end() ? std::format("skin on {}", NameOf(worn->second)) : std::format("body part {}", shape), path, use == "colour");
                        continue;
                    }
                    const bool fromNam = where.starts_with("NAM, from ");
                    const auto planned = plan.find(LowerText(path));
                    if (ownClothesSkin.contains(geometry)) continue;
                    if (!head && !builtIn && !body.pieces.empty()) {
                        // A file of its body skin: one of those Save planned for that piece (or, for the skin in what it
                        // wears, for its body skin).
                        const auto& expected = piece ? piece->textures : bodyTextures;
                        // The skin in what it wears is its body's skin, or its head's (ears, say): what's drawn on its head.
                        const bool headSkin = !piece && std::ranges::any_of(drawn, [&](const auto& a_head) {
                            return std::ranges::any_of(FilesOf(a_head.second), [&](const auto& a_file) { return LowerText(a_file.second) == LowerText(path); });
                        });
                        if (!expected.contains(LowerText(path)) && !headSkin) {
                            problems.push_back(std::format("its {} is drawn with {} {} from {}, which isn't one of the files of the body skin NAM's Save planned ({}) nor of its head",
                                worn != wornBy.end() ? std::format("skin on {}", NameOf(worn->second)) : std::format("body part {}", shape), use, path, where, body.skin));
                            if (worn == wornBy.end() && !fromNam && !where.starts_with("the game")) {
                                shared.emplace(problems.back(), std::pair{ std::format("{} {} {}", shape, use, where), shape });  // whichever of that mod's files: it may have one per skin tone
                            }
                        }
                    }
                    if (planned == plan.end()) {
                        // A face file Save didn't plan: not the face NAM gives.
                        if (head && madeFromParts) continue;  // not from its face file: said already, with why
                        if (head && !builtIn) {
                            problems.push_back(std::format("its {} {} is drawn with {} {} from {}, which NAM's Save didn't plan for its face", ShapeKind(own, shape), shape, use, path, where));
                        } else if (fromNam) {
                            // NAM serves this file, but not for this NPC: another NPC's file drawn on it.
                            problems.push_back(std::format("its {} {} is drawn with {} {} from {}, which NAM's Save didn't plan for it (NAM serves it for another NPC)",
                                head ? ShapeKind(own, shape) : "part", shape, use, path, where));
                        }
                        continue;
                    }
                    if (planned->second == "missing") {
                        continue;
                    }
                    if (planned->second.empty() && fromNam) {
                        problems.push_back(std::format("its {} {} is drawn with {} {} from {}, but NAM's Save left it to the mod list (NAM serves it for another NPC). This is NAM's problem",
                            ShapeKind(own, shape), shape, use, path, where));
                    } else if (const auto wrong = NotAsGiven(path, where); !wrong.empty()) {
                        problems.push_back(std::format("its {} {} is drawn with {} {} {}", ShapeKind(own, shape), shape, use, path, wrong));
                    }
                }
                // The skin in what it wears is called after that; its own pieces by name.
                const auto label = worn != wornBy.end() ? std::format("skin on {}", NameOf(worn->second))
                                 : shape.find('(') != std::string::npos || shape.find("0x") == 0 ? std::string("unnamed part") : shape;
                const auto look = LookOf(geometry);
                // RaceMenu's empty overlay layers (hidden, blank): there on every actor, nothing drawn.
                if (look.starts_with("hidden") && shape.find("[ovl") != std::string::npos) continue;
                drawnFiles.insert(std::format("{}{}: {}; {}", head ? "head, " : "", label, look, list.empty() ? "no texture" : list));
            }
            // All of them in one problem, before what's only about its body.
            if (!lost.files.empty()) problems.insert(problems.begin() + beforeBody, lost.Say(Record::SaveFace(npc)));
            // Every slot its race's normal body skin fills must have a piece in the body skin it has, or the game draws
            // nothing there (no torso, no hands).
            if (auto* worn = skinForm ? skinForm->As<RE::TESObjectARMO>() : nullptr; worn && race && race->skin && worn != race->skin) {
                const auto slots = [&](RE::TESObjectARMO* a_skin) {
                    std::uint32_t all = 0;
                    for (auto* piece : a_skin->armorAddons) {
                        if (piece && Looks::Fits(piece, race)) {
                            all |= piece->bipedModelData.bipedObjectSlots.underlying();
                        }
                    }
                    return all;
                };
                const auto missing = slots(race->skin) & ~slots(worn);
                for (int i = 0; i < 32; ++i) {
                    if (missing & (1u << i)) {
                        problems.push_back(std::format("what NAM gives it is incomplete: its body skin {} {} has no piece for its {} (slot {}) made for its race, which its race's normal body skin {} {} fills, so the game draws nothing there",
                            NameOf(worn), FromMod(worn), SlotName(30 + i), 30 + i, NameOf(race->skin), FromMod(race->skin)));
                        // A slot the game's own bodies don't use (44 and up) is one a mod adds to every body. A missing torso,
                        // hands or feet always stays the NPC's own problem.
                        if (30 + i >= 44) shared.emplace(problems.back(), std::pair{ std::format("no slot {} {}", 30 + i, FromMod(race->skin)), SlotName(30 + i) });
                    }
                }
            }
            // What the checks away from the main thread read: its head's and body skin's skin shapes as drawn (for the
            // seams where they meet), and every texture and expression file NAM gives it (for files the game can't use).
            {
                const auto feature = [](RE::BSGeometry* a_shape) {
                    auto* lit = netimmerse_cast<RE::BSLightingShaderProperty*>(a_shape->GetGeometryRuntimeData().shaderProperty.get());
                    return lit && lit->material ? lit->material->GetFeature() : RE::BSShaderMaterial::Feature::kNone;
                };
                const auto texture = [](RE::BSGeometry* a_shape, RE::BSTextureSet::Texture a_slot) {
                    auto* lit = netimmerse_cast<RE::BSLightingShaderProperty*>(a_shape->GetGeometryRuntimeData().shaderProperty.get());
                    auto* material = lit ? static_cast<RE::BSLightingShaderMaterialBase*>(lit->material) : nullptr;
                    const char* path = material && material->textureSet ? material->textureSet->GetTexturePath(a_slot) : nullptr;
                    return path && *path ? GamePath(path, "textures\\") : std::string{};
                };
                const auto files = [&](RE::BSGeometry* a_shape) {
                    for (const auto& [use, path] : FilesOf(a_shape)) {
                        if (LowerText(path).ends_with(".dds") && std::ranges::none_of(job.files, [&](const auto& a_file) { return LowerText(a_file.path) == LowerText(path); })) {
                            job.files.push_back({ path, Where(path) });
                        }
                    }
                };
                for (const auto& [shape, geometry] : drawn) {
                    if (geometry->GetFlags().any(RE::NiAVObject::Flag::kHidden)) continue;
                    files(geometry);
                    // Its expression and talking files (.tri) must move as many points as its shape has.
                    if (auto* part = HeadPartNamed(own, shape)) {
                        Checks::Shape points;
                        const auto    count = Checks::Read(geometry, points) ? static_cast<std::uint32_t>(points.points.size()) : 0u;
                        for (auto& morph : part->morphs) {
                            const char* tri = morph.GetModel();
                            if (!tri || !*tri) continue;
                            const auto path = GamePath(tri, "meshes\\");
                            if (std::ranges::none_of(job.files, [&](const auto& a_file) { return LowerText(a_file.path) == LowerText(path); })) {
                                job.files.push_back({ path, Where(path), shape, count });
                            }
                        }
                    }
                    if (feature(geometry) != RE::BSShaderMaterial::Feature::kFaceGen) continue;
                    Checks::Shape head{ .part = "head", .mesh = a_look.faceMesh, .meshFrom = a_look.faceMesh.empty() ? "" : Where(a_look.faceMesh) };
                    if (!Checks::Read(geometry, head)) continue;
                    head.skin = texture(geometry, RE::BSTextureSet::Texture::kDiffuse);
                    head.skinFrom = head.skin.empty() ? "" : Where(head.skin);
                    head.tint = texture(geometry, RE::BSTextureSet::Texture::kMultilayer);
                    head.tintFrom = head.tint.empty() ? "" : Where(head.tint);
                    job.shapes.push_back(std::move(head));
                }
                for (const auto& [geometry, at] : slotOf) {
                    auto* shape = const_cast<RE::BSGeometry*>(geometry);
                    if (shape->GetFlags().any(RE::NiAVObject::Flag::kHidden)) continue;
                    files(shape);
                    if (feature(shape) != RE::BSShaderMaterial::Feature::kFaceGenRGBTint) continue;
                    const auto& [slot, mesh] = at;
                    Checks::Shape piece{ .part = slot == 32 ? "body" : slot == 33 ? "hands" : slot == 37 ? "feet" : std::format("body piece in slot {}", slot),
                        .mesh = mesh, .meshFrom = mesh.empty() ? "" : Where(mesh) };
                    if (!Checks::Read(shape, piece)) continue;
                    piece.skin = texture(shape, RE::BSTextureSet::Texture::kDiffuse);
                    piece.skinFrom = piece.skin.empty() ? "" : Where(piece.skin);
                    job.shapes.insert(std::ranges::upper_bound(job.shapes, piece.Order(), {}, &Checks::Shape::Order), std::move(piece));
                }
                job.tone = tone;
                job.weight = self->weight;
            }
            // Every piece of its body skin Save planned (body, hands, feet...): drawn, unless something it wears covers that
            // slot, and drawn as planned: the same body skin, piece, mesh and parts.
            if (biped) {
                // Which record carries its body skin doesn't show (TheNewGentleman gives NPCs a copy while the game runs):
                // what's drawn is compared, piece by piece.
                for (const auto& piece : body.pieces) {
                    if (piece.slots.empty() || piece.slots.front() < 30 || piece.slots.front() - 30 >= static_cast<int>(std::size(biped->objects))) continue;
                    const auto  slot = piece.slots.front();
                    const auto& object = biped->objects[slot - 30];
                    const auto  kind = SlotName(slot);
                    if (object.item && object.item != skinForm) {
                        continue;  // something it wears there covers it
                    }
                    if (!object.item || !object.partClone || !AnyShapeShown(object.partClone.get())) {
                        problems.push_back(std::format("its {} (slot {}) isn't drawn, and nothing it wears covers it, so it shows without its {}. Cause: {}", kind, slot, kind,
                            WhyPartNotDrawn(skinForm, race, self->IsFemale(), slot, object.item ? object.partClone.get() : nullptr)));
                        continue;
                    }
                    if (object.addon && !IsSaved(object.addon, piece.addon)) {
                        problems.push_back(std::format("its {} is drawn with piece {} {}, but NAM's Save planned {}", kind, NameOf(object.addon), FromMod(object.addon), piece.addon));
                    }
                    // Its mesh: the one Save planned, from the mod Save planned (as its textures are checked). Then its parts
                    // are that mesh's, and each must show.
                    const char* model = object.part ? object.part->GetModel() : nullptr;
                    const auto  mesh = model && *model ? GamePath(model, "meshes\\") : std::string{};
                    if (!piece.mesh.empty() && WithoutWeight(mesh) != WithoutWeight(piece.mesh)) {
                        problems.push_back(std::format("its {} is drawn with mesh {} ({}), but NAM's Save planned {}", kind, mesh.empty() ? "none" : mesh, mesh.empty() ? "" : Where(mesh), piece.mesh));
                    } else if (const auto planned = plan.find(LowerText(mesh)); !mesh.empty() && planned != plan.end() && planned->second != "missing") {
                        const auto where = Where(mesh);
                        if (planned->second.empty() && where.starts_with("NAM, from ")) {
                            problems.push_back(std::format("its {} is drawn with mesh {} from {}, but NAM's Save left it to the mod list (NAM serves it for another NPC). This is NAM's problem", kind, mesh, where));
                        } else if (const auto wrong = NotAsGiven(mesh, where); !wrong.empty()) {
                            problems.push_back(std::format("its {} is drawn with mesh {} {}", kind, mesh, wrong));
                        }
                    }
                    for (auto* shape : ShapesUnder(object.partClone.get())) {
                        const std::string name = shape->name.c_str();
                        if (IsOverlayLayer(LowerText(name))) continue;
                        if (shape->GetFlags().any(RE::NiAVObject::Flag::kHidden) || shape->GetAppCulled()) {
                            problems.push_back(std::format("its {} part {} is hidden", kind, name.empty() ? "(unnamed)" : name));
                        }
                    }
                }
            }
            // The RaceMenu overlays NAM paints on it: each drawn where NAM puts it, with its texture.
            for (const auto& layer : a_look.paintOverlays) {
                const auto found = all.find(LowerText(layer.node));
                const auto texture = LowerText(GamePath(layer.texture, "textures\\"));
                if (found == all.end() || found->second->GetFlags().any(RE::NiAVObject::Flag::kHidden)) {
                    problems.push_back(std::format("its overlay {} isn't drawn ({} {})", layer.texture, layer.node, found == all.end() ? "isn't there" : "is hidden"));
                    continue;
                }
                const auto files = FilesOf(found->second);
                const auto colour = std::ranges::find_if(files, [](const auto& a_file) { return a_file.first == std::string("colour"); });
                if (colour == files.end() || LowerText(colour->second) != texture) {
                    problems.push_back(std::format("its overlay in {} is drawn with {} instead of {}", layer.node, colour == files.end() ? "no texture" : colour->second, layer.texture));
                }
            }
            // Where two of its skin meshes meet (head and body at the neck, hands at the wrists, feet at the ankles), a seam
            // found by the checks away from the main thread is said with what NAM's Save decided for its head's skin and body.
            std::string why;
            for (const auto& decided : Record::SaveDecisions(npc)) {
                if (decided.starts_with("own skin") || decided.starts_with("body:")) why += (why.empty() ? "" : "; and ") + decided;
            }
            const auto& skin = self->bodyTintColor;
            drawnFiles.insert(std::format("body skin colour: {}, {}, {}", skin.red, skin.green, skin.blue));
            drawnFiles.insert(std::format("size in the world: {:.2f} (its record's height {:.2f}, the reference's scale {:.2f})", a_actor->GetScale(), npc->GetHeight(), a_actor->GetReferenceRuntimeData().refScale / 100.0f));
            // Its values in game, and the mesh of every piece it's drawn with (face, body, hands, feet, what it wears).
            {
                auto* race = a_actor->GetRace();
                auto* hair = npc->headRelatedData ? npc->headRelatedData->hairColor : nullptr;
                auto* worn = self->skin ? self->skin : (race ? race->skin : nullptr);
                std::string parts;
                for (std::int8_t i = 0; npc->headParts && i < npc->numHeadParts; ++i) {
                    if (auto* part = npc->headParts[i]) parts += std::format("{}{} {}", parts.empty() ? "" : ", ", part->formEditorID.c_str(), FromMod(part));
                }
                drawnFiles.insert(std::format("values: race {} {}; {}; weight {}; height {}; hair colour {}{}; body skin {} {}{}; head parts {}",
                    race ? race->formEditorID.c_str() : "none", race ? FromMod(race) : "", npc->IsFemale() ? "female" : "male", npc->weight, npc->height,
                    hair ? NameOf(hair) : "none", hair ? std::format(" ({}, {}, {})", hair->color.red, hair->color.green, hair->color.blue) : "",
                    worn ? NameOf(worn) : "none", worn ? FromMod(worn) : "", npc->skin ? "" : " (its race's)", parts.empty() ? "none" : parts));
                if (!a_look.faceMesh.empty()) drawnFiles.insert(std::format("mesh, face: {} ({})", a_look.faceMesh, Where(a_look.faceMesh)));
                if (const auto& biped = a_actor->GetBiped(false)) {
                    std::set<const RE::TESModel*> seen;
                    for (const auto& object : biped->objects) {
                        if (!object.part || object.item != skinForm || !seen.insert(object.part).second) continue;  // what it wears isn't NAM's
                        const char* model = object.part->GetModel();
                        if (!model || !*model) continue;
                        const auto path = GamePath(model, "meshes\\");
                        drawnFiles.insert(std::format("mesh, {} {}{}: {} ({})", object.item ? NameOf(object.item) : "piece", object.item ? FromMod(object.item) : "",
                            object.addon ? std::format(", piece {} {}", NameOf(object.addon), FromMod(object.addon)) : "", path, Where(path)));
                    }
                }
            }
            std::string shapes;
            for (const auto& [shape, _] : drawn) shapes += (shapes.empty() ? "" : ", ") + shape;
            const auto loaded = a_look.faceMesh.empty() ? std::string("none given") : (Files::Redirect::WasServed(a_look.faceMesh) ? "yes" : "no");
            Checks::Run(std::move(job), [npc, who, why, shapes, loaded, handle = a_actor->GetHandle(), shared = std::move(shared), problems = std::move(problems), drawnFiles = std::move(drawnFiles)](std::vector<std::string> a_found, std::vector<std::string> a_drawn) mutable {
                const Record::Scope working(npc);
                for (auto& found : a_found) {
                    if (found.starts_with("seam: ")) {
                        const auto same = found;  // on another NPC with the same skins and meshes
                        found = std::format("{}. Cause: {}", found, why.empty() ? "NAM's last Save wrote no decision for its head's skin or its body (Save again to have them)" : why);
                        const auto pieces = same.substr(10, same.find(" don't ") - 10);
                        shared.emplace(found, std::pair{ same, same.starts_with("seam: its face tint") ? std::string("neck seam") : pieces + " seam" });
                    }
                    problems.push_back(std::move(found));
                }
                drawnFiles.insert(a_drawn.begin(), a_drawn.end());
                // What's done to many NPCs the same way: whole for the first one, and only named for the others (main thread
                // only). The first one's stays its own when it comes into view again.
                static std::unordered_map<std::string, std::pair<RE::FormID, std::string>> first;
                std::map<std::string, std::set<std::string>> named;  // the first NPC -> the pieces
                std::erase_if(problems, [&](const std::string& a_problem) {
                    const auto it = shared.find(a_problem);
                    if (it == shared.end()) return false;
                    const auto& on = first.try_emplace(it->second.first, npc->GetFormID(), who).first->second;
                    if (on.first == npc->GetFormID()) return false;
                    named[on.second].insert(it->second.second);
                    return true;
                });
                std::string same;
                for (const auto& [on, pieces] : named) {
                    same += std::format("{} its {} same as on {}", same.empty() ? ", besides" : ";", Join({ pieces.begin(), pieces.end() }), on);
                }
                for (const auto& problem : problems) Record::Unusual(npc, std::format("WARNING: {}: {}.", who, problem));
                if (!same.empty()) Record::Note(npc, std::format("Changed the way other NPCs are{}.", same));
                if (problems.empty()) {
                    Record::Note(npc, std::format("Checked in view: looks as picked. Face file loaded: {}; its head is drawn with: {}.", loaded, shapes.empty() ? "nothing read" : shapes));
                }
                if (!Record::Write(npc, "when it came into view", same)) {
                    return;  // nothing unusual: its one line says it all
                }
                // Everything on its head and body and where each file came from, once per change (main thread only).
                const Record::Scope none(std::string_view{});
                static std::unordered_map<RE::FormID, std::set<std::string>> written;
                if (auto& last = written[npc->GetFormID()]; last != drawnFiles) {
                    last = drawnFiles;
                    Record::Group(std::format("In game, {} {} as drawn", npc->GetName(), Record::Key(npc)), { drawnFiles.begin(), drawnFiles.end() });
                }
                // RaceMenu's body morphs, asked of RaceMenu (they come back later, and go in their own list).
                static const bool raceMenu = GetModuleHandleW(L"skee64.dll") != nullptr;
                if (const auto actor = raceMenu ? handle.get() : nullptr) {
                    CallNiOverride("GetMorphNames"sv, RE::MakeFunctionArguments(static_cast<RE::TESObjectREFR*>(actor.get())),
                        RE::BSTSmartPointer<RE::BSScript::IStackCallbackFunctor>{ new MorphNames(handle, std::format("{} {}", npc->GetName(), Record::Key(npc))) });
                }
            });
        }

        // Checks are made a while after an NPC appears: its head loads after it does.
        constexpr auto kCheckDelay = std::chrono::seconds(5);

        // Runs a task on the main thread after kCheckDelay. One waiting thread for all of them, however many NPCs appear.
        void Later(std::function<void()> a_task)
        {
            using Clock = std::chrono::steady_clock;
            static std::mutex                                                lock;
            static std::condition_variable                                   wake;
            static std::deque<std::pair<Clock::time_point, std::function<void()>>> queue;
            static std::once_flag                                            started;
            std::call_once(started, [] {
                std::thread([] {
                    std::unique_lock held(lock);
                    for (;;) {
                        wake.wait(held, [] { return !queue.empty(); });
                        const auto due = queue.front().first;
                        if (wake.wait_until(held, due, [&] { return Clock::now() >= due; })) {
                            auto task = std::move(queue.front().second);
                            queue.pop_front();
                            SKSE::GetTaskInterface()->AddTask(std::move(task));
                        }
                    }
                }).detach();
            });
            {
                std::scoped_lock held(lock);
                queue.emplace_back(Clock::now() + kCheckDelay, std::move(a_task));  // same delay for all: the queue stays in order
            }
            wake.notify_one();
        }

        // NPCs waiting for their check: the reference and its NPC (the game gives a gone NPC's reference ID to the next one
        // it spawns), and whether it was drawn when NAM noticed it (main thread only).
        using InWorld = std::pair<RE::FormID, const RE::TESNPC*>;
        std::map<InWorld, bool> g_waiting;

        // 5 seconds after it came into view. Until NAM's files are read (on their own thread, as the game starts),
        // the check waits another 5 seconds rather than stopping the game to read them.
        void CheckLater(RE::ActorHandle a_handle, InWorld a_who, RE::TESNPC* a_npc)
        {
            Later([handle = a_handle, who = a_who, npc = a_npc] {
                if (!Record::Ready()) {
                    CheckLater(handle, who, npc);
                    return;
                }
                g_waiting.erase(who);
                auto        shown = handle.get();
                const auto* look = shown && shown->Get3D() ? LookFor(shown.get()) : nullptr;
                if (look) {
                    LogChanged(*look, "5 seconds after it came into view");
                    Check(shown.get(), *look);  // writes its record once the checks are done
                } else {
                    // Out of view again before it could be checked: what NAM kept about it is written all the same.
                    Record::Write(npc, "when it came into view (gone from view before it could be checked)");
                }
            });
        }

        // A picked NPC coming into view: its values once more, in case a save brought back old ones. The game's own "loaded"
        // event and the hook below both come here for the same NPC: one line and one check between them (main thread only).
        void Appeared(RE::Actor* a_actor)
        {
            const auto  handle = a_actor->GetHandle();
            const InWorld who{ a_actor->GetFormID(), a_actor->GetActorBase() };
            const bool  drawn = a_actor->Get3D() != nullptr;
            const auto  waiting = g_waiting.find(who);
            const bool  noticed = waiting != g_waiting.end();
            if (const auto* look = LookFor(a_actor)) {
                auto* npc = look->npc;
                Record::Seen(npc);
                const Record::Scope working(npc);
                if (!noticed) {
                    SKSE::log::info("{} came into view: giving its look.", npc->GetName());
                    Record::Note(npc, "Came into view: given its look again.");
                }
                LogChanged(*look, "when it came into view");
                // Drawn again only when something it gives was different: one already as NAM gives it is drawn right.
                if (Looks::Apply(*look)) {
                    SKSE::GetTaskInterface()->AddTask([handle] { Redraw(handle.get().get()); });
                }
                if (!noticed) {
                    g_waiting.emplace(who, drawn);
                    CheckLater(handle, who, npc);
                }
            }
            // Painted once, unless it wasn't drawn yet the first time.
            if (!noticed || !waiting->second) {
                if (noticed) waiting->second = drawn;
                Overlays(handle);
            }
        }

        // The game says an NPC loaded only for those with a script on them, so NAM also
        // notices each one where the game makes its body, which it does for every NPC however it got into the world.
        struct MakeBody
        {
            static RE::NiAVObject* Hook(RE::Character* a_actor, bool a_background)
            {
                auto* body = original(a_actor, a_background);
                // Any thread: what follows runs on the main one, next frame.
                if (const auto handle = a_actor->GetHandle()) {
                    SKSE::GetTaskInterface()->AddTask([handle] {
                        if (const auto actor = handle.get()) Appeared(actor.get());
                    });
                }
                return body;
            }

            static inline REL::Relocation<decltype(&Hook)> original;
        };

        void HookMakeBody()
        {
            constexpr std::size_t kLoad3D = 0x6A;
            REL::Relocation<std::uintptr_t> vtable{ RE::VTABLE_Character[0] };
            static const void* original = nullptr;
            Hooks::Watch("the game making an NPC's body", Hooks::Kind::kPointer, reinterpret_cast<const void*>(vtable.address() + kLoad3D * sizeof(void*)), &original);
            MakeBody::original = vtable.write_vfunc(kLoad3D, MakeBody::Hook);
            original = reinterpret_cast<const void*>(MakeBody::original.address());
        }

        // The game's own word that an NPC loaded. Kept beside the hook, for one whose body the game never makes.
        class Appearing : public RE::BSTEventSink<RE::TESObjectLoadedEvent>
        {
        public:
            RE::BSEventNotifyControl ProcessEvent(const RE::TESObjectLoadedEvent* a_event, RE::BSTEventSource<RE::TESObjectLoadedEvent>*) override
            {
                if (a_event && a_event->loaded) {
                    if (auto* actor = RE::TESForm::LookupByID<RE::Actor>(a_event->formID)) Appeared(actor);
                }
                return RE::BSEventNotifyControl::kContinue;
            }
        };

        std::optional<toml::table> g_list;

        // The face files are served from the moment the game starts: while it loads, it lists the loose files that
        // win over its archives, and NAM adds its own to that list, so they must be known before that.
        // (Its forms and NPCs only exist once the plugins are loaded.)
        void ReadList()
        {
            const auto path = ListFolder() / "Picks.toml";
            if (!std::filesystem::exists(path)) {
                SKSE::log::info("No picks list at {}.", path.string());
                return;
            }
            try {
                g_list = toml::parse_file(path.string());
            } catch (const toml::parse_error& e) {
                SKSE::log::error("{}: {}", path.string(), e.description());
                return;
            }
            Files::Redirect::Load(*g_list);
            Files::Redirect::Start();
            SKSE::log::info("Face files are served from now on.");
        }

        // What NAM gives each NPC that Recast's and SkyPatcher's entries give too: they're given their files without it.
        Files::Trim::GivesMap g_gives;

        // The picks read once the game has loaded its plugins: when NAM gets that message, or when Recast or SkyPatcher
        // open their files then (whichever is first). Main thread.
        const Files::Trim::GivesMap* Prepared()
        {
            static std::once_flag    done;
            static std::atomic<bool> ready = false;
            if (!ready && !RE::TESForm::LookupByID(0x7)) {
                return nullptr;  // the game's plugins aren't loaded yet
            }
            std::call_once(done, [] {
                if (g_list) {
                    const auto& list = *g_list;
                    SKSE::log::info("Skyrim loaded its plugins: making forms...");
                    Forms::Load(list);
                    SKSE::log::info("Reading picked looks...");
                    g_looks = Looks::Load(list);  // drops the files of NPCs left as the game has them
                    for (const auto& look : g_looks) {
                        g_byNpc[look.npc] = &look;
                        const bool face = look.setHeadParts || !look.faceMesh.empty();
                        std::uint8_t gives = look.renamed ? Files::Trim::kName : Files::Trim::kNone;
                        if (face) {
                            gives |= Files::Trim::kLook;
                            if (look.height) gives |= Files::Trim::kHeight;
                            if (look.voice || look.speaksAs) gives |= Files::Trim::kVoice;
                        }
                        if (gives) g_gives[look.npc->GetFormID()] = gives;
                    }
                }
                ready = true;
            });
            return &g_gives;
        }

        // The picked face's overlays go in slots the left-out Recast entries didn't paint: Recast clears the slots it
        // painted once an NPC is no longer in its files, so paint of NAM's there could go.
        void PlaceOverlays()
        {
            for (auto& look : g_looks) {
                if (look.paintOverlays.empty()) {
                    continue;
                }
                const Record::Scope working(look.npc);
                std::set<std::string> recast;
                for (const auto& overlay : Files::PatchFiles::LeftOutOverlays(look.npc->GetFormID())) recast.insert(overlay.node);
                if (recast.empty()) {
                    continue;
                }
                std::set<std::string> used = recast;
                for (const auto& layer : look.paintOverlays) used.insert(layer.node);
                for (auto& layer : look.paintOverlays) {
                    if (!recast.contains(layer.node)) {
                        continue;
                    }
                    const auto part = layer.node.substr(0, layer.node.find(" ["));
                    const int  slots = part == "Body" ? 6 : 3;
                    bool       moved = false;
                    for (int i = 0; i < slots && !moved; ++i) {
                        auto free = std::format("{} [Ovl{}]", part, i);
                        if (used.insert(free).second) {
                            SKSE::log::info("{}: its overlay {} goes in {} (a left-out Recast entry painted {}).", look.npc->GetName(), layer.node, free, layer.node);
                            layer.node = std::move(free);
                            moved = true;
                        }
                    }
                    if (!moved) {
                        SKSE::log::warn("{}: no free {} overlay slot for {}, so it stays in {}, which a left-out Recast entry painted: if Recast clears it, it shows again next time the NPC comes into view.",
                            look.npc->GetName(), part, layer.texture, layer.node);
                    }
                }
            }
        }

        void Load()
        {
            if (!Prepared() || !g_list) {
                Files::PatchFiles::Finish();
                return;
            }
            Files::PatchFiles::Finish();
            PlaceOverlays();
            SKSE::log::info("Giving picked NPCs their looks...");
            std::unordered_map<RE::TESNPC*, RE::BGSVoiceType*> speaksAs;
            for (const auto& look : g_looks) {
                if (look.speaksAs) {
                    speaksAs[look.npc] = look.speaksAs;
                }
            }
            ApplyAll();
            Voices::Set(std::move(speaksAs));
            Skeletons::Set(g_looks);
            KidBodies::Set(g_looks);
            ReadPainted();

            HookMakeBody();
            static Appearing appearing;
            if (auto* events = RE::ScriptEventSourceHolder::GetSingleton()) {
                events->AddEventSink<RE::TESObjectLoadedEvent>(&appearing);
            }
            Watch::Arm();
            SKSE::log::info("Ready: waiting for a game to load.");
        }

        void OnMessage(SKSE::MessagingInterface::Message* a_message)
        {
            switch (a_message->type) {
            case SKSE::MessagingInterface::kPostLoad:
                Hooks::WriteDlls();
                Hooks::Check("all SKSE plugins in");
                // Every SKSE plugin is loaded (Recast and SkyPatcher too), and none has read its NPC files yet.
                Files::PatchFiles::Install(SavedFolder() / "Mod patches", [] { return Prepared(); });
                break;
            case SKSE::MessagingInterface::kDataLoaded:
                Hooks::Check("game plugins loaded");
                Prepared();
                // Mods with rules over groups of NPCs (SkyPatcher's: a race, a faction...) run them on this same message:
                // picks are given once they're done, on the next frame, so those rules see the NPCs as their plugins
                // have them, as NAM's scan reads them. They leave what NAM gives alone (see PatchFiles).
                SKSE::GetTaskInterface()->AddTask([] { Load(); });
                break;
            case SKSE::MessagingInterface::kPostLoadGame:
            case SKSE::MessagingInterface::kNewGame:
                g_leftOutChecked.clear();
                Hooks::Check("save loaded");
                SKSE::GetTaskInterface()->AddTask([] {
                    SKSE::log::info("Game loaded: giving NPCs in view their looks...");
                    ApplyAll("when the save loaded");
                    Watch::Arm();
                    RedrawLoaded();
                    SKSE::log::info("Done.");
                });
                break;
            default:
                break;
            }
        }
    }

    bool IsListed(const RE::TESNPC* a_npc)
    {
        if (g_byNpc.contains(const_cast<RE::TESNPC*>(a_npc))) return true;
        const auto* looks = g_list ? (*g_list)["looks"].as_array() : nullptr;
        if (!looks) return false;
        for (const auto& node : *looks) {
            const auto* entry = node.as_table();
            const auto  target = entry ? (*entry)["target"].value<std::string>() : std::nullopt;
            if (target && Forms::Lookup(*target) == a_npc) return true;
        }
        return false;
    }

    std::string Describe(const RE::BGSHeadPart* a_part)
    {
        return std::format("{} {} ({})", KindOf(a_part), a_part->formEditorID.c_str(), FromMod(a_part));
    }

    void Start()
    {
        ReadList();
        SKSE::GetMessagingInterface()->RegisterListener(OnMessage);
    }
}
