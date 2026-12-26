#pragma once

#include <RE/Skyrim.h>
#include <REL/Relocation.h>
#include <SKSE/SKSE.h>

#include <spdlog/sinks/basic_file_sink.h>
#include <toml++/toml.h>

#include <algorithm>
#include <atomic>
#include <filesystem>
#include <format>
#include <fstream>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

using namespace std::literals;

namespace NAM
{
    constexpr auto          kName = "NpcAppearanceManager"sv;
    // NAM's version, the same as its window's (see CMakeLists.txt).
    constexpr std::uint32_t kVersionMajor = NAM_VERSION_MAJOR;
    constexpr std::uint32_t kVersionMinor = NAM_VERSION_MINOR;
    constexpr std::uint32_t kVersionPatch = NAM_VERSION_PATCH;

    /// Where NAM keeps its saved files (the picks list and NAM.log): AppData\Local\Npc Appearance Manager, or the folder
    /// chosen in Settings, "Saved files" (the registry says which).
    const std::filesystem::path& SavedFolder();
}
