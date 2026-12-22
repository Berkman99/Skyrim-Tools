#include "PCH.h"

#include "Log/Watch.h"

#include "Log/Record.h"

#include <Windows.h>
#include <TlHelp32.h>

namespace NAM::Watch
{
    namespace
    {
        thread_local int t_namWrites = 0;

        // What changes, by the words a change starts with, and where in the NPC's record it's kept.
        struct Field
        {
            std::string_view words;
            std::size_t      size;
            void* (*where)(RE::TESNPC*);
        };

        void* HeadField(RE::TESNPC* a_npc, bool a_hairColour)
        {
            auto* head = a_npc->headRelatedData;
            return !head ? nullptr : a_hairColour ? static_cast<void*>(&head->hairColor) : static_cast<void*>(&head->faceDetails);
        }

        constexpr Field kFields[] = {
            { "skin tone", 4, [](RE::TESNPC* n) -> void* { return &n->bodyTintColor; } },
            { "skin", 8, [](RE::TESNPC* n) -> void* { return &n->skin; } },
            { "height", 4, [](RE::TESNPC* n) -> void* { return &n->height; } },
            { "weight", 4, [](RE::TESNPC* n) -> void* { return &n->weight; } },
            { "voice", 8, [](RE::TESNPC* n) -> void* { return &n->voiceType; } },
            { "race", 8, [](RE::TESNPC* n) -> void* { return &n->race; } },
            { "name", 8, [](RE::TESNPC* n) -> void* { return &n->fullName; } },
            { "sex", 4, [](RE::TESNPC* n) -> void* { return &n->actorData.actorBaseFlags; } },
            { "hair colour", 8, [](RE::TESNPC* n) { return HeadField(n, true); } },
            { "face texture", 8, [](RE::TESNPC* n) { return HeadField(n, false); } },
            { "head parts", 8, [](RE::TESNPC* n) -> void* { return &n->headParts; } },
            { "drawn with the face", 8, [](RE::TESNPC* n) -> void* { return &n->faceNPC; } },
        };

        const Field* FieldOf(std::string_view a_change)
        {
            for (const auto& field : kFields) {
                if (a_change.starts_with(field.words)) {
                    return &field;
                }
            }
            return nullptr;
        }

        struct Slot
        {
            RE::FormID       npc = 0;
            std::string      name;
            const Field*     field = nullptr;
            std::uintptr_t   address = 0;
            std::atomic_bool caught = false;
        };
        Slot g_slots[4];

        // A watchpoint that went off, written down by the thread that wrote (in the exception handler), logged later.
        struct Hit
        {
            int                        slot = -1;
            std::vector<std::wstring>  through;  // DLLs on the writing thread's call stack, innermost first
            std::string                papyrus;  // the Papyrus scripts running a native function at that moment
        };
        std::mutex       g_hitsLock;
        std::vector<Hit> g_hits;

        std::filesystem::path ListFile() { return SavedFolder() / "Changes to name.txt"; }

        // "NPC form ID|what" lines: values whose changer earlier game starts couldn't name.
        std::vector<std::pair<RE::FormID, std::string>> ReadList()
        {
            std::vector<std::pair<RE::FormID, std::string>> list;
            std::ifstream                                   in(ListFile());
            for (std::string line; std::getline(in, line);) {
                const auto bar = line.find('|');
                if (bar == std::string::npos) continue;
                try {
                    list.emplace_back(static_cast<RE::FormID>(std::stoul(line.substr(0, bar), nullptr, 16)), line.substr(bar + 1));
                } catch (...) {
                    SKSE::log::warn("{}: line \"{}\" isn't one NAM writes: left out.", ListFile().filename().string(), line);
                }
            }
            return list;
        }

        void WriteList(const std::vector<std::pair<RE::FormID, std::string>>& a_list)
        {
            std::error_code ec;
            if (a_list.empty()) {
                std::filesystem::remove(ListFile(), ec);
                return;
            }
            std::ofstream out(ListFile(), std::ios::trunc);
            for (const auto& [npc, what] : a_list) {
                out << std::format("{:08X}|{}\n", npc, what);
            }
        }

        std::wstring ModulePath(const void* a_address)
        {
            HMODULE module = nullptr;
            if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, static_cast<LPCWSTR>(a_address), &module)) {
                return {};
            }
            wchar_t path[MAX_PATH]{};
            GetModuleFileNameW(module, path, MAX_PATH);
            return path;
        }

        bool IsWindows(const std::wstring& a_path)
        {
            static const std::wstring windows = [] {
                wchar_t folder[MAX_PATH]{};
                GetWindowsDirectoryW(folder, MAX_PATH);
                return std::wstring(folder);
            }();
            return a_path.size() > windows.size() && _wcsnicmp(a_path.c_str(), windows.c_str(), windows.size()) == 0;
        }

        std::string Narrow(const std::wstring& a_text)
        {
            const int   size = WideCharToMultiByte(CP_UTF8, 0, a_text.c_str(), -1, nullptr, 0, nullptr, nullptr);
            std::string out(size > 0 ? static_cast<std::size_t>(size - 1) : 0, '\0');
            if (size > 1) WideCharToMultiByte(CP_UTF8, 0, a_text.c_str(), -1, out.data(), size, nullptr, nullptr);
            return out;
        }

        // The Papyrus native functions running now, with the script that called each (no lock: read as is, guarded).
        void PapyrusNow(char* a_out, std::size_t a_size)
        {
            a_out[0] = '\0';
            __try {
                auto* vm = RE::BSScript::Internal::VirtualMachine::GetSingleton();
                if (!vm) return;
                std::size_t used = 0;
                for (auto& entry : vm->allRunningStacks) {
                    const auto* stack = entry.second.get();
                    if (!stack || stack->state != RE::BSScript::Stack::State::kRunning || !stack->top) continue;
                    const auto* top = stack->top;
                    const auto* function = top->owningFunction.get();
                    if (!function || !function->GetIsNative()) continue;
                    const auto* caller = top->previousFrame ? top->previousFrame->owningFunction.get() : nullptr;
                    const int   wrote = snprintf(a_out + used, a_size - used, "%s%s.%s called by %s.%s", used ? "; " : "",
                          function->GetObjectTypeName().c_str(), function->GetName().c_str(),
                          caller ? caller->GetObjectTypeName().c_str() : "?", caller ? caller->GetName().c_str() : "?");
                    if (wrote <= 0 || static_cast<std::size_t>(wrote) >= a_size - used) break;
                    used += static_cast<std::size_t>(wrote);
                }
            } __except (EXCEPTION_EXECUTE_HANDLER) {
                // expected: the scripts' list changed while it was read; what was read is kept
            }
        }

        void LogHits();

        LONG CALLBACK OnException(EXCEPTION_POINTERS* a_info)
        {
            if (a_info->ExceptionRecord->ExceptionCode != EXCEPTION_SINGLE_STEP) {
                return EXCEPTION_CONTINUE_SEARCH;
            }
            auto*     context = a_info->ContextRecord;
            const int slot = context->Dr6 & 1 ? 0 : context->Dr6 & 2 ? 1 : context->Dr6 & 4 ? 2 : context->Dr6 & 8 ? 3 : -1;
            if (slot < 0 || g_slots[slot].address == 0) {
                return EXCEPTION_CONTINUE_SEARCH;
            }
            context->Dr6 = 0;
            if (t_namWrites > 0 || g_slots[slot].caught.exchange(true)) {
                return EXCEPTION_CONTINUE_EXECUTION;
            }
            Hit hit{ slot };
            // The call stack at the write, from the writing instruction out.
            CONTEXT walk = *context;
            for (int frame = 0; frame < 48 && walk.Rip; ++frame) {
                const auto path = ModulePath(reinterpret_cast<const void*>(walk.Rip));
                if (!path.empty() && !IsWindows(path) && (hit.through.empty() || hit.through.back() != path)) {
                    hit.through.push_back(path);
                }
                DWORD64 base = 0;
                auto*   entry = RtlLookupFunctionEntry(walk.Rip, &base, nullptr);
                if (entry) {
                    void*   handlerData = nullptr;
                    DWORD64 establisher = 0;
                    RtlVirtualUnwind(UNW_FLAG_NHANDLER, base, walk.Rip, entry, &walk, &handlerData, &establisher, nullptr);
                } else {
                    walk.Rip = *reinterpret_cast<DWORD64*>(walk.Rsp);
                    walk.Rsp += 8;
                }
            }
            char papyrus[1024];
            PapyrusNow(papyrus, sizeof(papyrus));
            hit.papyrus = papyrus;
            {
                std::scoped_lock held(g_hitsLock);
                g_hits.push_back(std::move(hit));
            }
            if (auto* tasks = SKSE::GetTaskInterface()) {
                tasks->AddTask([] { LogHits(); });
            }
            return EXCEPTION_CONTINUE_EXECUTION;
        }

        // Sets the 4 watchpoints on every thread but the one doing it. Threads are paused one at a time, and nothing is
        // allocated while one is paused (it may hold the heap's lock).
        void SetOnThreads(const DWORD64 (&a_addresses)[4], DWORD64 a_control)
        {
            struct Job
            {
                DWORD64 addresses[4];
                DWORD64 control;
            } job{ { a_addresses[0], a_addresses[1], a_addresses[2], a_addresses[3] }, a_control };
            const auto run = [](LPVOID a_job) -> DWORD {
                const auto& job = *static_cast<Job*>(a_job);
                const auto  snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
                if (snapshot == INVALID_HANDLE_VALUE) return 1;
                THREADENTRY32 entry{ sizeof(entry) };
                for (auto more = Thread32First(snapshot, &entry); more; more = Thread32Next(snapshot, &entry)) {
                    if (entry.th32OwnerProcessID != GetCurrentProcessId() || entry.th32ThreadID == GetCurrentThreadId()) continue;
                    const auto thread = OpenThread(THREAD_GET_CONTEXT | THREAD_SET_CONTEXT | THREAD_SUSPEND_RESUME, FALSE, entry.th32ThreadID);
                    if (!thread) continue;
                    if (SuspendThread(thread) != static_cast<DWORD>(-1)) {
                        CONTEXT context{};
                        context.ContextFlags = CONTEXT_DEBUG_REGISTERS;
                        if (GetThreadContext(thread, &context)) {
                            context.Dr0 = job.addresses[0];
                            context.Dr1 = job.addresses[1];
                            context.Dr2 = job.addresses[2];
                            context.Dr3 = job.addresses[3];
                            context.Dr7 = job.control;
                            SetThreadContext(thread, &context);
                        }
                        ResumeThread(thread);
                    }
                    CloseHandle(thread);
                }
                CloseHandle(snapshot);
                return 0;
            };
            // A thread of its own, so the thread asking gets them too.
            if (const auto worker = CreateThread(nullptr, 0, run, &job, 0, nullptr)) {
                WaitForSingleObject(worker, 10'000);
                CloseHandle(worker);
            }
        }

        void SetSlots()
        {
            DWORD64 addresses[4]{};
            DWORD64 control = 0;
            for (int i = 0; i < 4; ++i) {
                if (!g_slots[i].address || g_slots[i].caught) continue;
                addresses[i] = g_slots[i].address;
                const DWORD64 length = g_slots[i].field->size == 8 ? 0b10 : 0b11;  // 8 or 4 bytes
                control |= 1ull << (i * 2);                                       // on
                control |= (0b01ull | (length << 2)) << (16 + i * 4);              // on writes
            }
            SetOnThreads(addresses, control);
        }

        bool Watching(RE::FormID a_npc, std::string_view a_what)
        {
            for (const auto& slot : g_slots) {
                if (slot.address && slot.npc == a_npc && slot.field && slot.field->words == a_what) return true;
            }
            return false;
        }

        // Takes a free slot for the value (false when all 4 are taken).
        bool Take(RE::TESNPC* a_npc, const Field& a_field)
        {
            const auto address = reinterpret_cast<std::uintptr_t>(a_field.where(a_npc));
            if (!address || address % a_field.size != 0) return false;
            for (auto& slot : g_slots) {
                if (slot.address && !slot.caught) continue;
                slot.npc = a_npc->GetFormID();
                slot.name = a_npc->GetName();
                slot.field = &a_field;
                slot.address = address;
                slot.caught = false;
                return true;
            }
            return false;
        }

        void Install()
        {
            static std::once_flag once;
            std::call_once(once, [] { AddVectoredExceptionHandler(1, OnException); });
        }

        void LogHits()
        {
            std::vector<Hit> hits;
            {
                std::scoped_lock held(g_hitsLock);
                hits.swap(g_hits);
            }
            if (hits.empty()) return;
            auto list = ReadList();
            for (const auto& hit : hits) {
                auto& slot = g_slots[hit.slot];
                const Record::Scope about(RE::TESForm::LookupByID(slot.npc));  // waits with its record if not met yet
                // The first DLL on the call stack that isn't the game, SKSE or NAM is the one that wrote (or called the
                // game's code that did).
                std::string by;
                std::string chain;
                for (const auto& path : hit.through) {
                    const auto name = Narrow(std::filesystem::path(path).filename().wstring());
                    chain += (chain.empty() ? "" : " ← ") + name;
                    const auto lower = [&] { auto l = name; std::ranges::transform(l, l.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); }); return l; }();
                    if (by.empty() && lower != "skyrimse.exe" && lower != "skyrimvr.exe" && !lower.starts_with("skse64") && !lower.starts_with("sksevr") &&
                        lower != std::string(kName) + ".dll" && lower != "npcappearancemanager.dll") {
                        by = name;
                    }
                }
                const bool nam = chain.find("NpcAppearanceManager.dll") != std::string::npos;
                const auto who = !by.empty() ? by
                               : nam ? "NAM itself, outside of giving a look (a NAM bug)"
                               : !hit.papyrus.empty() ? "a Papyrus script: " + hit.papyrus
                                                       : "the game itself (no DLL or Papyrus script was running it)";
                SKSE::log::warn("Caught who changes {} ({:08X})'s {}: {}. Call stack: {}{}.", slot.name, slot.npc, slot.field->words, who, chain,
                    !by.empty() && !hit.papyrus.empty() ? ". Papyrus running then: " + hit.papyrus : "");
                std::erase_if(list, [&](const auto& item) { return item.first == slot.npc && item.second == slot.field->words; });
                slot.address = 0;
            }
            WriteList(list);
            SetSlots();
        }
    }

    NamWrites::NamWrites() { ++t_namWrites; }
    NamWrites::~NamWrites() { --t_namWrites; }

    void Unnamed(RE::TESNPC* a_npc, std::string_view a_change)
    {
        const auto* field = FieldOf(a_change);
        if (!a_npc || !field) return;
        auto list = ReadList();
        const auto id = a_npc->GetFormID();
        if (std::ranges::none_of(list, [&](const auto& item) { return item.first == id && item.second == field->words; })) {
            list.emplace_back(id, std::string(field->words));
            WriteList(list);
        }
        if (Watching(id, field->words)) return;
        Install();
        if (Take(a_npc, *field)) {
            SKSE::log::info("Watching {} ({:08X})'s {}: the next change names who makes it.", a_npc->GetName(), id, field->words);
            SetSlots();
        } else {
            SKSE::log::info("{} ({:08X})'s {} is watched from a later game start (all 4 watchpoints are in use).", a_npc->GetName(), id, field->words);
        }
    }

    void Arm()
    {
        const auto list = ReadList();
        if (list.empty()) return;
        Install();
        std::vector<std::string> watched;
        for (const auto& [id, what] : list) {
            auto* npc = RE::TESForm::LookupByID<RE::TESNPC>(id);
            const auto* field = npc ? FieldOf(what) : nullptr;
            if (!field) continue;
            if (Watching(id, field->words) || Take(npc, *field)) {
                watched.push_back(std::format("{} ({:08X})'s {}", npc->GetName(), id, field->words));
            }
        }
        SetSlots();
        if (!watched.empty()) {
            std::string text;
            for (const auto& item : watched) text += (text.empty() ? "" : ", ") + item;
            SKSE::log::info("Watching who changes {} ({} of {} still to name).", text, watched.size(), list.size());
        }
    }
}
