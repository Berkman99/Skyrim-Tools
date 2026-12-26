#pragma once

namespace NAM::Files::Redirect
{
    /// Hooks where the game asks Windows for a file, so the face files of picked NPCs come straight from the mods
    /// they were picked from, and adds those files to the game's list of loose files so it asks for them at all.
    void Install();

    /// The [[files]] of the picks list: each maps a game path (Data-relative, e.g.
    /// meshes\...\facegeom\skyrim.esm\0001327e.nif) to a loose file in a mod's folder, or a file inside its archive.
    void Load(const toml::table& a_list);

    /// Stops serving a listed file (an NPC left as the game has it), and why.
    void Drop(std::string_view a_gamePath, std::string_view a_why);

    /// Why the game can't open a file (Data-relative): no mod or archive has it, or NAM lists it and doesn't serve it.
    /// Empty when it can. Reads the disk: only for a crash.
    std::string WhyNotThere(std::string_view a_gamePath);

    /// Starts serving the listed files, once the looks that use them are checked.
    void Start();

    /// A listed game path whose file wasn't found (its mod was removed, or renamed and not found by its Nexus ID).
    bool IsMissing(std::string_view a_gamePath);

    /// A [[files]] or [[looks]] entry to use: any but a face next in line ("choice") whose mod isn't the one chosen for
    /// its NPC, the highest mod that's on in the profile being played (the NPC's original, "", when none is).
    bool IsChosen(const toml::table& a_entry);

    /// For NAM.log: which face a next-in-line entry's NPC gets ("the face from X", "its original face").
    std::string ChosenFor(const toml::table& a_entry);

    /// Whether the picks list gives the game this file in this game: all others are the mod list's. A file left out of it (a
    /// next-in-line face's, or one the mod list has) isn't.
    bool Gives(std::string_view a_gamePath);

    /// For NAM.log: what NAM does with a listed file and why ("served from ...", "missing: ...").
    std::string Outcome(std::string_view a_gamePath);

    /// Where NAM serves a listed file from: the loose file, or "archive|path inside it"; empty when it isn't listed.
    std::wstring ServedFrom(std::string_view a_gamePath);

    /// The mod a served mesh that NAM changed is from (it's served from NAM's own folder); empty for any other file.
    std::string ServedFromMod(std::string_view a_gamePath);

    /// The game has opened this listed file from NAM since it started (it asks for a face file the first time it loads it).
    bool WasServed(std::string_view a_gamePath);
}
