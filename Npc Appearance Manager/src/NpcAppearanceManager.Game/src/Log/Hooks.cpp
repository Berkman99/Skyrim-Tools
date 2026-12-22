#include "PCH.h"

#include "Log/FileSink.h"

#include "Log/Hooks.h"

#include <Windows.h>
#include <Psapi.h>

#pragma comment(lib, "version.lib")

namespace NAM::Hooks
{
    namespace
    {
        struct Spot
        {
            std::string        name;
            Kind               kind;
            const void*        spot;
            const void* const* original;
        };

        std::vector<Spot>& Spots()
        {
            static std::vector<Spot> spots;
            return spots;
        }

        std::string Narrow(const std::wstring& a_text)
        {
            if (a_text.empty()) {
                return {};
            }
            const int   size = WideCharToMultiByte(CP_UTF8, 0, a_text.data(), static_cast<int>(a_text.size()), nullptr, 0, nullptr, nullptr);
            std::string out(static_cast<std::size_t>(size), '\0');
            WideCharToMultiByte(CP_UTF8, 0, a_text.data(), static_cast<int>(a_text.size()), out.data(), size, nullptr, nullptr);
            return out;
        }

        bool Readable(const void* a_address, std::size_t a_size)
        {
            MEMORY_BASIC_INFORMATION info{};
            if (!a_address || VirtualQuery(a_address, &info, sizeof(info)) == 0 || info.State != MEM_COMMIT ||
                (info.Protect & (PAGE_NOACCESS | PAGE_GUARD)) != 0) {
                return false;
            }
            const auto end = static_cast<const std::byte*>(info.BaseAddress) + info.RegionSize;
            return static_cast<const std::byte*>(a_address) + a_size <= end;
        }

        HMODULE ModuleAt(const void* a_address)
        {
            HMODULE module = nullptr;
            GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                static_cast<LPCWSTR>(a_address), &module);
            return module;
        }

        std::wstring PathOf(HMODULE a_module)
        {
            std::wstring path(MAX_PATH, L'\0');
            for (;;) {
                const auto length = GetModuleFileNameW(a_module, path.data(), static_cast<DWORD>(path.size()));
                if (length < path.size()) {
                    path.resize(length);
                    return path;
                }
                path.resize(path.size() * 2);
            }
        }

        std::string NameOf(HMODULE a_module) { return a_module ? Narrow(std::filesystem::path(PathOf(a_module)).filename().wstring()) : std::string{}; }

        // Where a jump at this address goes (null if it isn't one): the jumps hooks write, and the ones Windows' own
        // functions forward with.
        const std::byte* JumpTarget(const std::byte* a, bool a_call)
        {
            if (!Readable(a, 16)) {
                return nullptr;
            }
            const auto u8 = [&](int i) { return static_cast<std::uint8_t>(a[i]); };
            const auto i32 = [&](int i) { std::int32_t v; std::memcpy(&v, a + i, 4); return v; };
            const auto u64 = [&](const void* p) { std::uint64_t v = 0; if (Readable(p, 8)) std::memcpy(&v, p, 8); return reinterpret_cast<const std::byte*>(v); };
            if (u8(0) == 0xE9 || (a_call && u8(0) == 0xE8)) return a + 5 + i32(1);                               // jmp/call rel32
            if (u8(0) == 0xEB) return a + 2 + static_cast<std::int8_t>(u8(1));                                    // jmp rel8
            if (u8(0) == 0xFF && u8(1) == 0x25) return u64(a + 6 + i32(2));                                       // jmp [rip+x]
            if (u8(0) == 0x48 && u8(1) == 0xFF && u8(2) == 0x25) return u64(a + 7 + i32(3));                      // rex jmp [rip+x]
            if (u8(0) == 0x48 && u8(1) == 0xB8 && u8(10) == 0xFF && u8(11) == 0xE0) return u64(a + 2);            // mov rax; jmp rax
            if (u8(0) == 0x49 && u8(1) == 0xBB && u8(10) == 0x41 && u8(11) == 0xFF && u8(12) == 0xE3) return u64(a + 2);  // mov r11; jmp r11
            if (u8(0) == 0x68 && u8(5) == 0xC7 && u8(6) == 0x44 && u8(7) == 0x24 && u8(8) == 0x04 && u8(13) == 0xC3) {  // push lo; mov [rsp+4], hi; ret
                const auto lo = static_cast<std::uint32_t>(i32(1));
                const auto hi = static_cast<std::uint32_t>(i32(9));
                return reinterpret_cast<const std::byte*>((static_cast<std::uint64_t>(hi) << 32) | lo);
            }
            return nullptr;
        }

        // The DLLs a call passes through from here, by following jumps (to where real code starts), in order.
        std::vector<HMODULE> Follow(const void* a_start, bool a_call)
        {
            std::vector<HMODULE> through;
            auto                 at = static_cast<const std::byte*>(a_start);
            for (int hop = 0; at && hop < 12; ++hop) {
                if (const auto module = ModuleAt(at); module && (through.empty() || through.back() != module)) {
                    through.push_back(module);
                }
                at = JumpTarget(at, a_call && hop == 0);
            }
            return through;
        }

        bool IsWindows(HMODULE a_module)
        {
            static const auto windows = [] {
                wchar_t folder[MAX_PATH]{};
                GetWindowsDirectoryW(folder, MAX_PATH);
                return std::filesystem::path(folder).wstring();
            }();
            const auto path = PathOf(a_module);
            return path.size() > windows.size() && _wcsnicmp(path.c_str(), windows.c_str(), windows.size()) == 0;
        }

        HMODULE Self()
        {
            static const auto self = ModuleAt(reinterpret_cast<const void*>(&Self));
            return self;
        }

        // Others on the way: not NAM, not the game, not Windows, not the function's own DLL.
        std::vector<std::string> Others(const std::vector<HMODULE>& a_through, HMODULE a_home)
        {
            std::vector<std::string> names;
            const auto               game = GetModuleHandleW(nullptr);
            for (const auto module : a_through) {
                if (module != Self() && module != game && module != a_home && !IsWindows(module)) {
                    names.push_back(NameOf(module));
                }
            }
            return names;
        }

        std::string Join(const std::vector<std::string>& a_items, std::string_view a_with = ", ")
        {
            std::string out;
            for (const auto& item : a_items) {
                if (!out.empty()) out += a_with;
                out += item;
            }
            return out;
        }

        std::string VersionOf(const std::wstring& a_path)
        {
            DWORD      ignored = 0;
            const auto size = GetFileVersionInfoSizeW(a_path.c_str(), &ignored);
            if (size == 0) {
                return {};
            }
            std::vector<std::byte> data(size);
            VS_FIXEDFILEINFO*      info = nullptr;
            UINT                   length = 0;
            if (!GetFileVersionInfoW(a_path.c_str(), 0, size, data.data()) || !VerQueryValueW(data.data(), L"\\", reinterpret_cast<void**>(&info), &length) || !info) {
                return {};
            }
            return std::format("{}.{}.{}.{}", HIWORD(info->dwFileVersionMS), LOWORD(info->dwFileVersionMS), HIWORD(info->dwFileVersionLS), LOWORD(info->dwFileVersionLS));
        }

        // Whether NAM.log already has this text (an earlier run wrote the same list).
        bool LogHas(std::string_view a_text)
        {
            const auto logger = spdlog::default_logger();
            for (const auto& sink : logger ? logger->sinks() : std::vector<spdlog::sink_ptr>{}) {
                if (const auto file = std::dynamic_pointer_cast<NAM::Log::FileSink>(sink)) {
                    std::ifstream     in(file->File(), std::ios::binary);
                    const std::string text{ std::istreambuf_iterator<char>(in), {} };
                    return text.find(a_text) != std::string::npos;
                }
            }
            return false;
        }

        std::uint64_t Hash(std::string_view a_text)
        {
            std::uint64_t hash = 14695981039346656037ull;
            for (const auto c : a_text) {
                hash = (hash ^ static_cast<std::uint8_t>(c)) * 1099511628211ull;
            }
            return hash;
        }
    }

    void Watch(std::string_view a_name, Kind a_kind, const void* a_spot, const void* const* a_original)
    {
        Spots().push_back({ std::string(a_name), a_kind, a_spot, a_original });
    }

    void WriteDlls()
    {
        std::vector<HMODULE> modules(1024);
        DWORD                needed = 0;
        if (!EnumProcessModules(GetCurrentProcess(), modules.data(), static_cast<DWORD>(modules.size() * sizeof(HMODULE)), &needed)) {
            SKSE::log::warn("Couldn't list the game's DLLs (error {}).", GetLastError());
            return;
        }
        modules.resize(std::min<std::size_t>(modules.size(), needed / sizeof(HMODULE)));
        std::vector<std::string> dlls;
        for (const auto module : modules) {
            if (IsWindows(module) || module == GetModuleHandleW(nullptr)) {
                continue;
            }
            const auto path = PathOf(module);
            const auto version = VersionOf(path);
            dlls.push_back(NameOf(module) + (version.empty() ? "" : " " + version));
        }
        std::ranges::sort(dlls, [](const std::string& a, const std::string& b) { return _stricmp(a.c_str(), b.c_str()) < 0; });
        const auto all = Join(dlls);
        const auto id = std::format("(#{:010x})", Hash(all) & 0xFFFFFFFFFFull);
        if (LogHas(id)) {
            SKSE::log::info("DLLs in the game: {} {}, same as before.", dlls.size(), id);
            return;
        }
        SKSE::log::info("DLLs in the game: {} {}:", dlls.size(), id);
        for (std::size_t i = 0; i < dlls.size(); i += 8) {
            const std::vector<std::string> chunk(dlls.begin() + static_cast<std::ptrdiff_t>(i), dlls.begin() + static_cast<std::ptrdiff_t>(std::min(i + 8, dlls.size())));
            SKSE::log::info("  {}", Join(chunk));
        }
    }

    void Check(std::string_view a_when)
    {
        // Called from the game's thread and NAM's checking thread: one check at a time.
        static std::mutex  lock;
        std::scoped_lock   held(lock);
        static std::string last;
        std::vector<std::string> lines;
        for (const auto& spot : Spots()) {
            // What runs at the spot now: past NAM's hook means a DLL hooked it after NAM (it runs first).
            const void* now = spot.spot;
            if (spot.kind == Kind::kPointer) {
                now = Readable(spot.spot, 8) ? *static_cast<const void* const*>(spot.spot) : nullptr;
            }
            const auto first = Follow(now, spot.kind == Kind::kCall);
            const auto home = spot.kind == Kind::kFunctionStart ? ModuleAt(spot.spot) : GetModuleHandleW(nullptr);
            const auto after = Others(first, home);
            const bool reachesNam = std::ranges::find(first, Self()) != first.end();
            // What NAM's hook calls on: past it, a DLL that hooked the spot before NAM (it runs after).
            const auto before = Others(Follow(*spot.original, false), home);
            if (!reachesNam) {
                lines.push_back(std::format("  {}: NAM's hook doesn't run: {} took the spot over{}.", spot.name,
                    after.empty() ? std::string("something") : Join(after), before.empty() ? "" : ", before NAM also " + Join(before)));
            } else if (!after.empty() || !before.empty()) {
                lines.push_back(std::format("  {}: also hooked by {}{}{}.", spot.name, Join(after), after.empty() || before.empty() ? "" : " (runs before NAM's) and ",
                    before.empty() ? (after.empty() ? "" : " (runs before NAM's)") : Join(before) + " (runs after NAM's)"));
            }
        }
        auto text = Join(lines, "\n");
        if (text == last) {
            return;
        }
        last = text;
        if (lines.empty()) {
            SKSE::log::info("Hooks ({}): no other DLL hooks the {} spots NAM hooks.", a_when, Spots().size());
            return;
        }
        SKSE::log::info("Hooks ({}): other DLLs on the spots NAM hooks:", a_when);
        for (const auto& line : lines) {
            SKSE::log::info("{}", line);
        }
    }
}
