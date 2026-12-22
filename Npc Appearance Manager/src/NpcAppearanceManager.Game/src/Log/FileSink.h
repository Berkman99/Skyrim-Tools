#pragma once

#include <spdlog/sinks/base_sink.h>

namespace NAM::Log
{
    /// NAM.log past 1.5 MB: the oldest runs go, whole, so it's back under 0.7 MB.
    void Trim(const std::filesystem::path& a_file);

    /// How many times NAM.log got shorter since the game started (trimmed by the game or by NAM): what was read from it
    /// before may be gone.
    std::uint64_t Shrinks();

    /// NAM.log's file: lines are added at its end, and it's trimmed whenever it passes 1.5 MB (NAM adds to it too).
    class FileSink : public spdlog::sinks::base_sink<std::mutex>
    {
    public:
        explicit FileSink(std::filesystem::path a_file);
        const std::filesystem::path& File() const { return _file; }

    protected:
        void sink_it_(const spdlog::details::log_msg& a_msg) override;
        void flush_() override;

    private:
        std::filesystem::path                              _file;
        std::shared_ptr<spdlog::sinks::basic_file_sink_st> _out;
        int                                                _sinceCheck = 0;
        std::uintmax_t                                     _lastSize = 0;
    };
}
