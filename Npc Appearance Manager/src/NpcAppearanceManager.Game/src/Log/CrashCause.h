#pragma once

#include <string>
#include <vector>

namespace NAM::CrashCause
{
    /// A file the game was loading when it crashed, or one the NPC's head is made of.
    struct File
    {
        std::string path;            // game path
        std::string what;            // "its face file"...
        std::string wrong;           // why the game can't load it (empty: it can)
        bool        own = false;     // one the head of the NPC being loaded is made of
        bool        face = false;    // that NPC's face file
        bool        opened = false;  // the crashed code had just asked for it (newest first in the list)
        bool        listed = false;  // NAM told the game it's there
    };

    /// Whether a file can have a part in the crash: the game loads many NPCs one after another, so the face file of another
    /// one, asked for just before, has none.
    inline bool Counts(const File& a_file, bool a_npcKnown)
    {
        if (a_file.own || !a_npcKnown) return true;
        std::string path = a_file.path;
        for (auto& c : path) c = c >= 'A' && c <= 'Z' ? static_cast<char>(c + 32) : c;
        return path.find("\\facegendata\\") == std::string::npos;
    }

    /// The files behind a crash on the game's stand-in for a mesh it couldn't load. Only a mesh gets a stand-in, so nothing
    /// else can be. First those the NPC's own head is made of: the one the crashed code had asked for, else the one NAM told
    /// the game is there, else any (its face file last, as without one the game makes the head from its parts). None of them
    /// wrong: the mesh asked for last. More than one: it's one of them.
    inline std::vector<const File*> Of(const std::vector<File>& a_files, bool a_npcKnown)
    {
        std::vector<const File*> own, other;
        for (const auto& file : a_files) {
            const bool mesh = file.path.ends_with(".nif") || file.path.ends_with(".NIF");
            if (mesh && !file.wrong.empty() && Counts(file, a_npcKnown)) (file.own ? own : other).push_back(&file);
        }
        if (own.empty()) {
            if (other.size() > 1) other.resize(1);
            return other;
        }
        for (const auto* file : own) {
            if (file->opened) return { file };
        }
        for (const auto* file : own) {
            if (file->listed) return { file };
        }
        if (own.size() > 1) std::erase_if(own, [](const auto* f) { return f->face; });
        return own;
    }
}
