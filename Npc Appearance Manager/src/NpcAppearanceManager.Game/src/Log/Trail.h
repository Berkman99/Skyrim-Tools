#pragma once

namespace NAM::Trail
{
    /// The steps NAM's game part takes (each hook call, with its file), kept in a small file Windows writes out even when
    /// the game dies on the spot (a crash no crash logger can catch). When the last run didn't end normally, its last
    /// steps go into NAM.log first. Call once, after NAM.log is open and before the hooks.
    void Start(const std::filesystem::path& a_folder);

    /// The game crashed: no step is kept from here on (what other programs do about the crash would push out what led to it).
    void Stop();

    /// NAM.log has the crash: the next start has nothing left to report about this run.
    void Reported();

    /// The face files, meshes and textures a thread asked for last, newest first, as game paths (lower case).
    std::vector<std::string> LastFiles(std::uint32_t a_thread, std::size_t a_most);

    /// One step: what runs (e.g. "CreateFileW"), and its detail (a file path). Cheap: called on every file the game opens.
    void Note(std::string_view a_what, std::string_view a_detail = {});
    void Note(std::string_view a_what, const wchar_t* a_detail);
    inline void Note(std::string_view a_what, const char* a_detail) { Note(a_what, a_detail ? std::string_view(a_detail) : std::string_view{}); }
}
