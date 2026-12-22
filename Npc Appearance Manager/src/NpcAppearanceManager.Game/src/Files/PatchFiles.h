#pragma once

#include "Files/Trim.h"

/// Recast's and SkyPatcher's files, given to them without what NAM gives NPCs (the NPCs it gives a face, the names it
/// gives), so those mods leave it to NAM. Done as the game starts, on the files those mods hold then: a mod added or
/// updated after NAM's Save leaves picked NPCs alone too. A file that needs it is written to NAM's folder and read from
/// there; it is only rewritten when what it holds changes (Recast reads its files again at game start only then).
namespace NAM::Files::PatchFiles
{
    /// Steps in where Recast, SkyPatcher and the C runtime open files (once every SKSE plugin is loaded, before they read
    /// their files when the game's data is loaded). a_gives: what NAM gives each NPC, or null while that isn't known yet.
    void Install(const std::filesystem::path& a_folder, std::function<const Trim::GivesMap*()> a_gives);

    /// The overlays the Recast entries left out paint on the NPC (warpaint a save may still hold).
    std::vector<Trim::Overlay> LeftOutOverlays(RE::FormID a_npc);

    /// Keeps what was worked out for next time, and removes NAM's files no mod read this time (once those mods are done).
    void Finish();
}
