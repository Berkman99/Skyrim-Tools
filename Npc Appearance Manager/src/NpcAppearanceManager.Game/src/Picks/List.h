#pragma once

namespace NAM::Picks
{
    /// The folder of the picks list this game uses: NAM's saved-files folder ("Default"), or the one of the picks profile
    /// chosen in NAM's Settings for the modlist that was started. Worked out once, at game start, and written to NAM.log.
    const std::filesystem::path& ListFolder();
}
