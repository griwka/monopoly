using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
namespace Alo.Client.Services;
public sealed record ThemePreset(string Id,string Name,string Mode,Dictionary<string,string> Colors);
public static class ThemeService {
 public static ThemePreset Read(string id){if(!Models.SettingsRules.ThemeIds.Contains(id))throw new ArgumentException("Unknown theme");using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"Assets","Themes",id+".json")));var root=doc.RootElement;return new(id,root.GetProperty("name").GetString()!,root.GetProperty("mode").GetString()!,root.GetProperty("colors").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetString()!));}
 public static ThemePreset WithAccent(ThemePreset theme, string? hex)
 {
    if (!Models.SettingsRules.ValidAccent(hex)) throw new ArgumentException("Некорректный акцент.");
    if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) return Read("contrast");
    if (hex == null || theme.Id == "contrast") return theme;
    var colors = new Dictionary<string, string>(theme.Colors, StringComparer.Ordinal) { ["accent"] = hex.ToUpperInvariant() };
    return theme with { Colors = colors };
 }
 public static Color Parse(string hex){var s=hex.TrimStart('#');return s.Length==8?Color.FromArgb(Convert.ToByte(s[..2],16),Convert.ToByte(s[2..4],16),Convert.ToByte(s[4..6],16),Convert.ToByte(s[6..8],16)):Color.FromArgb(255,Convert.ToByte(s[..2],16),Convert.ToByte(s[2..4],16),Convert.ToByte(s[4..6],16));}
 public static SolidColorBrush Brush(ThemePreset theme,string key)=>new(Parse(theme.Colors[key]));
 public static Color AccentInk(ThemePreset theme){var c=Parse(theme.Colors["accent"]);double Lin(byte x){double t=x/255d;return t<=0.04045?t/12.92:Math.Pow((t+0.055)/1.055,2.4);}var l=.2126*Lin(c.R)+.7152*Lin(c.G)+.0722*Lin(c.B);return l>.179?Microsoft.UI.Colors.Black:Microsoft.UI.Colors.White;}
 private static Color Blend(Color a,Color b,double t)=>Color.FromArgb(255,(byte)(a.R+(b.R-a.R)*t),(byte)(a.G+(b.G-a.G)*t),(byte)(a.B+(b.B-a.B)*t));
 public static void Apply(FrameworkElement root,ThemePreset t){var map=new Dictionary<string,string>{{"AloBackground","bg"},{"AloRail","rail"},{"AloSidebar","side"},{"AloPanel","panel"},{"AloText","text"},{"AloMuted","muted"},{"AloAccent","accent"},{"AloGreen","green"},{"AloRed","red"},{"AloPurple","purple"}};var res=Application.Current.Resources;void Set(string key,Color color){if(res[key] is SolidColorBrush b)b.Color=color;}foreach(var (key,value) in map)Set(key,Parse(t.Colors[value]));var panel=Parse(t.Colors["panel"]);var accent=Parse(t.Colors["accent"]);Set("AloAccentInk",AccentInk(t));Set("AloSelection",Blend(panel,accent,.13));Set("AloHover",Blend(panel,accent,.08));Set("AloAvatar",Blend(panel,accent,.24));Set("AloLine",t.Mode=="light"?Parse("#25000000"):Parse("#39FFFFFF"));root.RequestedTheme=t.Mode=="light"?ElementTheme.Light:ElementTheme.Dark;}
}
