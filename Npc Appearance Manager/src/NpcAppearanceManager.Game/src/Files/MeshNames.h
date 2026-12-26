#pragma once

#include <optional>
#include <string>
#include <utility>
#include <vector>

namespace NAM::Files::MeshNames
{
    /// The files a mesh names -> the names it gets instead, each a path under Data (the first in lower case).
    using Names = std::vector<std::pair<std::string, std::string>>;

    /// A mesh as the game gets it when some of the files it names (textures, physics and body shape files) have a name
    /// only the picked NPCs' meshes ask for. Everything else stays byte for byte. nullopt for a mesh that isn't Skyrim's.
    std::optional<std::vector<char>> Rename(const std::vector<char>& a_mesh, const Names& a_names);
}
