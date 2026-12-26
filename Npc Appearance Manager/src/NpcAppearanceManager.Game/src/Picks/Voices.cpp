#include "PCH.h"

#include "Picks/Voices.h"
#include "Log/Record.h"
#include "Log/Hooks.h"

#include "Log/Trail.h"

#include <detours/detours.h>
#include <mutex>

namespace NAM::Voices
{
    namespace
    {
        // Read once when the game has loaded its plugins; the hooks only read it afterwards.
        std::unordered_map<RE::TESNPC*, RE::BGSVoiceType*> g_speaksAs;

        // Whether the new voice has a recording of a line (by its path there), looked up once per game session.
        std::unordered_map<std::string, bool> g_hasRecording;
        std::mutex                            g_hasRecordingLock;

        // The game fills in each part of a line with its speaker; the part's sound path is made inside that, by a call
        // that gets the speaker's voice. Dynamic Dialogue Replacer hooks the same two places; both hooks run, in either
        // order. Any line whose sound is in the old voice's folder is handled the same, the game's or a dialogue mod's
        // (one that gives a line the recording of another line, say); a sound kept anywhere else plays as it is.
        using Populate = std::int64_t (*)(std::int64_t, RE::TESTopic*, RE::TESTopicInfo*, RE::Character*, RE::TESTopicInfo::TESResponse*);
        Populate                    g_populate = nullptr;
        thread_local RE::Character* t_speaker = nullptr;
        REL::Relocation<bool (*)(RE::TESTopicInfo::TESResponse*, char*, RE::BGSVoiceType*, RE::TESTopic*, RE::TESTopicInfo*)> g_construct;
        constexpr std::size_t       kPathSize = 0x104;

        // Lines a swapped NPC says that the new voice has no recording of (the sound file, for that NPC only): they play from
        // the old voice's own file, so the mouth moves as always, and the game makes the sound with no volume. Everyone with
        // the old voice shares that file, so it's silent only while the NPC itself is the one the game plays it for.
        std::unordered_map<const RE::TESNPC*, std::set<std::pair<std::uint32_t, std::uint32_t>>> g_silent;
        std::mutex                                                                              g_silentLock;

        // The swapped NPC the game is playing a line for right now, on this thread. The game does that in two places, both with
        // the speaker at hand: a line said in talk, and one a script or console command makes an NPC say. The last arguments
        // are only passed on, each as the whole slot it's in.
        thread_local const RE::TESNPC* t_playing = nullptr;
        using Slot = std::uint64_t;
        using PlayLine = float (*)(RE::TESObjectREFR*, Slot, Slot, Slot, Slot, Slot, Slot, Slot, Slot, Slot, Slot, Slot, Slot, Slot);
        using SayLine = Slot (*)(RE::TESObjectREFR*, Slot, Slot, Slot, Slot, Slot, Slot, Slot);
        PlayLine g_playLine = nullptr;
        SayLine  g_sayLine = nullptr;

        using GetByFile = void (*)(RE::BSAudioManager*, RE::BSSoundHandle&, const RE::BSResource::ID&, std::uint32_t, std::uint32_t);
        GetByFile g_getByFile = nullptr;

        // Lines already in NAM.log: each is listed once per game session.
        std::unordered_set<std::string> g_logged;
        std::mutex                      g_loggedLock;

        bool FirstTime(std::string_view a_what)
        {
            std::scoped_lock lock(g_loggedLock);
            return g_logged.emplace(a_what).second;
        }

        bool IsSeparator(char a_char) { return a_char == '\\' || a_char == '/'; }

        // A line's sound sits in a folder named after the voice: sound\voice\<plugin>\<voice>\<line>. The same line in
        // another voice is the same path with that voice's folder.
        std::optional<std::string> InVoice(std::string_view a_path, std::string_view a_from, std::string_view a_to)
        {
            for (std::size_t at = 0; at + a_from.size() + 2 <= a_path.size(); ++at) {
                if (IsSeparator(a_path[at]) && IsSeparator(a_path[at + a_from.size() + 1]) &&
                    _strnicmp(a_path.data() + at + 1, a_from.data(), a_from.size()) == 0) {
                    return std::format("{}{}{}", a_path.substr(0, at + 1), a_to, a_path.substr(at + a_from.size() + 1));
                }
            }
            return std::nullopt;
        }

        // "Data\Sound\Voice\...\x.wav" -> "sound\voice\...\x" (Data-relative, no extension), as the game's file loader takes it.
        std::string Base(std::string_view a_path)
        {
            std::string lower{ a_path };
            for (auto& c : lower) {
                c = c == '/' ? '\\' : static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
            }
            const auto from = lower.find("sound\\");
            if (from != std::string::npos) {
                lower.erase(0, from);
            }
            if (const auto dot = lower.find_last_of('.'); dot != std::string::npos && lower.find('\\', dot) == std::string::npos) {
                lower.erase(dot);
            }
            return lower;
        }

        // A recording through the game's own loader: loose files and every loaded archive.
        bool HasRecording(const std::string& a_base)
        {
            std::scoped_lock lock(g_hasRecordingLock);
            if (const auto it = g_hasRecording.find(a_base); it != g_hasRecording.end()) {
                return it->second;
            }
            const auto has = std::ranges::any_of(std::array{ ".fuz"sv, ".xwm"sv, ".wav"sv }, [&](std::string_view a_ext) {
                RE::BSResourceNiBinaryStream stream(a_base + std::string(a_ext));
                return stream.good();
            });
            return g_hasRecording[a_base] = has;
        }

        // The old voice's file of a line, made with no volume whenever this NPC says it.
        void Silence(const RE::TESNPC* a_npc, const std::string& a_base)
        {
            RE::BSResource::ID id;
            const auto         path = a_base + ".wav";
            id.GenerateFromPath(path.c_str());
            std::scoped_lock lock(g_silentLock);
            g_silent[a_npc].emplace(id.file, id.dir);
        }

        // Says who a line is played for until it's over (one line can be played inside another).
        struct Playing
        {
            explicit Playing(RE::TESObjectREFR* a_speaker) : before(t_playing)
            {
                auto* base = a_speaker ? a_speaker->GetBaseObject() : nullptr;
                auto* npc = base ? base->As<RE::TESNPC>() : nullptr;
                t_playing = npc && g_speaksAs.contains(npc) ? npc : nullptr;
            }
            ~Playing() { t_playing = before; }

            const RE::TESNPC* before;
        };

        float HookPlayLine(RE::TESObjectREFR* a_speaker, Slot a_2, Slot a_3, Slot a_4, Slot a_5, Slot a_6, Slot a_7, Slot a_8, Slot a_9, Slot a_10, Slot a_11, Slot a_12, Slot a_13, Slot a_14)
        {
            const Playing playing(a_speaker);
            return g_playLine(a_speaker, a_2, a_3, a_4, a_5, a_6, a_7, a_8, a_9, a_10, a_11, a_12, a_13, a_14);
        }

        Slot HookSayLine(RE::TESObjectREFR* a_speaker, Slot a_2, Slot a_3, Slot a_4, Slot a_5, Slot a_6, Slot a_7, Slot a_8)
        {
            const Playing playing(a_speaker);
            return g_sayLine(a_speaker, a_2, a_3, a_4, a_5, a_6, a_7, a_8);
        }

        // The game makes a sound from a file (a line's voice among them): a line silent for the NPC saying it gets no volume before it plays.
        void HookGetByFile(RE::BSAudioManager* a_manager, RE::BSSoundHandle& a_handle, const RE::BSResource::ID& a_file, std::uint32_t a_flags, std::uint32_t a_priority)
        {
            // The first sound says when it starts and ends, so a crash in it shows in NAM.log.
            static std::atomic_int calls = 0;
            const auto             call = ++calls;
            if (call == 1) {
                SKSE::log::info("Sound hook: first sound...");
            }
            Trail::Note("Sound starts");
            g_getByFile(a_manager, a_handle, a_file, a_flags, a_priority);
            Trail::Note("Sound made");
            if (call == 1) {
                SKSE::log::info("Sound hook: first sound done.");
            }
            if (!t_playing) {
                return;
            }
            {
                // Same file and folder; the extension is whichever the game found (.fuz, .xwm or .wav).
                std::scoped_lock lock(g_silentLock);
                const auto       it = g_silent.find(t_playing);
                if (it == g_silent.end() || !it->second.contains({ a_file.file, a_file.dir })) {
                    return;
                }
            }
            // The line itself is in NAM.log already (see HookConstruct).
            if (!a_handle.SetVolume(0.0f)) SKSE::log::warn("{:08X}: a line its new voice has no recording of couldn't be made silent.", t_playing->GetFormID());
        }

        std::int64_t HookPopulate(std::int64_t a_1, RE::TESTopic* a_topic, RE::TESTopicInfo* a_info, RE::Character* a_speaker, RE::TESTopicInfo::TESResponse* a_response)
        {
            static std::atomic_int calls = 0;
            const auto             call = ++calls;
            if (call == 1) {
                SKSE::log::info("Dialogue hook: first line...");
            }
            Trail::Note("Dialogue line starts");
            t_speaker = a_speaker;
            const auto result = g_populate(a_1, a_topic, a_info, a_speaker, a_response);
            t_speaker = nullptr;
            Trail::Note("Dialogue line done");
            if (call == 1) {
                SKSE::log::info("Dialogue hook: first line done.");
            }
            return result;
        }

        bool HookConstruct(RE::TESTopicInfo::TESResponse* a_response, char* a_path, RE::BGSVoiceType* a_voice, RE::TESTopic* a_topic, RE::TESTopicInfo* a_info)
        {
            if (!g_construct(a_response, a_path, a_voice, a_topic, a_info)) {
                return false;
            }
            auto*      npc = t_speaker ? t_speaker->GetActorBase() : nullptr;
            const auto it = npc ? g_speaksAs.find(npc) : g_speaksAs.end();
            if (it == g_speaksAs.end() || !a_voice || !a_path) {
                return true;
            }
            const Record::Scope    working(npc);
            const auto             info = a_info ? a_info->GetFormID() : 0;
            const std::string_view to = it->second->GetFormEditorID();
            const auto             moved = InVoice(a_path, a_voice->GetFormEditorID(), to);
            if (!moved || moved->size() >= kPathSize) {
                if (FirstTime(a_path)) SKSE::log::info("{:08X} says {:08X} with a sound outside the {} folder, left as it is: {}", npc->GetFormID(), info, a_voice->GetFormEditorID(), a_path);
                return true;
            }
            const auto newBase = Base(*moved);
            if (HasRecording(newBase)) {
                strcpy_s(a_path, kPathSize, moved->c_str());
                if (FirstTime(newBase)) SKSE::log::info("{:08X} says {:08X} in voice {}: {}", npc->GetFormID(), info, to, newBase);
            } else {
                Silence(npc, Base(a_path));
                if (FirstTime(newBase)) SKSE::log::info("{:08X} says {:08X} silently with its own mouth movements: the new voice has no recording ({}).", npc->GetFormID(), info, Base(a_path));
            }
            return true;
        }
    }

    void Install()
    {
        REL::Relocation<std::uintptr_t> populate{ RELOCATION_ID(34429, 35249) };
        auto&                           trampoline = SKSE::GetTrampoline();
        static const void* construct = nullptr;
        Hooks::Watch("the game's line sound path", Hooks::Kind::kCall, reinterpret_cast<const void*>(populate.address() + 0xDE), &construct);
        g_construct = trampoline.write_call<5>(populate.address() + 0xDE, HookConstruct);
        construct = reinterpret_cast<const void*>(g_construct.address());

        g_populate = reinterpret_cast<Populate>(populate.address());
        g_getByFile = reinterpret_cast<GetByFile>(REL::Relocation<std::uintptr_t>{ RELOCATION_ID(66402, 67664) }.address());
        Hooks::Watch("the game's dialogue line setup", Hooks::Kind::kFunctionStart, reinterpret_cast<const void*>(g_populate), reinterpret_cast<const void* const*>(&g_populate));
        Hooks::Watch("the game's sound file lookup", Hooks::Kind::kFunctionStart, reinterpret_cast<const void*>(g_getByFile), reinterpret_cast<const void* const*>(&g_getByFile));
        g_playLine = reinterpret_cast<PlayLine>(REL::Relocation<std::uintptr_t>{ RELOCATION_ID(36541, 37542) }.address());
        g_sayLine = reinterpret_cast<SayLine>(REL::Relocation<std::uintptr_t>{ RELOCATION_ID(36542, 37543) }.address());
        Hooks::Watch("the game's playing of a line", Hooks::Kind::kFunctionStart, reinterpret_cast<const void*>(g_playLine), reinterpret_cast<const void* const*>(&g_playLine));
        Hooks::Watch("the game's saying of a line for a script", Hooks::Kind::kFunctionStart, reinterpret_cast<const void*>(g_sayLine), reinterpret_cast<const void* const*>(&g_sayLine));
        DetourTransactionBegin();
        DetourUpdateThread(GetCurrentThread());
        DetourAttach(reinterpret_cast<PVOID*>(&g_populate), reinterpret_cast<PVOID>(&HookPopulate));
        DetourAttach(reinterpret_cast<PVOID*>(&g_getByFile), reinterpret_cast<PVOID>(&HookGetByFile));
        DetourAttach(reinterpret_cast<PVOID*>(&g_playLine), reinterpret_cast<PVOID>(&HookPlayLine));
        DetourAttach(reinterpret_cast<PVOID*>(&g_sayLine), reinterpret_cast<PVOID>(&HookSayLine));
        const auto result = DetourTransactionCommit();
        SKSE::log::info("Line sounds hooked (result {}).", result);
    }

    void Set(std::unordered_map<RE::TESNPC*, RE::BGSVoiceType*> a_speaksAs)
    {
        g_speaksAs = std::move(a_speaksAs);
        SKSE::log::info("Lines of {} NPCs who changed sex play in their new voice.", g_speaksAs.size());
    }
}
