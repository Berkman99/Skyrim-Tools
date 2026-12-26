#include "PCH.h"

#include "Log/CrashCatch.h"

#include <detours/detours.h>

#include <atomic>
#include <format>

namespace NAM::CrashCatch
{
    namespace
    {
        std::wstring  g_log;
        void (*g_first)() = nullptr;
        void (*g_report)(const Caught&) = nullptr;

        Caught           g_caught;
        HANDLE           g_crashed = nullptr;   // set by the crashed thread: the report starts
        HANDLE           g_reported = nullptr;  // set once it's written
        std::atomic_bool g_busy = false;
        constexpr DWORD  kLongest = 20'000;  // ms the game is held for the report at most

        // Windows calls this for a crash nothing handled, before any crash logger's own handler (theirs is called by it, and
        // may end the game).
        decltype(&UnhandledExceptionFilter) g_unhandled = nullptr;

        LONG WINAPI OnUnhandled(EXCEPTION_POINTERS* a_info)
        {
            if (a_info && a_info->ExceptionRecord && a_info->ContextRecord) {
                if (!g_busy.exchange(true)) {
                    g_first();
                    g_caught.thread = GetCurrentThreadId();
                    g_caught.record = *a_info->ExceptionRecord;
                    g_caught.context = *a_info->ContextRecord;
                    SetEvent(g_crashed);
                }
                // Another thread crashing meanwhile waits too: its crash logger would end the game before the report is written.
                WaitForSingleObject(g_reported, kLongest);
            }
            return g_unhandled(a_info);
        }

        DWORD WINAPI Reporter(LPVOID)
        {
            WaitForSingleObject(g_crashed, INFINITE);
            Try([] { g_report(g_caught); });
            SetEvent(g_reported);
            return 0;
        }
    }

    bool Try(void (*a_part)(void*), void* a_with)
    {
        __try {
            a_part(a_with);
            return true;
        } __except (EXCEPTION_EXECUTE_HANDLER) {
            return false;
        }
    }

    void Walk(Caught& a_caught)
    {
        CONTEXT    walk = a_caught.context;
        const auto add = [&](DWORD64 a_value) {
            if (a_value > 0xFFFF && std::find(a_caught.values.begin(), a_caught.values.end(), a_value) == a_caught.values.end()) a_caught.values.push_back(a_value);
        };
        for (const auto value : { walk.Rcx, walk.Rdx, walk.R8, walk.R9, walk.Rax, walk.R10, walk.R11 }) add(value);
        for (int step = 0; step < 64 && walk.Rip; ++step) {
            for (const auto value : { walk.Rbx, walk.Rsi, walk.Rdi, walk.Rbp, walk.R12, walk.R13, walk.R14, walk.R15 }) add(value);
            Frame   frame{ walk.Rip };
            HMODULE module = nullptr;
            if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, reinterpret_cast<LPCWSTR>(walk.Rip), &module)) {
                wchar_t path[1024]{};
                GetModuleFileNameW(module, path, static_cast<DWORD>(std::size(path)) - 1);
                frame.base = reinterpret_cast<std::uintptr_t>(module);
                frame.module = path;
            }
            a_caught.frames.push_back(std::move(frame));
            DWORD64 base = 0;
            if (auto* entry = RtlLookupFunctionEntry(walk.Rip, &base, nullptr)) {
                void*   handlerData = nullptr;
                DWORD64 establisher = 0;
                RtlVirtualUnwind(UNW_FLAG_NHANDLER, base, walk.Rip, entry, &walk, &handlerData, &establisher, nullptr);
            } else if (step == 0) {
                // Code that keeps nothing on the stack, or a jump to nowhere: its caller is on top of the stack.
                walk.Rip = *reinterpret_cast<DWORD64*>(walk.Rsp);
                walk.Rsp += 8;
            } else {
                break;
            }
        }
    }

    void Line(const std::string& a_text)
    {
        SYSTEMTIME now;
        GetLocalTime(&now);
        const auto line = std::format("[{:04}-{:02}-{:02} {:02}:{:02}:{:02}.{:03}] [game] {}\r\n", now.wYear, now.wMonth, now.wDay, now.wHour, now.wMinute, now.wSecond,
            now.wMilliseconds, a_text);
        const auto file = CreateFileW(g_log.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) {
            return;
        }
        DWORD written = 0;
        WriteFile(file, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
        CloseHandle(file);
    }

    void Install(const std::filesystem::path& a_log, void (*a_first)(), void (*a_report)(const Caught&))
    {
        g_log = a_log.wstring();
        g_first = a_first;
        g_report = a_report;
        const auto kernel = GetModuleHandleW(L"kernelbase.dll");
        g_unhandled = kernel ? reinterpret_cast<decltype(g_unhandled)>(GetProcAddress(kernel, "UnhandledExceptionFilter")) : nullptr;
        if (!g_unhandled) {
            g_unhandled = UnhandledExceptionFilter;
        }
        g_crashed = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        g_reported = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        // Made now: a crashed game may not be able to start a thread. It sleeps until a crash.
        const auto thread = g_crashed && g_reported ? CreateThread(nullptr, 1 << 20, Reporter, nullptr, STACK_SIZE_PARAM_IS_A_RESERVATION, nullptr) : nullptr;
        if (!thread) {
            return;
        }
        CloseHandle(thread);
        DetourTransactionBegin();
        DetourUpdateThread(GetCurrentThread());
        DetourAttach(reinterpret_cast<PVOID*>(&g_unhandled), reinterpret_cast<PVOID>(&OnUnhandled));
        DetourTransactionCommit();
    }
}
