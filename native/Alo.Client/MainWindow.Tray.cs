using Alo.Client.Controls;
using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Windowing;
using System.Drawing;
using Forms = System.Windows.Forms;

namespace Alo.Client;

public sealed partial class MainWindow
{
    private DesktopTray? tray;
    private AppSnapshot? shownTrayState;

    private void InitializeTray()
    {
        tray = new DesktopTray(
            () => DispatcherQueue.TryEnqueue(ShowFromTray),
            () => DispatcherQueue.TryEnqueue(() =>
            {
                if (!closed && CanHide(OnlineState)) AppWindow.Hide();
            }),
            () => DispatcherQueue.TryEnqueue(() => ChangeTrayVoice(microphone: true)),
            () => DispatcherQueue.TryEnqueue(() => ChangeTrayVoice(microphone: false)),
            () => DispatcherQueue.TryEnqueue(() => { if (!closed) Close(); }));
    }

    private void ShowFromTray()
    {
        if (closed) return;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
    }

    private static bool CanHide(AppSnapshot snapshot) =>
        snapshot.Voice.Share is { Phase: SharePhase.Off or SharePhase.Unknown or SharePhase.Faulted, BroadcastId: null } &&
        snapshot.Voice.Share.Recording?.Phase is not (Services.Streaming.RecordingPhase.Starting or
            Services.Streaming.RecordingPhase.Recording or Services.Streaming.RecordingPhase.Finalizing);

    private async void ChangeTrayVoice(bool microphone)
    {
        if (closed || shownTrayState is not { } shown) return;
        var intent = microphone ? VoiceUiPolicy.ToggleMic(shown) : VoiceUiPolicy.ToggleDeafen(shown);
        if (intent != null) await RunVoice(intent);
    }

    private void UpdateTray(AppSnapshot snapshot)
    {
        if (tray == null) return;
        shownTrayState = snapshot;
        if (!AppWindow.IsVisible && !CanHide(snapshot)) ShowFromTray();
        tray.Update(snapshot, automaticDnd, CanHide(snapshot) && AppWindow.IsVisible);
    }

    private void NotifyDesktop(VoiceCue[] cues, AppSnapshot snapshot)
    {
        if (tray == null || automaticDnd || snapshot.Auth != AuthPhase.SignedIn ||
            AppWindow.IsVisible && AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized })
            return;
        var text = cues.Where(cue => cue.Epoch == snapshot.AuthEpoch).Select(cue => cue.Id switch
        {
            "incoming-call" when IsCurrentRing(cue, snapshot) => "Входящий звонок",
            "dm" => "Новое личное сообщение",
            "mention" => "Вас упомянули",
            "friend-request" => "Новая заявка в друзья",
            _ => null
        }).FirstOrDefault(message => message != null);
        if (text != null) tray.Notify(text);
    }
}

internal sealed class DesktopTray : IDisposable
{
    private readonly Forms.NotifyIcon icon = new();
    private readonly Forms.ContextMenuStrip menu = new() { BackColor = Color.FromArgb(39, 39, 49), ForeColor = Color.FromArgb(245, 240, 246) };
    private readonly Dictionary<string, Icon> icons = new(StringComparer.Ordinal);
    private readonly Forms.ToolStripMenuItem hide, mic, sound;
    private string? shownIcon;
    private long lastNotice;

    internal DesktopTray(Action show, Action minimize, Action mute, Action deafen, Action exit)
    {
        Add("Открыть Alo", show);
        hide = Add("Свернуть в трей", minimize);
        menu.Items.Add(new Forms.ToolStripSeparator());
        mic = Add("Микрофон", mute);
        sound = Add("Звук", deafen);
        menu.Items.Add(new Forms.ToolStripSeparator());
        Add("Выйти из Alo", exit);
        icon.ContextMenuStrip = menu;
        icon.DoubleClick += (_, _) => show();
        icon.BalloonTipClicked += (_, _) => show();
        SetIcon("offline", "Alo");
        icon.Visible = true;
    }

    private Forms.ToolStripMenuItem Add(string label, Action click)
    {
        var item = new Forms.ToolStripMenuItem(label) { ForeColor = menu.ForeColor };
        item.Click += (_, _) => click();
        menu.Items.Add(item);
        return item;
    }

    internal void Update(AppSnapshot snapshot, bool dnd, bool canHide)
    {
        var voice = snapshot.Voice;
        hide.Enabled = canHide;
        mic.Enabled = VoiceUiPolicy.ToggleMic(snapshot) != null;
        sound.Enabled = VoiceUiPolicy.ToggleDeafen(snapshot) != null;
        mic.Text = voice.Muted == true ? "Включить микрофон" : "Выключить микрофон";
        sound.Text = voice.Deafened == true ? "Включить звук" : "Выключить звук";
        var (key, status) = voice.Share.BroadcastId != null ? ("streaming", "Alo — показывает экран") :
            snapshot.Connection == ConnectionPhase.Reconnecting ? ("reconnecting", "Alo — восстанавливаем связь") :
            snapshot.Auth != AuthPhase.SignedIn ? ("offline", "Alo") :
            dnd ? ("dnd", "Alo — не беспокоить") :
            voice.Room == null ? ("online", "Alo — в сети") :
            voice.Muted == true ? ("muted", "Alo — микрофон выключен") : ("in-call", "Alo — в звонке");
        SetIcon(key, status);
    }

    private void SetIcon(string key, string status)
    {
        if (shownIcon == key) return;
        if (!icons.TryGetValue(key, out var image))
        {
            image = new Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Windows", $"tray-{key}.ico"));
            icons.Add(key, image);
        }
        icon.Icon = image;
        icon.Text = status;
        shownIcon = key;
    }

    internal void Notify(string message)
    {
        long now = Environment.TickCount64;
        if (lastNotice != 0 && now - lastNotice < 1500) return;
        lastNotice = now;
        icon.ShowBalloonTip(4500, "Alo", message, Forms.ToolTipIcon.None);
    }

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
        menu.Dispose();
        foreach (var image in icons.Values) image.Dispose();
    }
}
