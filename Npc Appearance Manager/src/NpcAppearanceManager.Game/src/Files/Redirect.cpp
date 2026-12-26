#include "PCH.h"

#include "Files/Redirect.h"
#include "Log/Record.h"

#include "Files/Archive.h"
#include "Log/Hooks.h"
#include "Files/MeshNames.h"
#include "Log/Trail.h"

#include <Windows.h>
#include <detours/detours.h>
#include <regex>
#include <shared_mutex>

namespace NAM::Files::Redirect
{
    namespace
    {
        // Where a served file is: a loose file in a mod's folder, or a file
        // inside one of its archives.
        struct Target
        {
            std::wstring file;   // the loose file, or the archive
            std::string  entry;  // the file's path inside the archive; empty for a loose file
            std::string  mod;    // a mesh NAM changed at Save (it's in NAM's own folder): the mod it's from

            // A mesh naming files others use too: the names it gets instead, which only the picked NPCs' meshes ask for.
            // The mod's own file stays as it is: the names change as the game opens it.
            MeshNames::Names names;
        };

        // Data-relative path (lower case, backslashes) -> where it is.
        // Written once at kDataLoaded, read-only afterwards.
        std::unordered_map<std::string, Target> g_targets;
        std::unordered_set<std::string>         g_sources;  // the served loose files, lower case
        std::unordered_set<std::string>         g_missing;  // listed game paths whose file isn't there (Data-relative, lower case)
        std::unordered_map<std::string, std::string> g_outcome;  // listed game path -> what NAM does with it and why (for NAM.log)

        // A mod folder's Nexus ID: Mod Organizer keeps it in the folder's meta.ini ("modid="), Vortex in the folder's
        // name ("Name-12376-4-1-1637004719", or "Name 266 4.3.9c 2026-09-05T22-22Z lNkz9LChN").
        std::optional<int> NexusId(const std::filesystem::path& a_folder)
        {
            std::ifstream meta(a_folder / "meta.ini");
            for (std::string line; std::getline(meta, line);) {
                if (_strnicmp(line.c_str(), "modid=", 6) == 0) {
                    const auto id = std::atoi(line.c_str() + 6);
                    return id > 0 ? std::optional(id) : std::nullopt;
                }
            }
            static const std::regex nexusFile(R"(^(.+?)-(\d+)-[0-9A-Za-z.-]*?-(\d{9,11})$)");
            static const std::regex newVortex(R"(^(.+) (\d+) \S+ \d{4}-\d{2}-\d{2}T\d{2}-\d{2}Z \S+$)");
            const auto name = a_folder.filename().string();
            std::smatch match;
            if (std::regex_match(name, match, nexusFile) || std::regex_match(name, match, newVortex)) {
                return std::atoi(match[2].str().c_str());
            }
            return std::nullopt;
        }

        // A file of a mod renamed since Save: the folders next to its old one with the same Nexus ID, the first that has
        // the file at the same place. The folders are read once, only when a mod was renamed.
        std::optional<std::filesystem::path> InRenamedMod(const std::filesystem::path& a_old, int a_id, const std::filesystem::path& a_inMod)
        {
            static std::unordered_map<std::wstring, std::unordered_multimap<int, std::filesystem::path>> byFolder;
            auto oldMod = a_old;
            for (auto part = a_inMod; !part.empty() && part != part.parent_path(); part = part.parent_path()) {
                oldMod = oldMod.parent_path();
            }
            const auto mods = oldMod.parent_path();
            auto [it, isNew] = byFolder.try_emplace(mods.wstring());
            if (isNew) {
                std::error_code error;
                for (const auto& folder : std::filesystem::directory_iterator(mods, error)) {
                    if (folder.is_directory(error)) {
                        if (const auto id = NexusId(folder.path())) {
                            it->second.emplace(*id, folder.path());
                        }
                    }
                }
            }
            for (auto [first, last] = it->second.equal_range(a_id); first != last; ++first) {
                if (auto file = first->second / a_inMod; std::filesystem::exists(file)) {
                    return file;
                }
            }
            return std::nullopt;
        }
        std::atomic_bool                        g_ready = false;

        // Listed files no longer served (their NPC is left as the game has it). The list is read before the game
        // starts loading, so the game may already be asking for files when an NPC is found to lack something.
        std::unordered_map<std::string, std::string> g_dropped;  // -> why
        std::shared_mutex               g_droppedLock;
        std::atomic_bool                        g_listed = false;  // the game's own list of loose files has NAM's in it
        std::atomic_int                         g_logged = 0;
        std::atomic_uint                        g_opened = 0;

        decltype(&CreateFileA)          g_createFileA = CreateFileA;
        decltype(&CreateFileW)          g_createFileW = CreateFileW;
        decltype(&GetFileAttributesA)   g_getAttributesA = GetFileAttributesA;
        decltype(&GetFileAttributesW)   g_getAttributesW = GetFileAttributesW;
        decltype(&GetFileAttributesExA) g_getAttributesExA = GetFileAttributesExA;
        decltype(&GetFileAttributesExW) g_getAttributesExW = GetFileAttributesExW;
        decltype(&FindFirstFileA)       g_findFirstA = FindFirstFileA;
        decltype(&FindFirstFileW)       g_findFirstW = FindFirstFileW;

        std::string Lower(std::string_view a_path)
        {
            std::string s{ a_path };
            for (auto& c : s) {
                c = c == '/' ? '\\' : static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
            }
            return s;
        }

        std::string Narrow(const wchar_t* a_path)
        {
            std::string s;
            for (; *a_path; ++a_path) {
                s += *a_path < 128 ? static_cast<char>(*a_path) : '?';
            }
            return s;
        }

        std::wstring Wide(const std::string& a_utf8)
        {
            const auto   length = MultiByteToWideChar(CP_UTF8, 0, a_utf8.data(), static_cast<int>(a_utf8.size()), nullptr, 0);
            std::wstring wide(static_cast<std::size_t>(length), L'\0');
            MultiByteToWideChar(CP_UTF8, 0, a_utf8.data(), static_cast<int>(a_utf8.size()), wide.data(), length);
            return wide;
        }

        // The part of a path from its first "meshes\" or "textures\" folder:
        // "...\Data\meshes\x.nif" and "...\mods\Some Mod\meshes\x.nif" both
        // give "meshes\x.nif", with or without a mod manager in between.
        std::string_view Tail(std::string_view a_lower)
        {
            std::size_t best = std::string_view::npos;
            for (const auto root : { "meshes\\"sv, "textures\\"sv }) {
                for (std::size_t at = a_lower.find(root); at != std::string_view::npos; at = a_lower.find(root, at + 1)) {
                    if (at == 0 || a_lower[at - 1] == '\\') {
                        best = std::min(best, at);
                        break;
                    }
                }
            }
            return best == std::string_view::npos ? std::string_view{} : a_lower.substr(best);
        }

        // Set while NAM itself asks Windows whether a game file is there: its own hooks then pass the question on as it is
        // (Windows may route one file function through another, so calling the unhooked one isn't enough).
        thread_local bool t_askingWindows = false;

        const Target* Find(std::string_view a_path)
        {
            if (!g_ready || t_askingWindows) {
                return nullptr;
            }
            static std::atomic_bool running = false;
            if (!running.exchange(true)) {
                SKSE::log::info("File loading hook: first file asked for: {}", a_path);
            }
            const auto lower = Lower(a_path);
            // A file being served is opened as it is (a copied face's file
            // must not be swapped again for that NPC's own pick).
            if (g_sources.contains(lower)) {
                return nullptr;
            }
            const auto tail = Tail(lower);
            if (tail.empty()) {
                return nullptr;
            }
            const auto it = g_targets.find(std::string{ tail });
            if (it == g_targets.end()) {
                return nullptr;
            }
            {
                std::shared_lock lock(g_droppedLock);
                if (g_dropped.contains(it->first)) {
                    return nullptr;
                }
            }
            if (g_logged < 1) {
                ++g_logged;
                SKSE::log::info("First face file served: {} (the others are counted by the check once Skyrim has loaded its plugins)", tail);
            }
            Trail::Note("Serving face file", tail);
            return &it->second;
        }

        const Target* Find(const char* a_path) { return a_path ? Find(std::string_view{ a_path }) : nullptr; }
        const Target* Find(const wchar_t* a_path) { return a_path ? Find(Narrow(a_path)) : nullptr; }

        // The whole file of a target whose bytes aren't the game's to read as they are: one in an archive, or a mesh that
        // gets other names.
        std::optional<std::vector<char>> Bytes(const Target& a_target)
        {
            std::optional<std::vector<char>> bytes;
            if (!a_target.entry.empty()) {
                bytes = Archive::Read(a_target.file, a_target.entry);
            } else {
                const auto file = g_createFileW(a_target.file.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                    OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
                if (file == INVALID_HANDLE_VALUE) return std::nullopt;
                LARGE_INTEGER size{};
                DWORD         read = 0;
                if (GetFileSizeEx(file, &size) && size.QuadPart < (1ll << 31)) {
                    bytes.emplace(static_cast<std::size_t>(size.QuadPart));
                    if (!ReadFile(file, bytes->data(), static_cast<DWORD>(bytes->size()), &read, nullptr) || read != bytes->size()) bytes.reset();
                }
                CloseHandle(file);
            }
            if (!bytes || a_target.names.empty()) return bytes;
            if (auto renamed = MeshNames::Rename(*bytes, a_target.names)) return renamed;
            static std::mutex                        lock;
            static std::unordered_set<const Target*> said;
            if (std::scoped_lock once(lock); said.insert(&a_target).second) {
                SKSE::log::warn("{}{} can't be read as a mesh of Skyrim's: it's given as it is, with your mod list's files where others use them too.",
                    Narrow(a_target.file.c_str()), a_target.entry.empty() ? "" : " (" + a_target.entry + " in it)");
            }
            return bytes;
        }

        // The size the game gets a mesh with other names at: worked out once.
        std::optional<std::uint64_t> RenamedSize(const Target& a_target)
        {
            static std::mutex                                        lock;
            static std::unordered_map<const Target*, std::uint64_t> sizes;
            {
                std::scoped_lock known(lock);
                if (const auto it = sizes.find(&a_target); it != sizes.end()) return it->second;
            }
            const auto bytes = Bytes(a_target);
            if (!bytes) return std::nullopt;
            std::scoped_lock add(lock);
            return sizes[&a_target] = bytes->size();
        }

        // Such a file is read into memory and
        // handed to the game as a temporary file that Windows deletes as soon
        // as the game closes it (it normally never leaves memory).
        HANDLE OpenFromMemory(const Target& a_target, DWORD a_access, DWORD a_share, LPSECURITY_ATTRIBUTES a_security, DWORD a_flags)
        {
            const auto bytes = Bytes(a_target);
            if (!bytes) {
                SetLastError(ERROR_FILE_NOT_FOUND);
                return INVALID_HANDLE_VALUE;
            }
            wchar_t folder[MAX_PATH]{};
            GetTempPathW(MAX_PATH, folder);
            const auto temp = std::format(L"{}NAM {}-{}{}", folder, GetCurrentProcessId(), ++g_opened,
                (a_target.entry.empty() ? std::filesystem::path(a_target.file) : std::filesystem::path(a_target.entry)).extension().wstring());

            // The game reads from the handle the file was written with: opening it a second time takes Windows ten times as
            // long. Only a game asking for a special way of reading gets a handle of its own.
            if ((a_flags & (FILE_FLAG_OVERLAPPED | FILE_FLAG_NO_BUFFERING)) == 0) {
                const auto file = g_createFileW(temp.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, a_security,
                    CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
                if (file == INVALID_HANDLE_VALUE) {
                    return INVALID_HANDLE_VALUE;
                }
                DWORD      done = 0;
                const bool whole = WriteFile(file, bytes->data(), static_cast<DWORD>(bytes->size()), &done, nullptr) && done == bytes->size();
                if (!whole || SetFilePointer(file, 0, nullptr, FILE_BEGIN) == INVALID_SET_FILE_POINTER) {
                    const auto error = GetLastError();
                    CloseHandle(file);
                    SKSE::log::warn("Couldn't hand the game {} (Windows error {}).", Narrow(a_target.file.c_str()), error);
                    SetLastError(error);
                    return INVALID_HANDLE_VALUE;
                }
                SetLastError(ERROR_SUCCESS);
                return file;
            }
            const auto writer = g_createFileW(temp.c_str(), GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
            if (writer == INVALID_HANDLE_VALUE) {
                return INVALID_HANDLE_VALUE;
            }
            DWORD written = 0;
            WriteFile(writer, bytes->data(), static_cast<DWORD>(bytes->size()), &written, nullptr);
            const auto reader = g_createFileW(temp.c_str(), a_access & ~(GENERIC_WRITE | FILE_WRITE_DATA | FILE_APPEND_DATA),
                a_share | FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, a_security, OPEN_EXISTING,
                (a_flags & ~FILE_FLAG_DELETE_ON_CLOSE) | FILE_ATTRIBUTE_TEMPORARY, nullptr);
            CloseHandle(writer);  // the file goes once the game closes its handle too
            return reader;
        }

        // Served files the game has opened: a face file is opened the first time the game loads that face.
        std::mutex                          g_openedLock;
        std::unordered_set<const Target*>   g_openedByGame;

        HANDLE Open(const Target& a_target, DWORD a_access, DWORD a_share, LPSECURITY_ATTRIBUTES a_security, DWORD a_disposition, DWORD a_flags, HANDLE a_template)
        {
            {
                std::scoped_lock lock(g_openedLock);
                g_openedByGame.insert(&a_target);
            }
            return a_target.entry.empty() && a_target.names.empty()
                       ? g_createFileW(a_target.file.c_str(), a_access, a_share, a_security, a_disposition, a_flags, a_template)
                       : OpenFromMemory(a_target, a_access, a_share, a_security, a_flags);
        }

        // Size and dates of a served file: a loose file's own, or the archive's
        // dates with the size of the file inside it.
        bool Describe(const Target& a_target, WIN32_FILE_ATTRIBUTE_DATA& a_data)
        {
            if (!g_getAttributesExW(a_target.file.c_str(), GetFileExInfoStandard, &a_data)) {
                return false;
            }
            if (!a_target.entry.empty() || !a_target.names.empty()) {
                const auto size = a_target.names.empty() ? Archive::Size(a_target.file, a_target.entry) : RenamedSize(a_target);
                if (!size) {
                    return false;
                }
                a_data.dwFileAttributes = FILE_ATTRIBUTE_ARCHIVE;
                a_data.nFileSizeHigh = static_cast<DWORD>(*size >> 32);
                a_data.nFileSizeLow = static_cast<DWORD>(*size);
            }
            return true;
        }

        HANDLE WINAPI HookCreateFileA(LPCSTR a_name, DWORD a_access, DWORD a_share, LPSECURITY_ATTRIBUTES a_security, DWORD a_disposition, DWORD a_flags, HANDLE a_template)
        {
            Trail::Note("CreateFileA", a_name);
            if (const auto* target = Find(a_name)) {
                return Open(*target, a_access, a_share, a_security, a_disposition, a_flags, a_template);
            }
            return g_createFileA(a_name, a_access, a_share, a_security, a_disposition, a_flags, a_template);
        }

        HANDLE WINAPI HookCreateFileW(LPCWSTR a_name, DWORD a_access, DWORD a_share, LPSECURITY_ATTRIBUTES a_security, DWORD a_disposition, DWORD a_flags, HANDLE a_template)
        {
            Trail::Note("CreateFileW", a_name);
            if (const auto* target = Find(a_name)) {
                return Open(*target, a_access, a_share, a_security, a_disposition, a_flags, a_template);
            }
            return g_createFileW(a_name, a_access, a_share, a_security, a_disposition, a_flags, a_template);
        }

        DWORD Attributes(const Target& a_target)
        {
            WIN32_FILE_ATTRIBUTE_DATA data{};
            return Describe(a_target, data) ? data.dwFileAttributes : INVALID_FILE_ATTRIBUTES;
        }

        DWORD WINAPI HookGetAttributesA(LPCSTR a_name)
        {
            Trail::Note("GetAttributesA", a_name);
            if (const auto* target = Find(a_name)) {
                return Attributes(*target);
            }
            return g_getAttributesA(a_name);
        }

        DWORD WINAPI HookGetAttributesW(LPCWSTR a_name)
        {
            Trail::Note("GetAttributesW", a_name);
            if (const auto* target = Find(a_name)) {
                return Attributes(*target);
            }
            return g_getAttributesW(a_name);
        }

        BOOL AttributesEx(const Target& a_target, GET_FILEEX_INFO_LEVELS a_level, LPVOID a_info)
        {
            if (a_level != GetFileExInfoStandard || !a_info) {
                return g_getAttributesExW(a_target.file.c_str(), a_level, a_info);
            }
            return Describe(a_target, *static_cast<WIN32_FILE_ATTRIBUTE_DATA*>(a_info));
        }

        BOOL WINAPI HookGetAttributesExA(LPCSTR a_name, GET_FILEEX_INFO_LEVELS a_level, LPVOID a_info)
        {
            Trail::Note("GetAttributesExA", a_name);
            if (const auto* target = Find(a_name)) {
                return AttributesEx(*target, a_level, a_info);
            }
            return g_getAttributesExA(a_name, a_level, a_info);
        }

        BOOL WINAPI HookGetAttributesExW(LPCWSTR a_name, GET_FILEEX_INFO_LEVELS a_level, LPVOID a_info)
        {
            Trail::Note("GetAttributesExW", a_name);
            if (const auto* target = Find(a_name)) {
                return AttributesEx(*target, a_level, a_info);
            }
            return g_getAttributesExW(a_name, a_level, a_info);
        }

        // A find handle on the served file (a loose file, or the archive), with
        // the size and name of the file the game asked for.
        HANDLE FindServed(const Target& a_target, std::wstring_view a_asked, WIN32_FIND_DATAW& a_data)
        {
            WIN32_FILE_ATTRIBUTE_DATA info{};
            if (!Describe(a_target, info)) {
                SetLastError(ERROR_FILE_NOT_FOUND);
                return INVALID_HANDLE_VALUE;
            }
            const auto handle = g_findFirstW(a_target.file.c_str(), &a_data);
            if (handle == INVALID_HANDLE_VALUE) {
                return handle;
            }
            a_data.dwFileAttributes = info.dwFileAttributes;
            a_data.nFileSizeHigh = info.nFileSizeHigh;
            a_data.nFileSizeLow = info.nFileSizeLow;
            const auto slash = a_asked.find_last_of(L"\\/");
            const auto leaf = slash == std::wstring_view::npos ? a_asked : a_asked.substr(slash + 1);
            std::fill(std::begin(a_data.cFileName), std::end(a_data.cFileName), L'\0');
            leaf.copy(a_data.cFileName, std::min(leaf.size(), static_cast<std::size_t>(MAX_PATH - 1)));
            return handle;
        }

        HANDLE WINAPI HookFindFirstA(LPCSTR a_name, LPWIN32_FIND_DATAA a_data)
        {
            Trail::Note("FindFirstA", a_name);
            if (const auto* target = Find(a_name)) {
                WIN32_FIND_DATAW wide{};
                const std::string asked{ a_name };
                const auto        handle = FindServed(*target, std::wstring(asked.begin(), asked.end()), wide);
                if (handle != INVALID_HANDLE_VALUE) {
                    *a_data = {};
                    a_data->dwFileAttributes = wide.dwFileAttributes;
                    a_data->ftCreationTime = wide.ftCreationTime;
                    a_data->ftLastAccessTime = wide.ftLastAccessTime;
                    a_data->ftLastWriteTime = wide.ftLastWriteTime;
                    a_data->nFileSizeHigh = wide.nFileSizeHigh;
                    a_data->nFileSizeLow = wide.nFileSizeLow;
                    const auto slash = asked.find_last_of("\\/");
                    const auto leaf = slash == std::string::npos ? asked : asked.substr(slash + 1);
                    leaf.copy(a_data->cFileName, std::min(leaf.size(), static_cast<std::size_t>(MAX_PATH - 1)));
                }
                return handle;
            }
            return g_findFirstA(a_name, a_data);
        }

        HANDLE WINAPI HookFindFirstW(LPCWSTR a_name, LPWIN32_FIND_DATAW a_data)
        {
            Trail::Note("FindFirstW", a_name);
            if (const auto* target = Find(a_name)) {
                return FindServed(*target, a_name, *a_data);
            }
            return g_findFirstW(a_name, a_data);
        }

        std::string LowerText(std::string a_text)
        {
            for (auto& c : a_text) {
                c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
            }
            return a_text;
        }

        std::string Trimmed(std::string_view a_text)
        {
            const auto first = a_text.find_first_not_of(" \t\r\n");
            const auto last = a_text.find_last_not_of(" \t\r\n");
            return first == std::string_view::npos ? std::string{} : std::string{ a_text.substr(first, last - first + 1) };
        }

        // The mods on in the profile being played, by folder name (lower case), as NAM's window reads them: Mod
        // Organizer's selected profile's mod list ("+Name"), or the mods Vortex deployed. None: NAM can't tell, and every
        // mod counts as on.
        // Mod Organizer's profile being played (the one selected in it), as its folder; none without Mod Organizer.
        std::optional<std::filesystem::path> Mo2Profile(const toml::table& a_list)
        {
            const auto ini = a_list["mo2_ini"].value<std::string>();
            const auto profiles = a_list["mo2_profiles"].value<std::string>();
            if (!ini || !profiles) {
                return std::nullopt;
            }
            std::ifstream in(std::filesystem::path(Wide(*ini)));
            std::string   profile;
            for (std::string line; std::getline(in, line);) {
                if (_strnicmp(line.c_str(), "selected_profile=", 17) == 0) {
                    profile = Trimmed(std::string_view{ line }.substr(17));
                    if (profile.starts_with("@ByteArray(") && profile.ends_with(")")) {
                        profile = profile.substr(11, profile.size() - 12);
                    }
                    break;
                }
            }
            if (profile.empty()) {
                SKSE::log::warn("Couldn't tell Mod Organizer's profile from {}: every add-on counts as on.", *ini);
                return std::nullopt;
            }
            return std::filesystem::path(Wide(*profiles)) / Wide(profile);
        }

        // The mods on in the profile being played (lower case), read when the list is: none when NAM can't tell.
        std::optional<std::unordered_set<std::string>> g_modsOn;

        // Each mod's place in Mod Organizer's mod list of the profile being played (lower case; 0 is the top, the highest
        // priority). Empty without Mod Organizer: then the order NAM wrote is used.
        std::unordered_map<std::string, std::size_t> g_modPlace;

        // The face next in line chosen for each "Don't use" mod's NPC (its key): the mod's name, lower case ("": original).
        std::unordered_map<std::string, std::string> g_chosen;

        // For each NPC with faces next in line, the one of the highest mod that's on; its original when none is.
        void Choose(const toml::table& a_list)
        {
            const auto* looks = a_list["looks"].as_array();
            if (!looks) {
                return;
            }
            // NPC key -> (place, the order written, mod) of the best face found so far.
            std::unordered_map<std::string, std::tuple<std::size_t, std::size_t, std::string>> best;
            std::size_t written = 0;
            for (const auto& node : *looks) {
                const auto* entry = node.as_table();
                const auto  npc = entry ? (*entry)["choice"].value<std::string>() : std::nullopt;
                const auto  mod = npc ? (*entry)["choice_mod"].value<std::string>() : std::nullopt;
                if (!npc || !mod) {
                    continue;
                }
                const auto name = LowerText(*mod);
                ++written;
                if (!name.empty() && g_modsOn && !g_modsOn->contains(name)) {
                    continue;
                }
                const auto place = name.empty() ? SIZE_MAX : (g_modPlace.contains(name) ? g_modPlace.at(name) : SIZE_MAX - 1);
                const auto candidate = std::make_tuple(place, written, name);
                if (const auto it = best.find(*npc); it == best.end() || candidate < it->second) {
                    best[*npc] = candidate;
                }
            }
            for (const auto& [npc, face] : best) {
                g_chosen[npc] = std::get<2>(face);
            }
            if (!best.empty()) {
                SKSE::log::info("\"Don't use\" mods: {} NPCs get their next face in line.", best.size());
            }
        }

        std::optional<std::unordered_set<std::string>> ModsOn(const toml::table& a_list)
        {
            if (a_list["mo2_ini"].value<std::string>()) {
                const auto profile = Mo2Profile(a_list);
                if (!profile) {
                    return std::nullopt;
                }
                std::ifstream                   list(*profile / L"modlist.txt");
                std::unordered_set<std::string> on;
                for (std::string line; std::getline(list, line);) {
                    if (line.starts_with('+') || line.starts_with('-')) {
                        const auto mod = LowerText(Trimmed(std::string_view{ line }.substr(1)));
                        g_modPlace.try_emplace(mod, g_modPlace.size());
                        if (line.starts_with('+')) {
                            on.insert(mod);
                        }
                    }
                }
                SKSE::log::info("Mod Organizer profile \"{}\": {} mods on.", Narrow(profile->filename().c_str()), on.size());
                return on;
            }
            if (a_list["vortex"].value_or(false)) {
                wchar_t exe[MAX_PATH]{};
                GetModuleFileNameW(nullptr, exe, MAX_PATH);
                std::ifstream     in(std::filesystem::path(exe).parent_path() / L"Data" / L"vortex.deployment.json", std::ios::binary);
                const std::string text{ std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>() };
                static const std::regex          source(R"re("source"\s*:\s*"([^"]*)")re");
                std::unordered_set<std::string> on;
                for (std::sregex_iterator it(text.begin(), text.end(), source), end; it != end; ++it) {
                    on.insert(LowerText((*it)[1].str()));
                }
                SKSE::log::info("Vortex: {} mods deployed.", on.size());
                return on;
            }
            return std::nullopt;
        }

        template <class F>
        void Attach(F& a_original, F a_hook)
        {
            DetourAttach(reinterpret_cast<PVOID*>(&a_original), reinterpret_cast<PVOID>(a_hook));
        }

        // While it loads, the game lists every loose file under meshes\ and textures\: those, and only those, are
        // opened as loose files over the archives' copies; any other file comes straight from an archive, without the
        // game asking Windows for it. NAM's files are added to that list (each as the loose file it is served as), so
        // the game opens them through the hooks above even where no mod has a loose file of its own there.
        using ErrorCode = RE::BSResource::ErrorCode;
        using Location = RE::BSResource::Location;

        //
        // The game's own listing object goes to the listing untouched: mods that replace the game's folder walk (Cached
        // Recursive Directory Walk, for one) write straight into that object, so nothing else may stand in for it.
        struct ListLoose
        {
            // A loose file of its own at that place in the game's folder (which a mod manager fills): the game's listing
            // has it already. Asked of Windows directly, past NAM's own hooks, which would answer for NAM's files.
            static bool IsLooseFile(const std::string& a_path)
            {
                t_askingWindows = true;
                const auto attributes = g_getAttributesA(a_path.c_str());
                t_askingWindows = false;
                return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0;
            }

            static ErrorCode Hook(Location* a_this, const char* a_path, RE::BSResource::LocationTraverser& a_traverser)
            {
                // The first listing says when it starts and ends, so a crash in it shows in NAM.log.
                static std::atomic_int calls = 0;
                const auto             call = ++calls;
                if (call == 1) {
                    SKSE::log::info("Loose file listing hook: first listing ({})...", a_path ? a_path : "");
                }
                Trail::Note("Loose file listing starts:", a_path);
                const auto result = original(a_this, a_path, a_traverser);
                Trail::Note("Loose file listing: the game's own listing done:", a_path);
                if (call == 1) {
                    SKSE::log::info("Loose file listing hook: first listing done.");
                }
                if (!a_path || g_targets.empty()) {
                    Trail::Note("Loose file listing ends");
                    return result;
                }
                // "Data\MESHES\" lists the files under meshes\: their names are the folder and the rest of the path.
                const auto folder = Lower(a_path);
                const auto root = Tail(folder);
                if (root.empty() || root.find('\\') != root.size() - 1) {
                    Trail::Note("Loose file listing ends");
                    return result;
                }
                const std::string_view prefix{ a_path, folder.size() - root.size() };
                // Where the game lists from: the location's folder (the game's), then the listed path.
                const auto*       location = static_cast<RE::BSResource::LooseFileLocation*>(a_this);
                const std::string base = std::format("{}{}", location->prefix.c_str() ? location->prefix.c_str() : "", prefix);
                if (call == 1) {
                    SKSE::log::info("Loose file listing hook: face files already loose are looked for under {}", base);
                }
                std::size_t added = 0;
                for (const auto& [game, _] : g_targets) {
                    if (game.starts_with(root) && !IsLooseFile(base + game)) {
                        const auto name = std::format("{}{}", prefix, game);
                        Trail::Note("Loose file listing: NAM adds", name);
                        a_traverser.ProcessName(name.c_str(), *a_this);
                        Trail::Note("Loose file listing: added");
                        ++added;
                    }
                }
                if (added > 0) {
                    g_listed = true;
                    SKSE::log::info("Listed {} face files under {} as loose files.", added, a_path);
                }
                Trail::Note("Loose file listing ends");
                return result;
            }

            static inline REL::Relocation<decltype(&Hook)> original;
        };

        void HookLooseList()
        {
            REL::Relocation<std::uintptr_t> vtable{ RE::VTABLE_BSResource__LooseFileLocation[0] };
            static const void* original = nullptr;
            Hooks::Watch("the game's loose file listing", Hooks::Kind::kPointer, reinterpret_cast<const void*>(vtable.address() + 5 * sizeof(void*)), &original);
            ListLoose::original = vtable.write_vfunc(5, ListLoose::Hook);
            original = reinterpret_cast<const void*>(ListLoose::original.address());
        }
    }

    void Install()
    {
        // Hook where the game asks Windows for a file (Windows functions, the same in every game version), and the
        // game's list of loose files.
        const auto watch = [](std::string_view a_name, auto& a_original) {
            Hooks::Watch(a_name, Hooks::Kind::kFunctionStart, reinterpret_cast<const void*>(a_original), reinterpret_cast<const void* const*>(&a_original));
        };
        watch("Windows' CreateFileA", g_createFileA);
        watch("Windows' CreateFileW", g_createFileW);
        watch("Windows' GetFileAttributesA", g_getAttributesA);
        watch("Windows' GetFileAttributesW", g_getAttributesW);
        watch("Windows' GetFileAttributesExA", g_getAttributesExA);
        watch("Windows' GetFileAttributesExW", g_getAttributesExW);
        watch("Windows' FindFirstFileA", g_findFirstA);
        watch("Windows' FindFirstFileW", g_findFirstW);
        DetourTransactionBegin();
        DetourUpdateThread(GetCurrentThread());
        Attach(g_createFileA, &HookCreateFileA);
        Attach(g_createFileW, &HookCreateFileW);
        Attach(g_getAttributesA, &HookGetAttributesA);
        Attach(g_getAttributesW, &HookGetAttributesW);
        Attach(g_getAttributesExA, &HookGetAttributesExA);
        Attach(g_getAttributesExW, &HookGetAttributesExW);
        Attach(g_findFirstA, &HookFindFirstA);
        Attach(g_findFirstW, &HookFindFirstW);
        const auto result = DetourTransactionCommit();
        HookLooseList();
        SKSE::log::info("Face file loading hooked (result {}).", result);
    }

    void Load(const toml::table& a_list)
    {
        std::size_t missing = 0;
        g_modsOn = ModsOn(a_list);
        Choose(a_list);
        if (const auto* files = a_list["files"].as_array()) {
            for (const auto& node : *files) {
                const auto* entry = node.as_table();
                const auto  game = entry ? (*entry)["game"].value<std::string>() : std::nullopt;
                const auto  from = entry ? (*entry)["from"].value<std::string>() : std::nullopt;
                if (!game || !from) {
                    SKSE::log::warn("A [[files]] entry without its game path or file: {}", entry ? Record::Entry(*entry) : "not a table");
                    continue;
                }
                const auto key = Lower(*game);
                const auto tail = Tail(key);
                if (tail.empty()) {
                    SKSE::log::warn("Not a meshes or textures path: {}", *game);
                    continue;
                }
                auto& why = g_outcome[std::string{ tail }];
                if (!IsChosen(*entry)) {
                    // Next-in-line faces of one NPC share their game paths: the chosen one's outcome stands.
                    if (why.empty() || why.starts_with("not used")) why = std::format("not used: it's the next-in-line face from {}, and {} is the one chosen", (*entry)["choice_mod"].value_or(""s), ChosenFor(*entry));
                    continue;
                }
                // Not the face mod's own (a mod it needs has it): only while the mod list doesn't give the file.
                if (const auto* unless = (*entry)["unless"].as_array()) {
                    const bool on = g_modsOn && std::ranges::any_of(*unless, [](const auto& mod) { return g_modsOn->contains(LowerText(mod.value_or(std::string{}))); });
                    if (on || ListLoose::IsLooseFile("Data\\" + std::string{ tail })) {
                        why = "left to the mod list, which has it";
                        continue;
                    }
                }
                auto path = std::filesystem::path(Wide(*from));
                if (!std::filesystem::exists(path)) {
                    // The mod was renamed since Save: found again by its Nexus ID, the file at the same place in it.
                    const auto id = (*entry)["mod_id"].value<std::int64_t>();
                    const auto inMod = (*entry)["in_mod"].value<std::string>();
                    const auto moved = id && inMod ? InRenamedMod(path, static_cast<int>(*id), std::filesystem::path(Wide(*inMod))) : std::nullopt;
                    if (!moved) {
                        ++missing;
                        g_missing.insert(std::string{ tail });
                        why = std::format("missing: {} isn't there (its mod was removed or renamed)", *from);
                        SKSE::log::warn("Face file not found (its mod was removed or renamed): {}", *from);
                        continue;
                    } else {
                        SKSE::log::info("Face file found in its mod's new folder: {}", Narrow(moved->c_str()));
                        path = *moved;
                    }
                }
                // Was, now, was, now...
                MeshNames::Names names;
                if (const auto* list = (*entry)["names"].as_array()) {
                    for (std::size_t i = 0; i + 1 < list->size(); i += 2) {
                        names.emplace_back(Lower((*list)[i].value_or(std::string{})), (*list)[i + 1].value_or(std::string{}));
                    }
                }
                why = std::format("served from {}{}", Narrow(path.lexically_normal().c_str()), (*entry)["entry"].value<std::string>() ? " (in that archive)" : "");
                g_targets[std::string{ tail }] = Target{ path.lexically_normal().wstring(), (*entry)["entry"].value_or(std::string{}), (*entry)["made_from"].value_or(std::string{}), std::move(names) };
            }
        }
        SKSE::log::info("Face files listed: {} ({} missing).", g_targets.size(), missing);
    }

    void Drop(std::string_view a_gamePath, std::string_view a_why)
    {
        const auto key = Lower(a_gamePath);
        const auto tail = Tail(key);
        if (g_targets.contains(std::string{ tail })) {
            std::unique_lock lock(g_droppedLock);
            g_dropped.emplace(tail, a_why);
        }
    }

    void Start()
    {
        for (const auto& [_, target] : g_targets) {
            if (target.entry.empty()) {
                g_sources.insert(Lower(Narrow(target.file.c_str())));
            }
        }
        g_ready = !g_targets.empty();
    }

    bool IsMissing(std::string_view a_gamePath)
    {
        const auto key = Lower(a_gamePath);
        const auto tail = Tail(key);
        return !tail.empty() && g_missing.contains(std::string{ tail });
    }

    bool Gives(std::string_view a_gamePath)
    {
        const std::string tail{ Tail(Lower(a_gamePath)) };
        return !tail.empty() && (g_targets.contains(tail) || g_missing.contains(tail));
    }

    bool IsChosen(const toml::table& a_entry)
    {
        const auto npc = a_entry["choice"].value<std::string>();
        if (!npc) {
            return true;
        }
        const auto it = g_chosen.find(*npc);
        return it != g_chosen.end() && it->second == LowerText(a_entry["choice_mod"].value_or(std::string{}));
    }

    std::string ChosenFor(const toml::table& a_entry)
    {
        const auto npc = a_entry["choice"].value<std::string>();
        const auto it = npc ? g_chosen.find(*npc) : g_chosen.end();
        return it == g_chosen.end() ? "none of its next-in-line faces' mods is on, so none" : it->second.empty() ? "its original face" : std::format("the face from {}", it->second);
    }

    std::string Outcome(std::string_view a_gamePath)
    {
        const auto key = Lower(a_gamePath);
        const auto tail = std::string{ Tail(key) };
        const auto it = g_outcome.find(tail);
        std::string why = it == g_outcome.end() ? "not in the picks list" : it->second;
        {
            std::unique_lock lock(g_droppedLock);
            if (g_dropped.contains(tail)) why += ", then dropped: its NPC keeps its look from the game";
        }
        return why;
    }

    std::string WhyNotThere(std::string_view a_gamePath)
    {
        const std::string tail{ Tail(Lower(a_gamePath)) };
        if (tail.empty() || ListLoose::IsLooseFile("Data\\" + tail)) {
            return {};
        }
        if (const auto it = g_targets.find(tail); it != g_targets.end()) {
            std::string why;
            bool        dropped = false;
            {
                std::shared_lock lock(g_droppedLock);
                if (const auto left = g_dropped.find(tail); left != g_dropped.end()) {
                    dropped = true;
                    why = left->second;
                }
            }
            if (!dropped) {
                if (Attributes(it->second) != INVALID_FILE_ATTRIBUTES) {
                    return {};
                }
                return std::format("NAM gives it from {}{}, which isn't there anymore", Narrow(it->second.file.c_str()), it->second.entry.empty() ? "" : " (" + it->second.entry + " in it)");
            }
            // The game was told it's a loose file before NAM found it can't be used, so it looks nowhere else for it.
            if (g_listed) {
                return std::format("NAM told the game it has that file, then left it out ({}), so the game doesn't look for its own. This is NAM's problem", why);
            }
        }
        return RE::BSResourceNiBinaryStream(tail).good() ? std::string{} : "no mod or archive has it";
    }

    std::wstring ServedFrom(std::string_view a_gamePath)
    {
        const auto it = g_targets.find(std::string{ Tail(Lower(a_gamePath)) });
        if (it == g_targets.end()) {
            return {};
        }
        return it->second.entry.empty() ? it->second.file : it->second.file + L"|" + std::wstring(it->second.entry.begin(), it->second.entry.end());
    }

    std::string ServedFromMod(std::string_view a_gamePath)
    {
        const auto it = g_targets.find(std::string{ Tail(Lower(a_gamePath)) });
        return it == g_targets.end() ? std::string{} : it->second.mod;
    }

    bool WasServed(std::string_view a_gamePath)
    {
        const auto key = Lower(a_gamePath);
        const auto it = g_targets.find(std::string{ Tail(key) });
        if (it == g_targets.end()) {
            return false;
        }
        std::scoped_lock lock(g_openedLock);
        return g_openedByGame.contains(&it->second);
    }
}
