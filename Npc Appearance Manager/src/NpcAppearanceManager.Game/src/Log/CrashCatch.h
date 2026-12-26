#pragma once

#include <Windows.h>

#include <cstdint>
#include <filesystem>
#include <string>
#include <vector>

/// Catches the moment the game crashes, whatever other crash loggers are installed, and gives the report time to be written
/// before the game goes. Nothing here runs until then: it costs the game nothing.
namespace NAM::CrashCatch
{
    /// One step of the call stack at the crash, from where it crashed out.
    struct Frame
    {
        std::uintptr_t at = 0;
        std::uintptr_t base = 0;  // of the DLL or exe it's in (0: in none)
        std::wstring   module;    // its file
    };

    /// The crash: where, on which thread, the call stack, and every value the crashed code was working with (the registers
    /// each step of the call stack still held: never leftovers of earlier work, which the stack is full of).
    struct Caught
    {
        DWORD                       thread = 0;
        EXCEPTION_RECORD            record{};
        CONTEXT                     context{};
        std::vector<Frame>          frames;
        std::vector<std::uintptr_t> values;
    };

    /// Fills the call stack and the values from the crash's registers.
    void Walk(Caught& a_caught);

    /// From now on, a_report runs when the game crashes, on a thread of its own, while the crashed one waits. a_first runs
    /// before anything else, on the crashed thread (it must not allocate).
    void Install(const std::filesystem::path& a_log, void (*a_first)(), void (*a_report)(const Caught&));

    /// Adds a line to NAM.log right away, past the logger (the crash may have happened inside it).
    void Line(const std::string& a_text);

    /// Runs a part of the report; false when that part crashed itself (the game's memory may be broken).
    bool Try(void (*a_part)(void*), void* a_with);

    template <class F>
    bool Try(F&& a_part)
    {
        return Try([](void* a_with) { (*static_cast<std::remove_reference_t<F>*>(a_with))(); }, &a_part);
    }
}
