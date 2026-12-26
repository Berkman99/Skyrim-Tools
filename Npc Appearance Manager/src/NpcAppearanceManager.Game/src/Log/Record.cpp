#include "PCH.h"

#include "Log/FileSink.h"
#include "Log/Hooks.h"

#include "Log/Record.h"
#include "Picks/List.h"

#include <charconv>
#include <spdlog/details/null_mutex.h>
#include <spdlog/sinks/base_sink.h>
#include <map>
#include <regex>
#include <set>
#include <sstream>

namespace NAM::Record
{
    namespace
    {
        // An NPC's name in NAM.log, whatever the capitals: one plugin may write "skyrim.esm" where the game has "Skyrim.esm".
        struct AnyCase
        {
            using is_transparent = void;
            bool operator()(std::string_view a, std::string_view b) const
            {
                return std::ranges::lexicographical_compare(a, b, {}, Lower, Lower);
            }
            static char Lower(char c) { return static_cast<char>(std::tolower(static_cast<unsigned char>(c))); }
        };

        std::mutex                                                     g_lock;
        std::map<std::string, std::vector<std::string>, AnyCase>  g_kept;  // NPC as NAM.log names it ("0CAB2F:Skyrim.esm") -> its decisions
        std::set<std::string, AnyCase>                             g_unusual;  // NPCs something out of the ordinary happened to
        std::map<RE::FormID, std::vector<std::string>>                 g_byId;  // noted by form ID: named when written
        std::set<std::string, AnyCase>                             g_seen;  // NPCs that came into view this run
        thread_local std::string                                       t_current;  // the NPC NAM is working on, on this thread

        std::string KeyOf(const RE::TESForm* a_npc)
        {
            const auto* file = a_npc ? a_npc->GetFile(0) : nullptr;
            if (!file) {
                return {};
            }
            const auto id = a_npc->GetFormID();
            return std::format("{:06X}:{}", file->IsLight() ? (id & 0xFFF) : (id & 0xFFFFFF), file->GetFilename());
        }

        // Beside NAM.log's own sink: each line written while NAM works on an NPC not met yet waits in its record. One
        // already in NAM.log isn't written again with the record: a warning only makes the record a whole one.
        class Sink : public spdlog::sinks::base_sink<spdlog::details::null_mutex>
        {
        protected:
            void flush_() override {}

            void sink_it_(const spdlog::details::log_msg& a_msg) override
            {
                if (!t_current.empty()) {
                    const bool held = a_msg.level < spdlog::level::err && Held();
                    std::string line{ a_msg.payload.data(), a_msg.payload.size() };
                    if (a_msg.level >= spdlog::level::warn) line = (a_msg.level >= spdlog::level::err ? "ERROR: " : "WARNING: ") + line;
                    std::scoped_lock lock(g_lock);
                    if (held) g_kept[t_current].push_back(std::move(line));
                    if (a_msg.level >= spdlog::level::warn) g_unusual.insert(t_current);
                }
            }
        };

        // "0x0CAB2F~Skyrim.esm" (the picks list) -> "0CAB2F:Skyrim.esm" (NAM.log).
        std::string LogKey(std::string_view a_npc)
        {
            const auto at = a_npc.find('~');
            if (at == std::string_view::npos) {
                return std::string{ a_npc };
            }
            auto id = a_npc.substr(0, at);
            if (id.starts_with("0x") || id.starts_with("0X")) id.remove_prefix(2);
            std::uint32_t local = 0;
            std::from_chars(id.data(), id.data() + id.size(), local, 16);
            return std::format("{:06X}:{}", local & 0xFFFFFF, a_npc.substr(at + 1));
        }

        // NAM.log and the Save list are read once, on a thread of their own, never while the game waits: reading them
        // for each NPC that came into view stopped the game for a third of a second each time.
        std::filesystem::path LogPath()
        {
            const auto logger = spdlog::default_logger();
            for (const auto& sink : logger ? logger->sinks() : std::vector<spdlog::sink_ptr>{}) {
                if (const auto file = std::dynamic_pointer_cast<NAM::Log::FileSink>(sink)) {
                    file->flush();
                    return file->File();
                }
            }
            return {};
        }

        // What NAM's Save wrote for each NPC (every file, and where it came from), from the list it keeps beside
        // NAM.log. It changes only when you Save, and the game uses a new Save only once restarted: read once.
        std::atomic_bool                                                  g_saveReady = false;
        std::map<std::string, std::vector<std::string>, AnyCase>          g_saved;

        // The record ids in NAM.log (for "same as before"), and the NPCs NAM.log says you opened. Read again, on their
        // own thread, when NAM.log was trimmed; until then a record is written whole.
        std::mutex                         g_logLock;
        std::unordered_set<std::string>    g_ids;
        std::set<std::string, AnyCase> g_logOpened;
        std::uint64_t                      g_idsAt = ~0ull;  // NAM.log's trims when they were read
        bool                               g_scanning = false;

        void ScanLog()
        {
            const auto     at = Log::Shrinks();
            const auto     path = LogPath();
            std::ifstream  in(path, std::ios::binary);
            const std::string log{ std::istreambuf_iterator<char>(in), {} };
            std::unordered_set<std::string> ids;
            for (auto i = log.find("(#"); i != std::string::npos; i = log.find("(#", i + 2)) {
                if (i + 13 > log.size() || log[i + 12] != ')') continue;
                if (std::all_of(log.begin() + static_cast<std::ptrdiff_t>(i) + 2, log.begin() + static_cast<std::ptrdiff_t>(i) + 12, [](char c) { return std::isxdigit(static_cast<unsigned char>(c)) != 0; })) {
                    ids.insert(log.substr(i, 13));
                }
            }
            std::set<std::string, AnyCase> opened;
            static const std::regex            line{ R"(\] You opened .*? \(([0-9A-F]{6}:[^()]+)\)(?: \(#|: same as before))" };
            for (std::sregex_iterator it{ log.begin(), log.end(), line }, end; it != end; ++it) {
                opened.insert((*it)[1].str());
            }
            std::scoped_lock held(g_logLock);
            g_ids = std::move(ids);
            g_logOpened = std::move(opened);
            g_idsAt = at;
            g_scanning = false;
        }

        // Whether NAM.log has this record already. Not sure (not read yet, or trimmed since): no, so it's written whole.
        bool Logged(const std::string& a_id)
        {
            std::scoped_lock held(g_logLock);
            if (g_idsAt != Log::Shrinks()) {
                if (!g_scanning && g_idsAt != ~0ull) {
                    g_scanning = true;
                    std::thread([] {
                        try {
                            ScanLog();
                        } catch (...) {
                            SKSE::log::error("Couldn't read NAM.log for the NPCs it already has: each NPC's record is written whole.");
                            std::scoped_lock again(g_logLock);
                            g_scanning = false;
                        }
                    }).detach();
                }
                return false;
            }
            return g_ids.contains(a_id);
        }

        void Remember(std::string a_id)
        {
            std::scoped_lock held(g_logLock);
            g_ids.insert(std::move(a_id));
        }

        // The NPCs you opened in NAM: the small list NAM keeps beside NAM.log, and NAM.log's lines (read on their own
        // thread).
        std::set<std::string, AnyCase> Opened()
        {
            std::set<std::string, AnyCase> opened;
            std::ifstream list(SavedFolder() / "Opened NPCs.txt");
            for (std::string line; std::getline(list, line);) {
                if (!line.empty() && line.back() == '\r') line.pop_back();
                if (!line.empty()) opened.insert(line);
            }
            std::scoped_lock held(g_logLock);
            opened.insert(g_logOpened.begin(), g_logOpened.end());
            return opened;
        }

        // What NAM's Save wrote for these NPCs: nothing until the list is read (checks wait for it: see Ready).
        std::map<std::string, std::vector<std::string>, AnyCase> SavedFor(const std::set<std::string, AnyCase>& a_npcs)
        {
            std::map<std::string, std::vector<std::string>, AnyCase> found;
            if (!g_saveReady) {
                return found;
            }
            for (const auto& npc : a_npcs) {
                if (const auto it = g_saved.find(npc); it != g_saved.end()) found[npc] = it->second;
            }
            return found;
        }

        std::uint64_t Hash(std::string_view a_text)
        {
            std::uint64_t hash = 14695981039346656037ull;
            for (const auto c : a_text) {
                hash = (hash ^ static_cast<std::uint8_t>(c)) * 1099511628211ull;
            }
            return hash;
        }

        std::string Value(const toml::node& a_value)
        {
            std::ostringstream text;
            if (const auto* table = a_value.as_table()) {
                text << "{ " << Entry(*table) << " }";
            } else if (const auto* array = a_value.as_array()) {
                text << "[";
                for (std::size_t i = 0; i < array->size(); ++i) {
                    text << (i ? ", " : "") << Value(*array->get(i));
                }
                text << "]";
            } else if (const auto s = a_value.value<std::string>(); s && a_value.is_string()) {
                text << *s;
            } else {
                text << toml::toml_formatter{ a_value, toml::format_flags::none };
            }
            return text.str();
        }
    }

    void Note(std::string_view a_npc, std::string a_line)
    {
        std::scoped_lock lock(g_lock);
        g_kept[LogKey(a_npc)].push_back(std::move(a_line));
    }

    void Note(const RE::TESForm* a_npc, std::string a_line)
    {
        const auto key = KeyOf(a_npc);
        if (key.empty()) {
            return;
        }
        std::scoped_lock lock(g_lock);
        g_kept[key].push_back(std::move(a_line));
    }

    void Note(RE::FormID a_npc, std::string a_line)
    {
        std::scoped_lock lock(g_lock);
        g_byId[a_npc].push_back(std::move(a_line));
    }

    void Unusual(std::string_view a_npc, std::string a_line)
    {
        const auto key = LogKey(a_npc);
        std::scoped_lock lock(g_lock);
        g_kept[key].push_back(std::move(a_line));
        g_unusual.insert(key);
    }

    void Unusual(const RE::TESForm* a_npc, std::string a_line)
    {
        const auto key = KeyOf(a_npc);
        if (key.empty()) {
            return;
        }
        std::scoped_lock lock(g_lock);
        g_kept[key].push_back(std::move(a_line));
        g_unusual.insert(key);
    }

    std::string Key(const RE::TESForm* a_npc) { return KeyOf(a_npc); }

    bool Same(std::string_view a_key, std::string_view a_other) { return _stricmp(std::string(a_key).c_str(), std::string(a_other).c_str()) == 0; }

    std::vector<std::string> SaveDecisions(const RE::TESForm* a_npc)
    {
        std::vector<std::string> decided;
        const auto key = KeyOf(a_npc);
        if (key.empty()) {
            return decided;
        }
        for (const auto& line : SavedFor({ key })[key]) {
            if (const auto at = line.find(", decided: "); line.starts_with("Save, ") && at != std::string::npos) decided.push_back(line.substr(at + 11));
        }
        return decided;
    }

    std::string SaveFace(const RE::TESForm* a_npc)
    {
        const auto key = KeyOf(a_npc);
        if (key.empty()) {
            return {};
        }
        static constexpr std::string_view kFace = "Save, face from ";
        for (const auto& line : SavedFor({ key })[key]) {
            if (!line.starts_with(kFace)) continue;
            // What Save writes after the mod's name.
            auto end = std::string::npos;
            for (const auto* after : { ", decided: ", ", drawn: ", ", body", ", for the game: ", ": from ", ": the game's own file", ": no installed mod has: ", ": no mod that's on has: " }) {
                end = std::min(end, line.find(after, kFace.size()));
            }
            if (end != std::string::npos) return line.substr(kFace.size(), end - kFace.size());
        }
        return {};
    }

    std::map<std::string, std::string> SaveDrawn(const RE::TESForm* a_npc)
    {
        std::map<std::string, std::string> drawn;
        const auto key = KeyOf(a_npc);
        if (key.empty()) {
            return drawn;
        }
        static constexpr std::string_view kHair = ", drawn: hair colour on ";
        for (const auto& line : SavedFor({ key })[key]) {
            const auto at = line.find(kHair);
            if (!line.starts_with("Save, ") || at == std::string::npos) continue;
            const auto rest = std::string_view(line).substr(at + kHair.size());
            const auto colon = rest.rfind(": ");
            if (colon == std::string_view::npos) continue;
            drawn[std::string(rest.substr(0, colon))] = std::string(rest.substr(colon + 2));
        }
        return drawn;
    }

    Body SaveBody(const RE::TESForm* a_npc)
    {
        Body body;
        const auto key = KeyOf(a_npc);
        if (key.empty()) {
            return body;
        }
        const auto lower = [](std::string a_text) {
            std::ranges::transform(a_text, a_text.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
            std::ranges::replace(a_text, '/', '\\');
            return a_text;
        };
        const auto list = [&](std::string_view a_text, std::set<std::string>& a_into) {
            for (std::size_t start = 0; start < a_text.size();) {
                auto end = a_text.find(", ", start);
                if (end == std::string_view::npos) end = a_text.size();
                if (end > start) a_into.insert(lower(std::string(a_text.substr(start, end - start))));
                start = end + 2;
            }
        };
        for (const auto& line : SavedFor({ key })[key]) {
            if (!line.starts_with("Save, ")) continue;
            if (const auto at = line.find(", body skin: "); at != std::string::npos) {
                body.skin = line.substr(at + 13);
                continue;
            }
            const auto at = line.find(", body piece: ");
            if (at == std::string::npos) continue;
            // "KEY; slots 32 33; mesh M; parts a, b; textures t1, t2"
            BodyPiece piece;
            std::string_view rest = std::string_view(line).substr(at + 14);
            for (std::size_t start = 0, field = 0; start <= rest.size(); ++field) {
                auto end = rest.find("; ", start);
                if (end == std::string_view::npos) end = rest.size();
                const auto part = rest.substr(start, end - start);
                if (field == 0) piece.addon = std::string(part);
                else if (part.starts_with("slots ")) {
                    for (std::size_t s = 6; s < part.size();) {
                        int slot = 0;
                        const auto [next, ec] = std::from_chars(part.data() + s, part.data() + part.size(), slot);
                        if (ec != std::errc{}) break;
                        piece.slots.push_back(slot);
                        s = static_cast<std::size_t>(next - part.data()) + 1;
                    }
                } else if (part.starts_with("mesh ")) piece.mesh = lower(std::string(part.substr(5)));
                else if (part.starts_with("parts ")) list(part.substr(6), piece.parts);
                else if (part.starts_with("textures ")) list(part.substr(9), piece.textures);
                start = end + 2;
            }
            body.pieces.push_back(std::move(piece));
        }
        return body;
    }

    std::map<std::string, std::string> SavePlan(const RE::TESForm* a_npc)
    {
        std::map<std::string, std::string> plan;
        const auto key = KeyOf(a_npc);
        if (key.empty()) {
            return plan;
        }
        auto saved = SavedFor({ key });
        for (const auto& line : saved[key]) {
            // "Save, face from F: from M: p1, p2", "...: the game's own file, left to it: p", "...: no installed mod has: X: p"
            if (!line.starts_with("Save, ") || line.find(", for the game:") != std::string::npos) continue;
            const auto first = line.find(": ");
            if (first == std::string::npos) continue;
            auto rest = std::string_view(line).substr(first + 2);
            std::string source;
            if (rest.starts_with("from ")) {
                const auto end = rest.find(": ");
                if (end == std::string_view::npos) continue;
                source = std::string(rest.substr(5, end - 5));
                // Save says when the mod is an add-on for the face; the mod is the same one.
                if (source.starts_with("add-on ")) source.erase(0, 7);
                rest = rest.substr(end + 2);
            } else if (rest.starts_with("the game's own file, left to it: ")) {
                rest = rest.substr(33);
            } else if (rest.starts_with("no installed mod has: ") || rest.starts_with("no mod that's on has: ")) {
                const auto end = rest.find(": ", 22);
                if (end == std::string_view::npos) continue;
                source = "missing";
                rest = rest.substr(end + 2);
            } else {
                continue;
            }
            for (std::size_t start = 0; start < rest.size();) {
                auto end = rest.find(", ", start);
                if (end == std::string_view::npos) end = rest.size();
                std::string path(rest.substr(start, end - start));
                std::ranges::transform(path, path.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
                std::ranges::replace(path, '/', '\\');
                // Listed twice (a face file NAM serves, and the same path as the face mesh names it): the mod wins.
                if (auto [it, added] = plan.emplace(std::move(path), source); !added && it->second.empty()) it->second = source;
                start = end + 2;
            }
        }
        return plan;
    }

    Scope::Scope(std::string_view a_npc) :
        _previous(std::exchange(t_current, LogKey(a_npc))) {}

    Scope::Scope(const RE::TESForm* a_npc) :
        _previous(std::exchange(t_current, KeyOf(a_npc))) {}

    Scope::~Scope() { t_current = std::move(_previous); }

    std::shared_ptr<spdlog::sinks::sink> CaptureSink()
    {
        return std::make_shared<Sink>();
    }

    std::string Entry(const toml::table& a_entry)
    {
        std::string text;
        for (const auto& [key, value] : a_entry) {
            text += std::format("{}{} = {}", text.empty() ? "" : "; ", key.str(), Value(value));
        }
        return text;
    }

    void Seen(const RE::TESForm* a_npc)
    {
        if (auto key = KeyOf(a_npc); !key.empty()) {
            std::scoped_lock lock(g_lock);
            g_seen.insert(std::move(key));
        }
    }

    bool Held()
    {
        if (t_current.empty()) {
            return false;
        }
        std::scoped_lock lock(g_lock);
        return !g_seen.contains(t_current);
    }

    void Preload()
    {
        std::thread([] {
            try {
                std::ifstream             in(Picks::ListFolder() / "Last Save per NPC.txt");
                std::vector<std::string>* into = nullptr;
                for (std::string line; std::getline(in, line);) {
                    if (!line.empty() && line.back() == '\r') line.pop_back();
                    if (line.starts_with("== ")) {
                        into = &g_saved[line.substr(3)];
                    } else if (into) {
                        into->push_back(line.starts_with("  ") ? line.substr(2) : line);
                    }
                }
            } catch (...) {
                SKSE::log::error("Couldn't read the list of what NAM's last Save wrote: NPC checks go without it.");
            }
            g_saveReady = true;
            {
                std::scoped_lock held(g_logLock);
                g_scanning = true;
            }
            try {
                ScanLog();
            } catch (...) {
                SKSE::log::error("Couldn't read NAM.log for the NPCs it already has: each NPC's record is written whole.");
                std::scoped_lock held(g_logLock);
                g_scanning = false;
            }
        }).detach();
    }

    bool Ready() { return g_saveReady; }

    bool Write(const RE::TESForm* a_npc, std::string_view a_when, std::string_view a_shared)
    {
        const auto key = KeyOf(a_npc);
        if (key.empty()) {
            return false;
        }
        std::vector<std::string> lines;
        bool                     unusual = false;
        {
            std::scoped_lock lock(g_lock);
            if (const auto it = g_byId.find(a_npc->GetFormID()); it != g_byId.end()) {
                lines = std::move(it->second);
                g_byId.erase(it);
            }
            if (const auto it = g_kept.find(key); it != g_kept.end()) {
                lines.insert(lines.end(), std::make_move_iterator(it->second.begin()), std::make_move_iterator(it->second.end()));
                g_kept.erase(it);
            }
            unusual = g_unusual.erase(key) > 0;
        }
        if (lines.empty()) {
            return false;
        }
        Hooks::Check(a_when);
        const bool  opened = Opened().contains(key);
        const auto* name = a_npc->GetName();
        if (!unusual && !opened) {
            SKSE::log::info("In game, {} ({}) {}: nothing unusual{}.", name, key, a_when, a_shared);
            return false;
        }
        // Unusual and given its picked look: what Save wrote for it goes with its record (which file came from which
        // mod), as what's wrong may come from there. Not for one left as the game has it: its reason says it all.
        if (unusual && std::ranges::none_of(lines, [](const std::string& a_line) {
                return a_line.starts_with("Not given its look") || a_line.starts_with("Keeps its look from the game");
            })) {
            auto saved = SavedFor({ key });
            if (const auto it = saved.find(key); it != saved.end()) {
                lines.push_back("What NAM's last Save wrote for it:");
                for (auto& line : it->second) lines.push_back("  " + std::move(line));
            }
        }
        std::string all;
        for (const auto& line : lines) all += line + "\n";
        const auto id = std::format("(#{:010x})", Hash(all) & 0xFFFFFFFFFFull);
        const auto why = unusual ? "something unusual" : "you opened it in NAM";
        if (Logged(id)) {
            SKSE::log::info("In game, {} ({}) {} ({}): same as before {}.", name, key, a_when, why, id);
            return true;
        }
        Remember(id);
        SKSE::log::info("In game, {} ({}) {} ({}) {}:", name, key, a_when, why, id);
        for (const auto& line : lines) SKSE::log::info("  {}", line);
        return true;
    }

    void Group(std::string_view a_title, const std::vector<std::string>& a_lines, std::size_t a_count)
    {
        if (a_count == 0) a_count = a_lines.size();
        if (a_lines.empty()) {
            return;
        }
        std::string all;
        for (const auto& line : a_lines) all += line + "\n";
        const auto id = std::format("(#{:010x})", Hash(all) & 0xFFFFFFFFFFull);
        if (Logged(id)) {
            SKSE::log::info("{}: {}, same as before {}.", a_title, a_count, id);
            return;
        }
        Remember(id);
        SKSE::log::info("{}: {} {}:", a_title, a_count, id);
        for (const auto& line : a_lines) SKSE::log::info("  {}", line);
    }
}
