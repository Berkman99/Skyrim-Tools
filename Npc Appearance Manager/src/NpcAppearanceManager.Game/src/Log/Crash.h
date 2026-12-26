#pragma once

namespace NAM::Crash
{
    /// From now on, when the game crashes, NAM.log says so right away: which NPC the game was working on, and why it crashed
    /// when that can be proved from what it was working with and the files behind it. Call once NAM.log is open.
    void Install(const std::filesystem::path& a_log);
}
