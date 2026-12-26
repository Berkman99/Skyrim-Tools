#pragma once

namespace NAM::Record
{
    /// Something NAM decided for a picked NPC in game, and why: kept with the NPC's other decisions until
    /// <see cref="Write"/>. a_npc is the NPC as the picks list names it ("0x0CAB2F~Skyrim.esm").
    void Note(std::string_view a_npc, std::string a_line);

    /// The same for an NPC in the game.
    void Note(const RE::TESForm* a_npc, std::string a_line);

    /// The same for an NPC by its form ID (before the game's forms are looked up).
    void Note(RE::FormID a_npc, std::string a_line);

    /// How NAM.log names an NPC ("0CAB2F:Skyrim.esm"); empty when it has no plugin.
    std::string Key(const RE::TESForm* a_npc);

    /// Whether two of those name the same form, whatever the capitals ("0CAB2F:skyrim.esm").
    bool Same(std::string_view a_key, std::string_view a_other);

    /// What NAM's last Save decided for this NPC and why ("own skin: ...", "body: ..."), as Save wrote it.
    std::vector<std::string> SaveDecisions(const RE::TESForm* a_npc);

    /// The mod NAM's last Save took this NPC's face from; empty when Save wrote none.
    std::string SaveFace(const RE::TESForm* a_npc);

    /// How NAM's last Save says this NPC's face is drawn: each hair shape's colour as its face mesh stores it, shape name
    /// (lower case) -> "R, G, B".
    std::map<std::string, std::string> SaveDrawn(const RE::TESForm* a_npc);

    /// One piece of an NPC's body skin as NAM's last Save planned it: the armor piece ("0A2C94:Skyrim.esm"), the slots it
    /// fills (30...61), its mesh, its parts (shapes, lower case) and every texture it's drawn with (lower case).
    struct BodyPiece
    {
        std::string           addon;
        std::vector<int>      slots;
        std::string           mesh;
        std::set<std::string> parts;
        std::set<std::string> textures;
    };

    /// The body NAM's last Save planned for this NPC: its body skin ("0132AA:Skyrim.esm"; empty: Save wrote none) and pieces.
    struct Body
    {
        std::string            skin;
        std::vector<BodyPiece> pieces;
    };
    Body SaveBody(const RE::TESForm* a_npc);

    /// Where NAM's last Save planned each face file of this NPC to come from: game path (lower case) -> the mod's
    /// name, "" for the game's own file left to the mod list, or "missing".
    std::map<std::string, std::string> SavePlan(const RE::TESForm* a_npc);

    /// Something out of the ordinary for the NPC (a file missing, a part not shown...): its whole record goes in NAM.log.
    /// A warning or error written while working on it counts too.
    void Unusual(std::string_view a_npc, std::string a_line);
    void Unusual(const RE::TESForm* a_npc, std::string a_line);

    /// While one is alive on a thread, NAM is working on that NPC there: every line written to NAM.log on that thread is
    /// about the NPC (whatever part of NAM writes it, now or added later): it waits in its record until the NPC is met.
    class Scope
    {
    public:
        explicit Scope(std::string_view a_npc);
        explicit Scope(const RE::TESForm* a_npc);
        ~Scope();
        Scope(const Scope&) = delete;
        Scope& operator=(const Scope&) = delete;

    private:
        std::string _previous;
    };

    /// Goes beside NAM.log's file sink: each line also joins the record of the NPC NAM is working on (see Scope).
    std::shared_ptr<spdlog::sinks::sink> CaptureSink();

    /// Every key and value of a picks list entry, on one line ("race = ...; weight = 50.0"): a value added to the list
    /// later is in it too.
    std::string Entry(const toml::table& a_entry);

    /// The NPC came into view this run: from now on, lines about it go in NAM.log as they're written. Until then they
    /// wait in its record (someone reporting an NPC has gone to it; NPCs never met stay out of NAM.log).
    void Seen(const RE::TESForm* a_npc);

    /// The line being written now is about an NPC that hasn't come into view yet: it waits in that NPC's record.
    bool Held();

    /// In NAM.log, this NPC's record kept so far (since the game started, or since it was last written): whole when
    /// something unusual happened to it or you opened it in NAM, else one short line. Each different one once ("same as
    /// before" after). a_when: "when it came into view"... a_shared: what goes at the end of the short line. True when the
    /// record is a whole one (now, or the same as before).
    bool Write(const RE::TESForm* a_npc, std::string_view a_when, std::string_view a_shared = {});

    /// Reads NAM.log and the list of what NAM's last Save wrote, once, on a thread of their own (the game never waits
    /// for them). Call once NAM.log is open.
    void Preload();

    /// Whether the list of what NAM's last Save wrote is read (an NPC check waits for it).
    bool Ready();

    /// Lines that go together (the files left to the mod list, say) in NAM.log under a_title, written again only when
    /// they changed.
    void Group(std::string_view a_title, const std::vector<std::string>& a_lines, std::size_t a_count = 0);
}
