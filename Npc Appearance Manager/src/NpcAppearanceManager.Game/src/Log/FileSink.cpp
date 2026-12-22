#include "PCH.h"

#include "Log/FileSink.h"

#include "Log/Record.h"



namespace NAM::Log
{
    // Past kMaxSize (1.5 MB) the oldest runs go, whole, down to kKeepSize (as NAM does): the log stays the size of
    // other SKSE logs, and the newest runs are always complete. A run starts with a "==== " line.
    void Trim(const std::filesystem::path& a_file)
    {
        constexpr std::uintmax_t kMaxSize = 1'500'000;
        constexpr std::size_t    kKeepSize = 700'000;
        std::error_code ec;
        const auto size = std::filesystem::file_size(a_file, ec);
        if (ec || size <= kMaxSize) {
            return;
        }
        std::string text;
        {
            std::ifstream in(a_file, std::ios::binary);
            text.assign(std::istreambuf_iterator<char>(in), {});
        }
        if (text.size() <= kKeepSize) {
            return;
        }
        auto start = text.size() - kKeepSize;
        const auto run = text.find("==== ", start);
        if (run != std::string::npos) {
            start = text.rfind('\n', run);
            start = start == std::string::npos ? 0 : start + 1;
        } else {
            start = text.find('\n', start);
            start = start == std::string::npos ? text.size() : start + 1;
        }
        std::ofstream out(a_file, std::ios::binary | std::ios::trunc);
        out.write(text.data() + start, static_cast<std::streamsize>(text.size() - start));
    }

    FileSink::FileSink(std::filesystem::path a_file) :
        _file(std::move(a_file)), _out(std::make_shared<spdlog::sinks::basic_file_sink_st>(_file.string(), false))
    {
        _out->set_pattern("%v");
    }

    namespace
    {
        std::atomic_uint64_t g_shrinks = 0;
    }

    std::uint64_t Shrinks() { return g_shrinks; }

    void FileSink::sink_it_(const spdlog::details::log_msg& a_msg)
    {
        // About an NPC not met yet: it waits in that NPC's record (written once it comes into view). Errors are NAM
        // failing, not an NPC's look: written now, a crash may follow.
        if (a_msg.level < spdlog::level::err && Record::Held()) {
            return;
        }
        spdlog::memory_buf_t line;
        formatter_->format(a_msg, line);
        // The line as formatted here, written as it is.
        spdlog::details::log_msg plain(a_msg.time, a_msg.source, a_msg.logger_name, a_msg.level,
            spdlog::string_view_t(line.data(), line.size() - (line.size() && line[line.size() - 1] == '\n' ? 1 : 0)));
        _out->log(plain);
        // Every 50 lines: past 1.5 MB (with what NAM wrote too), trimmed. Lines are added at the file's end, so the
        // next ones follow what's kept.
        if (++_sinceCheck >= 50) {
            _sinceCheck = 0;
            std::error_code ec;
            auto            size = std::filesystem::file_size(_file, ec);
            if (!ec && size < _lastSize) ++g_shrinks;  // NAM trimmed it
            if (size > 1'500'000 && !ec) {
                _out->flush();
                try {
                    Trim(_file);
                    ++g_shrinks;
                    size = std::filesystem::file_size(_file, ec);
                } catch (...) {
                    // expected: NAM.log is held by another program for a moment; tried again 50 lines later
                }
            }
            if (!ec) _lastSize = size;
        }
    }

    void FileSink::flush_() { _out->flush(); }
}
