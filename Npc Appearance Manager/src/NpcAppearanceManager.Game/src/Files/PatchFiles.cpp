#include "PCH.h"

#include "Files/PatchFiles.h"
#include "Log/Record.h"

#include <Windows.h>

#include <fstream>
#include <mutex>
#include <set>

namespace NAM::Files::PatchFiles
{
    namespace
    {
        using CreateFileWFn = HANDLE(WINAPI*)(LPCWSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE);
        using CreateFile2Fn = HANDLE(WINAPI*)(LPCWSTR, DWORD, DWORD, DWORD, void*);
        using GetFileAttributesExWFn = BOOL(WINAPI*)(LPCWSTR, GET_FILEEX_INFO_LEVELS, LPVOID);

        // Windows' own (MO2's file view sits below them).
        CreateFileWFn          g_createFileW = nullptr;
        CreateFile2Fn          g_createFile2 = nullptr;
        GetFileAttributesExWFn g_getFileAttributesExW = nullptr;

        std::filesystem::path                    g_folder;
        std::function<const Trim::GivesMap*()> g_givesOf;

        // What a file holds once NAM's part is out of it: whether NAM's version is read, and the overlays left out.
        struct Result
        {
            bool                       copy = false;
            std::uint64_t              hash = 0;  // of NAM's version, so one another game start left half-done is made again
            std::vector<Trim::Overlay> overlays;
            Trim::Notes                notes;  // for NAM.log: what's left out for each NPC
        };

        std::mutex                                     g_lock;
        std::unordered_map<std::string, Result>        g_known;  // by file, size, date and what NAM gives (see Key)
        std::unordered_map<std::string, std::wstring>  g_copyPaths;  // by key, for the files read from NAM's folder
        std::set<std::string>                          g_used;
        std::unordered_map<RE::FormID, std::vector<Trim::Overlay>> g_leftOut;
        std::string                                    g_givesHash;
        thread_local bool                              t_inside = false;

        constexpr auto kKnownFile = "Files.txt";

        std::string Utf8(std::wstring_view a_text)
        {
            const auto  length = WideCharToMultiByte(CP_UTF8, 0, a_text.data(), static_cast<int>(a_text.size()), nullptr, 0, nullptr, nullptr);
            std::string out(static_cast<std::size_t>(length), '\0');
            WideCharToMultiByte(CP_UTF8, 0, a_text.data(), static_cast<int>(a_text.size()), out.data(), length, nullptr, nullptr);
            return out;
        }

        std::wstring Lower(std::wstring a_text)
        {
            for (auto& c : a_text) {
                c = c == L'/' ? L'\\' : static_cast<wchar_t>(towlower(c));
            }
            return a_text;
        }

        std::optional<std::string> ReadAll(const std::wstring& a_path)
        {
            const auto handle = g_createFileW(a_path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (handle == INVALID_HANDLE_VALUE) {
                return std::nullopt;
            }
            std::string   text;
            LARGE_INTEGER size{};
            if (GetFileSizeEx(handle, &size) && size.QuadPart < (64ll << 20)) {
                text.resize(static_cast<std::size_t>(size.QuadPart));
                DWORD read = 0;
                if (!text.empty() && (!ReadFile(handle, text.data(), static_cast<DWORD>(text.size()), &read, nullptr) || read != text.size())) {
                    CloseHandle(handle);
                    return std::nullopt;
                }
            }
            CloseHandle(handle);
            return text;
        }

        bool WriteAll(const std::wstring& a_path, const std::string& a_text)
        {
            if (ReadAll(a_path) == a_text) {
                return true;  // as it is: its date stays, so Recast's own record of its files stays good
            }
            std::error_code ec;
            std::filesystem::create_directories(std::filesystem::path(a_path).parent_path(), ec);
            const auto handle = g_createFileW(a_path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (handle == INVALID_HANDLE_VALUE) {
                return false;
            }
            DWORD      written = 0;
            const bool ok = WriteFile(handle, a_text.data(), static_cast<DWORD>(a_text.size()), &written, nullptr) && written == a_text.size();
            CloseHandle(handle);
            return ok;
        }

        std::uint64_t HashText(std::string_view a_text)
        {
            std::uint64_t hash = 14695981039346656037ull;
            for (const auto c : a_text) {
                hash ^= static_cast<std::uint8_t>(c);
                hash *= 1099511628211ull;
            }
            return hash;
        }

        std::string HashOf(const Trim::GivesMap& a_gives)
        {
            std::vector<std::pair<RE::FormID, std::uint8_t>> sorted(a_gives.begin(), a_gives.end());
            std::ranges::sort(sorted);
            std::uint64_t hash = 14695981039346656037ull;
            const auto    mix = [&](std::uint64_t a_value) {
                for (int i = 0; i < 8; ++i) {
                    hash ^= (a_value >> (i * 8)) & 0xFF;
                    hash *= 1099511628211ull;
                }
            };
            mix(2);  // how NAM trims: a change to it makes every file worked out again
            for (const auto& [id, g] : sorted) {
                mix(id);
                mix(g);
            }
            return std::format("{:016X}", hash);
        }

        void ReadKnown()
        {
            std::ifstream in(g_folder / kKnownFile);
            std::string   line;
            while (std::getline(in, line)) {
                std::vector<std::string> parts;
                for (std::size_t start = 0;;) {
                    const auto tab = line.find('\t', start);
                    parts.push_back(line.substr(start, tab == std::string::npos ? std::string::npos : tab - start));
                    if (tab == std::string::npos) break;
                    start = tab + 1;
                }
                if (parts.size() == 4 && parts[0] == "F") {
                    g_known[parts[1]].copy = parts[2] == "1";
                    g_known[parts[1]].hash = std::strtoull(parts[3].c_str(), nullptr, 16);
                } else if (parts.size() == 4 && parts[0] == "N") {
                    g_known[parts[1]].notes.emplace_back(static_cast<RE::FormID>(std::strtoul(parts[2].c_str(), nullptr, 16)), parts[3]);
                } else if (parts.size() == 5 && parts[0] == "O") {
                    g_known[parts[1]].overlays.push_back({ static_cast<RE::FormID>(std::strtoul(parts[2].c_str(), nullptr, 16)), parts[3], parts[4] });
                }
            }
        }

        // NAM's version of a file Recast or SkyPatcher opens, or null when they read the mod's own.
        const wchar_t* CopyFor(LPCWSTR a_path)
        {
            if (!a_path || t_inside) {
                return nullptr;
            }
            const auto asked = Lower(a_path);
            const bool recast = asked.find(L"\\skse\\plugins\\recast\\patches\\") != std::wstring::npos && asked.ends_with(L".toml");
            const bool skyPatcher = asked.find(L"\\skse\\plugins\\skypatcher\\npc\\") != std::wstring::npos && asked.find(L".ini") != std::wstring::npos;
            if (!recast && !skyPatcher) {
                return nullptr;
            }
            t_inside = true;
            const struct Leave
            {
                ~Leave() { t_inside = false; }
            } leave;

            // Known once the game's data is loaded (both mods read their files then).
            const auto* gives = g_givesOf ? g_givesOf() : nullptr;
            if (!gives) {
                return nullptr;
            }
            WIN32_FILE_ATTRIBUTE_DATA info{};
            if (!g_getFileAttributesExW(a_path, GetFileExInfoStandard, &info) || (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) {
                return nullptr;
            }
            const std::wstring original(a_path);
            const auto         relative = original.substr(asked.find(L"\\skse\\plugins\\") + 14);

            const std::scoped_lock held(g_lock);
            if (g_givesHash.empty()) {
                g_givesHash = HashOf(*gives);
            }
            // "|2": made again once, as files known before kept no notes for NAM.log.
            const auto key = std::format("{}|{}|{}|{}|2", Utf8(Lower(relative)),
                (static_cast<std::uint64_t>(info.nFileSizeHigh) << 32) | info.nFileSizeLow,
                (static_cast<std::uint64_t>(info.ftLastWriteTime.dwHighDateTime) << 32) | info.ftLastWriteTime.dwLowDateTime, g_givesHash);
            const auto copyPath = (g_folder / relative).wstring();
            const bool first = g_used.insert(key).second;

            auto known = g_known.find(key);
            if (known != g_known.end() && known->second.copy && first) {
                // NAM's version as it was made (not gone, nor one for another mod's file at the same place).
                if (const auto text = ReadAll(copyPath); !text || HashText(*text) != known->second.hash) {
                    g_known.erase(known);
                }
                known = g_known.find(key);
            }
            if (known == g_known.end()) {
                Result result;
                if (const auto text = ReadAll(original)) {
                    const auto trimmed = recast ? Trim::Recast(*text, *gives, result.overlays, result.notes) : Trim::SkyPatcher(*text, *gives, result.notes);
                    if (trimmed && WriteAll(copyPath, *trimmed)) {
                        result.copy = true;
                        result.hash = HashText(*trimmed);
                    } else if (trimmed) {
                        SKSE::log::error("Couldn't write {}: its mod reads its own, so it may change NPCs you picked.", Utf8(copyPath));
                    }
                }
                known = g_known.emplace(key, std::move(result)).first;
            }
            if (first) {
                for (const auto& overlay : known->second.overlays) g_leftOut[overlay.npc].push_back(overlay);
                for (const auto& [npc, note] : known->second.notes) Record::Note(npc, std::format("{} (in {}).", note, Utf8(relative)));
                if (known->second.copy) {
                    SKSE::log::info("{} is read without what NAM gives NPCs.", Utf8(original));
                }
            }
            if (!known->second.copy) {
                return nullptr;
            }
            return g_copyPaths.try_emplace(key, copyPath).first->second.c_str();
        }

        HANDLE WINAPI OnCreateFileW(LPCWSTR a_path, DWORD a_access, DWORD a_share, LPSECURITY_ATTRIBUTES a_security, DWORD a_how, DWORD a_flags, HANDLE a_template)
        {
            const auto* copy = CopyFor(a_path);
            return g_createFileW(copy ? copy : a_path, a_access, a_share, a_security, a_how, a_flags, a_template);
        }

        HANDLE WINAPI OnCreateFile2(LPCWSTR a_path, DWORD a_access, DWORD a_share, DWORD a_how, void* a_extra)
        {
            const auto* copy = CopyFor(a_path);
            return g_createFile2(copy ? copy : a_path, a_access, a_share, a_how, a_extra);
        }

        BOOL WINAPI OnGetFileAttributesExW(LPCWSTR a_path, GET_FILEEX_INFO_LEVELS a_level, LPVOID a_info)
        {
            const auto* copy = CopyFor(a_path);
            return g_getFileAttributesExW(copy ? copy : a_path, a_level, a_info);
        }

        // Points a module's imports of these functions at NAM's.
        int Redirect(HMODULE a_module)
        {
            if (!a_module) {
                return 0;
            }
            auto*       base = reinterpret_cast<std::uint8_t*>(a_module);
            const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
            const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
            const auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
            if (dir.VirtualAddress == 0) {
                return 0;
            }
            int done = 0;
            for (auto* desc = reinterpret_cast<IMAGE_IMPORT_DESCRIPTOR*>(base + dir.VirtualAddress); desc->Name; ++desc) {
                if (!desc->OriginalFirstThunk) {
                    continue;
                }
                auto* names = reinterpret_cast<IMAGE_THUNK_DATA*>(base + desc->OriginalFirstThunk);
                auto* slots = reinterpret_cast<IMAGE_THUNK_DATA*>(base + desc->FirstThunk);
                for (; names->u1.AddressOfData; ++names, ++slots) {
                    if (IMAGE_SNAP_BY_ORDINAL(names->u1.Ordinal)) {
                        continue;
                    }
                    const auto*    name = reinterpret_cast<const char*>(reinterpret_cast<IMAGE_IMPORT_BY_NAME*>(base + names->u1.AddressOfData)->Name);
                    std::uintptr_t mine = 0;
                    if (std::strcmp(name, "CreateFileW") == 0) {
                        mine = reinterpret_cast<std::uintptr_t>(&OnCreateFileW);
                    } else if (std::strcmp(name, "CreateFile2") == 0) {
                        mine = reinterpret_cast<std::uintptr_t>(&OnCreateFile2);
                    } else if (std::strcmp(name, "GetFileAttributesExW") == 0) {
                        mine = reinterpret_cast<std::uintptr_t>(&OnGetFileAttributesExW);
                    }
                    if (!mine) {
                        continue;
                    }
                    DWORD was = 0;
                    if (VirtualProtect(&slots->u1.Function, sizeof(slots->u1.Function), PAGE_READWRITE, &was)) {
                        slots->u1.Function = mine;
                        VirtualProtect(&slots->u1.Function, sizeof(slots->u1.Function), was, &was);
                        ++done;
                    }
                }
            }
            return done;
        }
    }

    void Install(const std::filesystem::path& a_folder, std::function<const Trim::GivesMap*()> a_gives)
    {
        g_folder = a_folder;
        g_givesOf = std::move(a_gives);
        auto* kernel = GetModuleHandleW(L"kernel32.dll");
        auto* kernelBase = GetModuleHandleW(L"kernelbase.dll");
        g_createFileW = reinterpret_cast<CreateFileWFn>(GetProcAddress(kernel, "CreateFileW"));
        g_createFile2 = reinterpret_cast<CreateFile2Fn>(GetProcAddress(kernelBase, "CreateFile2"));
        g_getFileAttributesExW = reinterpret_cast<GetFileAttributesExWFn>(GetProcAddress(kernel, "GetFileAttributesExW"));
        if (!g_createFileW || !g_createFile2 || !g_getFileAttributesExW) {
            SKSE::log::error("Couldn't find Windows' file functions: Recast and SkyPatcher read their files as they are, so they may change NPCs you picked.");
            return;
        }
        ReadKnown();
        // Recast opens its files itself (their sizes and dates) and through the C runtime (their text); SkyPatcher has
        // the C runtime built in.
        int done = 0;
        for (const auto* module : { L"Recast.dll", L"SkyPatcher.dll", L"ucrtbase.dll", L"msvcp140.dll" }) {
            done += Redirect(GetModuleHandleW(module));
        }
        SKSE::log::info("Ready to give Recast and SkyPatcher their files without what NAM gives NPCs ({} places).", done);
    }

    std::vector<Trim::Overlay> LeftOutOverlays(RE::FormID a_npc)
    {
        const std::scoped_lock held(g_lock);
        const auto             it = g_leftOut.find(a_npc);
        return it == g_leftOut.end() ? std::vector<Trim::Overlay>{} : it->second;
    }

    void Finish()
    {
        t_inside = true;
        const std::scoped_lock held(g_lock);
        std::error_code        ec;
        std::filesystem::create_directories(g_folder, ec);
        {
            std::ofstream out(g_folder / kKnownFile, std::ios::trunc);
            for (const auto& key : g_used) {
                const auto& result = g_known[key];
                out << std::format("F\t{}\t{}\t{:016X}\n", key, result.copy ? '1' : '0', result.hash);
                for (const auto& overlay : result.overlays) {
                    out << std::format("O\t{}\t{:08X}\t{}\t{}\n", key, overlay.npc, overlay.node, overlay.texture);
                }
                for (const auto& [npc, note] : result.notes) {
                    std::string flat = note;
                    std::ranges::replace(flat, '\t', ' ');
                    std::ranges::replace(flat, '\n', ' ');
                    out << std::format("N\t{}\t{:08X}\t{}\n", key, npc, flat);
                }
            }
        }
        // NAM's files no mod read this time (picks changed, a mod updated or removed): gone.
        std::set<std::wstring> kept;
        for (const auto& key : g_used) {
            if (const auto it = g_copyPaths.find(key); it != g_copyPaths.end()) kept.insert(Lower(it->second));
        }
        std::vector<std::filesystem::path> old;
        for (auto it = std::filesystem::recursive_directory_iterator(g_folder, ec); !ec && it != std::filesystem::recursive_directory_iterator(); it.increment(ec)) {
            if (it->is_regular_file(ec) && it->path().filename() != kKnownFile && !kept.contains(Lower(it->path().wstring()))) old.push_back(it->path());
        }
        for (const auto& path : old) std::filesystem::remove(path, ec);
        t_inside = false;
        SKSE::log::info("Recast and SkyPatcher read {} file(s) without what NAM gives NPCs.", kept.size());
    }
}
