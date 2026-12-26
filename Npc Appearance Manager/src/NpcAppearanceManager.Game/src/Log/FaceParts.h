#pragma once

#include <algorithm>
#include <string>
#include <vector>

namespace NAM::FaceParts
{
    /// One part of a head: of the picked face's file, or drawn on the NPC.
    struct Part
    {
        std::string name;              // its shape, lower case
        std::string kind;              // "eyes", "hair"...
        bool        attached = false;  // comes with another part (a hairline with its hair)
    };

    /// "a", "a and b", "a, b and c".
    inline std::string List(const std::vector<std::string>& a_items)
    {
        std::string text;
        for (std::size_t i = 0; i < a_items.size(); ++i) text += (i == 0 ? "" : i + 1 == a_items.size() ? " and " : ", ") + a_items[i];
        return text;
    }

    /// What the player sees wrong with a head: every part of the picked face against what's drawn. A part of a kind nothing
    /// drawn has is missing ("no eyes"); with another one of its kind drawn instead, it's the wrong one ("the wrong head").
    /// Empty when all of them are drawn. a_hairCovered: something it wears hides its hair.
    inline std::string Wrong(const std::vector<Part>& a_face, const std::vector<Part>& a_drawn, bool a_hairCovered)
    {
        std::vector<std::string> none, other, attached;
        const auto once = [](std::vector<std::string>& a_list, std::string a_text) {
            if (std::ranges::find(a_list, a_text) == a_list.end()) a_list.push_back(std::move(a_text));
        };
        for (const auto& part : a_face) {
            if (std::ranges::find(a_drawn, part.name, &Part::name) != a_drawn.end()) continue;
            if (a_hairCovered && (part.kind == "hair" || part.attached)) continue;
            if (part.attached || part.kind == "part" || part.kind == "head part") once(attached, part.name);
            else if (std::ranges::find(a_drawn, part.kind, &Part::kind) != a_drawn.end()) once(other, part.kind);
            else once(none, "no " + part.kind);
        }
        // Those that come with another part go unsaid beside it.
        if (none.empty() && other.empty()) return attached.empty() ? "" : "it's drawn without its " + List(attached);
        std::string text = none.empty() ? "" : "it has " + List(none);
        if (!other.empty()) text += (text.empty() ? "it has the wrong " : ", and the wrong ") + List(other);
        return text;
    }
}
