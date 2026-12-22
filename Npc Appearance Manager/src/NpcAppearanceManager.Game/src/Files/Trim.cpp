#include "PCH.h"

#include "Files/Trim.h"

#include <set>

namespace NAM::Files::Trim
{
    namespace
    {
        std::string Lower(std::string_view a_text)
        {
            std::string out(a_text);
            for (auto& c : out) {
                c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
            }
            return out;
        }

        std::string_view TrimWs(std::string_view a_text)
        {
            while (!a_text.empty() && (a_text.front() == ' ' || a_text.front() == '\t')) a_text.remove_prefix(1);
            while (!a_text.empty() && (a_text.back() == ' ' || a_text.back() == '\t' || a_text.back() == '\r')) a_text.remove_suffix(1);
            return a_text;
        }

        std::vector<std::string> Lines(const std::string& a_text)
        {
            std::vector<std::string> lines;
            std::size_t              start = 0;
            while (true) {
                const auto end = a_text.find('\n', start);
                lines.emplace_back(a_text.substr(start, end == std::string::npos ? std::string::npos : end - start));
                if (end == std::string::npos) {
                    break;
                }
                start = end + 1;
            }
            return lines;
        }

        std::string Join(const std::vector<std::string>& a_lines)
        {
            std::string out;
            for (std::size_t i = 0; i < a_lines.size(); ++i) {
                if (i) out += '\n';
                out += a_lines[i];
            }
            return out;
        }

        RE::FormID NpcId(RE::TESForm* a_form)
        {
            return a_form && a_form->Is(RE::FormType::NPC) ? a_form->GetFormID() : 0;
        }

        // "Plugin.esp|5900" as SkyPatcher writes NPCs (its ID in that plugin, in hex).
        std::string SkyPatcherId(RE::FormID a_id)
        {
            const auto* form = RE::TESForm::LookupByID(a_id);
            const auto* file = form ? form->GetFile(0) : nullptr;
            if (!file) {
                return {};
            }
            return std::format("{}|{:X}", file->GetFilename(), file->IsLight() ? (a_id & 0xFFF) : (a_id & 0xFFFFFF));
        }

        // ---- Recast ----

        // A Recast selector: "0x<hex>~<plugin>", an editor ID, or a table { form_id = ... } / { editor_id = ... }.
        RE::FormID RecastNpc(std::string_view a_text)
        {
            if (a_text.empty()) {
                return 0;
            }
            if (const auto tilde = a_text.find('~'); tilde != std::string_view::npos) {
                if (a_text.size() < 3 || a_text[0] != '0' || (a_text[1] != 'x' && a_text[1] != 'X') || tilde + 1 >= a_text.size()) {
                    return 0;  // Recast rejects it
                }
                RE::FormID id = 0;
                const auto hex = a_text.substr(2, tilde - 2);
                if (std::from_chars(hex.data(), hex.data() + hex.size(), id, 16).ec != std::errc{}) {
                    return 0;
                }
                auto* handler = RE::TESDataHandler::GetSingleton();
                return handler ? NpcId(handler->LookupForm(id, a_text.substr(tilde + 1))) : 0;
            }
            return NpcId(RE::TESForm::LookupByEditorID(std::string(a_text)));
        }

        RE::FormID RecastNpc(const toml::node* a_node)
        {
            if (!a_node) {
                return 0;
            }
            if (const auto text = a_node->value<std::string>()) {
                return RecastNpc(*text);
            }
            if (const auto* table = a_node->as_table()) {
                if (const auto form = (*table)["form_id"].value<std::string>()) return form->find('~') != std::string::npos ? RecastNpc(*form) : 0;
                if (const auto editor = (*table)["editor_id"].value<std::string>()) return editor->find('~') == std::string::npos ? RecastNpc(*editor) : 0;
            }
            return 0;
        }

        std::uint32_t Line(const toml::source_region& a_region) { return a_region.begin.line; }
    }

    std::optional<std::string> Recast(const std::string& a_text, const GivesMap& a_gives, std::vector<Overlay>& a_overlays, Notes& a_notes)
    {
        if (a_gives.empty()) {
            return std::nullopt;
        }
        toml::table doc;
        try {
            doc = toml::parse(a_text);
        } catch (const toml::parse_error& e) {
            // Recast skips a file it can't read: left as it is.
            SKSE::log::warn("A Recast file NAM trims can't be read (Recast skips it too), left as it is: {}", e.description());
            return std::nullopt;
        }
        const auto lines = Lines(a_text);
        const auto last = static_cast<std::uint32_t>(lines.size());

        // Each table's header line ("[bodies]", "[[npcs]]"): the nearest one above its first key.
        const auto headerOf = [&](const toml::table& a_table) -> std::uint32_t {
            std::uint32_t first = Line(a_table.source());
            for (auto&& [key, value] : a_table) {
                const auto at = key.source().begin.line ? key.source().begin.line : value.source().begin.line;
                if (at && (!first || at < first)) first = at;
            }
            for (auto line = first; line >= 1 && line <= last; --line) {
                if (TrimWs(lines[line - 1]).starts_with('[')) return line;
            }
            return first;
        };
        std::vector<std::uint32_t> headers;
        for (auto&& [key, value] : doc) {
            if (const auto* table = value.as_table()) {
                headers.push_back(headerOf(*table));
            } else if (const auto* array = value.as_array(); array && array->is_array_of_tables()) {
                for (const auto& element : *array) headers.push_back(headerOf(*element.as_table()));
            }
        }
        std::ranges::sort(headers);
        const auto blockEnd = [&](std::uint32_t a_header) {
            const auto next = std::ranges::upper_bound(headers, a_header);
            return next == headers.end() ? last : *next - 1;
        };

        std::set<std::uint32_t> drop;
        const auto              range = [&](std::uint32_t a_from, std::uint32_t a_to) {
            for (auto line = a_from; line && line <= a_to && line <= last; ++line) drop.insert(line);
        };
        const auto itemRange = [&](const toml::key& a_key, const toml::node& a_value) {
            const auto from = a_key.source().begin.line ? a_key.source().begin.line : a_value.source().begin.line;
            range(from, std::max(from, a_value.source().end.line));
        };
        const auto gives = [&](RE::FormID a_npc) -> std::uint8_t {
            const auto it = a_npc ? a_gives.find(a_npc) : a_gives.end();
            return it == a_gives.end() ? 0 : it->second;
        };

        // Whole blocks naming an NPC NAM gives a face.
        if (const auto* recasts = doc["recasts"].as_array()) {
            for (const auto& element : *recasts) {
                const auto* table = element.as_table();
                if (table && (gives(RecastNpc(table->get("target"))) & kLook)) {
                    const auto header = headerOf(*table);
                    range(header, blockEnd(header));
                }
            }
        }
        // Tables keyed by the NPC: [replacements] and [bodies] go with the face, [sexes] too, [voices] with NAM's voice.
        for (const auto& [name, kinds] : { std::pair{ "replacements"sv, kLook }, std::pair{ "bodies"sv, kLook }, std::pair{ "sexes"sv, kLook }, std::pair{ "voices"sv, kVoice } }) {
            if (const auto* table = doc[name].as_table()) {
                for (auto&& [key, value] : *table) {
                    const auto npc = RecastNpc(key.str());
                    const auto g = gives(npc);
                    if ((g & kLook) && (kinds == kLook || (g & kVoice))) {
                        itemRange(key, value);
                        a_notes.emplace_back(npc, std::format("Recast's [{}] entry for it is left out: NAM gives its {}", name, kinds == kLook ? "look" : "voice"));
                    }
                }
            }
        }
        // [[npcs]]: its keys, each with what it gives; the block goes once nothing but its target is left.
        if (const auto* npcs = doc["npcs"].as_array()) {
            for (const auto& element : *npcs) {
                const auto* table = element.as_table();
                const auto  npc = table ? RecastNpc(table->get("target")) : 0;
                const auto  g = gives(npc);
                if (!g) {
                    continue;
                }
                const bool face = g & kLook;
                int        items = 0;
                int        dropped = 0;
                std::string droppedKeys;
                std::string keptKeys;
                for (auto&& [key, value] : *table) {
                    if (key.str() == "target") continue;
                    ++items;
                    const auto k = key.str();
                    const bool goes = k == "name" ? (face || (g & kName)) : k == "voice" ? (face && (g & kVoice)) : face;
                    if (!goes) {
                        keptKeys += (keptKeys.empty() ? "" : ", ") + std::string(k);
                        continue;
                    }
                    droppedKeys += (droppedKeys.empty() ? "" : ", ") + std::string(k);
                    ++dropped;
                    itemRange(key, value);
                    if (k == "overlays") {
                        if (const auto* layers = value.as_array()) {
                            for (const auto& layer : *layers) {
                                const auto* t = layer.as_table();
                                const auto  node = t ? (*t)["node"].value<std::string>() : std::nullopt;
                                const auto  texture = t ? (*t)["texture"].value<std::string>() : std::nullopt;
                                if (node && texture && !texture->empty()) a_overlays.push_back({ npc, *node, *texture });
                            }
                        }
                    }
                }
                a_notes.emplace_back(npc, std::format("Recast's entry for it: {} left out (NAM gives them){}", droppedKeys.empty() ? "nothing" : droppedKeys,
                    keptKeys.empty() ? "" : "; kept: " + keptKeys));
                if (items > 0 && dropped == items) {
                    const auto header = headerOf(*table);
                    range(header, blockEnd(header));
                }
            }
        }
        if (drop.empty()) {
            return std::nullopt;
        }
        std::vector<std::string> kept;
        for (std::uint32_t line = 1; line <= last; ++line) {
            if (!drop.contains(line)) kept.push_back(lines[line - 1]);
        }
        return Join(kept);
    }

    // ---- SkyPatcher ----

    namespace
    {
        enum class Key
        {
            kOther,
            kFilter,    // a filter that only narrows (restrictTo..., ...Excluded, filterByGender...)
            kPositive,  // a filter that finds NPCs over the whole game (filterByRaces, filterByKeywords...)
            kNamed,     // filterByNpcs
            kExcluded,  // filterByNpcsExcluded
            kFlags,     // setFlags / removeFlags: "female" goes with a face
            kLook,
            kHeight,
            kVoice,
            kName,
            kAction,    // anything else SkyPatcher gives NPCs (outfits, keywords, factions, spells...)
        };

        // SkyPatcher's NPC keys (npc.cpp's table), lower case.
        const std::unordered_map<std::string, Key>& Keys()
        {
            static const std::unordered_map<std::string, Key> keys = [] {
                std::unordered_map<std::string, Key> k;
                for (const auto* name : { "filterbynpcs" }) k[name] = Key::kNamed;
                for (const auto* name : { "filterbynpcsexcluded" }) k[name] = Key::kExcluded;
                for (const auto* name : { "filterbyraces", "filterbykeywords", "filterbykeywordsor", "filterbyclass", "filterbycombatstyle", "filterbytemplate",
                         "filterbyfactions", "filterbyfactionsor", "filterbydefaultoutfits", "filterbyeditoridcontains", "filterbyeditoridcontainsor" })
                    k[name] = Key::kPositive;
                for (const auto* name : { "filterbykeywordsexcluded", "restricttoraces", "filterbyclassexclude", "filterbyfactionsexcluded", "restricttomalemodelcontains",
                         "levelrange", "restricttoskill", "filterbygender", "restricttogender", "restricttocombatstyle", "restricttokeywords", "filterbymodnames",
                         "filterbyeditoridcontainsexcluded", "filterbypclevelmult", "filterbyautocalc", "filterbyessential", "filterbyprotected", "restricttovoicetype",
                         "restricttoflags", "restricttotemplateflags", "filterbytemplateflagexclude" })
                    k[name] = Key::kFilter;
                for (const auto* name : { "setflags", "removeflags" }) k[name] = Key::kFlags;
                for (const auto* name : { "copyvisualstyle", "skin", "race", "haircolor", "weight", "setrandomvisualstyle", "addrandomvisualstyle", "rvsrestricttotraits" })
                    k[name] = Key::kLook;
                k["height"] = Key::kHeight;
                k["voicetype"] = Key::kVoice;
                k["fullname"] = Key::kName;
                for (const auto* name : { "setautocalcstats", "setpclevelmult", "setessential", "setprotected", "changestats", "changeskills", "factionstoadd",
                         "keywordstoadd", "keywordstoremove", "factionstoremove", "perkstoadd", "objectstoadd", "objectstoremove", "outfitdefault", "outfitsleep",
                         "deathitem", "class", "level", "calclevelmin", "calclevelmax", "healthbonus", "staminabonus", "magickabonus", "shoutstoadd",
                         "shoutstoremove", "levspellstoadd", "levspellstoremove", "spellstoadd", "spellstoremove", "speedmultiplier", "raceattack",
                         "clearclassfromattributes", "settemplateflags", "removetemplateflags", "clearinventory", "removeinventoryobjectsbycount",
                         "removeinventoryobjectsbykeywords", "addoncetoinventory", "setrandomcombatstyle", "aggressionradiusranges", "setaggression",
                         "setassistance", "setconfidence", "setmood", "setmorality", "aggressionradiusbehavior", "attackdatatoremove", "objectstoreplace",
                         "attackdatatoadd", "attackdatatochange", "changebaseobject" })
                    k[name] = Key::kAction;
                return k;
            }();
            return keys;
        }

        // SkyPatcher matches a key by the end of what comes before "=": the longest of its keys that it ends with.
        Key KeyOf(const std::string& a_key, std::string* a_matched = nullptr)
        {
            const auto& keys = Keys();
            if (const auto it = keys.find(a_key); it != keys.end()) {
                if (a_matched) *a_matched = it->first;
                return it->second;
            }
            std::size_t best = 0;
            Key         kind = Key::kOther;
            for (const auto& [name, k] : keys) {
                if (name.size() > best && a_key.size() > name.size() && a_key.ends_with(name)) {
                    best = name.size();
                    kind = k;
                    if (a_matched) *a_matched = name;
                }
            }
            return kind;
        }

        struct Token
        {
            std::string text;  // as written
            std::string key;   // the SkyPatcher key it is, lower case
            Key         kind = Key::kOther;

            std::string_view Value() const
            {
                const auto eq = text.find('=');
                return eq == std::string::npos ? std::string_view{} : TrimWs(std::string_view(text).substr(eq + 1));
            }
        };

        bool Live(std::string_view a_value) { return !a_value.empty() && Lower(a_value) != "none"; }

        std::vector<std::string> List(std::string_view a_value)
        {
            std::vector<std::string> items;
            std::size_t              start = 0;
            while (start <= a_value.size()) {
                const auto end = a_value.find(',', start);
                const auto item = TrimWs(a_value.substr(start, end == std::string_view::npos ? std::string_view::npos : end - start));
                if (Live(item)) items.emplace_back(item);
                if (end == std::string_view::npos) break;
                start = end + 1;
            }
            return items;
        }

        // An NPC as SkyPatcher finds it: "Plugin|ID" (hex, its ID in that plugin) or an editor ID.
        RE::FormID SkyPatcherNpc(const std::string& a_text)
        {
            const auto bar = a_text.find('|');
            if (bar == std::string::npos) {
                return NpcId(RE::TESForm::LookupByEditorID(a_text));
            }
            RE::FormID id = 0;
            const auto hex = std::string_view(a_text).substr(bar + 1);
            if (std::from_chars(hex.data(), hex.data() + hex.size(), id, 16).ec != std::errc{}) {
                return 0;
            }
            auto* handler = RE::TESDataHandler::GetSingleton();
            return handler ? NpcId(handler->LookupForm(id, std::string_view(a_text).substr(0, bar))) : 0;
        }

        // The line split where SkyPatcher splits it (":"); a name between tildes may hold ":" itself.
        std::vector<Token> Tokens(std::string_view a_content)
        {
            std::vector<Token> tokens;
            std::size_t        start = 0;
            while (start <= a_content.size()) {
                auto       end = a_content.find(':', start);
                const auto eq = a_content.find('=', start);
                std::string key;
                if (eq != std::string_view::npos && (end == std::string_view::npos || eq < end)) {
                    key = Lower(TrimWs(a_content.substr(start, eq - start)));
                }
                std::string matched;
                auto        kind = key.empty() ? Key::kOther : KeyOf(key, &matched);
                if (kind == Key::kName) {
                    auto open = eq + 1;
                    while (open < a_content.size() && (a_content[open] == ' ' || a_content[open] == '\t')) ++open;
                    if (open < a_content.size() && a_content[open] == '~') {
                        if (const auto close = a_content.find('~', open + 1); close != std::string_view::npos) end = a_content.find(':', close);
                    }
                }
                tokens.push_back({ std::string(a_content.substr(start, end == std::string_view::npos ? std::string_view::npos : end - start)), matched, kind });
                if (end == std::string_view::npos) break;
                start = end + 1;
            }
            return tokens;
        }

        std::string JoinTokens(const std::vector<Token>& a_tokens)
        {
            std::string out;
            for (std::size_t i = 0; i < a_tokens.size(); ++i) {
                if (i) out += ':';
                out += a_tokens[i].text;
            }
            return out;
        }

        std::string KeyText(const Token& a_token) { return a_token.text.substr(0, a_token.text.find('=')); }

        // The NPCs of the game, each as SkyPatcher writes it (for a line that may only reach some of them).
        const std::vector<std::pair<RE::FormID, std::string>>& AllNpcs()
        {
            static const auto all = [] {
                std::vector<std::pair<RE::FormID, std::string>> npcs;
                if (auto* handler = RE::TESDataHandler::GetSingleton()) {
                    for (auto* npc : handler->GetFormArray<RE::TESNPC>()) {
                        if (npc) {
                            if (auto id = SkyPatcherId(npc->GetFormID()); !id.empty()) npcs.emplace_back(npc->GetFormID(), std::move(id));
                        }
                    }
                }
                return npcs;
            }();
            return all;
        }

        // One line without what NAM gives the NPCs it reaches: the line for every other NPC as it was, then a line for
        // those NPCs (each group giving up the same keys) with the rest of it. Nullopt when it reaches none of them.
        std::optional<std::vector<std::string>> Line(const std::string& a_line, const GivesMap& a_gives, Notes& a_notes)
        {
            std::string_view text(a_line);
            const bool       cr = text.ends_with('\r');
            if (cr) text.remove_suffix(1);
            std::string_view bom;
            if (text.starts_with("\xEF\xBB\xBF")) {
                bom = text.substr(0, 3);
                text.remove_prefix(3);
            }
            // A ";" at the start or after a space starts a comment, as in SkyPatcher.
            std::size_t cut = text.size();
            for (std::size_t i = 0; i < text.size(); ++i) {
                if (text[i] == ';' && (i == 0 || text[i - 1] == ' ' || text[i - 1] == '\t')) {
                    cut = i;
                    break;
                }
            }
            const auto content = text.substr(0, cut);
            if (TrimWs(content).empty()) {
                return std::nullopt;
            }
            auto tokens = Tokens(content);

            std::uint8_t present = 0;
            for (const auto& token : tokens) {
                const auto value = token.Value();
                switch (token.kind) {
                case Key::kLook: if (Live(value)) present |= kLook; break;
                case Key::kHeight: if (Live(value)) present |= kHeight; break;
                case Key::kVoice: if (Live(value)) present |= kVoice; break;
                case Key::kName: if (value.starts_with('~')) present |= kName; break;
                case Key::kFlags:
                    for (const auto& flag : List(value)) {
                        if (Lower(flag) == "female") present |= kLook;
                    }
                    break;
                default: break;
                }
            }
            if (!present) {
                return std::nullopt;
            }

            std::vector<std::pair<std::string, RE::FormID>> named;
            bool                                            positive = false;
            bool                                            namedSeen = false;
            for (const auto& token : tokens) {
                if (token.kind == Key::kNamed && !std::exchange(namedSeen, true)) {  // SkyPatcher reads a key's first only
                    for (auto& item : List(token.Value())) {
                        const auto id = SkyPatcherNpc(item);
                        named.emplace_back(std::move(item), id);
                    }
                }
                if (token.kind == Key::kPositive && Live(token.Value())) positive = true;
            }
            const bool group = named.empty() || positive;

            // The NPCs it reaches that NAM gives something it gives, with what.
            std::map<RE::FormID, std::uint8_t> taken;
            const auto                         take = [&](RE::FormID a_npc) {
                if (const auto it = a_npc ? a_gives.find(a_npc) : a_gives.end(); it != a_gives.end()) {
                    // Height and voice go only with a face.
                    const std::uint8_t g = it->second & present;
                    if (g) taken[a_npc] = g;
                }
            };
            for (const auto& [_, id] : named) take(id);
            if (group) {
                for (const auto& [id, _] : a_gives) take(id);
            }
            if (taken.empty()) {
                return std::nullopt;
            }

            std::vector<std::string> out;
            const auto               excludedOf = [&](const std::vector<Token>& a_tokens) {
                std::vector<std::string> items;
                for (const auto& token : a_tokens) {
                    if (token.kind == Key::kExcluded) {
                        for (auto& item : List(token.Value())) items.push_back(std::move(item));
                        break;
                    }
                }
                return items;
            };
            const auto withNpcs = [&](std::vector<Token> a_tokens, const std::vector<std::string>& a_named, const std::vector<std::string>* a_excluded) -> std::optional<std::vector<Token>> {
                // The NPCs it names; a line naming NPCs with no group rule that names none now would reach every NPC.
                bool hadNamed = false;
                for (auto it = a_tokens.begin(); it != a_tokens.end();) {
                    if (it->kind == Key::kNamed) {
                        hadNamed = true;
                        it = a_tokens.erase(it);
                    } else {
                        ++it;
                    }
                }
                if (hadNamed && a_named.empty() && !positive) {
                    return std::nullopt;
                }
                if (!a_named.empty()) {
                    std::string list;
                    for (const auto& item : a_named) list += (list.empty() ? "" : ",") + item;
                    a_tokens.insert(a_tokens.begin(), Token{ "filterByNpcs=" + list, "filterbynpcs", Key::kNamed });
                }
                if (a_excluded) {
                    std::erase_if(a_tokens, [](const Token& t) { return t.kind == Key::kExcluded; });
                    std::string list;
                    for (const auto& item : *a_excluded) list += (list.empty() ? "" : ",") + item;
                    a_tokens.insert(a_tokens.begin() + (a_named.empty() ? 0 : 1), Token{ "filterByNpcsExcluded=" + list, "filterbynpcsexcluded", Key::kExcluded });
                }
                return a_tokens;
            };

            // Every other NPC: the line as it was, without those NPCs.
            {
                std::vector<std::string> others;
                for (const auto& [item, id] : named) {
                    if (!taken.contains(id)) others.push_back(item);
                }
                std::vector<std::string> excluded;
                if (group) {
                    excluded = excludedOf(tokens);
                    for (const auto& [id, _] : taken) {
                        if (auto item = SkyPatcherId(id); !item.empty()) excluded.push_back(std::move(item));
                    }
                }
                if (const auto line = withNpcs(tokens, others, group ? &excluded : nullptr)) {
                    out.push_back(std::string(bom) + JoinTokens(*line) + std::string(text.substr(cut)));
                }
            }

            // Those NPCs, by what NAM gives them: the rest of the line.
            std::map<std::uint8_t, std::set<RE::FormID>> bySig;
            for (const auto& [id, g] : taken) {
                bySig[g].insert(id);
                std::string what;
                if (g & kLook) what += "look";
                if (g & kHeight) what += std::string(what.empty() ? "" : ", ") + "height";
                if (g & kVoice) what += std::string(what.empty() ? "" : ", ") + "voice";
                if (g & kName) what += std::string(what.empty() ? "" : ", ") + "name";
                a_notes.emplace_back(id, std::format("A SkyPatcher line gives it its {} too, so for it that part is left out: {}", what, text));
            }
            for (const auto& [sig, npcs] : bySig) {
                std::vector<Token> kept;
                bool               gives = false;
                for (const auto& token : tokens) {
                    // A height on a line giving a face is that face's: it goes with it ("Exclude height" too, as NAM gives none).
                    const auto mine = (token.kind == Key::kLook && (sig & kLook)) ||
                                      (token.kind == Key::kHeight && ((sig & kHeight) || ((sig & kLook) && (present & kLook)))) ||
                                      (token.kind == Key::kVoice && (sig & kVoice)) || (token.kind == Key::kName && (sig & kName));
                    if (mine) continue;
                    if (token.kind == Key::kFlags && (sig & kLook)) {
                        std::vector<std::string> flags;
                        for (auto& flag : List(token.Value())) {
                            if (Lower(flag) != "female") flags.push_back(std::move(flag));
                        }
                        if (flags.empty()) continue;
                        std::string list;
                        for (const auto& flag : flags) list += (list.empty() ? "" : ",") + flag;
                        kept.push_back({ KeyText(token) + "=" + list, token.key, token.kind });
                        gives = true;
                        continue;
                    }
                    kept.push_back(token);
                    // Anything but a filter gives these NPCs something (a key NAM doesn't know too).
                    if (token.kind != Key::kFilter && token.kind != Key::kPositive && token.kind != Key::kNamed && token.kind != Key::kExcluded &&
                        !TrimWs(token.text).empty()) {
                        gives = true;
                    }
                }
                if (!gives) {
                    continue;
                }
                std::vector<std::string> mineNamed;
                for (const auto& [item, id] : named) {
                    if (npcs.contains(id)) mineNamed.push_back(item);
                }
                std::optional<std::vector<Token>> line;
                if (group) {
                    // Its group rule reaches only these NPCs: every other NPC of the game kept out.
                    auto excluded = excludedOf(tokens);
                    for (const auto& [id, item] : AllNpcs()) {
                        if (!npcs.contains(id)) excluded.push_back(item);
                    }
                    line = withNpcs(kept, mineNamed, &excluded);
                } else if (!mineNamed.empty()) {
                    line = withNpcs(kept, mineNamed, nullptr);
                }
                if (line) {
                    out.push_back(JoinTokens(*line));
                }
            }
            if (cr) {
                for (auto& line : out) line += '\r';
            }
            return out;
        }
    }

    std::optional<std::string> SkyPatcher(const std::string& a_text, const GivesMap& a_gives, Notes& a_notes)
    {
        if (a_gives.empty()) {
            return std::nullopt;
        }
        std::vector<std::string> out;
        bool                     changed = false;
        for (const auto& line : Lines(a_text)) {
            if (auto instead = Line(line, a_gives, a_notes)) {
                changed = true;
                for (auto& l : *instead) out.push_back(std::move(l));
            } else {
                out.push_back(line);
            }
        }
        return changed ? std::optional{ Join(out) } : std::nullopt;
    }
}
