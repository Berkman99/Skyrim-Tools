#include "PCH.h"

#include "Picks/Looks.h"
#include "Log/Record.h"

#include <cmath>

#include "Files/Redirect.h"
#include "Log/Watch.h"
#include "Picks/Forms.h"
#include "Picks/KidBodies.h"

#include <Windows.h>

namespace NAM::Looks
{
    namespace
    {
        using HeadType = RE::BGSHeadPart::HeadPartType;
        using Template = RE::ACTOR_BASE_DATA::TEMPLATE_USE_FLAG;

        // The list is UTF-8; the game's names are Windows-1252, as plugins store them. A name that doesn't fit
        // Western text (typed in Russian, say) stays UTF-8, the way translated mods store theirs.
        std::string GameText(const std::string& a_utf8)
        {
            const auto wideLength = MultiByteToWideChar(CP_UTF8, 0, a_utf8.data(), static_cast<int>(a_utf8.size()), nullptr, 0);
            std::wstring wide(static_cast<std::size_t>(wideLength), L'\0');
            MultiByteToWideChar(CP_UTF8, 0, a_utf8.data(), static_cast<int>(a_utf8.size()), wide.data(), wideLength);
            BOOL       lost = FALSE;
            const auto length = WideCharToMultiByte(1252, 0, wide.data(), wideLength, nullptr, 0, nullptr, &lost);
            if (lost) {
                return a_utf8;
            }
            std::string text(static_cast<std::size_t>(length), '\0');
            WideCharToMultiByte(1252, 0, wide.data(), wideLength, text.data(), length, nullptr, nullptr);
            return text;
        }

        template <class T>
        T* Form(const toml::table& a_entry, std::string_view a_key, std::vector<std::string>& a_lacking)
        {
            const auto text = a_entry[a_key].value<std::string>();
            if (!text || text->empty()) {
                return nullptr;
            }
            auto* form = Forms::LookupAs<T>(*text);
            if (!form) {
                a_lacking.push_back(std::format("its {} {}", a_key, *text));
            }
            return form;
        }

        // The game adds the race's head and mouth to an NPC whose record has none of its own (most vanilla NPCs),
        // so a list taken from such a record gets them too: they move the mouth and face when it talks.
        // a_leftOut: the race's parts of those kinds that aren't added, as the list has one of its own.
        std::vector<RE::BGSHeadPart*> WithRaceParts(std::vector<RE::BGSHeadPart*> a_parts, RE::TESRace* a_race, bool a_female,
            std::vector<RE::BGSHeadPart*>* a_leftOut = nullptr)
        {
            const auto has = [&](HeadType a_type) {
                return std::ranges::any_of(a_parts, [&](auto* p) {
                    return p && p->type == a_type && !p->flags.all(RE::BGSHeadPart::Flag::kIsExtraPart);
                });
            };
            const auto* data = a_race ? a_race->faceRelatedData[a_female ? RE::SEX::kFemale : RE::SEX::kMale] : nullptr;
            if (data && data->headParts) {
                const bool face = has(HeadType::kFace);
                const bool misc = has(HeadType::kMisc);
                for (auto* part : *data->headParts) {
                    if (part && ((part->type == HeadType::kFace && !face) || (part->type == HeadType::kMisc && !misc))) {
                        a_parts.push_back(part);
                    } else if (part && a_leftOut && (part->type == HeadType::kFace || part->type == HeadType::kMisc)) {
                        a_leftOut->push_back(part);
                    }
                }
            }
            return a_parts;
        }

        std::string LowerText(const char* a_text)
        {
            std::string text = a_text ? a_text : "";
            std::ranges::transform(text, text.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
            return text;
        }

        // Whether the game makes the head from its parts' own meshes instead of the face file: it does when the file lacks a
        // part the list gives. Only the first part listed of a kind an NPC has one of counts, and one without a mesh never does.
        bool MadeFromParts(const Look& a_look)
        {
            if (a_look.faceShapes.empty()) {
                return false;
            }
            std::set<std::string> inFile;
            for (const auto& shape : a_look.faceShapes) inFile.insert(LowerText(shape.c_str()));
            std::set<HeadType> seen;
            for (auto* part : a_look.headParts) {
                const auto type = part->type.get();
                const bool several = type == HeadType::kMisc || type == HeadType::kScar;
                if (!several && !seen.insert(type).second) continue;
                const char* model = part->GetModel();
                if (model && *model && !inFile.contains(LowerText(part->formEditorID.c_str()))) return true;
            }
            return false;
        }

        // Whether NAM, a mod or the game's archives have a head part's mesh.
        bool HasMesh(const RE::BGSHeadPart* a_part)
        {
            auto path = LowerText(a_part->GetModel());
            if (path.empty()) return false;
            if (path.starts_with("data\\")) path = path.substr(5);
            if (!path.starts_with("meshes\\")) path = "meshes\\" + path;
            return !Files::Redirect::ServedFrom(path).empty() || RE::BSResourceNiBinaryStream(path).good();
        }

        // A mouth of the face mod's own without a mesh shows only when the game draws the face file. When it makes the head
        // from separate parts, the NPC gets its race's mouth instead, as without NAM: otherwise it has no teeth. Done as the
        // list is read, before the game shows anything, and files are looked for only for such a face.
        void GiveRaceMouth(Look& a_look, std::string_view a_npc)
        {
            const auto own = std::ranges::find_if(a_look.headParts, [](auto* a_part) { return a_part->type == HeadType::kMisc && !a_part->flags.all(RE::BGSHeadPart::Flag::kIsExtraPart); });
            if (own == a_look.headParts.end() || !MadeFromParts(a_look) || HasMesh(*own)) {
                return;
            }
            auto*       race = a_look.race ? a_look.race : a_look.npc->race;
            const bool  female = a_look.female ? *a_look.female : a_look.npc->IsFemale();
            const auto* data = race ? race->faceRelatedData[female ? RE::SEX::kFemale : RE::SEX::kMale] : nullptr;
            if (!data || !data->headParts) {
                return;
            }
            for (auto* part : *data->headParts) {
                if (part && part->type == HeadType::kMisc && HasMesh(part)) {
                    Record::Note(a_npc, std::format("Gets its race's mouth {} ({:08X}): the game makes its head from separate parts, and its face mod's own mouth {} has no mesh ({}).",
                        part->formEditorID.c_str(), part->GetFormID(), (*own)->formEditorID.c_str(), (*own)->GetModel()));
                    *own = part;
                    a_look.raceMouth = part;
                    return;
                }
            }
        }

        // The game puts the parts attached to each head part (a hair's hairline, the lashes some eyes have) on the NPC
        // too, right after it, when it loads the NPC from its plugin: without them in the list, those parts get no
        // movement (lashes stay still when the eyelids blink).
        std::vector<RE::BGSHeadPart*> WithAttachedParts(const std::vector<RE::BGSHeadPart*>& a_parts)
        {
            std::vector<RE::BGSHeadPart*> all;
            std::function<void(RE::BGSHeadPart*)> add = [&](RE::BGSHeadPart* a_part) {
                if (!a_part || std::ranges::find(all, a_part) != all.end()) {
                    return;
                }
                all.push_back(a_part);
                for (auto* attached : a_part->extraParts) {
                    add(attached);
                }
            };
            for (auto* part : a_parts) {
                add(part);
            }
            return all;
        }

        void SetHeadParts(RE::TESNPC* a_npc, const std::vector<RE::BGSHeadPart*>& a_parts)
        {
            const auto count = static_cast<std::int8_t>(std::min<std::size_t>(a_parts.size(), 127));
            if (a_npc->numHeadParts == count && a_npc->headParts && std::equal(a_parts.begin(), a_parts.begin() + count, a_npc->headParts)) {
                return;
            }
            auto* parts = count > 0 ? RE::calloc<RE::BGSHeadPart*>(static_cast<std::size_t>(count)) : nullptr;
            std::copy_n(a_parts.begin(), count, parts);
            a_npc->headParts = parts;
            a_npc->numHeadParts = count;
        }

        // An NPC that takes its looks from a template ignores its own: it gets the template's looks as its own
        // first, so the picked values below are the ones the game uses.
        void StopUsingTemplateLooks(RE::TESNPC* a_npc)
        {
            if (!a_npc->actorData.templateUseFlags.all(Template::kTraits)) {
                return;
            }
            if (auto* from = a_npc->baseTemplateForm ? a_npc->baseTemplateForm->As<RE::TESNPC>() : nullptr) {
                a_npc->race = from->race;
                a_npc->skin = from->skin;
                a_npc->height = from->height;
                a_npc->weight = from->weight;
                a_npc->voiceType = from->voiceType;
            }
            a_npc->actorData.templateUseFlags.reset(Template::kTraits);
        }
    }

    std::vector<Look> Load(const toml::table& a_list)
    {
        std::vector<Look> looks;
        const auto*       entries = a_list["looks"].as_array();
        if (!entries) {
            return looks;
        }

        for (const auto& node : *entries) {
            const auto* entry = node.as_table();
            // A face with a race of a mod's own: while that race is in the game, its look with that race (else on the NPC's own).
            toml::table withRace;
            const auto* custom = entry ? (*entry)["with_race"].as_table() : nullptr;
            const auto  race = custom ? (*custom)["race"].value<std::string>() : std::nullopt;
            const bool raceThere = race && Forms::LookupAs<RE::TESRace>(*race);
            if (raceThere) {
                withRace = *entry;
                for (const auto& [key, value] : *custom) withRace.insert_or_assign(key.str(), value);
                entry = &withRace;
            }
            const auto  listed = entry ? (*entry)["target"].value<std::string>() : std::nullopt;
            if (!entry || !listed) {
                SKSE::log::warn("A [[looks]] entry without its NPC: {}", entry ? Record::Entry(*entry) : "not a table");
                continue;
            }
            const Record::Scope working(*listed);
            // A face next in line of a "Don't use" mod's NPC: only the one chosen for the profile being played.
            if (!Files::Redirect::IsChosen(*entry)) {
                Record::Note(*listed, std::format("Its next-in-line face from {} isn't used: {} is the one chosen.", (*entry)["choice_mod"].value_or(""s),
                    Files::Redirect::ChosenFor(*entry)));
                continue;
            }
            const auto  target = entry ? (*entry)["target"].value<std::string>() : std::nullopt;
            auto*       npc = target ? Forms::LookupAs<RE::TESNPC>(*target) : nullptr;
            if (!npc) {
                SKSE::log::warn("{} isn't in the game.", *listed);
                Record::Unusual(*listed, "Not given its look: it isn't in the game.");
                continue;
            }
            // Everything the list gives it, as Save wrote it, and what happens to each face file.
            Record::Note(*listed, "The picks list gives it: " + Record::Entry(*entry));
            if (const auto* faces = (*entry)["faces"].as_array()) {
                for (const auto& face : *faces) {
                    if (const auto path = face.value<std::string>()) {
                        const auto outcome = Files::Redirect::Outcome(*path);
                        const auto line = std::format("Face file {}: {}.", *path, outcome);
                        if (outcome.starts_with("served")) Record::Note(*listed, line);
                        else Record::Unusual(*listed, line);
                    }
                }
            }

            // What it needs that isn't in the game (a mod removed, renamed or turned off since Save): then the NPC is
            // left as the game has it, never given part of its picked face.
            std::vector<std::string> lacking;
            if (const auto* faces = (*entry)["faces"].as_array()) {
                for (const auto& face : *faces) {
                    if (const auto path = face.value<std::string>(); path && Files::Redirect::IsMissing(*path)) {
                        lacking.push_back(std::format("its face file {}", *path));
                    }
                }
            }

            Look look;
            look.npc = npc;
            look.plannedBody = !custom || raceThere == (*custom)["on"].value_or(raceThere);
            if (const auto* faces = (*entry)["faces"].as_array()) {
                for (const auto& face : *faces) {
                    if (const auto path = face.value<std::string>(); path && path->size() > 4 && _stricmp(path->c_str() + path->size() - 4, ".nif") == 0) {
                        look.faceMesh = *path;
                    }
                }
            }
            if (const auto* shapes = (*entry)["face_shapes"].as_array()) {
                for (const auto& shape : *shapes) {
                    if (const auto text = shape.value<std::string>()) look.faceShapes.push_back(*text);
                }
            }
            if (const auto* paint = (*entry)["paint_overlays"].as_array()) {
                for (const auto& item : *paint) {
                    const auto* layer = item.as_table();
                    const auto  node = layer ? (*layer)["node"].value<std::string>() : std::nullopt;
                    const auto  texture = layer ? (*layer)["texture"].value<std::string>() : std::nullopt;
                    if (!node || !texture) {
                        Record::Note(*listed, std::format("A paint overlay without its slot or texture is left out: {}.", layer ? Record::Entry(*layer) : "not a table"));
                        continue;
                    }
                    Look::Overlay overlay{ *node, *texture };
                    if (const auto tint = (*layer)["tint"].value<std::int64_t>()) overlay.tint = static_cast<std::int32_t>(*tint);
                    overlay.alpha = (*layer)["alpha"].value_or(1.0f);
                    look.paintOverlays.push_back(std::move(overlay));
                }
            }
            look.raceSkin = (*entry)["skin"].value<std::string>() == "none";
            look.skin = look.raceSkin ? nullptr : Form<RE::TESObjectARMO>(*entry, "skin", lacking);
            // The list names no body for a picked face whose mod brings none (a rename has no face files).
            look.usesOwnSkin = !look.faceMesh.empty() && (*entry)["skin"].value_or(""s).empty();
            // A race that isn't there (its mod is off) just isn't one of them.
            if (const auto* races = (*entry)["body_races"].as_array()) {
                for (const auto& raceNode : *races) {
                    if (const auto text = raceNode.value<std::string>(); text && !text->empty()) {
                        if (auto* race = Forms::LookupAs<RE::TESRace>(*text)) look.bodyRaces.push_back(race);
                    }
                }
                // A face made for another race lists that one, there or not; a kid's body lists its own.
                look.movedRace = !races->empty() && std::ranges::find(look.bodyRaces, npc->race) == look.bodyRaces.end();
            }
            look.hairColor = Form<RE::BGSColorForm>(*entry, "hair_color", lacking);
            look.headTexture = Form<RE::BGSTextureSet>(*entry, "head_texture", lacking);
            look.race = Form<RE::TESRace>(*entry, "race", lacking);
            // One that isn't there would leave the kid without a body: it gets its race's skeleton then.
            if (const auto path = (*entry)["skeleton"].value<std::string>()) {
                if (RE::BSResourceNiBinaryStream(*path).good()) {
                    look.skeleton = path->substr(_strnicmp(path->c_str(), "meshes\\", 7) == 0 ? 7 : 0);
                } else {
                    Record::Unusual(*listed, std::format("Gets its race's skeleton: {}, which its face was made with, isn't there.", *path));
                }
            }
            // The outfit a kid's face was made for: a piece that isn't there is only left out.
            if (const auto* pieces = (*entry)["outfit"].as_array()) {
                for (const auto& piece : *pieces) {
                    const auto text = piece.value<std::string>();
                    if (auto* addon = text ? Forms::LookupAs<RE::TESObjectARMA>(*text) : nullptr) look.outfit.push_back(addon);
                }
            }
            // A voice whose mod is off is only left out: the NPC keeps its own, and still gets its face.
            std::vector<std::string> noVoice;
            look.voice = Form<RE::BGSVoiceType>(*entry, "voice", noVoice);
            look.speaksAs = Form<RE::BGSVoiceType>(*entry, "speaks_as", noVoice);
            for (const auto& what : noVoice) Record::Unusual(*listed, std::format("Keeps its own voice: {} isn't in the game.", what));
            if (const auto value = (*entry)["height"].value<double>()) look.height = static_cast<float>(*value);
            if (const auto value = (*entry)["weight"].value<double>()) look.weight = static_cast<float>(*value);
            look.female = (*entry)["female"].value<bool>();
            if (look.female && npc->IsFemale() != *look.female) {
                look.sexChanged = true;
                Record::Note(*listed, std::format("Changes sex: {} -> {}.", npc->IsFemale() ? "female" : "male", *look.female ? "female" : "male"));
                SKSE::log::info("{}: sex {} -> {}, race {:08X} -> {:08X}, lines of voice {:08X} played in {:08X}, opposite-gender animations {} -> off.", *target,
                    npc->IsFemale() ? "female" : "male", *look.female ? "female" : "male",
                    npc->race ? npc->race->GetFormID() : 0, look.race ? look.race->GetFormID() : (npc->race ? npc->race->GetFormID() : 0),
                    npc->voiceType ? npc->voiceType->GetFormID() : 0, look.speaksAs ? look.speaksAs->GetFormID() : 0,
                    npc->UsesOppositeGenderAnims() ? "on" : "off");
            }
            if (const auto* tint = (*entry)["body_tint"].as_array(); tint && tint->size() == 3) {
                look.bodyTint = RE::Color{ static_cast<std::uint8_t>((*tint)[0].value_or(0)), static_cast<std::uint8_t>((*tint)[1].value_or(0)),
                    static_cast<std::uint8_t>((*tint)[2].value_or(0)), 0 };
            }
            if (const auto name = (*entry)["name"].value<std::string>()) {
                look.name = GameText(*name);
            }
            look.renamed = (*entry)["renamed"].value_or(false);
            if (const auto* parts = (*entry)["head_parts"].as_array()) {
                look.setHeadParts = true;
                for (const auto& part : *parts) {
                    const auto text = part.value<std::string>();
                    if (auto* headPart = text ? Forms::LookupAs<RE::BGSHeadPart>(*text) : nullptr) {
                        look.headParts.push_back(headPart);
                    } else if (text) {
                        lacking.push_back(std::format("its head part {}", *text));
                    }
                }
            }
            if (!lacking.empty()) {
                if (const auto* faces = (*entry)["faces"].as_array()) {
                    for (const auto& face : *faces) {
                        if (const auto path = face.value<std::string>()) {
                            Files::Redirect::Drop(*path, lacking.front() + " isn't in the game");
                        }
                    }
                }
                SKSE::log::warn("{} keeps its look from the game: {} isn't there anymore.", *target, lacking.front());
                std::string all;
                for (const auto& what : lacking) all += (all.empty() ? "" : ", ") + what;
                Record::Unusual(*listed, std::format("Keeps its look from the game: not in the game anymore: {}.", all));
                for (const auto& what : lacking | std::views::drop(1)) {
                    SKSE::log::warn("{}: {} isn't there either.", *target, what);
                }
                continue;
            }
            GiveRaceMouth(look, *listed);
            Record::Note(*listed, "Gets its picked look.");
            looks.push_back(std::move(look));
        }

        SKSE::log::info("Picked NPCs: {}.", looks.size());
        return looks;
    }

    RE::TESRace* WearsAs(RE::TESRace* a_race) { return a_race && a_race->armorParentRace ? a_race->armorParentRace : a_race; }

    bool IsFor(const RE::TESObjectARMA* a_piece, const RE::TESRace* a_race)
    {
        return a_race && (a_piece->race == a_race || std::ranges::find(a_piece->additionalRaces, a_race) != a_piece->additionalRaces.end());
    }

    bool Fits(const RE::TESObjectARMA* a_piece, RE::TESRace* a_race) { return IsFor(a_piece, WearsAs(a_race)); }

    namespace
    {
        // Body pieces NAM made to fit an NPC's race -> the piece each was copied from (main thread only).
        std::unordered_map<const RE::TESForm*, const RE::TESForm*> g_copiedFrom;

        // The NPC shows the same skin pieces as the face's owner, whatever either's race: the pieces for the face's race
        // (a_faceRace: the one it wears its pieces as, see Fits) and no others. A piece's own list of races says nothing here: a mod may have its body for a race
        // and leave out the hands and feet (Alva - High Poly Replacer's, for Dark Elves), and a skin lists pieces for
        // other races and creatures too (a child's, a horse's). PicksWriter.PiecesShown is the same rule, for NAM.log.
        // The NPC gets a skin of NAM's own for it, never the one it was made from: skins and their pieces are shared
        // (the game's own human skin lists the Argonian hands before the human ones, so making those fit Nords would give
        // every Nord Argonian hands). Made once for each skin and pair of races.
        // A kid always gets one, with copies of every piece: their skin textures stay off clothes made for another body (see KidBodies).
        void FitBody(RE::TESNPC* a_npc, RE::TESRace* a_faceRace)
        {
            auto* race = a_npc->race;
            auto* skin = a_npc->skin;
            if (!skin || !race || !a_faceRace) {
                return;
            }
            static std::map<std::tuple<RE::TESObjectARMO*, RE::TESRace*, RE::TESRace*>, RE::TESObjectARMO*> fitted;  // main thread only
            if (const auto it = fitted.find({ skin, race, a_faceRace }); it != fitted.end()) {
                a_npc->skin = it->second;
                return;
            }
            const auto onNpc = [&](RE::TESObjectARMA* a_piece) { return Fits(a_piece, race); };
            const auto onFace = [&](RE::TESObjectARMA* a_piece) { return IsFor(a_piece, a_faceRace); };
            const auto& pieces = skin->armorAddons;
            const bool  kid = race->IsChildRace();
            // Nothing for the face's race, or the NPC shows the same pieces already: the skin is right as it is.
            if (std::ranges::none_of(pieces, [&](auto* p) { return p && onFace(p); }) ||
                (!kid && std::ranges::all_of(pieces, [&](auto* p) { return !p || onFace(p) == onNpc(p); }))) {
                return;
            }
            auto* factory = RE::IFormFactory::GetConcreteFormFactoryByType<RE::TESObjectARMO>();
            auto* own = factory ? factory->Create() : nullptr;
            if (!own) {
                SKSE::log::warn("{:08X}: couldn't make a skin of its own, so its skin {:08X} doesn't fit its race.", a_npc->GetFormID(), skin->GetFormID());
                return;
            }
            own->Copy(skin);
            own->armorAddons.clear();
            for (auto* piece : pieces) {
                if (!piece || !onFace(piece)) {
                    continue;
                }
                const bool fits = onNpc(piece);
                auto* copy = fits && !kid ? nullptr : Forms::CopyOf(piece);
                if (copy) {
                    g_copiedFrom[copy] = piece;
                    if (kid) KidBodies::KeepToItself(copy);
                }
                if (copy && !fits) {
                    copy->additionalRaces.push_back(WearsAs(race));
                    SKSE::log::info("{:08X}: body piece {:08X} made to fit its race {:08X} (on a skin of its own).", a_npc->GetFormID(), piece->GetFormID(), race->GetFormID());
                }
                own->armorAddons.push_back(copy ? copy : piece);
            }
            fitted[{ skin, race, a_faceRace }] = own;
            g_copiedFrom[own] = skin;
            a_npc->skin = own;
        }
    }

    bool Apply(const Look& a_look, bool a_first)
    {
        const Watch::NamWrites ours;  // NAM's own writes: no watchpoint goes off on them
        auto* npc = a_look.npc;
        // Whether anything it gives was different (the same comparison NAM.log's "something changed it" uses): an NPC
        // already as NAM gives it needn't be drawn again.
        const bool different = !Changed(a_look).empty();
        const Record::Scope working(npc);
        StopUsingTemplateLooks(npc);
        // An NPC the game draws with another's face (its template's: The Caller, Galmar's and Rikke's copies): the picked
        // face is its own, so it's drawn with that. A rename alone keeps the face it has.
        const bool givesFace = a_look.setHeadParts || !a_look.faceMesh.empty();
        if (givesFace && npc->faceNPC && npc->faceNPC != npc) {
            SKSE::log::info("{} ({:08X}) was drawn with the face of {} ({:08X}) in game: it gets the picked face instead.",
                npc->GetName(), npc->GetFormID(), npc->faceNPC->GetName(), npc->faceNPC->GetFormID());
            Record::Note(npc, std::format("Was drawn with the face of {} ({:08X}): gets the picked face instead.", npc->faceNPC->GetName(), npc->faceNPC->GetFormID()));
            npc->faceNPC = nullptr;
        }
        if (a_look.race) npc->race = a_look.race;
        if (a_look.skin) {
            npc->skin = a_look.skin;
            FitBody(npc, a_look.bodyRaces.empty() ? nullptr : a_look.bodyRaces.back());
        }
        if (a_look.raceSkin) npc->skin = nullptr;
        // As when the face mod's plugin wins without NAM: the body another mod's plugin gives the NPC isn't used. Only the
        // first time: what's given a body while the game runs (TheNewGentleman does) keeps it.
        if (a_look.usesOwnSkin && a_first && npc->skin) {
            SKSE::log::info("{} ({:08X}): its picked face brings no body skin, so it uses your skin instead of {:08X} from {}.", npc->GetName(), npc->GetFormID(),
                npc->skin->GetFormID(), npc->skin->GetFile(0) ? npc->skin->GetFile(0)->GetFilename() : "no plugin"sv);
            npc->skin = nullptr;
        }
        if (a_look.height) npc->height = *a_look.height;
        if (a_look.weight) npc->weight = *a_look.weight;
        if (a_look.bodyTint) npc->bodyTintColor = *a_look.bodyTint;
        if (a_look.voice) npc->voiceType = a_look.voice;
        // The short name is what dialogue subtitles show in front of the lines (many NPCs have one), so it follows the rename.
        if (a_look.name) {
            npc->fullName = *a_look.name;
            npc->shortName = *a_look.name;
        }
        if (a_look.female) {
            if (*a_look.female) {
                npc->actorData.actorBaseFlags.set(RE::ACTOR_BASE_DATA::Flag::kFemale);
            } else {
                npc->actorData.actorBaseFlags.reset(RE::ACTOR_BASE_DATA::Flag::kFemale);
            }
        }
        // "Opposite gender animations" would give the new sex the old sex's animations: the NPC uses the new sex's own.
        if (a_look.sexChanged) {
            npc->actorData.actorBaseFlags.reset(RE::ACTOR_BASE_DATA::Flag::kOppositeGenderAnims);
        }
        if (a_look.hairColor) npc->SetHairColor(a_look.hairColor);
        if (a_look.headTexture) npc->SetFaceTexture(a_look.headTexture);
        if (a_look.setHeadParts) {
            SetHeadParts(npc, WithAttachedParts(WithRaceParts(a_look.headParts, npc->race, npc->IsFemale())));
        }
        return different;
    }

    namespace
    {
        std::string Named(const RE::TESForm* a_form)
        {
            if (!a_form) {
                return "none";
            }
            const char* id = a_form->GetFormEditorID();
            return std::format("{}{:08X}", id && *id ? std::string(id) + " " : "", a_form->GetFormID());
        }
    }

    const RE::TESForm* OriginalOf(const RE::TESForm* a_piece)
    {
        const auto it = g_copiedFrom.find(a_piece);
        return it != g_copiedFrom.end() ? it->second : a_piece;
    }

    std::vector<RE::BGSHeadPart*> GivenParts(const Look& a_look)
    {
        auto* npc = a_look.npc;
        return WithAttachedParts(WithRaceParts(a_look.headParts, a_look.race ? a_look.race : npc->race, a_look.female ? *a_look.female : npc->IsFemale()));
    }

    std::vector<RE::BGSHeadPart*> FromRace(const Look& a_look)
    {
        auto       given = GivenParts(a_look);
        const auto listed = WithAttachedParts(a_look.headParts);
        std::erase_if(given, [&](auto* a_part) { return std::ranges::find(listed, a_part) != listed.end(); });
        return given;
    }

    std::vector<RE::BGSHeadPart*> LeftOut(const Look& a_look)
    {
        auto*                         npc = a_look.npc;
        std::vector<RE::BGSHeadPart*> leftOut;
        WithRaceParts(a_look.headParts, a_look.race ? a_look.race : npc->race, a_look.female ? *a_look.female : npc->IsFemale(), &leftOut);
        return leftOut;
    }

    std::vector<std::string> Changed(const Look& a_look)
    {
        auto*                    npc = a_look.npc;
        std::vector<std::string> changed;
        const auto form = [&](std::string_view a_what, const RE::TESForm* a_has, const RE::TESForm* a_gives) {
            if (a_has != a_gives) changed.push_back(std::format("{} {} (NAM gives {})", a_what, Named(a_has), Named(a_gives)));
        };
        const auto number = [&](std::string_view a_what, float a_has, const std::optional<float>& a_gives) {
            if (a_gives && std::abs(a_has - *a_gives) > 0.0005f) changed.push_back(std::format("{} {:.3f} (NAM gives {:.3f})", a_what, a_has, *a_gives));
        };
        if (a_look.race) form("race", npc->race, a_look.race);
        if (a_look.skin) form("skin", OriginalOf(npc->skin), a_look.skin);  // a skin NAM made to fit its race is the one it gives
        if (a_look.raceSkin && npc->skin) form("skin", npc->skin, nullptr);
        number("height", npc->height, a_look.height);
        number("weight", npc->weight, a_look.weight);
        if (a_look.voice) form("voice", npc->voiceType, a_look.voice);
        if (npc->actorData.templateUseFlags.all(Template::kTraits)) {
            changed.push_back("looks from its template");
        }
        if (a_look.name && *a_look.name != (npc->fullName.c_str() ? npc->fullName.c_str() : "")) {
            changed.push_back(std::format("name \"{}\" (NAM gives \"{}\")", npc->fullName.c_str() ? npc->fullName.c_str() : "", *a_look.name));
        } else if (a_look.name && *a_look.name != (npc->shortName.c_str() ? npc->shortName.c_str() : "")) {
            changed.push_back(std::format("short name \"{}\" (NAM gives \"{}\")", npc->shortName.c_str() ? npc->shortName.c_str() : "", *a_look.name));
        }
        if (a_look.sexChanged && npc->actorData.actorBaseFlags.all(RE::ACTOR_BASE_DATA::Flag::kOppositeGenderAnims)) {
            changed.push_back("opposite sex animations on (NAM gives off)");
        }
        if (a_look.female && npc->IsFemale() != *a_look.female) {
            changed.push_back(std::format("sex {} (NAM gives {})", npc->IsFemale() ? "female" : "male", *a_look.female ? "female" : "male"));
        }
        if (a_look.bodyTint) {
            const auto& has = npc->bodyTintColor;
            const auto& gives = *a_look.bodyTint;
            if (has.red != gives.red || has.green != gives.green || has.blue != gives.blue) {
                changed.push_back(std::format("skin tone {},{},{} (NAM gives {},{},{})", has.red, has.green, has.blue, gives.red, gives.green, gives.blue));
            }
        }
        const auto* head = npc->headRelatedData;
        if (a_look.hairColor) form("hair colour", head ? head->hairColor : nullptr, a_look.hairColor);
        if (a_look.headTexture) form("face texture", head ? head->faceDetails : nullptr, a_look.headTexture);
        if (a_look.setHeadParts) {
            // Both ways: a part it should have and doesn't, and one it has that NAM doesn't give (another mod's).
            const auto gives = GivenParts(a_look);
            std::vector<RE::BGSHeadPart*> has;
            for (std::int8_t i = 0; npc->headParts && i < npc->numHeadParts; ++i) {
                if (npc->headParts[i]) has.push_back(npc->headParts[i]);
            }
            std::string missing, extra;
            for (auto* part : gives) {
                if (part && std::ranges::find(has, part) == has.end()) missing += (missing.empty() ? "" : ", ") + Named(part);
            }
            for (auto* part : has) {
                if (std::ranges::find(gives, part) == gives.end()) extra += (extra.empty() ? "" : ", ") + Named(part);
            }
            if (!missing.empty()) changed.push_back("head parts without " + missing);
            if (!extra.empty()) changed.push_back("head parts with " + extra + " too (NAM doesn't give them)");
        }
        const bool givesFace = a_look.setHeadParts || !a_look.faceMesh.empty();
        if (givesFace && npc->faceNPC && npc->faceNPC != npc) {
            changed.push_back(std::format("drawn with the face of {} ({:08X})", npc->faceNPC->GetName(), npc->faceNPC->GetFormID()));
        }
        return changed;
    }
}
