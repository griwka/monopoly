using Alo.Client.Models;
namespace Alo.Client.Services;
internal static class SettingsDraftMerge
{
    internal static SettingsState Merge(SettingsState latest, SettingsState draft, bool online)
    {
        var next = latest.Copy() with {
            EventVolume = draft.EventVolume, Sounds = new(draft.Sounds),
            DoNotDisturb = draft.DoNotDisturb, Theme = draft.Theme,
            AccentHex = draft.AccentHex, Motion = draft.Motion,
            MicGain = draft.MicGain, OutputVolume = draft.OutputVolume,
            NoiseSuppression = draft.NoiseSuppression,
            Resolution = draft.Resolution, Fps = draft.Fps, Bitrate = draft.Bitrate,
            ShareAudio = draft.ShareAudio,
            StreamEncoder = draft.StreamEncoder
        };
        return online ? next with {
            InputDeviceName = draft.InputDeviceName, OutputDeviceName = draft.OutputDeviceName
        } : next with { Microphone = draft.Microphone, Output = draft.Output };
    }
}
