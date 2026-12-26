#pragma once

namespace NAM::Picks
{
    /// When the game has loaded its plugins, reads the picks list NAM's Save wrote and gives each picked NPC its new
    /// face. Plugins set NPCs' looks every time the game starts, so this runs every time too, and again after each
    /// save is loaded (a save can carry an NPC's old values), redrawing NPCs already in view.
    void Start();

    /// Whether the picks list gives this NPC anything (a look, or one NAM had to leave out).
    bool IsListed(const RE::TESNPC* a_npc);

    /// A head part as NAM.log names it: "hair 0Hair7 (from Mod.esp)".
    std::string Describe(const RE::BGSHeadPart* a_part);
}
