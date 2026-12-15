using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using Alo.Client.Models;
using Alo.Client.Services;

internal static class M10Tests
{
    internal static async Task Run(Func<string, Func<Task>, Task> check)
    {
        await check("M10 compatible settings, scoped decor, merge, profiles and DND", () =>
        {
            var directory = Directory.CreateTempSubdirectory("alo-m10-settings-");
            var path = Path.Combine(directory.FullName, "settings.json");
            var store = new SettingsStore(path);
            try
            {
                Require(store.Load().Value.EventVolume == 20);
                var old = new SettingsState { EventVolume = 37, Resolution = "1440p", Fps = 60, Bitrate = 32,
                    Sounds = new() { ["incoming-call"] = false }, Peers = new() { ["42"] = new(35, 67) } };
                File.WriteAllText(path, JsonSerializer.Serialize(old, new JsonSerializerOptions
                { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault }));
                var loaded = store.Load().Value;
                string alice = OnlineProfileRules.DecorKey("test", "1"), bob = OnlineProfileRules.DecorKey("test", "2");
                var latest = loaded.Copy();
                latest.OnlineDecor[alice] = new("ember-orbit", "stars", true);
                var draft = loaded with { AccentHex = "#EF9F94", DoNotDisturb = true, InputDeviceName = "Test mic" };
                store.Save(SettingsDraftMerge.Merge(latest, draft, online: true));
                var saved = store.Load().Value;
                Require(saved.EventVolume == 37 && saved.Levels("42") == new PeerLevels(35,67) && saved.Bitrate == 32);
                Require(saved.OnlineDecor.ContainsKey(alice) && !saved.OnlineDecor.ContainsKey(bob));
                Require(saved.AccentHex == "#EF9F94" && saved.InputDeviceName == "Test mic");
                Require(!SettingsRules.ShouldPlay("error", saved, null));
                Require(!SettingsRules.ShouldPlay("incoming-call", saved with {DoNotDisturb=false}, "Не беспокоить"));
                Require(SettingsRules.ShouldPlay("incoming-call", saved, "Не беспокоить", preview:true));
                Require(!SettingsRules.ShouldPlay("incoming-call", saved with {EventVolume=0}, null, preview:true));
                Require(SettingsRules.PlaybackFactor(50, 25, false) == .125 &&
                    SettingsRules.PlaybackFactor(100, 100, true) == 0);
                File.WriteAllText(path, File.ReadAllText(path).Replace("#EF9F94", "?", StringComparison.Ordinal));
                Require(store.Load().Value is { AccentHex:null, EventVolume:37 });
                File.WriteAllText(path, "{");
                Require(store.Load().Warning != null);
                Require(!directory.EnumerateFiles("*.tmp").Any());
            }
            finally { directory.Delete(recursive: true); }
            return Task.CompletedTask;
        });

        await check("M10 typed profile rejects stale, 400 and ambiguous mutations", async () =>
        {
            int posts = 0;
            var server = new OnlineBackend((action, _, _) =>
            {
                switch (action)
                {
                    case "spaces":
                        return Task.FromResult(JsonSerializer.Deserialize<JsonElement>("""{"user":{"id":1,"name":"Fixture","bound":true},"spaces":[]}"""));
                    case "contacts": return Task.FromResult(JsonSerializer.Deserialize<JsonElement>("""{"people":[]}"""));
                    case "ring": return Task.FromResult(JsonSerializer.Deserialize<JsonElement>("{}"));
                    case "profile":
                        posts++;
                        throw new HttpRequestException("fixture rejection", null, HttpStatusCode.BadRequest);
                    case "account":
                        posts++;
                        throw new TimeoutException();
                    default: throw new InvalidOperationException(action);
                }
            });
            await using var coordinator = new SessionCoordinator();
            await coordinator.StartSessionAsync(server);
            long epoch = coordinator.Snapshot.AuthEpoch;
            var details = new UiRequest(UiAction.UpdateProfile, AccountEdit: new("Fixture", "", "Не беспокоить", true));
            var style = new UiRequest(UiAction.UpdateProfileStyle, StyleEdit: new("artist", "stars"));
            Require((await coordinator.ExecuteAsync(details, expectedAuthEpoch:epoch-1)).Code == "stale_session");
            Require((await coordinator.ExecuteAsync(style, expectedAuthEpoch:epoch)).Code == "invalid_input");
            Require(posts == 0);
            style = style with {StyleEdit = new("artist", "halo")};
            Require((await coordinator.ExecuteAsync(style, expectedAuthEpoch:epoch)).Code == "server_rejected");
            Require((await coordinator.ExecuteAsync(details, expectedAuthEpoch:epoch)).Code == "outcome_unknown");
            Require(posts == 2 && coordinator.Snapshot.Account?.ServerStatus == null);
        });
    }

    private static void Require(bool expected)
    {
        if (!expected) throw new InvalidOperationException("M10 settings/profile assertion failed.");
    }
}
