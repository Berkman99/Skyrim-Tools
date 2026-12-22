#pragma once

namespace NAM::Looks
{
    /// One picked NPC: the values of the record that goes with its new face, as NAM's Save wrote them. Values the
    /// list leaves out keep what the NPC has.
    struct Look
    {
        RE::TESNPC*                   npc = nullptr;
        bool                          setHeadParts = false;
        std::vector<RE::BGSHeadPart*> headParts;
        RE::TESObjectARMO*            skin = nullptr;
        bool                          raceSkin = false;  // "none": no body of its own, so the race's
        bool                          usesOwnSkin = false;  // a picked face without a body skin: your skin, never another mod's body for the NPC
        std::vector<RE::TESRace*>     bodyRaces;         // a copied face's own race (and its armor race): the body's pieces for it fit the NPC too
        bool plannedBody = true;  // the body Save planned (for NAM.log): not when its race's mod was turned on or off since
        RE::BGSColorForm*             hairColor = nullptr;
        RE::BGSTextureSet*            headTexture = nullptr;
        RE::TESRace*                  race = nullptr;
        RE::BGSVoiceType*             voice = nullptr;
        RE::BGSVoiceType*             speaksAs = nullptr;  // the voice its lines play in; its record keeps its own
        std::optional<float>          height;
        std::optional<float>          weight;
        std::optional<bool>           female;
        std::optional<RE::Color>      bodyTint;
        std::optional<std::string>    name;  // as the game stores names (Windows-1252)
        bool                          renamed = false;  // the name is one you gave it in NAM

        /// The pick makes the NPC the other sex (decided when the list is read, before any value is applied).
        bool sexChanged = false;

        /// The face mesh NAM serves for it (game path, e.g. meshes\...\facegeom\skyrim.esm\0001bdb4.nif); empty when none.
        std::string faceMesh;

        /// RaceMenu overlays painted with the picked face (a Recast face's own): slot, texture, tint (ARGB) and alpha.
        struct Overlay
        {
            std::string                 node;
            std::string                 texture;
            std::optional<std::int32_t> tint;
            float                       alpha = 1.0f;
        };
        std::vector<Overlay> paintOverlays;

        /// The shapes that face mesh is made of (hair, brows, eyes, the head...), as Save read them; empty when unknown.
        std::vector<std::string> faceShapes;
    };

    /// The [[looks]] of the picks list, for NPCs that are in the game.
    std::vector<Look> Load(const toml::table& a_list);

    /// Gives the NPC its picked look; true when any of it was different (it needs drawing again).
    /// a_first: the first time, right after the game has loaded its plugins.
    bool Apply(const Look& a_look, bool a_first = false);

    /// The picked values the NPC's record doesn't have now (something changed them after NAM gave them), as
    /// "height 1.00 (NAM gives 1.03)"; empty when it has them all.
    std::vector<std::string> Changed(const Look& a_look);

    /// The body piece a piece NAM made to fit an NPC's race was copied from (itself for any other).
    const RE::TESForm* OriginalOf(const RE::TESForm* a_piece);
}
