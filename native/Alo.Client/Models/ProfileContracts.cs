using System.Text;
namespace Alo.Client.Models;
public sealed record AccountEdit(string Name, string Bio, string Status, bool Private);
public sealed record StyleEdit(string Avatar, string Frame);
public sealed record LocalProfileDecor(string? Banner = null, string? Effect = null, bool AnimatedFrame = false);
public static class OnlineProfileRules
{
    public static readonly string[] EffectIds = ["comet","confetti","halo","orbit","petals","portal","prism","ripple","signal","stars"];
    public static readonly string[] StatusIds = ["В сети", "Отошёл", "Не беспокоить", "Невидимый"];
    private static bool ValidText(string? value, int max, bool nonempty)
    {
        if (value is null || (nonempty && value.Length == 0)) return false;
        // EnumerateRunes replaces malformed UTF-16; reject it instead.
        for (int i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i])) { if (++i >= value.Length || !char.IsLowSurrogate(value[i])) return false; }
            else if (char.IsLowSurrogate(value[i])) return false;
        }
        return value.EnumerateRunes().Count() <= max;
    }
    public static AccountEdit Normalize(AccountEdit value)
    {
        var name = value.Name?.Trim();
        if (!ValidText(name,40,true) || !ValidText(value.Bio,160,false) || !StatusIds.Contains(value.Status,StringComparer.Ordinal))
            throw new ArgumentException("Проверьте ник, описание и статус.");
        return value with { Name = name! };
    }
    public static StyleEdit Validate(StyleEdit value)
    {
        if (value.Avatar != "" && !SocialState.AvatarIds.Contains(value.Avatar,StringComparer.Ordinal) ||
            !SocialState.FrameIds.Contains(value.Frame,StringComparer.Ordinal))
            throw new ArgumentException("Оформление недоступно.");
        return value;
    }
    public static bool Matches(AccountSnapshot? current, AccountEdit expected) => current is not null &&
        current.Profile.Name == expected.Name && current.Profile.Bio == expected.Bio &&
        current.ServerStatus == expected.Status && current.Private == expected.Private;
    public static bool Matches(AccountSnapshot? current, StyleEdit expected) => current is not null &&
        (current.Profile.Avatar ?? "") == expected.Avatar && current.Profile.Frame == expected.Frame;
    public static string DecorKey(string serverNamespace, string selfId) =>
        $"{serverNamespace.Length}:{serverNamespace}{selfId}";
}
