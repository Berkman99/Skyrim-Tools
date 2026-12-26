#pragma once

namespace NAM::Forms
{
    /// "0x0001327E~Skyrim.esm" -> the loaded form, or the one made from NAM's
    /// [[forms]] list when its plugin isn't in the game (a disabled mod).
    RE::TESForm* Lookup(std::string_view a_text);

    template <class T>
    T* LookupAs(std::string_view a_text)
    {
        auto* form = Lookup(a_text);
        return form ? form->As<T>() : nullptr;
    }

    /// A piece of a skin, as a new one of NAM's own: the same models and textures, for the same races.
    RE::TESObjectARMA* CopyOf(RE::TESObjectARMA* a_piece);

    /// Whether a form is NAM's copy of a face part, which only NPCs with its face mod's faces get: it names that mod's
    /// files, where everyone else's part names the mod list's.
    bool IsCopy(const RE::TESForm* a_form);

    /// The plugin a form made from the list is described from ("Mod.esp"); empty for a form that wasn't made here.
    std::string MadeFrom(const RE::TESForm* a_form);

    /// Make the head parts, texture sets, hair colours, form lists and skins
    /// that faces from disabled mods use. Forms already in the game are left
    /// alone and used as they are.
    void Load(const toml::table& a_list);
}
