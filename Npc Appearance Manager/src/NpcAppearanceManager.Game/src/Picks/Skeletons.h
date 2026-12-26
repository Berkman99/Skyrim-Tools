#pragma once

#include "Picks/Looks.h"

namespace NAM::Skeletons
{
    /// Every kid of a race has the race's skeleton in game, and all kids' mods change the same few races: the last one's
    /// would go to kids with another mod's face too. A picked kid gets the one its face was made with, and nobody else does.
    /// Hooks where the game asks which model something is made from; installed when the plugin loads.
    void Install();

    /// The NPCs with a skeleton of their own (called once their looks are given).
    void Set(const std::vector<Looks::Look>& a_looks);
}
