using Alo.Client.Models;
using Alo.Client.Services;
namespace Alo.Client.Controls;
internal sealed record VoiceUiIntent(UiAction Action, long Epoch, long Generation, VoiceRoomKey? ExpectedRoom,
    VoiceRoomKey? TargetRoom = null, long? RingKey = null, string? PeerId = null, bool? Enabled = null, double? Volume = null)
{
    internal static VoiceUiIntent For(AppSnapshot s, UiAction action) =>
        new(action, s.AuthEpoch, s.Voice.Generation, s.Voice.Room);
    internal bool IsCurrent(AppSnapshot s) => s.Auth == AuthPhase.SignedIn && s.AuthEpoch == Epoch &&
        s.Voice.Generation == Generation && s.Voice.Room == ExpectedRoom &&
        (RingKey == null || s.Call.RingKey == RingKey);
}
internal static class VoiceUiPolicy
{
    internal static VoiceUiIntent? ToggleMic(AppSnapshot s) => s.Auth == AuthPhase.SignedIn &&
        s.Connection == ConnectionPhase.Online && s.Voice.Phase == VoicePhase.Connected && s.Voice.Room != null && s.Voice.Muted is bool muted
        ? VoiceUiIntent.For(s, UiAction.SetMicrophone) with { Enabled = muted } : null;
    internal static VoiceUiIntent? ToggleDeafen(AppSnapshot s) => s.Auth == AuthPhase.SignedIn &&
        s.Connection == ConnectionPhase.Online && s.Voice.Phase == VoicePhase.Connected && s.Voice.Room != null && s.Voice.Deafened is bool deaf
        ? VoiceUiIntent.For(s, UiAction.SetDeafen) with { Enabled = !deaf } : null;
    internal static VoiceUiIntent? SetLevel(AppSnapshot s, VoiceRowVisual row, double value)
    {
        if (s.Auth != AuthPhase.SignedIn || row.Stamp != new VoiceRowStamp(s.AuthEpoch,s.Voice.Generation,s.Voice.Room ?? default) ||
            !row.CanSetVolume || !double.IsFinite(value) || !double.IsFinite(s.Capabilities.MaxPeerVolume) ||
            value < 0 || value > s.Capabilities.MaxPeerVolume || s.Voice.Room == null) return null;
        var peer = s.Voice.Peers.FirstOrDefault(p => p.Id == row.Id);
        if (peer == null || !VoiceRowVisual.From(s,peer,row.Stamp).CanSetVolume) return null;
        return VoiceUiIntent.For(s, UiAction.SetPeerVolume) with { PeerId = row.Id, Volume = value };
    }
    internal static VoiceUiIntent? Answer(AppSnapshot s, bool accept) =>
        s.Auth == AuthPhase.SignedIn && s.Call.Phase == CallPhase.Incoming && s.Call.RingKey is < 0
        ? VoiceUiIntent.For(s, accept ? UiAction.AcceptCall : UiAction.DeclineCall) with { RingKey = s.Call.RingKey } : null;
}
