#include "PCH.h"

#include "Log/Trail.h"

#include <Windows.h>

namespace NAM::Trail
{
    namespace
    {
        // The file: a header, then a ring of fixed-size steps (the oldest is overwritten). It's a view of the file in
        // memory: Windows writes it to disk itself, also after the game is ended by force.
        constexpr std::uint32_t kMagic = 0x4C49'4154;  // "TAIL"
        constexpr std::size_t   kStepSize = 256;
        constexpr std::size_t   kSteps = 2048;
        constexpr std::size_t   kShown = 40;  // steps of an unfinished run that go into NAM.log

        struct Header
        {
            std::uint32_t              magic;
            std::uint32_t              finished;  // 1: the run ended normally
            std::atomic<std::uint64_t> next;      // steps written so far
        };

        struct Step
        {
            std::uint64_t number;  // 1 + its place in the run (0: never written)
            char          text[kStepSize - sizeof(std::uint64_t)];
        };

        constexpr std::size_t kFileSize = 64 + kSteps * sizeof(Step);

        Header* g_header = nullptr;
        Step*   g_steps = nullptr;
        std::atomic_bool g_stopped = false;

        // The run ended normally (the game closed): the next start has nothing to report.
        struct OnExit
        {
            ~OnExit()
            {
                if (g_header) {
                    g_header->finished = 1;
                }
            }
        } g_onExit;

        // The last steps of the run before, when it didn't end normally.
        void ReportLastRun(const std::filesystem::path& a_file)
        {
            std::ifstream in(a_file, std::ios::binary);
            if (!in) {
                return;
            }
            std::vector<char> bytes((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
            if (bytes.size() < kFileSize) {
                return;
            }
            const auto* header = reinterpret_cast<const Header*>(bytes.data());
            if (header->magic != kMagic || header->finished == 1) {
                return;
            }
            const auto* steps = reinterpret_cast<const Step*>(bytes.data() + 64);
            std::vector<const Step*> written;
            for (std::size_t i = 0; i < kSteps; ++i) {
                if (steps[i].number != 0) {
                    written.push_back(&steps[i]);
                }
            }
            if (written.empty()) {
                return;
            }
            std::ranges::sort(written, {}, &Step::number);
            const auto from = written.size() > kShown ? written.size() - kShown : 0;
            SKSE::log::warn("The last Skyrim run didn't end normally. It was closed by force, or it crashed in a way Windows tells no program about. NAM's last {} steps in it:",
                written.size() - from);
            for (auto i = from; i < written.size(); ++i) {
                const auto& text = written[i]->text;
                SKSE::log::warn("  {}", std::string_view(text, strnlen(text, sizeof(text))));
            }
        }
    }

    void Start(const std::filesystem::path& a_folder)
    {
        const auto file = a_folder / "NAM last steps.bin";
        ReportLastRun(file);
        const auto handle = CreateFileW(file.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
            CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (handle == INVALID_HANDLE_VALUE) {
            return;
        }
        const auto mapping = CreateFileMappingW(handle, nullptr, PAGE_READWRITE, 0, static_cast<DWORD>(kFileSize), nullptr);
        CloseHandle(handle);  // the mapping keeps the file open
        if (!mapping) {
            return;
        }
        auto* view = static_cast<char*>(MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, kFileSize));
        CloseHandle(mapping);  // the view keeps the mapping
        if (!view) {
            return;
        }
        std::memset(view, 0, kFileSize);
        g_steps = reinterpret_cast<Step*>(view + 64);
        auto* header = reinterpret_cast<Header*>(view);
        header->magic = kMagic;
        header->finished = 0;
        g_header = header;
    }

    void Stop() { g_stopped = true; }

    void Reported()
    {
        if (g_header) {
            g_header->finished = 1;
        }
    }

    std::vector<std::string> LastFiles(std::uint32_t a_thread, std::size_t a_most)
    {
        std::vector<std::string> files;
        if (!g_header) {
            return files;
        }
        const auto thread = std::format("[thread {}]", a_thread);
        const auto last = g_header->next.load();
        for (std::uint64_t number = last; number > 0 && last - number < kSteps && files.size() < a_most; --number) {
            const auto& step = g_steps[(number - 1) % kSteps];
            if (step.number != number) continue;
            std::string text(step.text, strnlen(step.text, sizeof(step.text)));
            if (text.find(thread) == std::string::npos) continue;
            std::ranges::transform(text, text.begin(), [](unsigned char c) { return c == '/' ? '\\' : static_cast<char>(std::tolower(c)); });
            if (!text.ends_with(".nif") && !text.ends_with(".dds") && !text.ends_with(".tri")) continue;
            auto at = std::string::npos;
            for (const auto root : { "meshes\\"sv, "textures\\"sv }) {
                if (const auto found = text.find(root); found != std::string::npos && found > 0 && (text[found - 1] == '\\' || text[found - 1] == ' ')) at = std::min(at, found);
            }
            if (at == std::string::npos) continue;
            text = text.substr(at);
            if (std::ranges::find(files, text) == files.end()) files.push_back(std::move(text));
        }
        return files;
    }

    void Note(std::string_view a_what, std::string_view a_detail)
    {
        if (!g_header || g_stopped) {
            return;
        }
        const auto number = ++g_header->next;
        auto&      step = g_steps[(number - 1) % kSteps];
        step.number = 0;  // being written
        SYSTEMTIME now;
        GetLocalTime(&now);
        const auto written = std::format_to_n(step.text, sizeof(step.text) - 1, "{:02}:{:02}:{:02}.{:03} [thread {}] {} {}", now.wHour, now.wMinute,
            now.wSecond, now.wMilliseconds, GetCurrentThreadId(), a_what, a_detail);
        *written.out = '\0';
        step.number = number;
    }

    void Note(std::string_view a_what, const wchar_t* a_detail)
    {
        if (!g_header || g_stopped) {
            return;
        }
        char narrow[sizeof(Step::text)];
        std::size_t n = 0;
        for (; a_detail && *a_detail && n < sizeof(narrow) - 1; ++a_detail) {
            narrow[n++] = *a_detail < 128 ? static_cast<char>(*a_detail) : '?';
        }
        Note(a_what, std::string_view(narrow, n));
    }
}
