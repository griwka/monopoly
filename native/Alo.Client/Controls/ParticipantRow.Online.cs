using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
namespace Alo.Client.Controls;
public sealed partial class ParticipantRow
{
    public bool IsTile { get; set; }
    private void ConfigureTile()
    {
        if (!IsTile || RowLayout.RowDefinitions.Count != 0) return;
        RowButton.VerticalContentAlignment = RowButton.VerticalAlignment = VerticalAlignment.Stretch;
        RowButton.Background = BrushFor("AloPanel");
        RowButton.Padding = new Thickness(12);
        RowButton.CornerRadius = new CornerRadius(14);
        RowButton.BorderThickness = new Thickness(2);
        RowLayout.ColumnDefinitions.Clear();
        RowLayout.ColumnSpacing = 0;
        RowLayout.RowDefinitions.Add(new RowDefinition());
        RowLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(RowText, 0);
        Grid.SetRow(RowText, 1);
        Grid.SetColumn(RowIcons, 0);
        RowIcons.VerticalAlignment = VerticalAlignment.Top;
        RowIcons.HorizontalAlignment = HorizontalAlignment.Right;
        AvatarRing.Width = AvatarRing.Height = 72;
        AvatarRing.HorizontalAlignment = HorizontalAlignment.Center;
        AvatarRing.CornerRadius = new CornerRadius(36);
        AvatarImage.Width = AvatarImage.Height = 56;
        AvatarFrame.Width = AvatarFrame.Height = 68;
        Initial.FontSize = 24;
        NameText.FontSize = 16;
        RowButton.BorderBrush = OnlineVisual?.Speaking == true ? BrushFor("AloGreen") : clearRing;
    }

    public static readonly DependencyProperty OnlineVisualProperty = DependencyProperty.Register(
        nameof(OnlineVisual), typeof(VoiceRowVisual), typeof(ParticipantRow),
        new PropertyMetadata(null, (obj,args) => ((ParticipantRow)obj).RenderOnline((VoiceRowVisual?)args.OldValue,(VoiceRowVisual?)args.NewValue)));
    public VoiceRowVisual? OnlineVisual
    {
        get => (VoiceRowVisual?)GetValue(OnlineVisualProperty);
        set => SetValue(OnlineVisualProperty, value);
    }
    public event EventHandler<VoiceRowVisual>? OnlinePeerClicked;
    // UI-thread resources, finite keys generated only by allowlists and fixed icons.
    private static readonly Dictionary<string,BitmapImage> voiceImages = new(StringComparer.Ordinal);
    private static BitmapImage CachedVoiceImage(string path)
    {
        if (!voiceImages.TryGetValue(path, out var image))
            voiceImages[path] = image = new(new Uri("ms-appx:///Assets/" + path));
        return image;
    }
    private static readonly SolidColorBrush clearRing = new(Microsoft.UI.Colors.Transparent);
    private void RenderOnline(VoiceRowVisual? old, VoiceRowVisual? value)
    {
        Unsubscribe(); participant = null; // a row is either demo or online, not both
        if (value is not { } p)
        {
            NameText.Text = StateText.Text = Initial.Text = "";
            AvatarImage.Source = AvatarFrame.Source = MicIcon.Source = null;
            AvatarImage.Visibility = AvatarFrame.Visibility = MicIcon.Visibility = DeafenIcon.Visibility = ShareIcon.Visibility = Visibility.Collapsed;
            AvatarRing.BorderBrush = RowButton.BorderBrush = clearRing;
            ToolTipService.SetToolTip(RowButton, null);
            AutomationProperties.SetName(RowButton, "Участник");
            return;
        }
        bool fresh = old == null || old.Stamp != p.Stamp || old.Id != p.Id;
        if (fresh || old!.Name != p.Name) { NameText.Text = p.Name; Initial.Text = VoiceRowVisual.Initial(p.Name); }
        if (fresh || old!.Avatar != p.Avatar)
        {
            AvatarImage.Source = p.Avatar == null ? null : CachedVoiceImage("Avatars/" + p.Avatar + ".png");
            AvatarImage.Visibility = p.Avatar == null ? Visibility.Collapsed : Visibility.Visible;
            Initial.Visibility = p.Avatar == null ? Visibility.Visible : Visibility.Collapsed;
        }
        if (fresh || old!.Frame != p.Frame)
        {
            AvatarFrame.Source = p.Frame == null ? null : CachedVoiceImage("Frames/" + p.Frame + ".png");
            AvatarFrame.Visibility = p.Frame == null ? Visibility.Collapsed : Visibility.Visible;
        }
        if (fresh || old!.Status != p.Status || old.Name != p.Name)
        {
            StateText.Text = p.Status;
            ToolTipService.SetToolTip(RowButton, p.Name + " — " + p.Status);
            AutomationProperties.SetName(RowButton, p.Name + ", " + p.Status);
        }
        if (fresh || old!.BrushKey != p.BrushKey) StateText.Foreground = BrushFor(p.BrushKey);
        if (fresh || old!.Speaking != p.Speaking) AvatarRing.BorderBrush = p.Speaking ? BrushFor("AloGreen") : clearRing;
        if (IsTile && (fresh || old!.Speaking != p.Speaking)) RowButton.BorderBrush = AvatarRing.BorderBrush;
        if (fresh || old!.MicIcon != p.MicIcon)
        {
            MicIcon.Source = CachedVoiceImage("Icons/02-voice-stream/" + p.MicIcon + ".png");
            MicIcon.Visibility = Visibility.Visible;
        }
        if (fresh || old!.Deafened != p.Deafened) DeafenIcon.Visibility = p.Deafened == true ? Visibility.Visible : Visibility.Collapsed;
        if (fresh || old!.Sharing != p.Sharing) ShareIcon.Visibility = p.Sharing ? Visibility.Visible : Visibility.Collapsed;
        if (fresh) { StateText.Visibility = Visibility.Visible; NameText.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; }
    }
}
