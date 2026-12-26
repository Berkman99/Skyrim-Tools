#include "PCH.h"

#include "Files/Redirect.h"
#include "Log/Crash.h"
#include "Log/FileSink.h"
#include "Log/Record.h"
#include "Log/Trail.h"
#include "Picks/KidBodies.h"
#include "Picks/List.h"
#include "Picks/Picks.h"
#include "Picks/Skeletons.h"
#include "Picks/Voices.h"

namespace
{
    // NAM.log next to the picks list, in NAM's saved-files folder, where NAM writes its own log (so it follows when that folder
    // moves). Without NAM's folder (NAM never ran), NpcAppearanceManager.log next to SKSE's own logs.
    std::optional<std::filesystem::path> LogFile()
    {
        std::error_code ec;
        if (std::filesystem::is_directory(NAM::SavedFolder(), ec)) {
            return NAM::SavedFolder() / "NAM.log";
        }
        const auto folder = SKSE::log::log_directory();
        return folder ? std::optional(*folder / std::format("{}.log", NAM::kName)) : std::nullopt;
    }

    void StartLog(const SKSE::LoadInterface* a_skse)
    {
        const auto file = LogFile();
        if (!file) {
            return;
        }
        std::string trimFailed;
        try {
            NAM::Log::Trim(*file);
        } catch (const std::exception& e) {
            trimFailed = e.what();  // written once NAM.log is open
        } catch (...) {
            trimFailed = "unknown error";  // written once NAM.log is open
        }
        std::shared_ptr<NAM::Log::FileSink> sink;
        try {
            sink = std::make_shared<NAM::Log::FileSink>(*file);
        } catch (...) {
            return;  // expected: NAM.log can't be opened (another program holds it), so there's nowhere to write this
        }
        auto log = std::make_shared<spdlog::logger>("NAM", spdlog::sinks_init_list{ std::move(sink), NAM::Record::CaptureSink() });
        log->set_level(spdlog::level::info);
        log->flush_on(spdlog::level::info);
        spdlog::set_default_logger(std::move(log));
        spdlog::set_pattern("[%Y-%m-%d %H:%M:%S.%e] [game] %v");  // milliseconds: to compare with other mods' logs
        // Which Skyrim, SKSE and NAM, for bug reports.
        SKSE::log::info("==== Skyrim {} started · SKSE {} · NAM {}.{}.{} ====", REL::Module::get().version().string("."sv),
            REL::Version::unpack(a_skse->SKSEVersion()).string("."sv), NAM::kVersionMajor, NAM::kVersionMinor, NAM::kVersionPatch);
        if (!trimFailed.empty()) {
            SKSE::log::warn("Couldn't shorten NAM.log: {}", trimFailed);
        }
    }

    consteval SKSE::PluginVersionData VersionData()
    {
        SKSE::PluginVersionData data;
        data.PluginVersion(REL::Version{ NAM::kVersionMajor, NAM::kVersionMinor, NAM::kVersionPatch, 0 });
        data.PluginName(NAM::kName);
        data.AuthorName("Berkman99"sv);
        // Every game address comes from Address Library, so one file works on SE, AE and VR.
        data.UsesAddressLibrary();
        data.UsesNoStructs();
        return data;
    }
}

SKSE_PLUGIN_VERSION = VersionData();

// What SKSE for Skyrim SE 1.5.97 and VR reads instead of the version data above.
SKSE_EXPORT bool SKSEPlugin_Query(SKSE::QueryInterface*, SKSE::PluginInfo* a_info)
{
    a_info->infoVersion = SKSE::PluginInfo::kVersion;
    a_info->name = NAM::kName.data();
    a_info->version = REL::Version{ NAM::kVersionMajor, NAM::kVersionMinor, NAM::kVersionPatch, 0 }.pack();
    return true;
}

SKSEPluginLoad(const SKSE::LoadInterface* a_skse)
{
    SKSE::Init(a_skse);
    StartLog(a_skse);
    // The last steps of a run that crashed go into NAM.log now; this run's steps are kept from here on.
    if (const auto file = LogFile()) {
        NAM::Trail::Start(file->parent_path());
        NAM::Crash::Install(*file);
    }
    NAM::Picks::ListFolder();  // which list this modlist uses: everything below reads from it
    NAM::Record::Preload();

    // Each step says when it starts, so the last line before a crash names the step it happened in.
    SKSE::AllocTrampoline(1 << 6);
    SKSE::log::info("Hooking face file loading...");
    NAM::Files::Redirect::Install();
    SKSE::log::info("Hooking line sounds...");
    NAM::Voices::Install();
    SKSE::log::info("Hooking skeletons...");
    NAM::Skeletons::Install();
    SKSE::log::info("Hooking kids' bodies...");
    NAM::KidBodies::Install();
    SKSE::log::info("Reading the picks list...");
    NAM::Picks::Start();
    SKSE::log::info("Waiting for Skyrim to load its plugins.");
    return true;
}
