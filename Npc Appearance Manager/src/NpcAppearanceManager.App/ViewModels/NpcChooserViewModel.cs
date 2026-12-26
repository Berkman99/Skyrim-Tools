using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Mutagen.Bethesda.Plugins;
using NpcAppearanceManager.Core.Build;
using NpcAppearanceManager.Core.Mugshots;
using NpcAppearanceManager.Core.Scanning;
using NpcAppearanceManager.Core.Settings;
using NpcAppearanceManager.Core.Text;
using NpcAppearanceManager.App.Views;

namespace NpcAppearanceManager.App.ViewModels;

public partial class NpcRowViewModel : ObservableObject, Views.IRemembered
{
    string Views.IRemembered.RememberAs => Entry.FormKey.ToString();

    public NpcEntry Entry { get; }

    /// <summary>Chosen mod name, or "" for the original look.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChoiceText))]
    [NotifyPropertyChangedFor(nameof(IsChanged))]
    [NotifyPropertyChangedFor(nameof(ShowCopyBar))]
    [NotifyPropertyChangedFor(nameof(IsLocked))]
    [NotifyPropertyChangedFor(nameof(LookCount))]
    [NotifyPropertyChangedFor(nameof(LookCountText))]
    [NotifyPropertyChangedFor(nameof(IsMissingPick))]
    private string _chosenMod;

    /// <summary>
    /// You picked its face (amber). Stays picked, even once the load order makes it the face the game shows, until
    /// Reset pick, Reset all picks or another pick. Pick mods' toggles never change it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTeal))]
    [NotifyPropertyChangedFor(nameof(IsLocked))]
    [NotifyPropertyChangedFor(nameof(CopyBarText))]
    [NotifyPropertyChangedFor(nameof(ShowCopyBar))]
    [NotifyPropertyChangedFor(nameof(LookCount))]
    [NotifyPropertyChangedFor(nameof(LookCountText))]
    private bool _isPicked;

    /// <summary>Pick mods' "Use for its NPCs" mod its face comes from when you didn't pick one (null: none).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTeal))]
    [NotifyPropertyChangedFor(nameof(ShowCopyBar))]
    [NotifyPropertyChangedFor(nameof(CopyBarText))]
    [NotifyPropertyChangedFor(nameof(LookCount))]
    [NotifyPropertyChangedFor(nameof(LookCountText))]
    private string? _useMod;

    /// <summary>Pick mods' "Don't use" mod whose face the game would show, skipped (null: none).</summary>
    public string? SkippedMod { get; set; }

    /// <summary>Teal: not picked by you, its face comes from a "Use for its NPCs" mod.</summary>
    public bool IsTeal => !IsPicked && UseMod != null;
    /// <summary>You set its face: an amber pick, a teal face or a copy.</summary>
    public bool IsSet => IsPicked || IsTeal || HasCopy;

    /// <summary>The picked face's mod isn't installed (uninstalled, or renamed without a Nexus ID): shown as "Not installed".</summary>
    public bool IsMissingPick => PickKeys.IsMissing(ChosenMod, Entry.Looks);

    /// <summary>The name you gave it (null: its own). Shown as "Own name (New name)"; the game shows the new one.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string? _customName;

    /// <summary>"Copy faces": the NPC whose face it gets, and which of its faces (a pick key, like <see cref="ChosenMod"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCopy))]
    [NotifyPropertyChangedFor(nameof(ShowCopyBar))]
    [NotifyPropertyChangedFor(nameof(CopyText))]
    [NotifyPropertyChangedFor(nameof(IsLocked))]
    private (NpcRowViewModel From, string Face)? _copy;

    public bool HasCopy => Copy != null;

    /// <summary>
    /// Pick faces' "copied face" bar: your pick there differs from what the game shows, or its face comes from a Pick
    /// mods switch (teal); either waits on the copy.
    /// </summary>
    public bool ShowCopyBar => HasCopy && (IsPicked && IsChanged || IsTeal);

    public string CopyBarText => IsTeal
        ? NamText.Get("Pick faces / Copied face bar, teal")
        : NamText.Get("Pick faces / Copied face bar");

    /// <summary>
    /// Pick faces' warning bar: a mod's SkyPatcher lines give this NPC a random face each time it spawns, over any face
    /// picked here (null: none does).
    /// </summary>
    public string? RandomLookText => Entry.RandomLookBy is { } mod
        ? NamText.Get("Pick faces / Random face bar", ("mod", mod))
        : null;

    /// <summary>Copy faces' NPC 1 list: where the copied face comes from (null: nothing copied).</summary>
    public string? CopyText => Copy is not { } c ? null
        : c.Face.Length == 0 ? c.From.Entry.OriginalName
        : c.From.Online.FirstOrDefault(o => o.ChoiceKey == c.Face) is { } online ? NamText.Get("Pick faces / Mod not installed", ("mod", online.Mod.Name))
        : PickKeys.IsMissing(c.Face, c.From.Entry.Looks) ? NamText.Get("Pick faces / Mod not installed", ("mod", PickKeys.NameOf(c.Face)))
        : c.Face;

    /// <summary>Amber in Copy faces' NPC 2 list: the selected NPC 1 has its face.</summary>
    [ObservableProperty] private bool _isCopySource;

    /// <summary>A face copied onto some NPC comes from this one: an NPC 2 pick (amber in NPC 2's list).</summary>
    [ObservableProperty] private bool _isCopiedFrom;

    /// <summary>Which of its faces were copied onto NPCs (pick keys).</summary>
    public IReadOnlyCollection<string> CopiedFaces { get; set; } = [];

    /// <summary>For an NPC a mod you don't have adds: its own face's pick key (see <see cref="NpcChooserViewModel.OwnFaceKey"/>).</summary>
    public Func<NpcRowViewModel, string?>? OwnFaceOf { get; set; }

    /// <summary>
    /// It has a face to copy that no NPC has: not the one it has itself (your pick, a "Use for its NPCs" mod's, or the one
    /// the game shows), unless a copied face replaces it, and none already copied onto an NPC.
    /// </summary>
    public bool HasFreeFace
    {
        get
        {
            var taken = CopiedFaces.Select(Same).ToHashSet();
            if (!HasCopy && (!Entry.OnlyToCopy || IsPicked || IsTeal)) taken.Add(Same(ChosenMod)); // an NPC that isn't in the game shows no face there
            var faces = Entry.Looks.Select(l => Same(l.ModName)).Concat(ShownOnline.Select(o => o.ChoiceKey));
            if (Entry.NotInstalled) { if (OwnFaceOf?.Invoke(this) is { } own) faces = faces.Append(own); }
            else if (CopyableLook("") != null) faces = faces.Append(""); // none for a random face: there's nothing to copy
            var hidden = HiddenFaces();
            return faces.Any(f => !taken.Contains(f) && !hidden.Contains(f));
        }
    }

    /// <summary>Its face was changed in Pick faces (away from what the game shows now).</summary>
    public bool IsChanged => ChosenMod != DefaultChoice(Entry);

    /// <summary>Locked in Copy faces' NPC 1 list: you changed its face in Pick faces, with no face copied onto it.</summary>
    public bool IsLocked => IsPicked && IsChanged && Copy == null;

    /// <summary>Greyed out in Copy faces' NPC 2 list: it's the NPC 1 selected there.</summary>
    [ObservableProperty] private bool _isCopyTarget;

    /// <summary>One of its faces by pick key ("" the original), as a face to copy; null when there's none to copy.</summary>
    public NpcLook? CopyableLook(string key) =>
        key.Length == 0 ? Entry.Original ?? Entry.OriginalPicture : Entry.Looks.FirstOrDefault(l => l.ModName == key);

    public NpcRowViewModel(NpcEntry entry, string chosenMod)
    {
        Entry = entry;
        _chosenMod = chosenMod;
    }

    /// <summary>Faces from FaceFinder of mods you don't have installed.</summary>
    public IReadOnlyList<OnlineLook> Online { get; private set; } = [];

    /// <summary>A saved pick of a FaceFinder face ("ff:id") waiting for FaceFinder's list to be loaded.</summary>
    public string? PendingOnlinePick { get; set; }

    public void SetOnline(IReadOnlyList<OnlineLook> online)
    {
        Online = online;
        OnPropertyChanged(nameof(LookCount));
        OnPropertyChanged(nameof(LookCountText));
        OnPropertyChanged(nameof(ChoiceText));
    }

    public void RefreshLookCount()
    {
        OnPropertyChanged(nameof(LookCount));
        OnPropertyChanged(nameof(LookCountText));
    }

    public string DisplayName => CustomName == null ? Entry.DisplayName : $"{Entry.DisplayName} ({CustomName})";
    public string Details => Entry.EditorId == null ? Entry.FormKey.ToString() : $"{Entry.EditorId}  ·  {Entry.FormKey}";
    public string ChoiceText => ChosenMod.Length == 0 ? Entry.OriginalName
        : ChosenOnline is { } online ? NamText.Get("Pick faces / Mod not installed", ("mod", online.Mod.Name))
        : IsMissingPick ? NamText.Get("Pick faces / Mod not installed", ("mod", PickKeys.NameOf(ChosenMod)))
        : ChosenMod;
    /// <summary>"Hide mods not installed" (Settings): FaceFinder faces and your own mugshots of mods you don't have aren't shown, except the picked face.</summary>
    public static bool HideNotInstalled { get; set; }

    /// <summary>The FaceFinder faces shown for it (all, or only the picked one with "Hide mods not installed").</summary>
    public IEnumerable<OnlineLook> ShownOnline => HideNotInstalled ? Online.Where(o => o.ChoiceKey == ChosenMod) : Online;

    /// <summary>The mods whose faces aren't shown (see <see cref="HiddenMods"/>).</summary>
    public static HiddenMods Hidden { get; set; } = HiddenMods.None;

    private static readonly HashSet<string> NoFaces = [];

    /// <summary>A mod that adds the NPC: its face there is the original too, one face with two keys.</summary>
    public string Same(string key) => Entry.OriginalIsLook && key == Entry.Original!.ModName ? "" : key;

    /// <summary>
    /// Its faces "Hide this mod's faces" leaves out (keys as <see cref="Same"/> gives them). A face you gave it (your pick or
    /// a teal mod's) always shows, and when every face of it would be hidden, the one it has in game does.
    /// </summary>
    public IReadOnlySet<string> HiddenFaces()
    {
        if (!Hidden.Any) return NoFaces;
        var own = Entry.NotInstalled ? OwnFaceOf?.Invoke(this) : null;
        var hidden = new HashSet<string>();
        var shown = false;
        void Add(string key, bool isHidden) { if (isHidden) hidden.Add(Same(key)); else shown = true; }
        foreach (var look in Entry.Looks) Add(look.ModName, Hidden.Has(look.ModName));
        foreach (var online in ShownOnline) Add(online.ChoiceKey, Hidden.Has(online.Mod) || online.ChoiceKey == own && Hidden.Has(Entry.OriginalName));
        if (own != null) { if (Online.All(o => o.ChoiceKey != own)) Add(own, Hidden.Has(Entry.OriginalName)); }
        else if (!Entry.OriginalIsLook) Add("", Hidden.Has(Entry.OriginalName));
        if (IsPicked || IsTeal || !shown) hidden.Remove(own != null && ChosenMod.Length == 0 ? own : Same(ChosenMod));
        return hidden;
    }

    /// <summary>Its faces: mods' and FaceFinder's, or just the original for an NPC no mod changes. Hidden ones don't count.</summary>
    public int LookCount
    {
        get
        {
            var hidden = HiddenFaces();
            var looks = Entry.Looks.Count(l => !hidden.Contains(Same(l.ModName)));
            var original = looks == 0 && (Entry.Looks.Count == 0 || !Entry.OriginalIsLook) && !hidden.Contains("");
            return Math.Max(1, looks + ShownOnline.Count(o => !hidden.Contains(o.ChoiceKey)) + (original ? 1 : 0));
        }
    }
    public string LookCountText => LookCount == 1 ? NamText.Get("Pick faces / 1 face") : NamText.Get("Pick faces / Faces", ("count", LookCount));

    public NpcLook? ChosenLook => Entry.Looks.FirstOrDefault(l => l.ModName == ChosenMod);
    public OnlineLook? ChosenOnline => Online.FirstOrDefault(o => o.ChoiceKey == ChosenMod);

    /// <summary>Where a pick starts: the look the game shows right now ("" when that's the original).</summary>
    public static string DefaultChoice(NpcEntry entry) => entry.DefaultLook?.ModName ?? "";
}

/// <summary>A face tile's border in Pick faces.</summary>
/// <summary>A face's "In use" badge: amber (picked, or copied onto an NPC), teal (a "Use for its NPCs" mod's face), 
/// white (the NPC it was copied from has it in game from your mods, so both have it), or none.</summary>
public enum TileUse { None, Picked, UseMod, GameShown }

public enum TileBorder
{
    None,
    /// <summary>White: the face the game shows now.</summary>
    GameShown,
    /// <summary>Amber: your pick.</summary>
    Picked,
    /// <summary>Teal: the face it gets from a "Use for its NPCs" mod.</summary>
    UseMod,
}

/// <summary>A face mod's toggle in Pick mods.</summary>
public enum ModToggle
{
    /// <summary>As the game shows.</summary>
    Off,
    /// <summary>Teal: use for its NPCs.</summary>
    Use,
    /// <summary>Red: don't use for its NPCs.</summary>
    DontUse,
}

public enum TileKind
{
    /// <summary>A look from a loaded mod.</summary>
    Look,
    /// <summary>The NPC's own look from where it comes from, named after its source.</summary>
    Original,
    /// <summary>A mugshot of a mod that isn't loaded; it can't be picked.</summary>
    Unavailable,
    /// <summary>A FaceFinder face of a mod that isn't installed: it can be picked, and built once the mod is installed.</summary>
    Online,
    /// <summary>The picked face of a mod you uninstalled (or renamed, without a Nexus ID): stays picked until you pick another.</summary>
    Missing,
}

public partial class LookTileViewModel : ObservableObject
{
    private readonly NpcChooserViewModel _owner;
    public string ModName { get; }
    public NpcLook? Look { get; }
    public FormKey Npc { get; }
    public TileKind Kind { get; }

    /// <summary>For an unavailable tile: its mugshot, and why it can't be picked.</summary>
    public string? MugshotPath { get; init; }
    public Func<string>? UnavailableReasonText { get; init; }
    public Func<string>? UnavailableMessageText { get; init; }
    /// <summary>Its mod isn't installed (otherwise the mod is, but has no face for this NPC).</summary>
    public bool IsOfModNotInstalled { get; init; }
    /// <summary>The installed mod its mugshot folder belongs to: the folder can be called something else.</summary>
    public string? FolderOf { get; init; }
    public string? UnavailableReason => UnavailableReasonText?.Invoke();
    public string? UnavailableMessage => UnavailableMessageText?.Invoke();

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private TileBorder _border;
    [ObservableProperty] private ImageSource? _image;
    [ObservableProperty] private string _pictureStatus = NamText.Get("Pick faces / Mugshot loading");

    /// <summary>Hover text of <see cref="PictureStatus"/>, when there's more to say (null: none).</summary>
    [ObservableProperty] private string? _pictureStatusHover;

    /// <summary>The picture's file, for NAM.log's checks (null: none shown).</summary>
    internal string? ShownFrom { get; private set; }

    /// <summary>When its picture was shown, or found missing (null: still loading).</summary>
    internal DateTime? LoadedAt { get; private set; }

    /// <summary>Its "FF" tag, known once its mugshot is looked up.</summary>
    [ObservableProperty] private FaceFinderTag _faceFinder;
    [RelayCommand] private void ToggleFaceFinder() => _owner.ToggleFaceFinder(ModName);

    /// <summary>Goes up each time its mugshot is looked up, so an older, slower lookup never puts its mugshot over a newer one's.</summary>
    private int _lookup;
    internal bool LookedUp => _lookup > 0;

    public LookTileViewModel(NpcChooserViewModel owner, string modName, NpcLook? look, FormKey npc, TileKind kind)
    {
        _owner = owner;
        ModName = modName;
        Look = look;
        Npc = npc;
        Kind = kind;
        owner.Track(this);
    }

    /// <summary>Its "In use" badge: the face is in your summary (picked, a "Use for its NPCs" mod's, or copied onto an NPC).</summary>
    public TileUse InUse => _owner.UseOf(this).Use;

    /// <summary>Where it's used, one NPC a line (null: nowhere).</summary>
    public string? InUseText => _owner.UseOf(this).Text;

    /// <summary>The badge's text: "✓ In use", with how many NPCs use it when it's more than one ("✓ In use ×3").</summary>
    public string InUseLabel => Label(_owner.UseOf(this).Count);

    internal static string Label(int count) => count > 1 ? NamText.Get("Pick faces / In use, count", ("count", count)) : NamText.Get("Pick faces / In use");

    public void RefreshInUse()
    {
        OnPropertyChanged(nameof(InUse));
        OnPropertyChanged(nameof(InUseText));
        OnPropertyChanged(nameof(InUseLabel));
    }

    /// <summary>For an online tile: the FaceFinder face.</summary>
    public OnlineLook? OnlineLook { get; init; }

    /// <summary>The NPC whose face this is (its row in the lists).</summary>
    public NpcRowViewModel? Row { get; init; }

    /// <summary>The face's pick key: "" the original, the mod's name, or "ff:id" for a FaceFinder face.</summary>
    public string Key => IsOriginal ? "" : OnlineLook?.ChoiceKey ?? MissingKey ?? ModName;

    /// <summary>A mugshot-only tile has no face behind it to keep as a favorite.</summary>
    public bool CanBeFavorite => !IsUnavailable && Row != null;

    public bool IsFavorite => _owner.IsFavorite(this);
    public string FavoriteMenuText => IsFavorite ? NamText.Get("Pick faces / Remove from favorites") : NamText.Get("Pick faces / Add to favorites");

    [RelayCommand] private void ToggleFavorite() => _owner.ToggleFavorite(this);
    public void RefreshFavorite() => OnPropertyChanged(nameof(FavoriteMenuText));

    /// <summary>"Hide this mod's faces" isn't there for a face that only still shows because you gave it, or as the NPC's last one.</summary>
    public bool CanHideMod => !NpcRowViewModel.Hidden.Has(HideAs);

    /// <summary>The mod "Hide this mod's faces" hides.</summary>
    internal string HideAs => FolderOf ?? ModName;
    [RelayCommand] private void HideMod() => _owner.HideMod(this);

    /// <summary>Its mod's Nexus number, when it's known.</summary>
    internal int? NexusId => OnlineLook?.Mod.NexusId ?? PickKeys.NexusIdOf(MissingKey ?? "") ?? (IsOriginal ? null : Look?.Source.Mod.NexusId);

    /// <summary>What a click does instead of picking the face for the NPC (Copy faces copies it).</summary>
    public Action<LookTileViewModel>? OnClick { get; init; }

    /// <summary>"Use this mod for all its NPCs" only makes sense in Pick faces, for a face of an installed mod.</summary>
    public bool CanUseForAll => OnClick == null && Kind == TileKind.Look;

    public bool IsOriginal => Kind == TileKind.Original;
    public bool IsUnavailable => Kind == TileKind.Unavailable;
    public bool IsOnline => Kind == TileKind.Online;

    /// <summary>Amber "Not installed": a FaceFinder face, or the picked face of a mod that isn't installed anymore.</summary>
    public bool IsNotInstalled => Kind is TileKind.Online or TileKind.Missing;

    /// <summary>For a missing tile: the pick key as saved (the mod's name, with its Nexus ID when it has one).</summary>
    public string? MissingKey { get; init; }

    public string ToolTip => OnlineLook is { } o
        ? NamText.Get("Pick faces / Not installed face (tooltip)", ("mod", o.Mod.Name))
        : Kind == TileKind.Missing ? NamText.Get("Pick faces / Uninstalled face (tooltip)", ("mod", ModName))
        : FacePlugin is { } p ? NamText.Get("Pick faces / Face files only (tooltip)", ("mod", ModName), ("plugin", p))
        : OriginalNoteToolTip ?? ModName;

    /// <summary>A ticked mod's look that is also the NPC's original (the mod adds the NPC).</summary>
    public bool IsOwnModLook { get; init; }

    /// <summary>For a pluginless look: the installed plugin, on or off, whose record its face was made for (found in the background).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Caption))]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    private string? _facePlugin;

    /// <summary>Replaces the caption (and the tooltip) of an original tile, e.g. for a random face.</summary>
    public Func<string>? OriginalNoteText { get; init; }
    public Func<string>? OriginalNoteToolTipText { get; init; }
    public string? OriginalNote => OriginalNoteText?.Invoke();
    public string? OriginalNoteToolTip => OriginalNoteToolTipText?.Invoke();

    /// <summary>Shown instead of "No mugshot" when there is none (e.g. a random face).</summary>
    public Func<string>? NoPictureTextOf { get; init; }
    public string? NoPictureText => NoPictureTextOf?.Invoke();

    public string Caption => Kind switch
    {
        TileKind.Original => OriginalNote ?? NamText.Get("Pick faces / Original"),
        TileKind.Unavailable => UnavailableReason ?? "",
        TileKind.Online => NamText.Get("Pick faces / Not installed"),
        TileKind.Missing => NamText.Get("Pick faces / Not installed"),
        _ when IsOwnModLook => NamText.Get("Pick faces / Original"),
        _ => Look!.IsFacesOnly ? FacePlugin ?? NamText.Get("Pick faces / Pluginless") : Look.SourcePlugin?.FileName.String ?? "",
    };

    public async Task LoadImageAsync(CancellationToken ct)
    {
        var lookup = ++_lookup;
        bool Old() => ct.IsCancellationRequested || lookup != _lookup;
        LoadedAt = null;
        try
        {
            // Pictures already on disk (your mugshots, saved FaceFinder pictures, earlier renders) show at once:
            // no "Loading...", just the time to read the file.
            var saved = MugshotPath ?? (OnlineLook != null ? _owner.FindSavedOnline(OnlineLook, Npc) : _owner.FindSaved(ModName, Look, Npc));
            FaceFinder = IsUnavailable ? FaceFinderTag.None : _owner.FaceFinderTagOf(ModName, Look, Npc, saved, IsOnline);
            if (saved != null)
            {
                LiveText.Set(this, "PictureStatus", () => PictureStatus = "");
                await ShowAsync(saved, Old);
                return;
            }
            if (Image != null)
            {
                // The one it had isn't its mugshot anymore.
                Image = null;
                ShownFrom = null;
                LiveText.Set(this, "PictureStatus", () => PictureStatus = NamText.Get("Pick faces / Mugshot loading"));
            }

            var task = OnlineLook != null ? _owner.GetOnlinePicture(OnlineLook, Npc) : _owner.GetPicture(ModName, Look, Npc);
            if (!task.IsCompleted) LiveText.OnSave(this, "PictureStatus", () => { if (PictureStatus.Length > 0) PictureStatus = NamText.Get("Pick faces / Mugshot loading"); });
            var path = task.IsCompletedSuccessfully ? task.Result : await task;
            if (Old()) return;

            // A FaceFinder picture not saved yet is downloaded when its tile is shown, then saved.
            if (path != null && MugshotService.IsWebPicture(path))
            {
                var image = await _owner.LoadWebBitmapAsync(path, ct);
                if (Old()) return;
                Image = image;
                ShownFrom = image == null ? null : _owner.SavedFrom(path);
                LoadedAt = DateTime.UtcNow;
                var none = image == null; // not the picture itself: that would keep it in memory
                LiveText.Set(this, "PictureStatus", () => PictureStatus = none ? NamText.Get("Pick faces / No mugshot") : "");
                return;
            }
            await ShowAsync(path, Old);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Core.Logging.NamLog.Repeated("Showing a mugshot failed", $"Mugshot for {Npc} ({ModName}) failed: {ex}");
            LiveText.Set(this, "PictureStatus", () => PictureStatus = NamText.Get("Pick faces / No mugshot"));
        }
    }

    private async Task ShowAsync(string? path, Func<bool> old)
    {
        if (path == null)
        {
            Image = null; // the one it had may be from another mugshot folder
            ShownFrom = null;
            LoadedAt = DateTime.UtcNow;
            var why = OnlineLook == null ? _owner.WhyNotRendered(ModName, Look, Npc) : NotRendered.No;
            // FaceFinder may still have this face, so nothing is wrong yet.
            var waits = _owner.RenderingWaits || (why != NotRendered.No && _owner.WaitsForFaceFinder);
            LiveText.Set(this, "PictureStatus", () => PictureStatus = NoPictureText ?? (waits ? NamText.Get("Pick faces / Waiting for FaceFinder") : why switch
            {
                NotRendered.InternalRendererCantStart => NamText.Get("Pick faces / Renderer couldn't start"),
                NotRendered.PortraitCreatorMissing => NamText.Get("Pick faces / Portrait Creator not found"),
                NotRendered.ThisFaceFailed => NamText.Get("Pick faces / Face not rendered"),
                _ => NamText.Get("Pick faces / No mugshot"),
            }));
            if (NoPictureText == null && !waits && why == NotRendered.InternalRendererCantStart)
                LiveText.Set(this, "PictureStatusHover", () => PictureStatusHover = NamText.Get("Pick faces / Renderer couldn't start (tooltip)"));
            return;
        }
        var image = await _owner.LoadBitmapAsync(path);
        if (old()) return;
        Image = image;
        ShownFrom = path;
        LoadedAt = DateTime.UtcNow;
        var unreadable = image == null; // not the picture itself: that would keep it in memory
        LiveText.Set(this, "PictureStatus", () => PictureStatus = unreadable ? NamText.Get("Pick faces / Mugshot unreadable") : "");
    }

    [RelayCommand] private void Select() => (OnClick ?? _owner.Choose)(this);
    [RelayCommand] private void UseForAll() => _owner.UseModForAll(this);
    [RelayCommand] private void DontUseForAll() => _owner.DontUseModForAll(this);
    [RelayCommand] private void LinkMugshotFolder() => _owner.LinkMugshotFolder(ModName);

    [RelayCommand]
    private void OpenModPage() => UrlOpener.Open(ModPage);

    /// <summary>The web page of the mod this face is from (FaceFinder's link when it isn't installed); null when none is known.</summary>
    public string? ModPage => Kind switch
    {
        TileKind.Online => OnlineLook?.Mod.Url,
        TileKind.Missing => Core.Environment.ModFolder.NexusPage(PickKeys.NexusIdOf(MissingKey ?? "")),
        _ => Look?.Source.Mod.FindPage(),
    };
    public bool HasModPage => ModPage != null;
}

public partial class NpcChooserViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private CancellationTokenSource? _tileLoading;
    private CancellationTokenSource? _pictureJob;
    private readonly ConcurrentDictionary<(FormKey, string), Task<string?>> _pictures = new();
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private int _picturesDone, _picturesTotal;
    /// <summary>The filters' own choices, in the words NAM text.nam has now (and had before it was last saved).</summary>
    public sealed record FilterWords(string AllMods, string AllGenders, string AllRaces, string Male, string Female)
    {
        public static FilterWords Read() => new(NamText.Get("Pick faces / Filter: all NPCs"), NamText.Get("Pick faces / Filter: all genders"),
            NamText.Get("Pick faces / Filter: all races"), NamText.Get("Pick faces / Filter: male"), NamText.Get("Pick faces / Filter: female"));
    }

    public static FilterWords Words { get; private set; } = FilterWords.Read();
    public static FilterWords OldWords { get; private set; } = Words;
    public static string AllModsFilter => Words.AllMods;
    public static string AllGendersFilter => Words.AllGenders;
    public static string AllRacesFilter => Words.AllRaces;
    public static string MaleFilter => Words.Male;
    public static string FemaleFilter => Words.Female;

    /// <summary>The gender filter's choices (every list has the same).</summary>
    public static ObservableCollection<string> GenderFilters { get; } = [AllGendersFilter, MaleFilter, FemaleFilter];
    public IReadOnlyList<string> Genders => GenderFilters;

    static NpcChooserViewModel() => LiveText.First(() =>
    {
        OldWords = Words;
        Words = FilterWords.Read();
    });

    /// <summary>A filter's own choice in its new words (anything else as it is).</summary>
    public static string Swap(string value, FilterWords old, FilterWords now) =>
        value == old.AllMods ? now.AllMods : value == old.AllGenders ? now.AllGenders : value == old.AllRaces ? now.AllRaces
        : value == old.Male ? now.Male : value == old.Female ? now.Female : value;

    /// <summary>A gender filter as saved: the same whatever its words are.</summary>
    public static string? SavedGender(string value) => value == MaleFilter ? "Male" : value == FemaleFilter ? "Female" : null;

    private void RewordFilters()
    {
        // The new words go in each list first, then what's picked moves to them, then the old words go: a dropdown
        // never shows a pick its list doesn't have.
        var (old, now) = (OldWords, Words);
        if (old == now) return;
        List<ObservableCollection<string>> lists = [GenderFilters, RaceFilters, ModFilters];
        if (_main.CopyFaces is { } copy) lists.AddRange([copy.SourceModFilters, copy.SourceRaceFilters, copy.TargetRaceFilters]);
        foreach (var list in lists)
            for (var i = 0; i < list.Count; i++)
                if (Swap(list[i], old, now) is var swapped && swapped != list[i] && !list.Contains(swapped)) list.Insert(i++, swapped);
        // Only the words change, not what's listed: nothing is filtered again.
        _genderFilter = Swap(_genderFilter, old, now);
        _raceFilter = Swap(_raceFilter, old, now);
        _modFilter = Swap(_modFilter, old, now);
        OnPropertyChanged(nameof(GenderFilter));
        OnPropertyChanged(nameof(RaceFilter));
        OnPropertyChanged(nameof(ModFilter));
        _main.CopyFaces?.RewordPicks(old, now);
        foreach (var list in lists)
            for (var i = list.Count - 1; i >= 0; i--)
                if (Swap(list[i], old, now) != list[i]) list.RemoveAt(i);
    }

    /// <summary>The race filter's choices: every race the listed NPCs have, A–Z (every list has the same).</summary>
    public ObservableCollection<string> RaceFilters { get; } = [AllRacesFilter];

    // Decoded pictures of recently shown NPCs, so going back to an NPC shows them instantly.
    private const int BitmapCacheSize = 300;
    private readonly Dictionary<string, LinkedListNode<(string Path, BitmapImage Image)>> _bitmaps = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Path, BitmapImage Image)> _bitmapOrder = new();

    public ObservableCollection<NpcRowViewModel> Rows { get; } = [];
    public ICollectionView View { get; }
    public ObservableCollection<LookTileViewModel> Tiles { get; } = [];
    public ObservableCollection<string> ModFilters { get; } = [];
    private readonly NpcIndex _index;

    [ObservableProperty] private string _searchText;
    [ObservableProperty] private string _modFilter;
    [ObservableProperty] private bool _hideSingleLook;
    [ObservableProperty] private bool _showGenericNpcs;

    /// <summary>"Picked", "Use for its NPCs" and "Everyone else": the kinds shown (shared with Copy faces' NPC 1 list). One always stays on.</summary>
    [ObservableProperty] private bool _showPicked;
    [ObservableProperty] private bool _showUseMod;
    [ObservableProperty] private bool _showOthers;

    [ObservableProperty] private string _genderFilter;
    [ObservableProperty] private string _raceFilter;
    [ObservableProperty] private NpcRowViewModel? _selectedNpc;
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private double _pictureSize;
    [ObservableProperty] private string _pictureProgress = "";

    /// <summary>The picks this page was made for: they stay its own while NAM changes to another picks profile.</summary>
    private readonly ProfileSelections _selections;

    /// <summary>Where this page's scrollbars, dividers, sizes and folds are kept (see Views.Remember).</summary>
    public Views.ViewMemory Memory { get; }

    public NpcChooserViewModel(MainViewModel main, NpcIndex index)
    {
        _selections = main.Selections;
        Memory = main.MemoryOf(_selections);
        var lap = System.Diagnostics.Stopwatch.StartNew(); var laps = new List<string>();
        void Lap(string what) { laps.Add($"{what} {lap.Elapsed.TotalSeconds:0.00}"); lap.Restart(); }
        _main = main;
        LiveText.OnSave(this, "filters", RewordFilters);
        LiveText.OnSave(this, "in use", InUseChanged);
        var settings = main.Settings;
        var pages = _selections.Pages;
        NpcRowViewModel.HideNotInstalled = settings.HideNotInstalled;
        ReadHiddenMods();
        ReadNoFaceFinderMods();
        var saved = _selections.Choices;
        foreach (var entry in index.Npcs)
        {
            saved.TryGetValue(entry.FormKey.ToString(), out var c);
            // No pick: the look the game shows right now. A FaceFinder pick waits for FaceFinder's list. A pick whose
            // mod isn't installed stays picked (as "Not installed").
            var online = c != null && OnlineLook.ModIdOf(c) != null;
            var choice = c == null || online ? NpcRowViewModel.DefaultChoice(entry) : PickKeys.Load(c, entry.Looks);
            AddRow(new NpcRowViewModel(entry, choice) { IsPicked = c != null, PendingOnlinePick = online ? c : null });
        }
        Lap("rows");
        AddNotInstalledNpcs(index);
        Lap("AddNotInstalledNpcs");
        _index = index;
        _hideDisabled = pages.HideDisabledNpcs;
        pages.ReadOldTicks(); // Copy faces' NPC 2 list reads its own after this page is made
        _showPicked = pages.ShowPicked == true;
        _showUseMod = pages.ShowUseMod == true;
        _showOthers = pages.ShowOthers == true;
        FillModFilters();
        Lap("FillModFilters");
        AddRaces();
        Lap("AddRaces");
        if (main.Catalog != null && settings.UseFaceFinder) AddOnlineLooks(main.Catalog);
        Lap("AddOnlineLooks");
        RestoreCopiesAndNames();
        Lap("RestoreCopiesAndNames");
        RememberNpcs();
        Lap("RememberNpcs");
        ApplyToggles(); // NPCs you didn't pick get their face from Pick mods' toggles
        Lap("ApplyToggles");
        ClearOldModPicks();
        Lap("ClearOldModPicks");

        _searchText = pages.NpcSearch;
        _modFilter = pages.NpcModFilter is { } f && ModFilters.Contains(f) ? f : AllModsFilter;
        _hideSingleLook = pages.HideSingleLookNpcs;
        _showGenericNpcs = pages.ShowGenericNpcs;
        _genderFilter = GenderFilterOrAll(pages.NpcGenderFilter);
        _raceFilter = RaceFilterOrAll(pages.NpcRaceFilter);
        _pictureSize = Math.Clamp(Memory.Number(ViewState.FaceMugshots) ?? 230, 120, 400);

        View = CollectionViewSource.GetDefaultView(Rows);
        View.Filter = Filter;
        // NPCs only FaceFinder has looks for are added at the end; the list stays in name order.
        if (View is ListCollectionView list)
            list.CustomSort = Comparer<object>.Create((a, b) =>
                StringComparer.CurrentCultureIgnoreCase.Compare(((NpcRowViewModel)a).DisplayName, ((NpcRowViewModel)b).DisplayName));
        var last = _selections.LastSelectedNpc;
        // Whatever the search and filters are: nothing hides the NPC you have selected.
        SelectedNpc = Rows.FirstOrDefault(r => string.Equals(r.Entry.FormKey.ToString(), last, StringComparison.OrdinalIgnoreCase)
                                               && Matches(r, "", AllModsFilter, hideSingleLook: false, hideDisabled: false))
                      ?? View.Cast<NpcRowViewModel>().FirstOrDefault();
        _selectedElsewhere = false;
        Lap("view+select");
        UpdateSummary();
        Lap("UpdateSummary");
        FillRaces();
        Lap("FillRaces");

        _progressTimer.Tick += (_, _) => UpdatePictureProgress();
        Core.Logging.NamLog.Write("Pick faces setup: " + string.Join(", ", laps) + ".");
        StartPictureJob();
    }

    // Nothing hides the NPC you have selected; it goes once you select another and it doesn't fit the search and filters.
    private bool Filter(object o) => o is NpcRowViewModel r && (r == SelectedNpc || MatchesFilters(r));

    private bool MatchesFilters(NpcRowViewModel r) => Matches(r, SearchText, ModFilter, HideSingleLook, HideDisabled,
        ShowPicked, ShowUseMod, ShowOthers, gender: GenderFilter, race: RaceFilter, showGeneric: ShowGenericNpcs);

    /// <summary>
    /// Whether an NPC list with this search and these filters shows the NPC: it must pass every one of them, and none lets
    /// through an NPC another one hides.
    /// <paramref name="showPicked"/>: amber NPCs show, whose face was picked in Pick faces, and with <paramref name="withCopies"/> also those a face was copied onto.
    /// <paramref name="showUseMod"/>: teal NPCs show, whose face comes from a "Use for its NPCs" mod (one with a copied face is amber in Copy faces, never both).
    /// <paramref name="showOthers"/>: all other NPCs show. <paramref name="hideUsed"/>: NPCs with no free face are hidden.
    /// <paramref name="gender"/> and <paramref name="race"/>: the NPC's own, before any face copy.
    /// </summary>
    public static bool Matches(NpcRowViewModel r, string search, string modFilter, bool hideSingleLook, bool hideDisabled,
        bool showPicked = true, bool showUseMod = true, bool showOthers = true, bool withCopies = false, string? gender = null, string? race = null, bool showGeneric = true, bool withSources = false, bool hideUsed = false)
    {
        // An NPC that isn't in the game only shows as a face to copy, except one a disabled mod adds: it's listed like the rest.
        if (r.Entry.OnlyToCopy && !withSources && !r.Entry.FromDisabledMod && !r.Entry.NotInstalled) return false;
        // "Hide disabled": NPCs a disabled mod adds are hidden.
        if (hideDisabled && r.Entry.FromDisabledMod) return false;
        // Generic NPCs (not named characters) only show when asked for.
        if (!showGeneric && !r.Entry.IsNamed) return false;
        // As the lists color them. Amber: picked (or, in Copy faces, a face copied onto it). Teal: from a "Use for its NPCs" mod.
        var amber = r.IsPicked || (withCopies && r.HasCopy);
        var teal = r.IsTeal && !amber;
        if (!(amber ? showPicked : teal ? showUseMod : showOthers)) return false;
        if (hideUsed && !r.HasFreeFace) return false;
        if (gender == MaleFilter && r.Entry.IsFemale || gender == FemaleFilter && !r.Entry.IsFemale) return false;
        if (race != null && race != AllRacesFilter && !string.Equals(r.Entry.Race, race, StringComparison.CurrentCultureIgnoreCase)) return false;
        if (hideSingleLook && r.LookCount < 2 && !r.Entry.NotInstalled) return false;
        // A source: a face mod's face, or the NPC's own face (the game's, or its NPC mod's).
        if (modFilter != AllModsFilter && !r.Entry.Looks.Any(l => l.ModName == modFilter) &&
            !string.Equals(r.Entry.OriginalName, modFilter, StringComparison.OrdinalIgnoreCase)) return false;
        if (search.Length == 0) return true;
        return r.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
               (r.Entry.EditorId?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
               r.Entry.FormKey.ToString().Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A list over the same NPCs (Copy faces has two), in name order, filtered by <paramref name="filter"/>.</summary>
    public ListCollectionView NewView(Predicate<object> filter) => new(Rows)
    {
        Filter = filter,
        CustomSort = Comparer<object>.Create((a, b) =>
            StringComparer.CurrentCultureIgnoreCase.Compare(((NpcRowViewModel)a).DisplayName, ((NpcRowViewModel)b).DisplayName)),
    };

    /// <summary>The search or a filter changed (Copy faces' NPC 1 list uses the same ones).</summary>
    public event Action? FilterChanged;

    private bool _redrawing;

    /// <summary>Redraws the list. The selection the list reports while it does isn't a choice of yours, so it's put back.</summary>
    private void RedrawView()
    {
        var keep = SelectedNpc;
        _redrawing = true;
        try { View.Refresh(); }
        finally { _redrawing = false; }
        if (SelectedNpc != keep) SelectedNpc = keep;
    }

    /// <summary>Shows the NPCs that match the search and filters now (in every list using them).</summary>
    public void RefreshLists()
    {
        RedrawView();
        FillRaces();
        FilterChanged?.Invoke();
        _main.CheckScreenSoon();
    }

    /// <summary>
    /// Fills a race dropdown with the races of the NPCs <paramref name="listed"/> says its list shows (not counting the
    /// race choice itself, so you can switch straight to another race). The selected race always stays.
    /// </summary>
    public void FillRaces(ObservableCollection<string> filters, Func<NpcRowViewModel, bool> listed, string selected)
    {
        var races = Rows.Where(listed).Select(r => r.Entry.Race).OfType<string>().Append(selected)
            .Where(r => r != AllRacesFilter).Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(NpcRaces.OrderOf).ThenBy(r => r, StringComparer.CurrentCultureIgnoreCase).Prepend(AllRacesFilter).ToList();
        for (var i = filters.Count - 1; i >= 0; i--)
            if (!races.Contains(filters[i], StringComparer.CurrentCultureIgnoreCase)) filters.RemoveAt(i);
        for (var i = 0; i < races.Count; i++)
            if (i >= filters.Count || !string.Equals(filters[i], races[i], StringComparison.CurrentCultureIgnoreCase)) filters.Insert(i, races[i]);
    }

    private void FillRaces() => FillRaces(RaceFilters,
        r => r == SelectedNpc || Matches(r, SearchText, ModFilter, HideSingleLook, HideDisabled, ShowPicked, ShowUseMod, ShowOthers, gender: GenderFilter, showGeneric: ShowGenericNpcs), RaceFilter);

    partial void OnSearchTextChanged(string value)
    {
        RefreshLists();
        _selections.Pages.NpcSearch = value;
        _main.SaveSettingsSoon();
    }

    partial void OnModFilterChanged(string value)
    {
        RefreshLists();
        _selections.Pages.NpcModFilter = value;
        _main.SaveSettings();
    }

    /// <summary>
    /// The filter lists the mods that change NPCs' looks: overhauls (also ones with other content) and mods that add
    /// NPCs and change others, enabled or disabled (their faces work either way).
    /// </summary>
    private void FillModFilters() => FillModFilters(ModFilters, HideDisabled);

    /// <summary>
    /// Every source of NPCs' faces, modded or not: face mods, and where NPCs' own faces come from (the game, with its DLCs
    /// and Creation Club, or the NPC mod that adds them). With <paramref name="hideDisabled"/>, disabled mods are left out.
    /// </summary>
    public void FillModFilters(ObservableCollection<string> target, bool hideDisabled)
    {
        var enabled = (_main.Setup?.AllMods ?? []).GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Any(m => m.IsEnabled), StringComparer.OrdinalIgnoreCase);
        var names = _index.Npcs.SelectMany(n => n.Looks.Select(l => l.ModName).Append(n.OriginalName))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(n => !hideDisabled || enabled.GetValueOrDefault(n, true))
            .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList();
        target.Clear();
        target.Add(AllModsFilter);
        foreach (var n in names) target.Add(n);
    }

    /// <summary>"Hide disabled" (shared with Copy faces' NPC 1 list): NPCs a disabled mod adds are hidden.</summary>
    [ObservableProperty] private bool _hideDisabled;

    partial void OnHideDisabledChanged(bool value)
    {
        var current = ModFilter;
        FillModFilters();
        ModFilter = ModFilters.Contains(current) ? current : AllModsFilter; // a disabled mod picked there goes
        RefreshLists();
        _selections.Pages.HideDisabledNpcs = value;
        _main.SaveSettings();
    }

    partial void OnShowPickedChanged(bool value) => ShowKinds();
    partial void OnShowUseModChanged(bool value) => ShowKinds();
    partial void OnShowOthersChanged(bool value) => ShowKinds();

    private void ShowKinds()
    {
        var pages = _selections.Pages;
        // The last one can't be unticked: the list would be empty. What was on is put back, before anything is redrawn or saved.
        if (!ShowPicked && !ShowUseMod && !ShowOthers)
        {
            if (pages.ShowPicked == true) ShowPicked = true;
            else if (pages.ShowUseMod == true) ShowUseMod = true;
            else ShowOthers = true;
            return;
        }
        if ((pages.ShowPicked, pages.ShowUseMod, pages.ShowOthers) == (ShowPicked, ShowUseMod, ShowOthers)) return;
        (pages.ShowPicked, pages.ShowUseMod, pages.ShowOthers) = (ShowPicked, ShowUseMod, ShowOthers);
        RefreshLists();
        _main.SaveSettings();
    }

    partial void OnShowGenericNpcsChanged(bool value)
    {
        RefreshLists();
        _selections.Pages.ShowGenericNpcs = value;
        _main.SaveSettings();
    }

    partial void OnHideSingleLookChanged(bool value)
    {
        RefreshLists();
        _selections.Pages.HideSingleLookNpcs = value;
        _main.SaveSettings();
    }

    partial void OnGenderFilterChanged(string value)
    {
        RefreshLists();
        _selections.Pages.NpcGenderFilter = SavedGender(value);
        _main.SaveSettings();
    }

    partial void OnRaceFilterChanged(string value)
    {
        RefreshLists();
        _selections.Pages.NpcRaceFilter = value;
        _main.SaveSettings();
    }

    /// <summary>A saved gender filter, or "All genders" when there's none.</summary>
    public static string GenderFilterOrAll(string? saved) => saved == "Male" ? MaleFilter : saved == "Female" ? FemaleFilter : AllGendersFilter;

    /// <summary>A saved race filter if a listed NPC still has that race, else "All races".</summary>
    public string RaceFilterOrAll(string? saved) => saved != null && Rows.Any(r => string.Equals(r.Entry.Race, saved, StringComparison.CurrentCultureIgnoreCase)) ? saved : AllRacesFilter;

    /// <summary>Races of listed NPCs not in the race filter yet, put in the order of <see cref="NpcRaces.Labels"/>. Choices already there are never removed, so a selection stays.</summary>
    private void AddRaces()
    {
        var known = RaceFilters.ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        foreach (var race in Rows.Select(r => r.Entry.Race).OfType<string>().Where(known.Add).ToList())
        {
            var at = 1;
            while (at < RaceFilters.Count && (NpcRaces.OrderOf(RaceFilters[at]), RaceFilters[at]).CompareTo((NpcRaces.OrderOf(race), race)) < 0) at++;
            RaceFilters.Insert(at, race);
        }
    }

    /// <summary>A pick or copy changed (Copy faces' NPC 2 list follows it too).</summary>
    public event Action? PicksChanged;

    /// <summary>Lists that leave out a kind of NPC show the ones that are of the others now.</summary>
    private void OnPicksChanged()
    {
        UpdateCopySources();
        if (!(ShowPicked && ShowUseMod && ShowOthers) && View != null) RefreshLists();
        PicksChanged?.Invoke();
    }

    partial void OnPictureSizeChanged(double value)
    {
        Memory.Set(ViewState.FaceMugshots, value);
    }

    partial void OnSelectedNpcChanged(NpcRowViewModel? oldValue, NpcRowViewModel? newValue)
    {
        if (_redrawing) return;
        // The NPC kept in the list for being selected goes when it doesn't fit the search and filters.
        if (View != null && (oldValue != null && !MatchesFilters(oldValue) || newValue != null && !View.Contains(newValue))) RefreshLists();
    }

    partial void OnSelectedNpcChanged(NpcRowViewModel? value)
    {
        if (_redrawing) return;
        ShowTiles(value);
        InUseChanged();
        ResetPickCommand.NotifyCanExecuteChanged();
        RemoveCopyCommand.NotifyCanExecuteChanged();
        _selectedElsewhere = true;
        if (value == null) return;
        _selections.LastSelectedNpc = value.Entry.FormKey.ToString();
        _main.SaveSettingsSoon();
    }

    private bool _selectedElsewhere;

    /// <summary>The NPC was selected on another page since Pick faces' list last showed it: the list goes to it (once). Otherwise it stays where you scrolled it.</summary>
    public bool TakeSelectedElsewhere()
    {
        var elsewhere = _selectedElsewhere;
        _selectedElsewhere = false;
        return elsewhere;
    }

    /// <summary>
    /// The picture for one look. Each one is looked up (or downloaded/generated) once; the background job and the
    /// tiles share the result, so clicking an NPC that isn't done yet simply starts its pictures right away.
    /// </summary>
    public Task<string?> GetPicture(string modName, NpcLook? look, FormKey npc)
    {
        var key = (npc, modName);
        // Until FaceFinder's list is there, nothing is rendered: FaceFinder may have this face. The look is looked
        // up again once the list arrives (the tiles are shown again then).
        if (RenderingWaits) return Task.Run(() => _main.Mugshots.GetAsync(modName, look, npc, CancellationToken.None, render: false));
        var task = _pictures.GetOrAdd(key, _ => Task.Run(() => _main.Mugshots.GetAsync(modName, look, npc, CancellationToken.None)));
        if (task.IsFaulted || task.IsCanceled) _pictures.TryRemove(key, out _);
        return task;
    }

    /// <summary>A renderer is on, but FaceFinder's list isn't there yet.</summary>
    public bool RenderingWaits => _main.Mugshots.Generator != null && _main.Settings.Generator != MugshotGeneratorKind.Off && _main.WaitingForCatalog;

    /// <summary>FaceFinder is on, but its list isn't there yet.</summary>
    public bool WaitsForFaceFinder => _main.WaitingForCatalog;

    public NotRendered WhyNotRendered(string modName, NpcLook? look, FormKey npc) => _main.Mugshots.WhyNotRendered(modName, look, npc);

    /// <summary>The picture of a FaceFinder face (from your mugshots folder if you have one, else downloaded).</summary>
    public Task<string?> GetOnlinePicture(OnlineLook online, FormKey npc)
    {
        var key = (npc, online.ChoiceKey);
        return _pictures.GetOrAdd(key, _ => Task.FromResult(_main.Mugshots.GetOnline(online.Face, npc)));
    }

    // FaceFinder pictures being downloaded, so two tiles (or the NPC opened twice) share one download.
    private readonly ConcurrentDictionary<string, Task<string?>> _webSaves = new();

    /// <summary>
    /// A FaceFinder picture not saved yet: downloaded and saved (like NPC Plugin Chooser 2), so from then on it
    /// shows straight away, also after restarting.
    /// </summary>
    public async Task<BitmapImage?> LoadWebBitmapAsync(string url, CancellationToken ct)
    {
        var save = _webSaves.GetOrAdd(url, u => Task.Run(() => _main.Mugshots.SaveWebPictureAsync(u, CancellationToken.None)));
        var path = await save;
        if (path == null) _webSaves.TryRemove(url, out _); // try again next time
        if (path == null || ct.IsCancellationRequested) return null;
        return await LoadBitmapAsync(path);
    }

    /// <summary>The file a FaceFinder picture was saved to (null: not known).</summary>
    internal string? SavedFrom(string url) => _webSaves.TryGetValue(url, out var save) && save.IsCompletedSuccessfully ? save.Result : null;

    /// <summary>A picture already on disk for this look, found without waiting (null if there's none yet).</summary>
    public string? FindSaved(string modName, NpcLook? look, FormKey npc) => _main.Mugshots.FindSaved(modName, look, npc);

    public string? FindSavedOnline(OnlineLook online, FormKey npc) => _main.Mugshots.FindSavedOnline(online.Face, npc);

    /// <summary>
    /// Reads a picture without holding up the window: one shown recently comes from memory straight away; others are
    /// read on a background thread (many at once), so opening an NPC with 100 looks doesn't stutter.
    /// </summary>
    public async Task<BitmapImage?> LoadBitmapAsync(string path)
    {
        if (_bitmaps.ContainsKey(path)) return LoadBitmap(path);
        var bmp = await Task.Run(() => ReadBitmap(path));
        if (bmp != null) Remember(path, bmp);
        return bmp;
    }

    private static BitmapImage? ReadBitmap(string path)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.DecodePixelWidth = 400;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception failure) { Core.Logging.NamLog.Failed(failure); return null; }
    }

    /// <summary>FaceFinder's faces are in the lists (they were made while "Use FaceFinder" was on, or it was turned on since).</summary>
    public bool HasFaceFinder { get; private set; }

    /// <summary>After FaceFinder's list is downloaded: adds its faces and shows them.</summary>
    public void ApplyCatalog(FaceFinderCatalog catalog)
    {
        AddOnlineLooks(catalog);
        RestoreCopiesAndNames(); // NPCs only FaceFinder has faces for are there now
        ApplyToggles();
        _pictures.Clear(); // looks FaceFinder has faces for now use those
        _webSaves.Clear(); // pictures FaceFinder changed were deleted and are downloaded again
        _bitmaps.Clear();
        _bitmapOrder.Clear();
        RefreshLists();
        ShowTiles(SelectedNpc);
        LoadTiles(OnOtherPages().Where(t => t.LookedUp).ToList(), CancellationToken.None);
        UpdateSummary();
        SaveChoices();
        _main.Favorites?.Reload(); // FaceFinder faces of mods installed since move to their real face
        StartPictureJob(); // renders only what neither your mugshots nor FaceFinder have
    }

    /// <summary>Starts rendering after FaceFinder's list couldn't be downloaded.</summary>
    public void ResumePictures()
    {
        ShowTiles(SelectedNpc); // its missing mugshots can be rendered now
        StartPictureJob();
    }

    /// <summary>
    /// Adds FaceFinder's faces from mods you don't have installed as looks, also for NPCs no installed mod changes
    /// (as long as the NPC's plugin is in your game). Saved picks of such faces are restored; when the mod has been
    /// installed since, the pick moves to its real look.
    /// </summary>
    private void AddOnlineLooks(FaceFinderCatalog catalog)
    {
        HasFaceFinder = true;
        var setup = _main.Setup!;
        var installed = setup.AllMods;
        var findInstalled = FaceFinderCatalog.InstalledModFinder(installed);
        var installedById = catalog.Mods.ToDictionary(m => m.Id, findInstalled);
        // No manager: FaceFinder mods you said you copied into Data ("I've installed it" on Summary).
        var byHand = _selections.InstalledByHand.ToHashSet();
        // A version of it that has a face for the NPC counts as installed too (see FaceFinderCatalog.IsVersionOf).
        List<OnlineLook> OnlineFor(IEnumerable<FaceFinderFace> faces, IReadOnlyList<NpcLook> looks) => faces
            .Where(f => installedById.TryGetValue(f.ModId, out var folder) && folder == null && !byHand.Contains(f.ModId) && !FaceFinderCatalog.IsBaseGame(catalog.Mod(f.ModId)!) &&
                        VersionLook(looks, catalog.Mod(f.ModId)!) == null)
            .GroupBy(f => f.ModId).Select(g => new OnlineLook(catalog.Mod(g.Key)!, g.First()))
            .OrderBy(o => o.Mod.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        var known = new HashSet<string>();
        foreach (var row in Rows)
        {
            known.Add(FaceFinderCatalog.NpcKey(row.Entry.FormKey));
            row.SetOnline(OnlineFor(catalog.FacesFor(row.Entry.FormKey), row.Entry.Looks));
            if (row.IsPicked && OnlineFaceOf(row, row.ChosenMod) is { } online) row.ChosenMod = online;
        }

        // NPCs only FaceFinder has looks for. Their plugin must be in the game, or the NPC doesn't exist there.
        var loadOrder = setup.LoadOrder.ToDictionary(k => k.FileName.String, StringComparer.OrdinalIgnoreCase);
        var saved = _selections.Choices;
        foreach (var (key, faces) in catalog.FacesByNpc)
        {
            if (known.Contains(key)) continue;
            var colon = key.IndexOf(':');
            if (!loadOrder.TryGetValue(key[(colon + 1)..], out var plugin)) continue;
            var online = OnlineFor(faces, []);
            if (online.Count == 0) continue;
            var formKey = new FormKey(plugin, uint.Parse(key[..colon], System.Globalization.NumberStyles.HexNumber));
            // The game's own record gives the name (FaceFinder's copy can hold stray line breaks); no record means
            // the NPC doesn't exist in this game.
            if (NpcScanner.FindRecord(_main.Plugins, formKey) is not { } record) continue;
            if (_main.Plugins.RaceLabel(record.Race.FormKey) is not { } raceLabel) continue;
            string? recordName;
            try { recordName = NameText.Fix(record.Name?.String); } catch (Exception failure) { Core.Logging.NamLog.Failed(failure); recordName = null; }
            var entry = new NpcEntry
            {
                FormKey = formKey,
                EditorId = record.EditorID,
                Name = CleanName(recordName) ?? CleanName(faces.Select(f => f.NpcName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))),
                IsFemale = record.Configuration.Flags.HasFlag(Mutagen.Bethesda.Skyrim.NpcConfiguration.Flag.Female),
                IsNamed = NpcScanner.IsNamed(record),
                Race = raceLabel,
                Looks = [],
                OriginalName = OriginalNameOf(plugin.FileName.String),
            };
            saved.TryGetValue(formKey.ToString(), out var c);
            var row = new NpcRowViewModel(entry, "") { IsPicked = c != null, PendingOnlinePick = c != null && OnlineLook.ModIdOf(c) != null ? c : null };
            row.SetOnline(online);
            AddRow(row);
        }

        foreach (var row in Rows.Where(r => r.PendingOnlinePick != null))
        {
            var pick = row.PendingOnlinePick!;
            row.PendingOnlinePick = null;
            var modId = OnlineLook.ModIdOf(pick)!.Value;
            if (row.Online.Any(o => o.Mod.Id == modId)) { row.ChosenMod = pick; continue; }
            // Copied into Data by hand: the face in Data now (what the game shows) is that mod's.
            if (byHand.Contains(modId)) { row.ChosenMod = NpcRowViewModel.DefaultChoice(row.Entry); continue; }
            // Installed since it was picked: use its real look.
            var folder = installedById.GetValueOrDefault(modId);
            var look = (folder == null ? null : row.Entry.Looks.FirstOrDefault(l => l.Source.Mod == folder))
                       ?? (catalog.Mod(modId) is { } mod ? VersionLook(row.Entry.Looks, mod) : null);
            if (look != null) row.ChosenMod = look.ModName;
        }
        AddRaces();
    }

    /// <summary>The NPC's face from an installed version of a FaceFinder mod (see <see cref="FaceFinderCatalog.IsVersionOf"/>), or null.</summary>
    private static NpcLook? VersionLook(IReadOnlyList<NpcLook> looks, FaceFinderMod mod) =>
        looks.FirstOrDefault(l => l.Faces.IsFace && FaceFinderCatalog.IsVersionOf(l.Source.Mod.Name, mod));

    /// <summary>A name on one line: line breaks and repeated spaces become one space.</summary>
    private static string? CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return string.Join(' ', name.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
    }

    private string OriginalNameOf(string plugin) =>
        _main.Setup!.PluginOwner(plugin)?.Name
        ?? (OriginalSources.IsGamePlugin(plugin) ? OriginalSources.BaseGameName : plugin);

    /// <summary>Reads a picture (or takes it from the recently shown ones).</summary>
    public BitmapImage? LoadBitmap(string path)
    {
        if (_bitmaps.TryGetValue(path, out var node))
        {
            _bitmapOrder.Remove(node);
            _bitmapOrder.AddFirst(node);
            return node.Value.Image;
        }
        if (ReadBitmap(path) is not { } bmp) return null;
        Remember(path, bmp);
        return bmp;
    }

    private void Remember(string key, BitmapImage bmp)
    {
        if (_bitmaps.ContainsKey(key)) return;
        _bitmaps[key] = _bitmapOrder.AddFirst((key, bmp));
        while (_bitmapOrder.Count > BitmapCacheSize)
        {
            _bitmaps.Remove(_bitmapOrder.Last!.Value.Path);
            _bitmapOrder.RemoveLast();
        }
    }

    /// <summary>
    /// With "Render all NPCs" on: renders, in the background, the pictures of looks that have none yet: no mugshot,
    /// no FaceFinder face and not rendered before. Otherwise only the NPC you open is rendered (by its tiles).
    /// </summary>
    private void StartPictureJob()
    {
        _pictureJob?.Cancel();
        var cts = _pictureJob = new CancellationTokenSource();
        var visibleFirst = View.Cast<NpcRowViewModel>().Concat(Rows).Distinct().ToList();
        var mugshots = _main.Mugshots;
        _picturesTotal = 0;
        _picturesDone = 0;
        LiveText.Set(this, "PictureProgress", () => PictureProgress = "");
        if (mugshots.Generator == null || _main.Settings.Generator == MugshotGeneratorKind.Off || !_main.Settings.RenderAllNpcs) return;
        // Until FaceFinder's list is there, it isn't known which looks it has faces for, and those are never rendered.
        if (_main.WaitingForCatalog) { LiveText.Set(this, "PictureProgress", () => PictureProgress = NamText.Get("Pick faces / Rendering waits")); return; }

        _ = Task.Run(async () =>
        {
            try
            {
                // Checking what's missing only looks at files and FaceFinder's list, so it's quick.
                var items = visibleFirst.SelectMany(r =>
                {
                    var looks = r.Entry.Looks.Select(l => (ModName: l.ModName, Look: (NpcLook?)l, r.Entry.FormKey));
                    if (r.Entry.Original == null)
                        // A templated NPC's original is the face of the NPC it borrows its look from.
                        return r.Entry.OriginalPicture is { } p ? looks.Append((ModName: r.Entry.OriginalName, Look: (NpcLook?)p, FormKey: p.Npc)) : looks;
                    return r.Entry.OriginalIsLook ? looks : looks.Append((ModName: r.Entry.OriginalName, Look: r.Entry.Original, r.Entry.FormKey));
                }).Where(i => i.Look != null && !mugshots.HasPicture(i.ModName, i.Look, i.FormKey)).ToList();
                if (cts.IsCancellationRequested) return;
                _picturesTotal = items.Count;
                Application.Current.Dispatcher.Invoke(() => { if (!cts.IsCancellationRequested) { _progressTimer.Start(); UpdatePictureProgress(); } });

                await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = cts.Token },
                    async (item, _) =>
                    {
                        try { await GetPicture(item.ModName, item.Look, item.FormKey); }
                        catch { /* already in NAM.log: written by the picture service */ }
                        Interlocked.Increment(ref _picturesDone);
                    });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void UpdatePictureProgress()
    {
        if (_picturesDone >= _picturesTotal)
        {
            _progressTimer.Stop();
            LiveText.Set(this, "PictureProgress", () => PictureProgress = _picturesTotal == 0 ? "" : NamText.Get("Pick faces / Rendered", ("count", _picturesTotal.ToString("N0"))));
            return;
        }
        LiveText.Set(this, "PictureProgress", () => PictureProgress = NamText.Get("Pick faces / Rendering", ("number", _picturesDone.ToString("N0")), ("count", _picturesTotal.ToString("N0"))));
    }

    /// <summary>"Hide mods not installed" (or "Use FaceFinder") changed: shows or hides the faces and mugshots of mods you don't have.</summary>
    public void RefreshNotInstalled()
    {
        NpcRowViewModel.HideNotInstalled = _main.Settings.HideNotInstalled;
        foreach (var row in Rows) row.RefreshLookCount();
        RefreshLists();
        ShowTiles(SelectedNpc);
    }

    private void ReadHiddenMods()
    {
        var installed = (_main.Setup?.AllMods ?? []).Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        NpcRowViewModel.Hidden = _selections.HiddenMods.Count == 0 ? HiddenMods.None
            : new(_selections.HiddenMods, m => _selections.KnownModIds.TryGetValue(m, out var id) ? id : null, _main.Mugshots.MugshotFolderOf, installed.Contains);
    }

    /// <summary>Right-click "Hide this mod's faces": the mod's faces don't show in Pick faces and Copy faces, until you unhide it in Settings.</summary>
    public void HideMod(LookTileViewModel tile)
    {
        var mod = tile.HideAs;
        if (_selections.HiddenMods.Contains(mod, StringComparer.OrdinalIgnoreCase)) return;
        _selections.HiddenMods.Add(mod);
        // Also for one that isn't installed: it stays hidden once you install it, whatever its folder is called.
        if (tile.NexusId is { } id) _selections.KnownModIds.TryAdd(mod, id);
        HiddenModsChanged($"You hid the faces of \"{mod}\".");
    }

    /// <summary>Settings, "Unhide": the mod's faces show again.</summary>
    public void UnhideMod(string mod)
    {
        _selections.HiddenMods.RemoveAll(m => string.Equals(m, mod, StringComparison.OrdinalIgnoreCase));
        HiddenModsChanged($"You unhid the faces of \"{mod}\".");
    }

    private void HiddenModsChanged(string log)
    {
        Core.Logging.NamLog.Write(log);
        ReadHiddenMods();
        foreach (var row in Rows) row.RefreshLookCount();
        RefreshLists();
        ShowTiles(SelectedNpc);
        _main.CopyFaces?.RefreshFaces();
        _main.SaveSettings();
    }

    private void ReadNoFaceFinderMods() => _main.Mugshots.WithoutFaceFinder = _selections.NoFaceFinderMods.ToHashSet(StringComparer.OrdinalIgnoreCase);

    public FaceFinderTag FaceFinderTagOf(string modName, NpcLook? look, FormKey npc, string? saved, bool online) => _main.Mugshots.TagOf(modName, look, npc, saved, online);

    /// <summary>A click on the "FF" tag: the mod's faces show the renderer's mugshots instead of FaceFinder's, or FaceFinder's again.</summary>
    public void ToggleFaceFinder(string mod)
    {
        var on = _selections.NoFaceFinderMods.RemoveAll(m => string.Equals(m, mod, StringComparison.OrdinalIgnoreCase)) > 0;
        if (!on) _selections.NoFaceFinderMods.Add(mod);
        Core.Logging.NamLog.Write($"You turned FaceFinder's mugshots {(on ? "on" : "off")} for \"{mod}\".");
        ReadNoFaceFinderMods();
        foreach (var key in _pictures.Keys.Where(k => string.Equals(k.Item2, mod, StringComparison.OrdinalIgnoreCase)).ToList()) _pictures.TryRemove(key, out _);
        // Where they are: the lists stay scrolled.
        LoadTiles(Tiles.Concat(OnOtherPages()).Where(t => t.LookedUp && string.Equals(t.ModName, mod, StringComparison.OrdinalIgnoreCase)).ToList(), CancellationToken.None);
        if (_main.Settings.RenderAllNpcs) StartPictureJob(); // the mod's other faces need one from the renderer now, or don't anymore
        _main.SaveSettings();
    }

    /// <summary>The faces on the pages that are open besides this one. (Summary looks its own up again when you open it.)</summary>
    private IEnumerable<LookTileViewModel> OnOtherPages() =>
        (_main.ModPicker?.Faces ?? []).Concat(_main.CopyFaces?.Tiles ?? []).Concat(_main.Favorites?.Items.Select(f => f.Tile) ?? []);

    /// <summary>"Render all NPCs" changed: starts or stops rendering in the background.</summary>
    public void RestartPictureJob() => StartPictureJob();

    /// <summary>After switching renderer (or picture settings), look everything up again.</summary>
    public void RestartPictures()
    {
        _pictureJob?.Cancel();
        _pictures.Clear();
        _webSaves.Clear(); // saved FaceFinder pictures may have been removed
        _bitmaps.Clear(); // a picture made again keeps its file name, so don't show the old one from memory
        _bitmapOrder.Clear();
        ShowTiles(SelectedNpc);
        StartPictureJob();
        _main.Favorites?.Reload();
    }

    private void ShowTiles(NpcRowViewModel? row)
    {
        _tileLoading?.Cancel();
        Tiles.Clear();
        if (row == null || _selectedRows.Count > 1) return; // several NPCs selected: no faces
        _tileLoading = new CancellationTokenSource();
        foreach (var tile in MakeTiles(row, row.ChosenMod, null)) Tiles.Add(tile);
        UpdateBorders(row);
        LogOpened(row);
        LoadTiles(Tiles.ToList(), _tileLoading.Token);
    }

    private readonly HashSet<FormKey> _logged = [];

    /// <summary>
    /// An NPC you open, in NAM.log once per run: everything NAM decided for it (the face the game shows and why, each face's
    /// rank, your pick, Pick mods' toggles, each tile's border, "In use"...), read from the NPC, its faces and its tiles
    /// themselves. A user reporting a problem with an NPC has opened it, so its reasons are there. Written again in a later
    /// run only when something changed.
    /// </summary>
    private void LogOpened(NpcRowViewModel row)
    {
        if (!_logged.Add(row.Entry.FormKey)) return;
        Core.Logging.SaveRecord.Open(row.Entry.FormKey.ToString());
        var ranking = new LookRanking(_main.Setup);
        // Left out: what's on its own line, the same thing again, and on-screen wording (a badge's or menu's text, which
        // NAM keeps even where it isn't shown): the values behind it are written.
        string[] wording = ["FaceFiles.HasNif", "FaceFiles.HasDds", "FaceFiles.IsFace", "NpcLook.FaceNpc", "NpcLook.ModName",
            "LookTileViewModel.InUseLabel", "LookTileViewModel.FavoriteMenuText", "LookTileViewModel.FaceFinder", "LookTileViewModel.ToolTip", "LookTileViewModel.Caption",
            "LookTileViewModel.PictureStatus", "LookTileViewModel.PictureStatusHover", "LookTileViewModel.Npc", "LookTileViewModel.Key", "NpcRowViewModel.CopyBarText",
            "NpcRowViewModel.LookCountText", "NpcRowViewModel.Details", "NpcRowViewModel.ChoiceText", "NpcRowViewModel.DisplayName"];
        var lines = new List<string>
        {
            "  NPC: " + Core.Logging.Describe.Of(row.Entry, [nameof(NpcEntry.Looks), nameof(NpcEntry.DisplayName), .. wording]),
            "  In NAM: " + Core.Logging.Describe.Of(row, [nameof(NpcRowViewModel.Entry), .. wording]),
        };
        string Tile(LookTileViewModel tile) =>
            Core.Logging.Describe.Of(tile, [nameof(LookTileViewModel.Look), nameof(LookTileViewModel.Row), nameof(LookTileViewModel.ModName), nameof(LookTileViewModel.ModPage), nameof(LookTileViewModel.HasModPage), .. wording]);
        // Each face with its tile on one line; tiles of no face here (FaceFinder's, a missing pick) on their own.
        foreach (var look in row.Entry.Looks)
        {
            var tile = Tiles.FirstOrDefault(t => t.Look == look);
            lines.Add($"  Face from {look.ModName} ({(look.Faces.HasNif ? ranking.Why(look) : "no face mesh")}): " +
                      Core.Logging.Describe.Of(look, [nameof(NpcLook.Source), nameof(NpcLook.Npc), .. wording]) +
                      (tile == null ? NpcRowViewModel.Hidden.Has(look.ModName) ? " | no tile: you hid this mod's faces" : " | no tile" : " | tile: " + Tile(tile)));
        }
        foreach (var tile in Tiles.Where(t => t.Look == null || !row.Entry.Looks.Contains(t.Look)))
            lines.Add($"  Tile \"{tile.Caption}\" ({tile.ModName}): " + Tile(tile));
        // What the last Save handed the game part for it (every file and its look), as Save wrote it down.
        lines.AddRange(Core.Logging.SaveRecord.Of(row.Entry.FormKey.ToString(), PicksProfiles.FolderOf(_main.Settings.PicksProfileInUse?.Id)));
        var id = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines))))[..10];
        var who = $"{row.Entry.DisplayName} ({row.Entry.FormKey})";
        if (Core.Logging.NamLog.Contains($"(#{id})"))
        {
            Core.Logging.NamLog.Write($"You opened {who}: same as before (#{id}).");
            return;
        }
        Core.Logging.NamLog.Write($"You opened {who} (#{id}):");
        foreach (var line in lines) Core.Logging.NamLog.Write(line);
    }

    /// <summary>
    /// Pick faces' borders: amber your pick, teal the face a "Use for its NPCs" mod gives it, white the face the game shows
    /// now (only for an NPC you didn't pick, with no "Use" mod face: otherwise it's not the face it gets). A face from a "Don't use" mod's skip gets none: nothing was picked. A "Don't use" mod's face gets no white
    /// border either: its faces are never used.
    /// </summary>
    private void UpdateBorders(NpcRowViewModel row)
    {
        foreach (var tile in Tiles)
            tile.Border = tile.IsSelected && row.IsPicked ? TileBorder.Picked
                : tile.IsSelected && row.IsTeal ? TileBorder.UseMod
                : GameShows(row, tile) ? TileBorder.GameShown
                : TileBorder.None;
    }

    /// <summary>The tile is the face the game shows on an NPC you set no face for (see <see cref="UpdateBorders"/>); none for an NPC that isn't in the profile's game.</summary>
    private bool GameShows(NpcRowViewModel row, LookTileViewModel tile) =>
        !row.IsPicked && !row.IsTeal && !row.Entry.OnlyToCopy && NpcRowViewModel.DefaultChoice(row.Entry) is var shown
        && !_selections.DontUseMods.Contains(shown) && IsFace(tile, shown);

    /// <summary>The tile is the face NPC 2 has in game without you setting one: as in Pick faces, but not with a face copied onto it.</summary>
    internal bool IsOwnFaceInGame(NpcRowViewModel row, LookTileViewModel tile) => !row.HasCopy && GameShows(row, tile);

    /// <summary>The tile is the NPC's face with this pick key (a mod that adds the NPC shows its original as its own face).</summary>
    private static bool IsFace(LookTileViewModel tile, string key) => tile.Kind switch
    {
        TileKind.Look => tile.ModName == key || key.Length == 0 && tile.IsOwnModLook,
        TileKind.Original => key.Length == 0,
        TileKind.Online => tile.OnlineLook!.ChoiceKey == key,
        _ => false,
    };

    /// <summary>
    /// The tiles of an NPC's faces, with the one of <paramref name="chosen"/> (a pick key) selected (none when null).
    /// A click picks the face for the NPC, or runs <paramref name="onClick"/> when given. Faces of hidden mods are left out,
    /// but never the chosen one: it was given (Pick faces, without <paramref name="onClick"/>, also passes the face an NPC you
    /// set nothing for has in game; <see cref="NpcRowViewModel.HiddenFaces"/> tells those apart).
    /// </summary>
    public List<LookTileViewModel> MakeTiles(NpcRowViewModel row, string? chosen, Action<LookTileViewModel>? onClick)
    {
        var tiles = new List<LookTileViewModel>();
        var entry = row.Entry;
        var hidden = row.HiddenFaces();
        // An NPC a mod you don't have adds: its own face is that mod's face, "Not installed" (its original is that face).
        var ownFace = OwnFaceKey(row);
        if (ownFace != null && chosen?.Length == 0) chosen = ownFace;
        bool Hides(string key) => hidden.Contains(row.Same(key)) && !(onClick != null && chosen != null && row.Same(chosen) == row.Same(key));
        foreach (var look in entry.Looks.Where(l => !Hides(l.ModName)))
        {
            bool own = entry.OriginalIsLook && look == entry.Original;
            tiles.Add(new LookTileViewModel(this, look.ModName, look, entry.FormKey, TileKind.Look)
            {
                IsOwnModLook = own,
                Row = row,
                IsSelected = chosen == look.ModName || (own && chosen?.Length == 0),
                OnClick = onClick,
            });
        }
        if (!entry.OriginalIsLook && ownFace == null && !Hides(""))
            tiles.Add(OriginalTile(row, chosen, onClick));
        foreach (var online in row.Online.Where(o => !NpcRowViewModel.HideNotInstalled || o.ChoiceKey == row.ChosenMod || o.ChoiceKey == chosen || o.ChoiceKey == ownFace).Where(o => !Hides(o.ChoiceKey)))
            tiles.Add(new LookTileViewModel(this, online.Mod.Name, null, entry.FormKey, TileKind.Online)
            {
                OnlineLook = online,
                Row = row,
                IsSelected = chosen == online.ChoiceKey,
                OnClick = onClick,
            });
        var unavailable = UnavailableTiles(row, onClick).ToList();
        // The picked face of a mod that isn't installed anymore stays, amber "Not installed", with its mugshot if you
        // have one (instead of a red tile for that mugshot).
        var missing = new List<string>();
        if (ownFace != null && OnlineLook.ModIdOf(ownFace) == null && !Hides(ownFace)) missing.Add(ownFace);
        if (chosen != null && chosen != ownFace && OnlineLook.ModIdOf(chosen) == null && PickKeys.IsMissing(chosen, entry.Looks)) missing.Add(chosen);
        foreach (var key in missing)
        {
            var name = PickKeys.NameOf(key);
            // A renamed mod's mugshots are in a folder with the name the mod had on Nexus.
            var nexusName = PickKeys.NexusIdOf(key) is { } nexus ? _main.Catalog?.Mods.FirstOrDefault(m => m.NexusId == nexus)?.Name : null;
            var mugshot = unavailable.FirstOrDefault(t => string.Equals(t.ModName, _main.Mugshots.MugshotFolderOf(name), StringComparison.OrdinalIgnoreCase) ||
                nexusName != null && FaceFinderCatalog.Normalize(t.ModName) == FaceFinderCatalog.Normalize(nexusName));
            if (mugshot != null) unavailable.Remove(mugshot);
            tiles.Add(new LookTileViewModel(this, name, null, entry.FormKey, TileKind.Missing)
            {
                MissingKey = key,
                MugshotPath = mugshot?.MugshotPath,
                IsSelected = key == chosen,
                OnClick = onClick,
                Row = row,
            });
        }
        // Hidden only now: a picked face above still uses its mugshot.
        tiles.AddRange(unavailable.Where(t => (!NpcRowViewModel.HideNotInstalled || !t.IsOfModNotInstalled) && !NpcRowViewModel.Hidden.HasFolder(t.ModName)));
        return tiles;
    }

    /// <summary>
    /// For an NPC a mod you don't have adds: its own face, as that mod's pick key (its FaceFinder face when FaceFinder has
    /// it, so it's one "Not installed" tile). Null for any other NPC.
    /// </summary>
    public string? OwnFaceKey(NpcRowViewModel row)
    {
        if (!row.Entry.NotInstalled) return null;
        _selections.KnownNpcs.TryGetValue(row.Entry.FormKey.ToString(), out var known);
        if (known?.NexusId is { } id)
            return row.Online.FirstOrDefault(o => o.Mod.NexusId == id)?.ChoiceKey ?? $"nexus:{id}:{row.Entry.OriginalName}";
        return row.Online.FirstOrDefault(o => FaceFinderCatalog.Normalize(o.Mod.Name) == FaceFinderCatalog.Normalize(row.Entry.OriginalName))?.ChoiceKey
            ?? row.Entry.OriginalName;
    }

    /// <summary>One of an NPC's faces by pick key ("" the original), as a tile with its picture; null when it has none.</summary>
    public LookTileViewModel? FaceTile(NpcRowViewModel row, string key) =>
        MakeTiles(row, key, _ => { }).FirstOrDefault(t => t.IsSelected);

    /// <summary>Starts loading the tiles' pictures (and finding pluginless faces' plugins).</summary>
    public void LoadTiles(IReadOnlyList<LookTileViewModel> tiles, CancellationToken ct)
    {
        _ = ThenCheck(tiles.Select(tile => tile.LoadImageAsync(ct)).ToList());
        _ = FindFacePluginsAsync(tiles.Where(t => t.Kind == TileKind.Look && t.Look is { IsFacesOnly: true }).ToList(), ct);
    }

    // LoadImageAsync never fails: it says so itself.
    private async Task ThenCheck(List<Task> loading)
    {
        await Task.WhenAll(loading);
        _main.CheckScreenSoon();
    }

    private IReadOnlyList<NpcLook> FacesOf(FormKey npc) => _index.Npcs.FirstOrDefault(n => n.FormKey == npc)?.Looks ?? [];

    /// <summary>Finds, for each pluginless look shown, the plugin its face was made for (see <see cref="FacePlugins"/>).</summary>
    private async Task FindFacePluginsAsync(List<LookTileViewModel> tiles, CancellationToken ct)
    {
        if (tiles.Count == 0) return;
        try
        {
            var finder = await _main.FacePlugins;
            foreach (var tile in tiles)
            {
                var plugin = await Task.Run(() => finder.PluginFor(tile.Look!, FacesOf(tile.Look!.FaceNpc)), ct);
                if (ct.IsCancellationRequested) return;
                tile.FacePlugin = plugin?.FileName.String;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Core.Logging.NamLog.Repeated("Finding face plugins failed", "Finding face plugins failed: " + ex); }
    }

    /// <summary>
    /// The tile for the NPC's own look. An NPC whose look comes from another NPC (a template) shows that NPC's face;
    /// one whose template is a leveled list gets a random face in game, so there's no single face to show.
    /// </summary>
    private LookTileViewModel OriginalTile(NpcRowViewModel row, string? chosen, Action<LookTileViewModel>? onClick)
    {
        var entry = row.Entry;
        var (borrowed, random) = (entry.OriginalBorrowedFrom, entry.OriginalIsRandom);
        if (entry.Original == null && borrowed == null && !random && entry.Looks.Count == 0 &&
            NpcScanner.FindRecord(_main.Plugins, entry.FormKey) is { } record && NpcScanner.IsTemplatedForLooks(record))
            (borrowed, random) = NpcScanner.LookSource(_main.Plugins, record); // an NPC only FaceFinder has looks for
        var pictureNpc = entry.Original == null ? entry.OriginalPicture?.Npc ?? borrowed ?? entry.FormKey : entry.FormKey;
        return new LookTileViewModel(this, entry.OriginalName, entry.Original ?? entry.OriginalPicture, pictureNpc, TileKind.Original)
        {
            IsSelected = chosen?.Length == 0,
            OnClick = onClick,
            Row = row,
            OriginalNoteText = random ? () => NamText.Get("Pick faces / Original, random face") : null,
            NoPictureTextOf = random ? () => NamText.Get("Pick faces / Random face in game") : null,
            OriginalNoteToolTipText = random
                ? () => NamText.Get("Pick faces / Random face (tooltip)")
                : borrowed != null ? () => NamText.Get("Pick faces / Another NPC's face (tooltip)") : null,
        };
    }

    /// <summary>Mugshots in your mugshot folder of mods that aren't loaded: shown like the others, but can't be picked.</summary>
    private IEnumerable<LookTileViewModel> UnavailableTiles(NpcRowViewModel row, Action<LookTileViewModel>? onClick)
    {
        var entry = row.Entry;
        var mugshots = _main.Mugshots;
        // Skyrim Special Edition (and NPC2's "Skyrim" and "Creation Club") isn't a mod: its folders are only ever the original look.
        var shown = entry.Looks.Select(l => mugshots.MugshotFolderOf(l.ModName))
            .Append(mugshots.MugshotFolderOf(entry.OriginalName))
            .Append(OriginalSources.BaseGameName).Concat(OriginalSources.OlderBaseGameFolders)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A FaceFinder tile already shows that mod (and uses this mugshot as its picture).
        var online = row.Online.Select(o => FaceFinderCatalog.Normalize(o.Mod.Name)).ToHashSet();
        shown.UnionWith(mugshots.FindAllMugshots(entry.FormKey).Select(m => m.Folder).Where(f => online.Contains(FaceFinderCatalog.Normalize(f))));
        var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mod in _main.Setup?.AllMods ?? []) installed.TryAdd(mugshots.MugshotFolderOf(mod.Name), mod.Name);
        foreach (var (folder, picture) in mugshots.FindAllMugshots(entry.FormKey))
        {
            if (shown.Contains(folder)) continue;
            // Every installed mod with faces is loaded, so an installed one here just has no face for this NPC.
            var (reason, message) = installed.TryGetValue(folder, out var mod)
                ? ((Func<string>)(() => NamText.Get("Pick faces / No face for this NPC")), (Func<string>)(() => NamText.Get("Pick faces / No face for this NPC (tooltip)", ("mod", mod))))
                : (() => NamText.Get("Pick faces / Not installed"), () => NamText.Get("Pick faces / Mugshot of uninstalled mod (tooltip)", ("mod", folder)));
            yield return new LookTileViewModel(this, folder, null, entry.FormKey, TileKind.Unavailable)
            {
                MugshotPath = picture,
                Row = row,
                UnavailableReasonText = reason,
                UnavailableMessageText = message,
                IsOfModNotInstalled = mod == null,
                FolderOf = mod,
                OnClick = onClick,
            };
        }
    }

    public bool IsFavorite(LookTileViewModel tile) => tile.Row != null && _main.Favorites?.Contains(tile.Row, tile.Key) == true;

    public void ToggleFavorite(LookTileViewModel tile) => _main.Favorites?.Toggle(tile);

    /// <summary>Faces on show say "Add to favorites" or "Remove from favorites" as they are now.</summary>
    public void RefreshFavoriteMenus()
    {
        foreach (var tile in Tiles.Concat(_main.CopyFaces?.Tiles ?? []).Concat(_main.ModPicker?.Faces ?? [])) tile.RefreshFavorite();
    }

    /// <summary>A face by pick key, moved to the installed mod's face when it's a FaceFinder face of a mod installed since.</summary>
    public string InstalledFaceOrSame(NpcRowViewModel row, string face) => InstalledFace(row, face) ?? OnlineFaceOf(row, face) ?? face;

    /// <summary>The search or a filter hides the NPC a favorite takes you to: they're cleared, so it shows in the list.</summary>
    public void ShowInLists(NpcRowViewModel row)
    {
        if (View.Cast<NpcRowViewModel>().Contains(row)) return;
        SearchText = "";
        ModFilter = AllModsFilter;
        GenderFilter = AllGendersFilter;
        RaceFilter = AllRacesFilter;
        ShowPicked = ShowUseMod = ShowOthers = true;
        if (!View.Cast<NpcRowViewModel>().Contains(row)) { HideSingleLook = false; HideDisabled = false; ShowGenericNpcs = true; }
    }

    /// <summary>
    /// A favorite of the NPC itself: shows the NPC in Pick faces and picks that face for it, taking off a face copied
    /// onto it, so it's the face the NPC uses.
    /// </summary>
    public void PickFace(NpcRowViewModel row, string key)
    {
        if (row.Copy != null) SetCopy(row, null);
        ShowInLists(row);
        SelectedNpc = row;
        if (Tiles.FirstOrDefault(t => t.Key == key && !t.IsUnavailable) is { } tile) Choose(tile);
        else
        {
            // A FaceFinder face hidden by "Hide not installed": picked all the same, and shown now that it's the pick.
            row.ChosenMod = key;
            row.IsPicked = true;
            ShowTiles(row);
            UpdateSummary();
            SaveChoices();
            OnPicksChanged();
        }
    }

    /// <summary>A click on the face that's already picked: the NPC list scrolls to the NPC (if it isn't on screen).</summary>
    public event Action? ScrollToSelectedRequested;

    public void Choose(LookTileViewModel tile)
    {
        if (SelectedNpc == null) return;
        if (tile.IsUnavailable)
        {
            Views.Message.Show(Application.Current.MainWindow!, tile.UnavailableMessage, AppSettings.AppName);
            return;
        }
        if (tile.IsSelected && SelectedNpc.IsPicked) // your pick already (also a picked face whose mod isn't installed): the list goes to its NPC
        {
            ScrollToSelectedRequested?.Invoke();
            return;
        }
        // The face it had only showed because the NPC had it: it hides now.
        var hides = NpcRowViewModel.HideNotInstalled && (SelectedNpc.ChosenOnline != null || SelectedNpc.IsMissingPick);
        SetPick(SelectedNpc, tile.Key);
        foreach (var t in Tiles) t.IsSelected = t == tile;
        UpdateBorders(SelectedNpc);
        var hidden = SelectedNpc.HiddenFaces();
        if (hides || Tiles.Any(t => hidden.Contains(SelectedNpc.Same(t.Key)))) ShowTiles(SelectedNpc);
        UpdateSummary();
        SaveChoices();
        OnPicksChanged();
    }

    /// <summary>
    /// Picks a face for an NPC (amber). The face a "Use for its NPCs" mod gives it already isn't a pick: it stays teal
    /// (and a pick it had is undone).
    /// </summary>
    private void SetPick(NpcRowViewModel row, string key)
    {
        row.ChosenMod = key;
        row.IsPicked = !(row.UseMod != null && key == ToggledChoice(row));
    }

    /// <summary>The NPCs selected in the list (several with Ctrl or Shift: then no faces show).</summary>
    private List<NpcRowViewModel> _selectedRows = [];

    public void SetSelectedRows(IEnumerable<NpcRowViewModel> rows)
    {
        var several = _selectedRows.Count > 1;
        _selectedRows = rows.ToList();
        if (several != _selectedRows.Count > 1) ShowTiles(SelectedNpc);
        ResetPickCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Right-click "Use this mod for all its NPCs": the mod's toggle in Pick mods turns teal. Your picks stay.</summary>
    public void UseModForAll(LookTileViewModel tile)
    {
        if (tile.CanUseForAll) SetToggle(tile.ModName, ModToggle.Use);
    }

    /// <summary>Right-click "Don't use this mod for all its NPCs": the mod's toggle in Pick mods turns red. Your picks stay.</summary>
    public void DontUseModForAll(LookTileViewModel tile)
    {
        if (tile.CanUseForAll) SetToggle(tile.ModName, ModToggle.DontUse);
    }

    /// <summary>A face mod's toggle in Pick mods.</summary>
    public ModToggle ToggleOf(string mod) =>
        _selections.UseMods.Contains(mod) ? ModToggle.Use : _selections.DontUseMods.Contains(mod) ? ModToggle.DontUse : ModToggle.Off;

    /// <summary>Sets a face mod's toggle. A mod turned teal goes to the bottom of Loadorder's teal mods (it wins).</summary>
    public void SetToggle(string mod, ModToggle state) => SetToggles([mod], state);

    /// <summary>Sets several face mods' toggles at once (several mods selected in Pick mods).</summary>
    public void SetToggles(IEnumerable<string> mods, ModToggle state)
    {
        var selections = _selections;
        var changed = false;
        foreach (var mod in mods)
        {
            if (ToggleOf(mod) == state) continue;
            selections.UseOrderKept = UseOrder.Follow(selections.UseOrderKept, selections.UseMods);
            selections.UseMods.Remove(mod);
            selections.DontUseMods.Remove(mod);
            // Teal again: back in the spot it had in Loadorder.
            if (state == ModToggle.Use) selections.UseMods.Insert(UseOrder.SpotFor(selections.UseOrderKept, selections.UseMods, mod), mod);
            else if (state == ModToggle.DontUse) selections.DontUseMods.Add(mod);
            selections.UseOrderKept = UseOrder.Follow(selections.UseOrderKept, selections.UseMods);
            changed = true;
        }
        if (changed) OnTogglesChanged();
    }

    /// <summary>Loadorder dragged into a new order (the later one wins).</summary>
    public void SetUseOrder(IReadOnlyList<string> order)
    {
        var selections = _selections;
        if (order.SequenceEqual(selections.UseMods)) return;
        selections.UseMods = order.ToList();
        selections.UseOrderKept = UseOrder.Follow(selections.UseOrderKept, selections.UseMods);
        OnTogglesChanged();
    }

    /// <summary>Pick mods' toggles changed (in Pick mods, or from a right-click here).</summary>
    public event Action? TogglesChanged;

    private void OnTogglesChanged()
    {
        ApplyToggles();
        ShowTiles(SelectedNpc);
        UpdateSummary();
        _main.SaveSettings();
        OnPicksChanged();
        TogglesChanged?.Invoke();
    }

    /// <summary>
    /// Gives every NPC you didn't pick its face from Pick mods' toggles (see <see cref="ModToggles"/>): a "Use for its
    /// NPCs" mod's face, else what the game shows, skipping every "Don't use" mod. Your picks stay.
    /// </summary>
    private void ApplyToggles()
    {
        if (_main.Setup == null) return;
        var selections = _selections;
        var dontUse = selections.DontUseMods.ToHashSet();
        var ranking = new LookRanking(_main.Setup);
        foreach (var row in Rows)
        {
            var face = ModToggles.Decide(row.Entry, selections.UseMods, dontUse, ranking);
            row.UseMod = face.UseMod;
            row.SkippedMod = face.SkippedMod;
            if (!row.IsPicked) row.ChosenMod = face.Choice;
        }
    }

    /// <summary>
    /// Once per profile (with toggles set): the old right-click "Use / Don't use this mod for all its NPCs" saved its
    /// result as a pick for every NPC of the mod. Those picks are the face the toggles give now, so they're taken off;
    /// the NPCs keep the same face, from the toggles.
    /// </summary>
    private void ClearOldModPicks()
    {
        var selections = _selections;
        if (selections.OldModPicksCleared || _main.Setup == null || selections.UseMods.Count + selections.DontUseMods.Count == 0) return;
        var cleared = 0;
        var dontUse = selections.DontUseMods.ToHashSet();
        var ranking = new LookRanking(_main.Setup);
        foreach (var row in Rows.Where(r => r.IsPicked && r.PendingOnlinePick == null && (r.UseMod != null || r.SkippedMod != null)))
        {
            // The old "Don't use" saved what the game shows without that mod; the old "Use" saved the mod's face.
            var oldDontUse = dontUse.Contains(NpcRowViewModel.DefaultChoice(row.Entry)) && row.ChosenMod == ModToggles.Decide(row.Entry, [], dontUse, ranking).Choice;
            if (!oldDontUse && row.ChosenMod != ToggledChoice(row)) continue;
            row.ChosenMod = ToggledChoice(row);
            row.IsPicked = false;
            selections.Choices.Remove(row.Entry.FormKey.ToString());
            cleared++;
        }
        selections.OldModPicksCleared = true;
        MugshotService.Log($"Took off {cleared} old picks the toggles in Pick mods give now.");
        _main.SaveSettings();
    }

    /// <summary>The face an NPC gets when you don't pick one: from Pick mods' toggles, else what the game shows.</summary>
    private string ToggledChoice(NpcRowViewModel row) => _main.Setup == null ? NpcRowViewModel.DefaultChoice(row.Entry)
        : ModToggles.Decide(row.Entry, _selections.UseMods, _selections.DontUseMods.ToHashSet(), new LookRanking(_main.Setup)).Choice;

    public void LinkMugshotFolder(string modName)
    {
        var settings = _main.Settings;
        Directory.CreateDirectory(settings.EffectiveMugshotsFolder);
        var dialog = new OpenFolderDialog { Title = ColorText.Plain(NamText.Get("Pick faces · pop-ups / Mugshot folder (window title)", ("mod", modName))), InitialDirectory = settings.EffectiveMugshotsFolder };
        if (dialog.ShowDialog() == true) UseMugshotFolder(modName, Path.GetFileName(dialog.FolderName));
    }

    /// <summary>The mod's mugshots are in this folder of your mugshots folder from now on.</summary>
    public void UseMugshotFolder(string modName, string folder)
    {
        _main.Settings.MugshotFolderLinks[modName] = folder;
        _main.SaveSettings();
        foreach (var key in _pictures.Keys.Where(k => k.Item2 == modName).ToList()) _pictures.TryRemove(key, out _);
        ShowTiles(SelectedNpc);
        // The mod's faces on the other pages and in favorites get their new mugshots where they are (lists stay scrolled).
        LoadTiles(_tracked.Select(w => w.TryGetTarget(out var tile) ? tile : null).OfType<LookTileViewModel>()
            .Where(t => t.LoadedAt != null && string.Equals(t.ModName, modName, StringComparison.OrdinalIgnoreCase)).ToList(), CancellationToken.None);
    }

    internal static string SummaryText(int picked) => picked == 1 ? NamText.Get("Pick faces / 1 face picked") : NamText.Get("Pick faces / Faces picked", ("count", picked.ToString("N0")));

    private void UpdateSummary()
    {
        var picked = Rows.Count(r => r.IsPicked);
        LiveText.Set(this, "Summary", () => Summary = SummaryText(picked));
        ResetPickCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Picked looks from mods you don't have installed, by mod, with how many NPCs wait on each.</summary>
    public List<(FaceFinderMod Mod, List<string> Npcs)> OnlinePicks() => Rows
        .Select(r => (Row: r, Online: r.Copy is { } copy ? copy.From.Online.FirstOrDefault(o => o.ChoiceKey == copy.Face) : r.ChosenOnline))
        .Where(p => p.Online != null)
        .GroupBy(p => p.Online!.Mod.Id)
        .Select(g => (g.First().Online!.Mod, g.Select(p => p.Row.DisplayName).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList()))
        .OrderBy(p => p.Mod.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>
    /// Picked faces of mods that aren't installed anymore, by mod: the mod's name, its Nexus ID if it has one, and the
    /// NPCs waiting on it. A copy on an NPC counts instead of its own pick, as in Save.
    /// </summary>
    public List<(string Name, string? Url, List<string> Npcs)> MissingPicks() => Rows
        .Select(r => (Row: r, Key: r.Copy is { } copy
            ? (OnlineLook.ModIdOf(copy.Face) == null && PickKeys.IsMissing(copy.Face, copy.From.Entry.Looks) ? copy.Face : null)
            : r.IsMissingPick && r.PendingOnlinePick == null ? r.ChosenMod : null))
        .Where(p => p.Key != null && !FaceModInstalled(p.Row, p.Key))
        .Select(p => (Mod: PickKeys.NameOf(p.Key!), Url: Core.Environment.ModFolder.NexusPage(PickKeys.NexusIdOf(p.Key!)), Npc: p.Row.DisplayName))
        .GroupBy(p => p.Mod, StringComparer.OrdinalIgnoreCase)
        .Select(g => (g.Key, g.Select(p => p.Url).FirstOrDefault(u => u != null),
            g.Select(p => p.Npc).Distinct().OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToList()))
        .OrderBy(p => p.Key, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>
    /// A face on an NPC (or copied from one) that a mod you don't have adds: it has no faces now, so every face looks
    /// missing, but only a face whose own mod isn't installed is one to install. The NPC's mod itself never is.
    /// </summary>
    private bool FaceModInstalled(NpcRowViewModel row, string? face)
    {
        var from = row.Copy is { } c ? c.From : row;
        if (face == null || !from.Entry.NotInstalled || _main.Setup is not { } setup) return false;
        var name = PickKeys.NameOf(face);
        return setup.AllMods.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Remembers who the NPCs you set something for are and which mod adds them, for when that mod isn't installed.</summary>
    private void RememberNpcs()
    {
        var s = _selections;
        if (_main.Setup is not { } setup) return;
        var byKey = Rows.ToDictionary(r => r.Entry.FormKey.ToString(), StringComparer.OrdinalIgnoreCase);
        Dictionary<string, Core.Environment.ModFolder>? mods = null;
        Dictionary<string, Core.Environment.ModFolder> Mods() => mods ??= setup.AllMods.GroupBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var key in SetKeys())
        {
            if (!byKey.TryGetValue(key, out var row) || row.Entry.NotInstalled) continue;
            var e = row.Entry;
            if (s.KnownNpcs.TryGetValue(key, out var known) && known.Mod == e.OriginalName && known.Name == e.DisplayName && known.Race == e.Race) continue;
            s.KnownNpcs[key] = new KnownNpc
            {
                Name = e.DisplayName, Mod = e.OriginalName, NexusId = Mods().TryGetValue(e.OriginalName, out var info) ? info.NexusId : null,
                EditorId = e.EditorId, IsFemale = e.IsFemale, IsNamed = e.IsNamed, Race = e.Race,
            };
        }
    }

    /// <summary>The NPCs you set something for in any step: picks, copies (both NPCs), names, favorites.</summary>
    private IEnumerable<string> SetKeys()
    {
        var s = _selections;
        return s.Choices.Keys.Concat(s.Copies.Keys).Concat(s.Copies.Values.Select(c => c.From)).Concat(s.Names.Keys)
            .Concat(s.Favorites.Select(f => f.From)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// NPCs you set something for that a mod you don't have adds: listed as NAM last saw them, their faces "Not installed",
    /// so nothing you set disappears. They're back to normal once the mod is installed.
    /// </summary>
    private void AddNotInstalledNpcs(NpcIndex index)
    {
        if (_main.Setup is not { } setup) return;
        var s = _selections;
        var listed = index.Npcs.Select(n => n.FormKey.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plugins = setup.AllMods.SelectMany(m => m.TopLevelFiles).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var key in SetKeys())
        {
            // Its plugin is in one of your mods: not this (a creature, or an NPC gone from its mod since).
            if (listed.Contains(key) || !FormKey.TryFactory(key, out var formKey) || plugins.Contains(formKey.ModKey.FileName.String)) continue;
            s.KnownNpcs.TryGetValue(key, out var known);
            var name = known?.Name is { Length: > 0 } n ? n : s.Names.TryGetValue(key, out var custom) ? custom : null;
            var entry = new NpcEntry
            {
                FormKey = formKey,
                Name = name,
                NameText = () => NamText.Get("Pick faces / Unknown NPC", ("plugin", formKey.ModKey.FileName)),
                EditorId = known?.EditorId,
                IsFemale = known?.IsFemale ?? false,
                IsNamed = known?.IsNamed ?? true,
                Race = known?.Race,
                Looks = [],
                OriginalName = known?.Mod is { Length: > 0 } mod ? mod : formKey.ModKey.FileName.String,
                OnlyToCopy = true,
                NotInstalled = true,
            };
            s.Choices.TryGetValue(key, out var c);
            var online = c != null && OnlineLook.ModIdOf(c) != null;
            AddRow(new NpcRowViewModel(entry, c == null || online ? "" : PickKeys.Load(c, entry.Looks)) { IsPicked = c != null, PendingOnlinePick = online ? c : null });
        }
    }

    /// <summary>
    /// The picks as Save needs them. An NPC with a face copied onto it gets that face (a look of the other
    /// NPC); its pick here waits until the copy is removed.
    /// </summary>
    public Dictionary<FormKey, NpcLook> GetChoices()
    {
        var choices = new Dictionary<FormKey, NpcLook>();
        foreach (var row in Rows)
        {
            // Not in the game: only what you set, so it's there once the NPC's mod is on.
            if (row.Entry.OnlyToCopy && !(row.IsSet && CanSaveFace(row))) continue;
            var look = row.Copy is { } copy ? copy.From.CopyableLook(copy.Face) : row.ChosenLook;
            if (look != null) choices[row.Entry.FormKey] = look;
        }
        return choices;
    }

    /// <summary>
    /// Whether Save can write the NPC's face: it's in the game, or the mod that adds it is installed but off (its face is
    /// there as soon as that mod is on, without another Save).
    /// </summary>
    public bool CanSaveFace(NpcRowViewModel row) =>
        !row.Entry.OnlyToCopy || !row.Entry.NotInstalled && _main.Setup?.ResolvePluginPath(row.Entry.FormKey.ModKey.FileName) != null;

    /// <summary>The names you gave NPCs, as Save needs them.</summary>
    public Dictionary<FormKey, string> GetNames() =>
        Rows.Where(r => r.CustomName != null && !r.Entry.NotInstalled).ToDictionary(r => r.Entry.FormKey, r => r.CustomName!);

    public int CopiedCount => Rows.Count(r => r.HasCopy);
    public int RenamedCount => Rows.Count(r => r.CustomName != null);
    private bool AnyRenamed() => Rows.Any(r => r.CustomName != null);

    private void AddRow(NpcRowViewModel row)
    {
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NpcRowViewModel.CustomName)) SaveName(row);
            if (e.PropertyName is nameof(NpcRowViewModel.IsPicked) or nameof(NpcRowViewModel.ChosenMod) or nameof(NpcRowViewModel.UseMod)
                or nameof(NpcRowViewModel.Copy) or nameof(NpcRowViewModel.CustomName)) InUseChanged();
        };
        Rows.Add(row);
    }

    /// <summary>Puts back saved copies and names, for NPCs (and copied-from NPCs) that are in the list now.</summary>
    private void RestoreCopiesAndNames()
    {
        var byKey = Rows.ToDictionary(r => r.Entry.FormKey.ToString(), StringComparer.OrdinalIgnoreCase);
        var selections = _selections;
        foreach (var (key, copy) in selections.Copies.ToList())
        {
            if (!byKey.TryGetValue(key, out var row) || row.Copy != null || !byKey.TryGetValue(copy.From, out var from)) continue;
            // A face of a mod that isn't installed stays copied (as "Not installed"); a renamed one is found by its Nexus ID.
            row.Copy = (from, OnlineLook.ModIdOf(copy.Face) == null ? PickKeys.Load(copy.Face, from.Entry.Looks) : copy.Face);
        }
        // A FaceFinder face of a mod installed since it was copied: the copy moves to the mod's real face.
        foreach (var row in Rows.ToList())
            if (row.Copy is { } c && (InstalledFace(c.From, c.Face) ?? OnlineFaceOf(c.From, c.Face)) is { } moved) SetCopy(row, (c.From, moved));
        foreach (var (key, name) in selections.Names)
            if (byKey.TryGetValue(key, out var row) && row.CustomName == null) row.CustomName = name;
        ResetNamesCommand.NotifyCanExecuteChanged();
        UpdateCopySources();
    }

    /// <summary>Marks the NPCs a face was copied from (see <see cref="NpcRowViewModel.IsCopiedFrom"/>).</summary>
    private void UpdateCopySources()
    {
        var sources = Rows.Where(r => r.Copy != null).Select(r => r.Copy!.Value).ToLookup(c => c.From, c => c.Face);
        foreach (var row in Rows)
        {
            row.IsCopiedFrom = sources.Contains(row);
            row.CopiedFaces = row.IsCopiedFrom ? sources[row].ToHashSet() : [];
            if (row.Entry.NotInstalled) row.OwnFaceOf ??= OwnFaceKey;
        }
    }

    /// <summary>
    /// A pick of a mod that isn't installed (saved with its Nexus ID) that FaceFinder has a face for: that FaceFinder face's
    /// key, so it's one "Not installed" tile with FaceFinder's picture instead of two. Null when it's not that.
    /// </summary>
    private static string? OnlineFaceOf(NpcRowViewModel row, string face) =>
        PickKeys.NexusIdOf(face) is { } nexus && PickKeys.IsMissing(face, row.Entry.Looks) && row.Online.FirstOrDefault(o => o.Mod.NexusId == nexus) is { } online
            ? online.ChoiceKey : null;

    /// <summary>For a FaceFinder face ("ff:id") of a mod that's installed now: that mod's face for the NPC (its pick key).</summary>
    private string? InstalledFace(NpcRowViewModel from, string face)
    {
        if (OnlineLook.ModIdOf(face) is not { } modId || _main.Catalog is not { } catalog) return null;
        if (from.Online.Any(o => o.Mod.Id == modId) || catalog.Mod(modId) is not { } mod) return null;
        // Copied into Data by hand (no manager): the face in Data now is that mod's.
        if (_selections.InstalledByHand.Contains(modId)) return from.Entry.DefaultLook?.ModName;
        var folder = FaceFinderCatalog.InstalledMod(mod, _main.Setup!.AllMods);
        return (folder == null ? null : from.Entry.Looks.FirstOrDefault(l => l.Source.Mod == folder)?.ModName)
            ?? VersionLook(from.Entry.Looks, mod)?.ModName;
    }

    // The faces in your summary, by NPC and pick key: each with where it's used. Worked out again (once, after the
    // changes that come together) whenever a pick, a "Use for its NPCs" face or a copy changes, for every face tile.
    private readonly Dictionary<FormKey, List<(string Face, TileUse Use, FormKey User, string Where)>> _inUse = [];
    private readonly List<WeakReference<LookTileViewModel>> _tracked = [];
    private bool _inUseQueued, _inUseKnown;

    internal void Track(LookTileViewModel tile)
    {
        if (_tracked.Count > 4096) _tracked.RemoveAll(w => !w.TryGetTarget(out _));
        _tracked.Add(new WeakReference<LookTileViewModel>(tile));
    }

    internal void InUseChanged()
    {
        _inUseKnown = false; // a page opened before the tiles are redrawn (Summary) works it out again first
        if (_inUseQueued) return;
        _inUseQueued = true;
        Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, RefreshInUse);
    }

    private void RefreshInUse()
    {
        _inUseQueued = false;
        WorkOutInUse();
        _main.CheckScreenSoon();
        _tracked.RemoveAll(w => !w.TryGetTarget(out _));
        foreach (var weak in _tracked)
            if (weak.TryGetTarget(out var tile)) tile.RefreshInUse();
    }

    private void WorkOutInUse()
    {
        _inUseKnown = true;
        _inUse.Clear();
        void Add(FormKey npc, string face, TileUse use, NpcRowViewModel user, string where)
        {
            if (!_inUse.TryGetValue(npc, out var list)) _inUse[npc] = list = [];
            list.Add((face, use, user.Entry.FormKey, where));
        }
        foreach (var row in Rows)
        {
            if (row.Copy is { } c) Add(c.From.Entry.FormKey, c.Face, TileUse.Picked, row, NamText.Get("Pick faces / In use: copied onto", ("npc", row.DisplayName)));
            else if (row.IsPicked) Add(row.Entry.FormKey, row.ChosenMod, TileUse.Picked, row, NamText.Get("Pick faces / In use: picked for", ("npc", row.DisplayName)));
            else if (row.IsTeal) Add(row.Entry.FormKey, row.ChosenMod, TileUse.UseMod, row, NamText.Get("Pick faces / In use: used for", ("npc", row.DisplayName)));
        }
    }

    /// <summary>A face tile's badge: amber when any use of it is a pick or a copy, else teal, else white.</summary>
    internal (TileUse Use, string? Text, int Count) UseOf(LookTileViewModel tile) =>
        UseOf(tile, _main.CurrentStep switch
        {
            // In Pick faces and Copy faces, only uses by other NPCs than the one you're giving a face: the NPC open, or
            // NPC 1 (Favorites follow the step they're open on). Pick mods shows every use.
            Page.Copy => _main.CopyFaces?.Target?.Entry.FormKey,
            Page.Npcs => SelectedNpc?.Entry.FormKey,
            _ => null,
        });

    /// <summary>
    /// A face's uses by NPCs other than <paramref name="current"/> (null: all of them), the same on every page:
    /// a face copied from an NPC that has it in game itself counts that NPC too, as both have the same face.
    /// </summary>
    internal (TileUse Use, string? Text, int Count) UseOf(LookTileViewModel tile, FormKey? current)
    {
        if (!_inUseKnown) WorkOutInUse();
        var npc = tile.Row?.Entry.FormKey ?? tile.Npc;
        var everyUse = _inUse.TryGetValue(npc, out var all) ? all.Where(u => IsFace(tile, u.Face)).ToList() : [];
        if (everyUse.Count > 0 && tile.Row is { } row && IsOwnFaceInGame(row, tile))
            everyUse.Add((everyUse[0].Face, TileUse.GameShown, npc, NamText.Get("Copy faces / In use: has it in game", ("npc", row.DisplayName))));
        var uses = everyUse.Where(u => u.User != current).ToList();
        if (uses.Count == 0) return (TileUse.None, null, 0);
        return (uses.Any(u => u.Use == TileUse.Picked) ? TileUse.Picked : uses.Any(u => u.Use == TileUse.UseMod) ? TileUse.UseMod : TileUse.GameShown, string.Join("\n", uses.Select(u => u.Where).Distinct()),
            uses.Select(u => u.User).Distinct().Count());
    }

    /// <summary>Gives an NPC another NPC's face (null: takes the copy off), saved at once.</summary>
    public void SetCopy(NpcRowViewModel row, (NpcRowViewModel From, string Face)? copy)
    {
        row.Copy = copy;
        var key = row.Entry.FormKey.ToString();
        if (copy is { } c) _selections.Copies[key] = new FaceCopy { From = c.From.Entry.FormKey.ToString(), Face = PickKeys.Save(c.Face, c.From.Entry.Looks) };
        else _selections.Copies.Remove(key);
        _main.SaveSettings();
        RemoveCopyCommand.NotifyCanExecuteChanged();
        OnPicksChanged();
    }

    private void SaveName(NpcRowViewModel row)
    {
        var key = row.Entry.FormKey.ToString();
        if (row.CustomName == null) _selections.Names.Remove(key);
        else _selections.Names[key] = row.CustomName;
        _main.SaveSettings();
        ResetNamesCommand.NotifyCanExecuteChanged();
        _main.Favorites?.RefreshNames();
    }

    /// <summary>Step 1's "Remove copied face": the NPC's own pick here applies again.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveCopy))]
    private void RemoveCopy()
    {
        if (SelectedNpc is { } row) SetCopy(row, null);
    }

    private bool CanRemoveCopy() => SelectedNpc?.HasCopy == true;

    /// <summary>"Reset names": a small window listing every renamed NPC, each with an x that gives its own name back.</summary>
    [RelayCommand(CanExecute = nameof(AnyRenamed))]
    private void ResetNames()
    {
        new Views.RenamedNpcsWindow(this) { Owner = Application.Current.MainWindow }.ShowDialog();
    }

    /// <summary>
    /// Only faces you picked are stored, so new or reordered mods still apply to the others. A pick names its mod by Nexus ID
    /// when it has one (<see cref="PickKeys"/>), so renaming the mod keeps it.
    /// </summary>
    public void SaveChoices()
    {
        var choices = _selections.Choices;
        foreach (var row in Rows)
        {
            var key = row.Entry.FormKey.ToString();
            if (row.PendingOnlinePick != null) continue; // FaceFinder's list isn't loaded yet: keep the saved pick
            if (row.IsPicked) choices[key] = PickKeys.Save(row.ChosenMod, row.Entry.Looks);
            else choices.Remove(key);
        }
        RememberNpcs();
        _main.SaveSettings();
    }

    public void StopPictures()
    {
        _pictureJob?.Cancel();
        _progressTimer.Stop();
    }

    [RelayCommand]
    private void Next()
    {
        SaveChoices();
        _main.ShowPage(Page.Copy);
    }

    /// <summary>Undoes your pick for the selected NPCs: each gets its face from Pick mods' toggles, or what the game shows.</summary>
    [RelayCommand(CanExecute = nameof(CanResetPick))]
    private void ResetPick()
    {
        if (SelectedNpc is not { } selected) return;
        foreach (var row in _selectedRows.Append(selected).Distinct().Where(r => r.IsPicked))
        {
            row.IsPicked = false;
            row.ChosenMod = ToggledChoice(row);
            row.PendingOnlinePick = null;
        }
        ShowTiles(selected);
        UpdateSummary();
        SaveChoices();
        OnPicksChanged();
    }

    private bool CanResetPick() => SelectedNpc is { IsPicked: true } || _selectedRows.Any(r => r.IsPicked);

    /// <summary>Undoes all your picks (after asking). Pick mods' toggles stay.</summary>
    [RelayCommand]
    private void ResetPicks()
    {
        var picked = Rows.Count(r => r.IsPicked);
        var answer = Views.Message.Show(Application.Current.MainWindow!,
            NamText.Get("Pick faces · pop-ups / Reset all picks", ("count", picked.ToString("N0"))),
            AppSettings.AppName, MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        foreach (var row in Rows)
        {
            row.IsPicked = false;
            row.PendingOnlinePick = null;
        }
        ApplyToggles();
        _selections.Choices.Clear();
        SaveChoices();
        ShowTiles(SelectedNpc);
        UpdateSummary();
        OnPicksChanged();
    }
}
