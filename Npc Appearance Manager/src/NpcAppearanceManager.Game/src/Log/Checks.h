#pragma once

namespace NAM::Checks
{
    /// One skin shape of an NPC as the game draws it (its head, or a piece of its body skin): where its points are, their
    /// places on its textures, its triangles, and its skin texture files with the mod each comes from.
    struct Shape
    {
        std::string                               part;  // "head", "body", "hands", "feet", "body piece in slot N"
        std::string                               mesh;  // its mesh's game path, and where the game got it
        std::string                               meshFrom;
        std::vector<RE::NiPoint3>                 points;
        std::vector<std::pair<float, float>>      places;
        std::vector<std::array<std::uint32_t, 3>> triangles;
        std::string                               skin;  // its colour texture, and where the game got it
        std::string                               skinFrom;
        std::string                               tint;  // the head's face tint, and where the game got it
        std::string                               tintFrom;

        /// The same order each time, whichever the game lists first: the same NPC then gives the same lines.
        auto Order() const { return std::tie(part, mesh, skin); }
    };

    /// A file NAM gives an NPC that the game reads (a texture or an expression file), and where the game got it. An
    /// expression file names the face part it's for and how many points that part has.
    struct File
    {
        std::string   path;
        std::string   from;
        std::string   shape;
        std::uint32_t points = 0;
    };

    /// A face part's resting shape in game (its points before talking and blinking move them).
    struct Resting
    {
        std::string               shape;
        std::string               kind;  // "head", "hair"...
        std::vector<RE::NiPoint3> points;
    };

    /// Everything about an NPC the checks read files for, taken on the main thread when it comes into view.
    struct Job
    {
        std::vector<Shape>       shapes;
        std::vector<File>        files;
        std::vector<Resting>     resting;
        std::string              faceMesh;  // the face file NAM gives it (game path)
        std::optional<RE::Color> tone;      // the skin tone painted on its body
        float                    weight = 0;
        RE::NiPoint3             place;     // where it stood: the ones nearest the player are checked first
    };

    /// A skin shape as the game draws it: its points (moved as its mesh places it), their places on its textures and its
    /// triangles. False when the game keeps none of that for it.
    bool Read(RE::BSGeometry* a_shape, Shape& a_out);

    /// Why the game can't use a mesh or texture it has (broken, cut short); empty when it can, or when no mod has it.
    std::string Problem(const std::string& a_path);

    /// Runs the checks that read files away from the main thread (Skyrim doesn't wait for them), then a_done on the main
    /// thread with what they found, as NAM.log says it, and the lines that go in the NPC's "as drawn" list.
    void Run(Job a_job, std::function<void(std::vector<std::string> a_problems, std::vector<std::string> a_drawn)> a_done);
}
