#pragma once

namespace NAM::Hooks
{
    /// How NAM took over a spot: a jump at the start of a function, a call it rewrote, or a pointer it swapped.
    enum class Kind
    {
        kFunctionStart,
        kCall,
        kPointer,
    };

    /// A spot NAM hooks: where (before NAM hooks it), how, and where NAM's copy of what was there ends up (after hooking).
    /// Call before hooking.
    void Watch(std::string_view a_name, Kind a_kind, const void* a_spot, const void* const* a_original);

    /// Every DLL in the game with its version, in NAM.log (written again only when the list changed).
    void WriteDlls();

    /// Other DLLs that hooked the spots NAM hooks, before or after NAM, in NAM.log (written when it changed since the
    /// last check). Called once all SKSE plugins are in, when the game's plugins are loaded, when a save loads, and before
    /// each NPC's record, so a DLL that hooks in later is named before anything it could cause.
    void Check(std::string_view a_when);
}
