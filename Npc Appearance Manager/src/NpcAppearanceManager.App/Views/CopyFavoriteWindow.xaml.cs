using System.Windows;
using NpcAppearanceManager.App.ViewModels;
using NpcAppearanceManager.Core.Text;

namespace NpcAppearanceManager.App.Views;

/// <summary>A click on a favorite: "Copy this face to (NPC)?", with the face, whose it is and where it comes from.</summary>
public partial class CopyFavoriteWindow : Window
{
    public CopyFavoriteWindow(FavoriteViewModel favorite, NpcRowViewModel target)
    {
        InitializeComponent();
        LiveText.Set(this, "Question", () => Question.Text = NamText.Get("Favorite copy window / Question", ("npc", target.DisplayName)));
        Face.Source = favorite.Tile.Image;
        FaceFinderPlace.DataContext = favorite.Tile;
        FaceName.Text = favorite.Name;
        LiveText.Set(this, "From", () => FaceSource.Text = NamText.Get("Favorite copy window / From", ("mod", favorite.Source)));
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
    }

    private void Yes(object sender, RoutedEventArgs e) => DialogResult = true;
}
