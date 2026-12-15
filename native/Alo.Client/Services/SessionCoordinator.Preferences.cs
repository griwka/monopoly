using Alo.Client.Models;

namespace Alo.Client.Services;

internal sealed partial class SessionCoordinator
{
    internal async Task<AccountSnapshot?> ConfirmProfileAsync(long epoch, CancellationToken ct = default)
    {
        Session owner;
        long generation;
        CancellationToken sessionToken;
        lock (sync)
        {
            if (session is not { } current || snapshot.AuthEpoch != epoch || current.NeedsVerification) return null;
            owner = current;
            generation = current.SocialGeneration;
            sessionToken = current.Lifetime.Token;
        }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionToken);
        try
        {
            var refreshed = await owner.Backend.GetBootstrapAsync(operation.Token).ConfigureAwait(false);
            lock (sync)
            {
                if (!IsCurrent(owner) || operation.IsCancellationRequested || snapshot.AuthEpoch != epoch ||
                    snapshot.Account?.SelfId != refreshed.Account?.SelfId || owner.NeedsVerification ||
                    generation != owner.SocialGeneration) return null;
                Publish(snapshot with { Account = refreshed.Account });
                return refreshed.Account;
            }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { return null; }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            HandleReadFailure(owner, ex);
            return null;
        }
    }

    internal async Task WithAudioProbe(long epoch, Func<IVoiceMedia?, CancellationToken, Task> probe, CancellationToken ct)
    {
        Session owner;
        CancellationToken sessionToken;
        lock (sync)
        {
            if (session is not { } current || !VoiceAllowed(current) || snapshot.AuthEpoch != epoch)
                throw new InvalidOperationException("Сеанс изменился.");
            owner = current;
            sessionToken = owner.Lifetime.Token;
        }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionToken);
        operation.CancelAfter(TimeSpan.FromSeconds(10));
        if (!await owner.Voice.Lane.WaitAsync(0, operation.Token).ConfigureAwait(false))
            throw new InvalidOperationException("Дождитесь окончания голосового подключения.");
        try
        {
            IVoiceMedia? media;
            lock (sync)
            {
                if (!VoiceAllowed(owner) || snapshot.AuthEpoch != epoch) throw new InvalidOperationException("Сеанс изменился.");
                if (owner.Voice.Attempt != null && snapshot.Voice.Phase != VoicePhase.Connected)
                    throw new InvalidOperationException("Дождитесь окончания голосового подключения.");
                owner.Voice.Probe = operation;
                media = owner.Voice.Attempt?.Media;
            }
            await probe(media, operation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        finally
        {
            lock (sync) if (ReferenceEquals(owner.Voice.Probe, operation)) owner.Voice.Probe = null;
            owner.Voice.Lane.Release();
        }
    }

    internal async Task ApplyVoicePreferences(long epoch, SettingsState preferences)
    {
        Session owner;
        lock (sync)
        {
            if (session is not { } current || snapshot.AuthEpoch != epoch) return;
            owner = current;
        }
        await owner.Voice.Lane.WaitAsync().ConfigureAwait(false);
        try
        {
            IVoiceMedia? media;
            lock (sync)
                media = VoiceAllowed(owner) && snapshot.AuthEpoch == epoch ? owner.Voice.Attempt?.Media : null;
            media?.ApplyPreferences(preferences.MicGain, preferences.OutputVolume, preferences.NoiseSuppression);
        }
        finally { owner.Voice.Lane.Release(); }
    }
}
