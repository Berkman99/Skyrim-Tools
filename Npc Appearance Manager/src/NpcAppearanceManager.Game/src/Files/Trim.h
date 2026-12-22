#pragma once

/// Recast's and SkyPatcher's files without what NAM gives NPCs, so those mods leave it to NAM. Done in game, as the game
/// part gives those mods their files, on whatever their mods hold then (added or updated after NAM's Save included).
namespace NAM::Files::Trim
{
    /// What NAM gives an NPC that a mod's entries give too.
    enum Gives : std::uint8_t
    {
        kNone = 0,
        kLook = 1 << 0,    // a face (with its head parts, skin, race, hair colour, weight, sex, overlays)
        kHeight = 1 << 1,  // its height, with the face
        kVoice = 1 << 2,   // a voice, with the face
        kName = 1 << 3,    // a name you gave it
    };

    /// What NAM gives each NPC, by form ID.
    using GivesMap = std::unordered_map<RE::FormID, std::uint8_t>;

    /// An overlay a Recast entry left out paints on an NPC: its slot and texture.
    struct Overlay
    {
        RE::FormID  npc = 0;
        std::string node;
        std::string texture;
    };

    /// For NAM.log: what was left out for each NPC, and why.
    using Notes = std::vector<std::pair<RE::FormID, std::string>>;

    /// A Recast patch file without what NAM gives; nullopt when it has nothing NAM gives. The overlays the left-out
    /// entries paint are added to a_overlays, and what's left out for each NPC to a_notes.
    std::optional<std::string> Recast(const std::string& a_text, const GivesMap& a_gives, std::vector<Overlay>& a_overlays, Notes& a_notes);

    /// A SkyPatcher NPC file without what NAM gives; nullopt when it has nothing NAM gives. What's left out for each NPC
    /// goes in a_notes.
    std::optional<std::string> SkyPatcher(const std::string& a_text, const GivesMap& a_gives, Notes& a_notes);
}
