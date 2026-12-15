using Alo.Client.Controls;
using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Alo.Client;

public sealed partial class MainWindow
{
    private readonly string profileServer = "";
    private readonly Dictionary<string, ImageSource> profileImages = new(StringComparer.Ordinal);
    private (long Epoch, ProfileSnapshot Profile, LocalProfileDecor Decor)? drawnProfile;
    private Storyboard? profileMotion;
    private bool editingProfile;

    private string DecorKey(AccountSnapshot account) => OnlineProfileRules.DecorKey(profileServer, account.SelfId);

    private LocalProfileDecor Decor(AccountSnapshot account) =>
        settings.OnlineDecor.GetValueOrDefault(DecorKey(account)) ?? new();

    private ImageSource? ProfileImage(string set, string? id)
    {
        if (id == null || id == "" || id == "none") return null;
        string path = set + "/" + id;
        if (!profileImages.TryGetValue(path, out var image))
            profileImages[path] = image = set == "Effects"
                ? new SvgImageSource(new Uri("ms-appx:///Assets/" + path + ".svg"))
                : ImageFrom(path + ".png");
        return image;
    }

    private void RenderOnlineProfile(AppSnapshot snapshot)
    {
        if (snapshot.Account is not { } account) return;
        bool visible = OnlineAccountView.Visibility == Visibility.Visible;
        OnlineEditProfile.IsEnabled = visible && !editingProfile && !authAction && authorization?.Barrier == AuthBarrier.None;
        if (!visible)
        {
            if (drawnProfile != null) { drawnProfile = null; profileMotion?.Stop(); }
            return;
        }
        var decor = Decor(account);
        var key = (snapshot.AuthEpoch, account.Profile, decor);
        if (drawnProfile == key) return;
        bool animate = drawnProfile?.Epoch != key.AuthEpoch || drawnProfile?.Decor != decor;
        drawnProfile = key;
        OnlineProfileState.Text = string.Join(" · ", new[] { account.ServerStatus, account.Private == true ? "Приватный профиль" : null }
            .Where(item => !string.IsNullOrEmpty(item)));
        OnlineProfileBio.Text = account.Profile.Bio ?? "";
        OnlineProfileBanner.Source = ProfileImage("Banners", decor.Banner);
        OnlineInitial.Text = VoiceRowVisual.Initial(account.Profile.Name);
        OnlineProfileAvatar.Source = ProfileImage("Avatars", account.Profile.Avatar);
        OnlineInitial.Visibility = OnlineProfileAvatar.Source == null ? Visibility.Visible : Visibility.Collapsed;
        OnlineProfileFrame.Source = ProfileImage("Frames", account.Profile.Frame);
        OnlineProfileEffect.Source = ProfileImage("Effects", decor.Effect);
        if (animate) AnimateProfile(OnlineProfileEffect, decor.AnimatedFrame ? OnlineProfileFrame : null);
    }

    private void AnimateProfile(Image effect, Image? frame)
    {
        profileMotion?.Stop();
        profileMotion = null;
        effect.Opacity = effect.Source == null ? 0 : .65;
        if (!settings.Motion || !voiceMotion.AnimationsEnabled) return;
        var animation = new Storyboard();
        if (effect.Source != null)
        {
            var glow = new DoubleAnimationUsingKeyFrames();
            glow.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 0 });
            glow.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(250)), Value = 1 });
            glow.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1250)), Value = 0 });
            Storyboard.SetTarget(glow, effect);
            Storyboard.SetTargetProperty(glow, "Opacity");
            animation.Children.Add(glow);
            effect.Opacity = 0;
        }
        if (frame?.Source != null)
        {
            var fade = new DoubleAnimation { From = .35, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(420)) };
            Storyboard.SetTarget(fade, frame);
            Storyboard.SetTargetProperty(fade, "Opacity");
            animation.Children.Add(fade);
        }
        if (animation.Children.Count == 0) return;
        profileMotion = animation;
        animation.Begin();
    }

    private static ComboBox ProfileChoice(string title, IEnumerable<string> values, string? selected, string empty)
    {
        var items = new[] { empty }.Concat(values.Where(value => value != "none")).ToArray();
        var box = new ComboBox { Header = title, ItemsSource = items, HorizontalAlignment = HorizontalAlignment.Stretch };
        box.SelectedItem = selected != null && items.Contains(selected) ? selected : empty;
        AutomationProperties.SetName(box, title);
        return box;
    }

    private async void EditOnlineProfileClick(object sender, RoutedEventArgs args)
    {
        if (closed || editingProfile || authorization == null || OnlineState.Account is not { } account) return;
        var epoch = OnlineState.AuthEpoch;
        var initialDecor = Decor(account);
        editingProfile = true;
        OnlineEditProfile.IsEnabled = false;
        try
        {
            var fields = new StackPanel { Spacing = 10, MinWidth = 340 };
            var name = new TextBox { Header = "Ник", Text = account.Profile.Name, MaxLength = 80 };
            AutomationProperties.SetAutomationId(name, "AloProfileNameInput");
            var bio = new TextBox { Header = "О себе", Text = account.Profile.Bio ?? "", MaxLength = 320,
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 65 };
            AutomationProperties.SetAutomationId(bio, "AloProfileBioInput");
            var status = ProfileChoice("Статус", OnlineProfileRules.StatusIds, account.ServerStatus, "Не задан");
            var privacy = new ToggleSwitch { Header = "Приватный профиль", IsOn = account.Private == true };
            fields.Children.Add(name); fields.Children.Add(bio); fields.Children.Add(status); fields.Children.Add(privacy);
            var avatar = ProfileChoice("Аватар", SocialState.AvatarIds, account.Profile.Avatar, "Текущий");
            var frame = ProfileChoice("Рамка", SocialState.FrameIds, account.Profile.Frame, "Без рамки");
            var banner = ProfileChoice("Баннер · локально", SocialState.BannerIds, initialDecor.Banner, "Без баннера");
            var effect = ProfileChoice("Эффект · локально", OnlineProfileRules.EffectIds, initialDecor.Effect, "Без эффекта");
            var animated = new ToggleSwitch { Header = "Анимация рамки · локально", IsOn = initialDecor.AnimatedFrame };
            var preview = new Grid { Height = 115, Background = B("AloPanel"), CornerRadius = new CornerRadius(10) };
            var bannerImage = new Image { Stretch = Stretch.UniformToFill };
            var avatarImage = new Image { Width = 60, Height = 60 };
            var frameImage = new Image { Width = 70, Height = 70 };
            var effectImage = new Image { Width = 188, Height = 115, IsHitTestVisible = false };
            preview.Children.Add(bannerImage); preview.Children.Add(avatarImage);
            preview.Children.Add(frameImage); preview.Children.Add(effectImage);
            void UpdatePreview(bool animate = false)
            {
                bannerImage.Source = ProfileImage("Banners", banner.SelectedIndex > 0 ? (string)banner.SelectedItem : null);
                avatarImage.Source = ProfileImage("Avatars", avatar.SelectedIndex > 0 ? (string)avatar.SelectedItem : account.Profile.Avatar);
                frameImage.Source = ProfileImage("Frames", frame.SelectedIndex > 0 ? (string)frame.SelectedItem : null);
                effectImage.Source = ProfileImage("Effects", effect.SelectedIndex > 0 ? (string)effect.SelectedItem : null);
                if (animate) AnimateProfile(effectImage, animated.IsOn ? frameImage : null);
            }
            UpdatePreview();
            fields.Children.Add(preview);
            foreach (var choice in new[] { avatar, frame, banner, effect })
            {
                fields.Children.Add(choice);
                choice.SelectionChanged += (_, _) => UpdatePreview();
            }
            var previewEffect = new Button { Content = "Показать эффект", Style = (Style)Application.Current.Resources["AloButton"] };
            previewEffect.Click += (_, _) => UpdatePreview(animate: true);
            fields.Children.Add(previewEffect);
            fields.Children.Add(animated);
            fields.Children.Add(Label("Баннер и эффекты видны на этом устройстве. Сервер хранит аватар и рамку."));
            bool network = authorization.CanUseSocial;
            foreach (var editor in new Control[] { name, bio, status, privacy, avatar, frame }) editor.IsEnabled = network;

            var dialog = Dialog("Редактировать профиль", new ScrollViewer
            { Content = fields, MaxHeight = Math.Clamp(Root.ActualHeight - 240, 260, 440) }, "Сохранить профиль");
            if (await ShowOnlineDialog(dialog) != ContentDialogResult.Primary || closed || OnlineState.AuthEpoch != epoch) return;
            profileMotion?.Stop();
            var own = OnlineState.Account;
            if (own?.SelfId != account.SelfId) return;

            var detailsEdited = name.Text != account.Profile.Name || bio.Text != (account.Profile.Bio ?? "") ||
                status.SelectedIndex > 0 && (string)status.SelectedItem != account.ServerStatus || privacy.IsOn != (account.Private == true);
            string? avatarId = avatar.SelectedIndex > 0 ? (string)avatar.SelectedItem : account.Profile.Avatar;
            string frameId = frame.SelectedIndex > 0 ? (string)frame.SelectedItem : "none";
            bool styleEdited = avatarId != account.Profile.Avatar || frameId != (account.Profile.Frame ?? "none");
            AccountEdit? details = detailsEdited ? OnlineProfileRules.Normalize(new(name.Text, bio.Text,
                status.SelectedIndex > 0 ? (string)status.SelectedItem : "В сети", privacy.IsOn)) : null;
            StyleEdit? style = styleEdited ? OnlineProfileRules.Validate(new(avatarId ?? "", frameId)) : null;
            var decor = new LocalProfileDecor(banner.SelectedIndex > 0 ? (string)banner.SelectedItem : null,
                effect.SelectedIndex > 0 ? (string)effect.SelectedItem : null, animated.IsOn);
            var summary = await SaveServerProfile(epoch, details, style);
            if (closed || OnlineState.AuthEpoch != epoch) return;
            if (decor != initialDecor)
            {
                var next = settings.Copy();
                next.OnlineDecor[DecorKey(account)] = decor;
                summary += Persist(next, notify: false) ? " Оформление сохранено на этом устройстве." :
                    " Не удалось сохранить локальное оформление.";
            }
            ApplyAuthorization(OnlineState);
            ShowNotice(OnlineNotice, summary);
        }
        catch (ArgumentException) { if (!closed) ShowNotice(OnlineNotice, "Проверьте ник, описание и оформление."); }
        catch (Exception) { if (!closed) ShowNotice(OnlineNotice, "Не удалось изменить профиль. Проверьте подключение."); }
        finally
        {
            editingProfile = false;
            if (!closed) OnlineEditProfile.IsEnabled = authorization.Barrier == AuthBarrier.None;
        }
    }

    private async Task<string> SaveServerProfile(long epoch, AccountEdit? details, StyleEdit? style)
    {
        var owner = authorization!;
        if (details == null && style == null) return "";
        UiResult? accountResult = null, styleResult = null;
        if (details != null)
            accountResult = await owner.ExecuteSocialAsync(new(UiAction.UpdateProfile, AccountEdit: details), expectedAuthEpoch: epoch);
        if ((accountResult?.Success ?? true) && style != null)
            styleResult = await owner.ExecuteSocialAsync(new(UiAction.UpdateProfileStyle, StyleEdit: style), expectedAuthEpoch: epoch);
        var confirmed = await owner.Coordinator.ConfirmProfileAsync(epoch);
        bool detailsConfirmed = details == null || accountResult?.Success == true && OnlineProfileRules.Matches(confirmed, details);
        bool styleConfirmed = style == null || styleResult?.Success == true && OnlineProfileRules.Matches(confirmed, style);
        if (detailsConfirmed && styleConfirmed) return "Профиль сохранён на сервере.";
        if (accountResult?.Code == "outcome_unknown" || styleResult?.Code == "outcome_unknown")
            return "Сервер не подтвердил сохранение. Проверьте показанные данные перед повтором.";
        if (detailsConfirmed && details != null) return "Данные профиля сохранены. Сервер не подтвердил оформление.";
        return "Сервер не подтвердил изменения профиля.";
    }
}
