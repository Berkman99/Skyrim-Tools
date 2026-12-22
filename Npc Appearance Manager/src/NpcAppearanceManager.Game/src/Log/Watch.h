#pragma once

namespace NAM::Watch
{
    /// While one is alive on a thread, what that thread writes is NAM's own (giving a look): watchpoints ignore it.
    struct NamWrites
    {
        NamWrites();
        ~NamWrites();
    };

    /// A picked NPC's value something changed, and nothing named what (the change was only seen afterwards): NAM watches
    /// that value with one of the CPU's 4 watchpoints, this game start and the next ones until the next change is caught,
    /// and NAM.log then names the DLL (or the Papyrus script) that wrote it. a_change starts with what changed
    /// ("height 1.000 (NAM gives 1.030)").
    void Unnamed(RE::TESNPC* a_npc, std::string_view a_change);

    /// Arms the watchpoints on the values earlier game starts couldn't name, and on every thread running now (threads
    /// started later don't have them until this runs again: on each save load).
    void Arm();
}
