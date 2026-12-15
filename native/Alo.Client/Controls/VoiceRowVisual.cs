using Alo.Client.Models;
using System.Globalization;
namespace Alo.Client.Controls;
public readonly record struct VoiceRowStamp(long Epoch, long Generation, VoiceRoomKey Room);
public sealed record VoiceRowVisual(VoiceRowStamp Stamp, string Id, string Name, bool Self,
    string? Avatar, string? Frame, bool? Muted, bool? Deafened, bool Speaking,
    bool Sharing, string Status, string BrushKey, string MicIcon, bool CanSetVolume, double? Volume)
{
    internal static VoiceRowVisual From(AppSnapshot s, PeerSnapshot p, VoiceRowStamp stamp)
    {
        bool self = p.Id == s.Account?.SelfId;
        bool? muted = self ? s.Voice.Muted : p.Muted;
        bool? deaf = self ? s.Voice.Deafened : p.Deafened;
        bool connected = s.Voice.Phase == VoicePhase.Connected && p.Connection == "connected";
        bool speaking = connected && p.Speaking == true && muted != true;
        var parts = new List<string>(4);
        if (!connected) parts.Add(s.Voice.Phase == VoicePhase.Reconnecting ? "Восстановление связи" : p.Connection switch
        {
            "failed" or "disconnected" => "Нет связи", "connecting" => "Подключение", _ => "Проверяем связь"
        });
        else if (speaking) parts.Add("Говорит");
        if (muted == true) parts.Add("Микрофон выкл.");
        else if (muted == null) parts.Add("Микрофон неизвестен");
        if (deaf == true) parts.Add("Звук выкл.");
        else if (deaf == null) parts.Add("Звук неизвестен");
        if (!self && connected && p.Speaking == null) parts.Add("Активность неизвестна");
        if (p.Sharing == true) parts.Add("Показывает экран");
        if (parts.Count == 0) parts.Add("В канале");
        if (self) parts.Add("Вы");
        var brush = !connected ? (p.Connection is "failed" or "disconnected" ? "AloRed" : "AloMuted") :
            speaking ? "AloGreen" : muted == true || deaf == true ? "AloRed" : "AloMuted";
        var mic = muted == true ? "mic-off" : muted == null ? "signal" : speaking ? "speaking" : "mic";
        double? level = p.Levels?.Voice;
        bool volume = !self && connected && s.Connection == ConnectionPhase.Online &&
            double.IsFinite(s.Capabilities.MaxPeerVolume) && s.Capabilities.MaxPeerVolume > 0 &&
            level is double l && double.IsFinite(l) && l >= 0 && l <= s.Capabilities.MaxPeerVolume;
        return new(stamp, p.Id, string.IsNullOrWhiteSpace(p.Name) ? "Участник" : p.Name, self,
            Allowed(p.Avatar, SocialState.AvatarIds), Allowed(p.Frame, SocialState.FrameIds), muted, deaf,
            speaking, p.Sharing == true, string.Join(" · ", parts), brush, mic, volume, level);
    }
    private static string? Allowed(string? id, string[] ids) => id != null && id != "none" && ids.Contains(id, StringComparer.Ordinal) ? id : null;
    internal static string Initial(string name) => string.IsNullOrEmpty(name) ? "?" : StringInfo.GetNextTextElement(name).ToUpperInvariant();
}
