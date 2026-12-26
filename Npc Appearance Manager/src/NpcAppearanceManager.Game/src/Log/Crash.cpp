#include "PCH.h"

#include "Log/Crash.h"

#include "Files/Redirect.h"
#include "Log/Checks.h"
#include "Log/CrashCatch.h"
#include "Log/CrashCause.h"
#include "Log/Record.h"
#include "Log/Trail.h"
#include "Picks/Picks.h"

namespace NAM::Crash
{
    namespace
    {
        // Memory read without trusting it: after a crash, any pointer may be broken.
        bool Read(std::uintptr_t a_from, void* a_to, std::size_t a_size)
        {
            SIZE_T read = 0;
            return ReadProcessMemory(GetCurrentProcess(), reinterpret_cast<const void*>(a_from), a_to, a_size, &read) && read == a_size;
        }

        template <class T>
        T Read(std::uintptr_t a_from)
        {
            T value{};
            return Read(a_from, &value, sizeof(T)) ? value : T{};
        }

        // What a value points at, by the class the game's own code says it is: the class, those it's made from, and where the
        // whole object starts.
        struct Object
        {
            std::uintptr_t        at = 0;
            std::string           kind;
            std::set<std::string> kinds;
        };

        std::string ClassName(std::uintptr_t a_type)
        {
            char text[128]{};
            if (!Read(a_type + 16, text, sizeof(text) - 1)) return {};
            const std::string_view name{ text };
            const auto             end = name.find("@@");
            return (name.starts_with(".?AV") || name.starts_with(".?AU")) && end != std::string_view::npos ? std::string{ name.substr(4, end - 4) } : std::string{};
        }

        std::optional<Object> ObjectAt(std::uintptr_t a_value)
        {
            if (a_value % 8 != 0) return std::nullopt;
            const auto table = Read<std::uintptr_t>(a_value);
            if (table < 0x10000 || table % 8 != 0) return std::nullopt;
            const auto about = Read<std::uintptr_t>(table - 8);
            if (about < 0x10000) return std::nullopt;
            const auto locator = Read<std::array<std::uint32_t, 6>>(about);
            if (locator[0] != 1 || locator[5] == 0) return std::nullopt;
            const auto base = about - locator[5];
            Object     object{ a_value - locator[1], ClassName(base + locator[3]) };
            if (object.kind.empty()) return std::nullopt;
            const auto hierarchy = Read<std::array<std::uint32_t, 4>>(base + locator[4]);
            for (std::uint32_t i = 0; i < std::min(hierarchy[2], 64u); ++i) {
                const auto entry = Read<std::uint32_t>(base + hierarchy[3] + i * 4);
                object.kinds.insert(ClassName(base + Read<std::uint32_t>(base + entry)));
            }
            return object;
        }

        RE::TESNPC* NpcOf(const Object& a_object)
        {
            if (a_object.kinds.contains("TESNPC")) return reinterpret_cast<RE::TESNPC*>(a_object.at);
            if (a_object.kinds.contains("Actor")) return reinterpret_cast<RE::Actor*>(a_object.at)->GetActorBase();
            return nullptr;
        }

        // What the crashed code was working with.
        struct Working
        {
            std::vector<Object>      objects;
            std::vector<std::string> meshes;  // the 3D objects among them, by name
            RE::TESNPC*              npc = nullptr;
            bool                     head = false;     // it was making an NPC's head
            bool                     standIn = false;  // it was handed the game's stand-in for a mesh it couldn't load
        };

        void Look(const CrashCatch::Caught& a_caught, Working& a_working)
        {
            for (const auto value : a_caught.values) {
                if (auto object = ObjectAt(value); object && std::ranges::none_of(a_working.objects, [&](const auto& o) { return o.at == object->at; })) {
                    a_working.objects.push_back(std::move(*object));
                }
            }
            for (const auto& object : a_working.objects) {
                if (!a_working.npc) a_working.npc = NpcOf(object);
                if (object.kind == "QueuedHead" || object.kind.starts_with("BSFaceGen")) a_working.head = true;
                if (!object.kinds.contains("NiAVObject")) continue;
                char name[128]{};
                const auto text = Read<std::uintptr_t>(object.at + offsetof(RE::NiObjectNET, name));
                if (text && Read(text, name, sizeof(name) - 1) && *name) {
                    a_working.meshes.push_back(name);
                    if (_strnicmp(name, "marker_error", 12) == 0) a_working.standIn = true;
                }
            }
            // None directly: the NPC a piece of its work (a head being loaded, say) belongs to.
            for (const auto& object : a_working.objects) {
                if (a_working.npc) break;
                const auto fields = Read<std::array<std::uintptr_t, 24>>(object.at);
                for (const auto field : fields | std::views::drop(1)) {
                    if (const auto part = ObjectAt(field); part && !a_working.npc) a_working.npc = NpcOf(*part);
                }
            }
        }

        std::string FileName(const std::wstring& a_path)
        {
            std::string name;
            for (const auto c : std::filesystem::path(a_path).filename().wstring()) name += c < 128 ? static_cast<char>(c) : '?';
            return name;
        }

        bool IsWindows(const std::wstring& a_path)
        {
            wchar_t windows[MAX_PATH]{};
            const auto size = GetWindowsDirectoryW(windows, MAX_PATH);
            return size && _wcsnicmp(a_path.c_str(), windows, size) == 0;
        }

        std::string What(const EXCEPTION_RECORD& a_record)
        {
            switch (a_record.ExceptionCode) {
            case EXCEPTION_ACCESS_VIOLATION:
                return a_record.NumberParameters > 0 && a_record.ExceptionInformation[0] == 1 ? "it wrote to memory that isn't there"
                     : a_record.NumberParameters > 0 && a_record.ExceptionInformation[0] == 8 ? "it ran code that isn't there"
                                                                                              : "it read memory that isn't there";
            case EXCEPTION_STACK_OVERFLOW: return "it called itself without end";
            case EXCEPTION_ILLEGAL_INSTRUCTION: return "it ran something that isn't code";
            case EXCEPTION_INT_DIVIDE_BY_ZERO: return "it divided by zero";
            case 0xE06D7363: return "it hit an error of its own that nothing handled";
            default: return std::format("error {:08X}", a_record.ExceptionCode);
            }
        }

        std::string MeshPath(const char* a_model)
        {
            std::string path = a_model ? a_model : "";
            std::ranges::transform(path, path.begin(), [](unsigned char c) { return c == '/' ? '\\' : static_cast<char>(std::tolower(c)); });
            if (path.starts_with("data\\")) path = path.substr(5);
            return path.empty() || path.starts_with("meshes\\") ? path : "meshes\\" + path;
        }

        constexpr auto kFaceFile = "its face file";

        // The files an NPC's head is made of, and what each is of it.
        std::vector<std::pair<std::string, std::string>> HeadFiles(RE::TESNPC* a_npc)
        {
            std::vector<std::pair<std::string, std::string>> files;
            if (const auto* plugin = a_npc->GetFile(0)) {
                const auto id = a_npc->GetFormID() & (plugin->IsLight() ? 0xFFF : 0xFFFFFF);
                files.emplace_back(std::format("meshes\\actors\\character\\facegendata\\facegeom\\{}\\{:08x}.nif", plugin->GetFilename(), id), kFaceFile);
                files.emplace_back(std::format("textures\\actors\\character\\facegendata\\facetint\\{}\\{:08x}.dds", plugin->GetFilename(), id), "its face tint");
            }
            for (std::int8_t i = 0; a_npc->headParts && i < a_npc->numHeadParts; ++i) {
                if (auto* part = a_npc->headParts[i]) {
                    if (auto path = MeshPath(part->GetModel()); !path.empty()) files.emplace_back(std::move(path), "the mesh of its " + Picks::Describe(part));
                }
            }
            return files;
        }

        std::string Joined(const std::vector<std::string>& a_list, std::string_view a_between)
        {
            std::string text;
            for (const auto& item : a_list) text += (text.empty() ? "" : std::string(a_between)) + item;
            return text;
        }

        // Each part writes its lines as soon as it knows them, and one that fails leaves the others standing.
        void Report(const CrashCatch::Caught& a_crash)
        {
            static CrashCatch::Caught caught;
            caught = a_crash;
            CrashCatch::Try([] { CrashCatch::Walk(caught); });
            static std::string place;
            CrashCatch::Try([] {
                place = caught.frames.empty() || caught.frames[0].module.empty()
                          ? std::format("{:X}", caught.context.Rip)
                          : std::format("{}+{:X}", FileName(caught.frames[0].module), caught.frames[0].at - caught.frames[0].base);
            });
            CrashCatch::Line(std::format("Skyrim crashed: {} (at {}).", What(caught.record), place));

            static Working     working;
            static std::string who;
            CrashCatch::Try([] { Look(caught, working); });
            CrashCatch::Try([] {
                if (working.npc) {
                    who = working.npc->GetFormID() == 0x7 ? "the player" : std::format("{} ({})", working.npc->GetName(), Record::Key(working.npc));
                    CrashCatch::Line(std::format("  It was {} {}.", working.head ? "loading the head of" : "working on", who));
                }
            });

            // The files it was loading there, then those the NPC's head is made of: which can't be used, and why.
            static std::vector<std::string>      opened;
            static std::vector<CrashCause::File> files;
            CrashCatch::Try([] {
                opened = Trail::LastFiles(caught.thread, 6);
                std::vector<std::pair<std::string, std::string>> head;
                if (working.npc) CrashCatch::Try([&] { head = HeadFiles(working.npc); });
                const auto same = [](const std::string& a, const std::string& b) { return _stricmp(a.c_str(), b.c_str()) == 0; };
                for (const auto& path : opened) {
                    const auto it = std::ranges::find_if(head, [&](const auto& f) { return same(f.first, path); });
                    files.push_back({ .path = path, .what = it != head.end() ? it->second : "the file", .own = it != head.end(), .opened = true });
                }
                for (const auto& [path, what] : head) {
                    if (std::ranges::none_of(files, [&](const auto& f) { return same(f.path, path); })) files.push_back({ .path = path, .what = what, .own = true });
                }
                for (auto& file : files) {
                    file.face = file.what == kFaceFile;
                    file.listed = !Files::Redirect::ServedFrom(file.path).empty();
                    if (const auto why = Files::Redirect::WhyNotThere(file.path); !why.empty()) {
                        file.wrong = "isn't there: " + why;
                    } else if (const auto problem = Checks::Problem(file.path); !problem.empty()) {
                        file.wrong = "can't be used: " + problem;
                    }
                }
            });
            CrashCatch::Try([] {
                const auto said = [](const CrashCause::File& a_file) { return std::format("{} {} {}", a_file.what, a_file.path, a_file.wrong); };
                if (working.standIn) {
                    // Files that are missing but had no part in it aren't said: they'd read as causes.
                    std::vector<std::string> causes;
                    for (const auto* file : CrashCause::Of(files, working.npc != nullptr)) causes.push_back(said(*file));
                    CrashCatch::Line(std::format("  Cause: {}. The game puts its own error marker in place of a mesh it can't load, and it crashed on that marker.",
                        causes.empty()       ? "a mesh it couldn't load, which isn't one its head is made of or one it had just asked for"s
                        : causes.size() == 1 ? causes.front()
                                             : "one of these meshes: " + Joined(causes, "; ")));
                    return;
                }
                // Not on the marker: a missing file isn't what crashed it, a broken one it was reading may be.
                bool whole = true;
                for (const auto& file : files) {
                    if (!CrashCause::Counts(file, working.npc != nullptr)) continue;
                    if (file.wrong.starts_with("can't be used")) CrashCatch::Line("  Broken file: " + said(file) + ".");
                    whole = whole && file.wrong.empty();
                }
                if (working.npc && whole) CrashCatch::Line("  Every file its head is made of is there and whole.");
            });

            // Whose code it was in, and whether NAM had any part in it.
            CrashCatch::Try([] {
                std::vector<std::string> through;
                std::string              first;
                for (const auto& frame : caught.frames) {
                    if (frame.module.empty() || IsWindows(frame.module)) continue;
                    const auto name = FileName(frame.module);
                    if (first.empty()) first = name;
                    if (through.empty() || through.back() != name) through.push_back(name);
                }
                const bool nam = std::ranges::find(through, std::string(kName) + ".dll") != through.end();
                if (!first.empty()) {
                    CrashCatch::Line(std::format("  It crashed in {}{}{}.", _strnicmp(first.c_str(), "Skyrim", 6) == 0 ? "the game's own code" : first,
                        first == std::string(kName) + ".dll" ? ", which is NAM" : "", through.size() > 1 ? ", called through " + Joined(through, " <- ") : ""));
                }
                if (!nam && !(working.npc && Picks::IsListed(working.npc))) {
                    CrashCatch::Line("  NAM wasn't running then, and it gives nothing to what the game was working on.");
                }
                if (!working.meshes.empty()) CrashCatch::Line("  3D objects it was working with: " + Joined(working.meshes, ", ") + ".");
                if (!opened.empty()) CrashCatch::Line("  Files it had just asked for, newest first: " + Joined(opened, ", ") + ".");
            });
            Trail::Reported();
            // What NAM did for that NPC: through the logger, so last (the crash may hold its lock).
            CrashCatch::Try([] {
                if (working.npc) {
                    Record::Seen(working.npc);
                    Record::Write(working.npc, "when Skyrim crashed");
                }
            });
        }
    }

    void Install(const std::filesystem::path& a_log)
    {
        CrashCatch::Install(a_log, [] { Trail::Stop(); }, Report);
    }
}
