#include "Picks/List.h"

#include <Psapi.h>

namespace NAM
{
    const std::filesystem::path& SavedFolder()
    {
        static const auto folder = []() -> std::filesystem::path {
            // The same place and names as NAM's window (StorageLocation).
            constexpr auto key = L"Software\\Npc Appearance Manager";
            constexpr auto value = L"SavedFiles";
            DWORD          size = 0;
            if (RegGetValueW(HKEY_CURRENT_USER, key, value, RRF_RT_REG_SZ, nullptr, nullptr, &size) == ERROR_SUCCESS && size > sizeof(wchar_t)) {
                std::wstring chosen(size / sizeof(wchar_t), L'\0');
                if (RegGetValueW(HKEY_CURRENT_USER, key, value, RRF_RT_REG_SZ, nullptr, chosen.data(), &size) == ERROR_SUCCESS) {
                    chosen.resize(wcslen(chosen.c_str()));
                    if (!chosen.empty()) return chosen;
                }
            }
            std::filesystem::path base;
            if (const auto* local = _wgetenv(L"LOCALAPPDATA")) {
                base = std::filesystem::path(local) / L"Npc Appearance Manager";
            }
            // NAM 1.6.15 and older kept it in a file there. NAM's window moves it to the registry when it opens, and Skyrim
            // can be started before that.
            try {
                std::ifstream note(base / "location.txt", std::ios::binary);
                std::string   line;
                if (note && std::getline(note, line)) {
                    while (!line.empty() && (line.back() == '\r' || line.back() == '\n' || line.back() == ' ')) {
                        line.pop_back();
                    }
                    if (!line.empty()) return std::filesystem::path(std::u8string(line.begin(), line.end()));
                }
            } catch (...) {
                // expected: the file isn't a path. Not in NAM.log, which isn't open yet: this says where it is.
            }
            return base;
        }();
        return folder;
    }
}

namespace NAM::Picks
{
    namespace
    {
        std::wstring Wide(std::string_view a_utf8)
        {
            const auto   length = MultiByteToWideChar(CP_UTF8, 0, a_utf8.data(), static_cast<int>(a_utf8.size()), nullptr, 0);
            std::wstring wide(static_cast<std::size_t>(length), L'\0');
            MultiByteToWideChar(CP_UTF8, 0, a_utf8.data(), static_cast<int>(a_utf8.size()), wide.data(), length);
            return wide;
        }

        std::string Utf8(const std::filesystem::path& a_path)
        {
            const auto text = a_path.u8string();
            return { text.begin(), text.end() };
        }

        bool Same(const std::filesystem::path& a_one, const std::filesystem::path& a_other)
        {
            return CompareStringOrdinal(a_one.lexically_normal().c_str(), -1, a_other.lexically_normal().c_str(), -1, TRUE) == CSTR_EQUAL;
        }

        bool Inside(const std::filesystem::path& a_file, const std::filesystem::path& a_folder)
        {
            for (auto up = a_file.parent_path(); !up.empty(); up = up.parent_path()) {
                if (Same(up, a_folder)) return true;
                if (up == up.root_path()) break;
            }
            return false;
        }

        std::filesystem::path PathOf(HMODULE a_module)
        {
            std::wstring path(32768, L'\0');
            path.resize(GetModuleFileNameW(a_module, path.data(), static_cast<DWORD>(path.size())));
            return path;
        }

        // Where NAM's game part really is: Mod Organizer shows it in the game's Data folder, Windows knows which mod it's in.
        std::filesystem::path RealPath()
        {
            std::wstring path(32768, L'\0');
            path.resize(K32GetMappedFileNameW(GetCurrentProcess(), reinterpret_cast<void*>(&RealPath), path.data(), static_cast<DWORD>(path.size())));
            // "\Device\HarddiskVolume3\..." → "D:\..."
            for (wchar_t letter = L'A'; letter <= L'Z'; ++letter) {
                const wchar_t drive[]{ letter, L':', L'\0' };
                wchar_t       device[1024]{};
                if (!QueryDosDeviceW(drive, device, 1024)) continue;
                const std::wstring start = std::wstring(device) + L'\\';
                if (path.starts_with(start)) return std::wstring(drive) + L'\\' + path.substr(start.size());
            }
            return {};
        }

        // The Mod Organizer that started the game (its ini), from the folder it runs in. Portable: the ini next to it. If
        // not, the instance it has open. The same rules as NAM's window.
        std::filesystem::path Mo2Ini(const std::filesystem::path& a_folder, bool& a_portable)
        {
            std::error_code ec;
            const auto      own = a_folder / L"ModOrganizer.ini";
            a_portable = std::filesystem::exists(a_folder / L"portable.txt", ec) && std::filesystem::exists(own, ec);
            if (a_portable) return own;
            wchar_t name[512]{};
            DWORD   size = sizeof(name);
            if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\Mod Organizer Team\\Mod Organizer", L"CurrentInstance", RRF_RT_REG_SZ, nullptr, name, &size) == ERROR_SUCCESS && name[0]) {
                if (const auto* local = _wgetenv(L"LOCALAPPDATA")) {
                    const auto ini = std::filesystem::path(local) / L"ModOrganizer" / name / L"ModOrganizer.ini";
                    if (std::filesystem::exists(ini, ec)) return ini;
                }
            }
            a_portable = std::filesystem::exists(own, ec);
            return a_portable ? own : std::filesystem::path{};
        }

        // Vortex's active Skyrim profile: it writes one of these lines whenever it opens, switches to or deploys a profile.
        std::string ProfileIn(std::string_view a_line)
        {
            for (const auto game : { R"("gameId":"skyrimse",")"sv, R"("game":"skyrimse",")"sv }) {
                const auto at = a_line.find(game);
                if (at == std::string_view::npos) continue;
                const auto rest = a_line.substr(at + game.size());
                for (const auto name : { R"(current":")"sv, R"(profile":")"sv, R"(id":")"sv }) {
                    if (!rest.starts_with(name)) continue;
                    const auto value = rest.substr(name.size());
                    if (const auto end = value.find('"'); end != std::string_view::npos && end > 0) return std::string(value.substr(0, end));
                }
            }
            return {};
        }

        std::string VortexProfile()
        {
            const auto* data = _wgetenv(L"APPDATA");
            if (!data) return {};
            std::error_code ec;
            std::vector<std::pair<std::filesystem::file_time_type, std::filesystem::path>> logs;
            for (std::filesystem::directory_iterator it(std::filesystem::path(data) / L"Vortex", ec), end; !ec && it != end; it.increment(ec)) {
                const auto name = it->path().filename().wstring();
                if (name.starts_with(L"vortex") && name.ends_with(L".log")) logs.emplace_back(it->last_write_time(ec), it->path());
            }
            std::ranges::sort(logs, std::greater{}, &decltype(logs)::value_type::first);
            for (const auto& [time, path] : logs) {
                std::ifstream in(path, std::ios::binary);
                std::string   text(static_cast<std::size_t>(std::filesystem::file_size(path, ec)), '\0');
                in.read(text.data(), static_cast<std::streamsize>(text.size()));
                text.resize(static_cast<std::size_t>(in.gcount()));
                // From its end: the last such line is the profile now, and the rest isn't looked at.
                for (auto at = text.rfind("skyrimse\",\""); at != std::string::npos; at = at == 0 ? std::string::npos : text.rfind("skyrimse\",\"", at - 1)) {
                    const auto start = text.rfind('\n', at) + 1;  // 0 without one
                    const auto stop = std::min(text.find('\n', at), text.size());
                    if (auto id = ProfileIn(std::string_view{ text }.substr(start, stop - start)); !id.empty()) return id;
                }
            }
            return {};
        }

        std::filesystem::path Choose()
        {
            const auto      saved = SavedFolder();
            const auto      map = saved / L"Picks profiles.toml";
            std::error_code ec;
            if (!std::filesystem::exists(map, ec)) return saved;  // every modlist uses "Default"
            toml::table list;
            try {
                std::ifstream in(map, std::ios::binary);
                list = toml::parse(in);
            } catch (const toml::parse_error& e) {
                SKSE::log::error("Couldn't read which picks profile each modlist uses, so \"Default\" is used: {}", e.description());
                return saved;
            }
            const auto* modlists = list["modlists"].as_array();
            if (!modlists) return saved;

            const auto find = [&](auto a_fits) -> const toml::table* {
                for (const auto& node : *modlists) {
                    if (const auto* entry = node.as_table(); entry && a_fits(*entry)) return entry;
                }
                return nullptr;
            };
            const auto path = [](const toml::table& a_entry, std::string_view a_key) { return std::filesystem::path(Wide(a_entry[a_key].value_or(""sv))); };

            const toml::table* entry = nullptr;
            std::string        why;
            if (const auto usvfs = GetModuleHandleW(L"usvfs_x64.dll")) {
                bool       portable = false;
                const auto ini = Mo2Ini(PathOf(usvfs).parent_path(), portable);
                const auto real = RealPath();
                const auto game = PathOf(nullptr).parent_path();
                why = std::format("Mod Organizer: {}; NAM's mod: {}", ini.empty() ? "not known" : Utf8(ini), real.empty() ? "not known" : Utf8(real));
                const auto byIni = find([&](const toml::table& e) { return !ini.empty() && e.contains("mo2_ini") && Same(path(e, "mo2_ini"), ini); });
                if (portable) {
                    entry = byIni;
                } else {
                    // The instance Mod Organizer had open last isn't always the one a shortcut starts: the mods folder NAM
                    // is in says which one this is, unless it's not in a mod (the game's folder, or Overwrite).
                    const auto mods = [&](const toml::table& e) { return e.contains("mo2_mods") && Inside(real, path(e, "mo2_mods")); };
                    entry = byIni && mods(*byIni) ? byIni : find(mods);
                    const bool inMod = !real.empty() && !Inside(real, game) &&
                                       std::ranges::none_of(real, [](const auto& part) { return _wcsicmp(part.c_str(), L"overwrite") == 0; });
                    if (!entry && !inMod) entry = byIni;
                }
            } else {
                const bool deployed = std::filesystem::exists(PathOf(nullptr).parent_path() / L"Data" / L"vortex.deployment.json", ec);
                if (deployed) {
                    const auto id = VortexProfile();
                    why = std::format("Vortex, profile {}", id.empty() ? "not known" : id);
                    entry = find([&](const toml::table& e) { return e.contains("vortex") && e["vortex"].value_or(""sv) == id; });
                } else {
                    why = "no mod manager";
                    entry = find([](const toml::table& e) { return e.contains("no_manager"); });
                }
            }
            if (!entry) {
                SKSE::log::info("Picks profile: Default ({}).", why);
                return saved;
            }
            SKSE::log::info("Picks profile: {} ({}).", (*entry)["name"].value_or(""sv), why);
            return saved / path(*entry, "folder");
        }
    }

    const std::filesystem::path& ListFolder()
    {
        static const auto folder = [] {
            try {
                return Choose();
            } catch (const std::exception& e) {
                SKSE::log::error("Couldn't tell which picks profile this modlist uses, so \"Default\" is used: {}", e.what());
                return SavedFolder();
            }
        }();
        return folder;
    }
}
