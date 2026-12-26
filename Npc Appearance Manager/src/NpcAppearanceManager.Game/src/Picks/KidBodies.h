#pragma once

#include "Picks/Looks.h"

namespace NAM::KidBodies
{
    /// Every kids' mod has a body of its own, and clothes cut to meet that body at the neck, wrists and ankles. A kid has the
    /// body its picked face was made for, but clothes are everyone's: RS Children puts its own in place of the game's for all
    /// kids, so a kid with another mod's face had gaps at the wrists and another body's skin showing. So as a kid puts on a
    /// piece whose skin doesn't meet its body, it's shown in the piece of the outfit its face was made for. What it carries
    /// stays. A piece that meets its body, or has no skin to compare, stays too.
    ///
    /// The game also lets clothes take the skin textures of the body worn under them, and RaceMenu changes the skin built into
    /// clothes to the kind of skin that body has. That's right only for clothes that meet the body: on others the skin sits
    /// elsewhere, and can be of a kind they can't be drawn with. The game keeps that failed drawing setup for every part laid
    /// out the same, so adults' bodies, hands and feet turned white too. So a kid's own skin goes on the skin of clothes that
    /// meet its body and are drawn with the same kind, and other clothes keep theirs.
    ///
    /// Hooks where the game puts on a worn piece; installed when the plugin loads.
    void Install();

    /// Keeps the skin textures of this body piece (NAM's own copy, no one else's) off clothes that don't meet it.
    void KeepToItself(RE::TESObjectARMA* a_piece);

    /// The kids with a picked face and the outfits they were made for (called once their looks are given).
    void Set(const std::vector<Looks::Look>& a_looks);
}
