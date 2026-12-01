#include "PCH.h"

#include "Picks/Picks.h"

#include "Files/Redirect.h"
#include "Picks/Forms.h"
#include "Picks/Looks.h"
#include "Picks/Voices.h"

#include <condition_variable>
#include <deque>
#include <map>
#include <set>

namespace NAM::Picks
{
    namespace
    {
        // Read once when the game has loaded its plugins; the main thread only uses them afterwards.
        std::vector<Looks::Look>                               g_looks;
        std::unordered_map<RE::TESNPC*, const Looks::Look*> g_byNpc;

        void ApplyAll()
        {
            for (const auto& look : g_looks) {
                Looks::Apply(look);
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
                pieces += std::format(" [{:08X} race {} model {}]", arma->GetFormID(), arma->IsValidRace(race) ? "ok" : "NO", model && *model ? "yes" : "NO");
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
            const auto it = g_byNpc.find(a_actor->GetActorBase());
            if (it == g_byNpc.end() || !it->second->sexChanged) {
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

        // A shape's colour texture when the game can't find it (it draws the shape pink then); empty when it's there.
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

        // The head part a shape is named after (shapes are named after their head parts), by editor ID in lower case.
        RE::BGSHeadPart* HeadPartNamed(const std::string& a_shape)
        {
            static std::unordered_map<std::string, RE::BGSHeadPart*> parts;  // main thread only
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
            default: return "head part";
            }
        }

        std::string ShapeKind(RE::TESNPC*, const std::string& a_shape) { return KindOf(HeadPartNamed(a_shape)); }

        // The mod a record comes from, and the mod that changed it last when that's another one.
        std::string FromMod(const RE::TESForm* a_form)
        {
            const auto* first = a_form ? a_form->GetFile(0) : nullptr;
            const auto* last = a_form ? a_form->GetFile(-1) : nullptr;
            if (!first) {
                return "made while the game runs (not from a mod's plugin)";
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

        // Why a shape of the face NAM gives isn't shown: what the NPC wears on its hair, or the head part of that kind the
        // NPC has in game now when it isn't NAM's (something changed it after NAM gave its pick), with the mods behind them.
        std::string WhyNotShown(RE::Actor* a_actor, RE::TESNPC* a_npc, const std::string& a_shape)
        {
            auto*       expected = HeadPartNamed(a_shape);
            std::vector<std::string> causes;
            if (expected && expected->type == RE::BGSHeadPart::HeadPartType::kHair) {
                if (const auto worn = WornOnHair(a_actor); !worn.empty()) {
                    causes.push_back("it wears on its hair " + Join(worn, " and "));
                }
            }
            if (expected) {
                bool has = false;
                std::vector<std::string> instead;
                for (std::int8_t i = 0; a_npc->headParts && i < a_npc->numHeadParts; ++i) {
                    auto* part = a_npc->headParts[i];
                    if (!part) continue;
                    if (part == expected) has = true;
                    else if (part->type == expected->type) instead.push_back(std::format("{} {}", part->formEditorID.c_str(), FromMod(part)));
                }
                if (!has) {
                    causes.push_back(instead.empty()
                        ? std::format("its record in game no longer has any {} (something took it away after NAM gave its pick)", KindOf(expected))
                        : std::format("its record in game has {} {} instead (something changed it after NAM gave its pick)", KindOf(expected), Join(instead)));
                }
            }
            if (causes.empty()) {
                return "nothing it wears covers it and its record still has it, so no plugin record did this (an SKSE plugin or a script did)";
            }
            return Join(causes, "; ");
        }

        // Whether a picked NPC in view shows the face NAM gives it: the game loaded that face file, and the head drawn in game
        // is made of that face file's shapes (hair, brows, eyes, the head...). What differs is what the player sees: a shape
        // missing is a part the NPC shows without (no hair, say); shapes the face file doesn't have mean the head was made
        // some other way; a shape whose colour texture the game can't find is drawn pink. Each problem is logged once per NPC
        // (main thread only).
        bool HasProblems(RE::Actor* a_actor, const Looks::Look& a_look)
        {
            auto*       npc = a_look.npc;
            const auto  who = std::format("{} ({:08X})", npc->GetName(), npc->GetFormID());
            std::vector<std::string> problems;
            if (!a_look.faceMesh.empty() && !Files::Redirect::WasServed(a_look.faceMesh)) {
                problems.push_back(std::format("the game didn't load the face file NAM gives it ({})", a_look.faceMesh));
            }
            const auto drawn = HeadShapes(a_actor);
            for (const auto& [shape, geometry] : drawn) {
                if (const auto texture = MissingColourTexture(geometry); !texture.empty()) {
                    problems.push_back(std::format("its {} {} shows pink: its texture {} isn't there", ShapeKind(npc, shape), shape, texture));
                }
            }
            if (!a_look.faceShapes.empty() && !drawn.empty()) {
                std::set<std::string> expected;
                for (const auto& shape : a_look.faceShapes) {
                    expected.insert(LowerText(shape));
                }
                std::vector<std::string> other;
                for (const auto& shape : expected) {
                    if (KindOf(HeadPartNamed(shape)) == "hair" && WearsShownOnHair(a_actor)) {
                        continue;  // a hat, hood or helmet the player sees covers it: nothing wrong
                    }
                    const auto found = drawn.find(shape);
                    if (found == drawn.end()) {
                        problems.push_back(std::format("its {} {} from the face NAM gives it isn't on its head in game. Cause: {}",
                            ShapeKind(npc, shape), shape, WhyNotShown(a_actor, npc, shape)));
                    } else if (!AnyShapeShown(found->second)) {
                        problems.push_back(std::format("its {} {} is on its head but hidden. Cause: {}",
                            ShapeKind(npc, shape), shape, WhyNotShown(a_actor, npc, shape)));
                    }
                }
                for (const auto& [shape, _] : drawn) {
                    if (expected.contains(shape)) continue;
                    auto* part = HeadPartNamed(shape);
                    other.push_back(part ? std::format("{} {} {}", KindOf(part), shape, FromMod(part)) : shape);
                }
                if (!other.empty()) {
                    problems.push_back(std::format("its head in game has parts the face NAM gives it doesn't, so its head was made some other way: {}",
                        Join(other)));
                }
            }
            static std::unordered_set<std::string> logged;
            for (const auto& problem : problems) {
                if (logged.insert(who + problem).second) {
                    SKSE::log::warn("{}: {}.", who, problem);
                }
            }
            return !problems.empty();
        }

        // Checks are made a while after an NPC appears: its head loads after it does.
        constexpr auto kCheckDelay = std::chrono::seconds(10);

        void CheckInView()
        {
            auto* lists = RE::ProcessLists::GetSingleton();
            if (!lists) {
                return;
            }
            std::size_t checked = 0;
            std::size_t withProblems = 0;
            for (const auto& handle : lists->highActorHandles) {
                auto actor = handle.get();
                const auto it = actor && actor->Get3D() ? g_byNpc.find(actor->GetActorBase()) : g_byNpc.end();
                if (it == g_byNpc.end()) {
                    continue;
                }
                ++checked;
                if (HasProblems(actor.get(), *it->second)) {
                    ++withProblems;
                }
            }
            // Only when something is wrong: a log without these lines means every picked NPC in view looked right.
            if (withProblems > 0) {
                SKSE::log::info("Checked {} picked NPCs in view: {} had problems (above).", checked, withProblems);
            }
        }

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

        // A picked NPC coming into view: its values once more, in case a save brought back old ones.
        class Appearing : public RE::BSTEventSink<RE::TESObjectLoadedEvent>
        {
        public:
            RE::BSEventNotifyControl ProcessEvent(const RE::TESObjectLoadedEvent* a_event, RE::BSTEventSource<RE::TESObjectLoadedEvent>*) override
            {
                if (!a_event || !a_event->loaded) {
                    return RE::BSEventNotifyControl::kContinue;
                }
                auto* actor = RE::TESForm::LookupByID<RE::Actor>(a_event->formID);
                auto* npc = actor ? actor->GetActorBase() : nullptr;
                if (const auto it = npc ? g_byNpc.find(npc) : g_byNpc.end(); it != g_byNpc.end()) {
                    Looks::Apply(*it->second);
                    const auto handle = actor->GetHandle();
                    SKSE::GetTaskInterface()->AddTask([handle] { Redraw(handle.get().get()); });
                    Later([handle] {
                        auto shown = handle.get();
                        const auto found = shown && shown->Get3D() ? g_byNpc.find(shown->GetActorBase()) : g_byNpc.end();
                        if (found != g_byNpc.end()) {
                            HasProblems(shown.get(), *found->second);
                        }
                    });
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
            const auto path = SavedFolder() / "Picks.toml";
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

        void Load()
        {
            if (!g_list) {
                return;
            }
            const auto& list = *g_list;
            SKSE::log::info("Skyrim loaded its plugins: making forms...");
            Forms::Load(list);
            SKSE::log::info("Reading picked looks...");
            g_looks = Looks::Load(list);  // drops the files of NPCs left as the game has them
            SKSE::log::info("Checking face files...");
            Files::Redirect::SelfCheck();
            SKSE::log::info("Giving picked NPCs their looks...");
            std::unordered_map<RE::TESNPC*, RE::BGSVoiceType*> speaksAs;
            for (const auto& look : g_looks) {
                g_byNpc[look.npc] = &look;
                if (look.speaksAs) {
                    speaksAs[look.npc] = look.speaksAs;
                }
            }
            ApplyAll();
            Voices::Set(std::move(speaksAs));

            static Appearing appearing;
            if (auto* events = RE::ScriptEventSourceHolder::GetSingleton()) {
                events->AddEventSink<RE::TESObjectLoadedEvent>(&appearing);
            }
            SKSE::log::info("Ready: waiting for a game to load.");
        }

        void OnMessage(SKSE::MessagingInterface::Message* a_message)
        {
            switch (a_message->type) {
            case SKSE::MessagingInterface::kDataLoaded:
                Load();
                break;
            case SKSE::MessagingInterface::kPostLoadGame:
            case SKSE::MessagingInterface::kNewGame:
                SKSE::GetTaskInterface()->AddTask([] {
                    SKSE::log::info("Game loaded: giving NPCs in view their looks...");
                    ApplyAll();
                    RedrawLoaded();
                    SKSE::log::info("Done.");
                    Later(CheckInView);
                });
                break;
            default:
                break;
            }
        }
    }

    void Start()
    {
        ReadList();
        SKSE::GetMessagingInterface()->RegisterListener(OnMessage);
    }
}
