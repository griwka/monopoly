using Alo.Client.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Alo.Client.Controls;

public sealed partial class SettingsDialog
{
    private readonly SessionCoordinator? audioOwner;
    private readonly long authEpoch;
    private readonly Action? stopAutomatic;
    private CancellationTokenSource? deviceTest;
    private Task? deviceWork;
    private bool dialogClosed;
    private double meter;
    internal bool IsPreviewing => sounds.IsPlaying;

    private void AccentChanged(object sender, TextChangedEventArgs args)
    {
        if (initialized) UpdateTheme();
    }

    private void ResetAccentClick(object sender, RoutedEventArgs args) => AccentInput.Text = "";

    private void ConfigureOnline(string? name)
    {
        InputHint.Text = "Говорите 3 секунды, затем послушайте запись. В звонке вас слышно, пока микрофон включён.";
        OutputHint.Text = "Тестовый сигнал ограничен 20%. Смена устройств вступит в силу при следующем подключении.";
        ProfileHint.Text = "Ник, описание, статус, приватность, аватар и рамка сохраняются на сервере. Баннер и эффекты хранятся на этом устройстве.";
        MicDenied.Visibility = MicLost.Visibility = Visibility.Collapsed;
        OtherMic.Content = "Обновить список";
        PreviewName.Text = name ?? "Ваш профиль";
        AutomationProperties.SetName(MicMeter, "Уровень микрофона");
        LoadDevices(firstLoad: true);
    }

    private static string? DeviceName(ComboBox selector) =>
        selector.SelectedValue is string { Length: > 0 } name ? name : null;

    private void LoadDevices(bool firstLoad = false)
    {
        string? input = firstLoad ? original.InputDeviceName : DeviceName(MicDevice);
        string? output = firstLoad ? original.OutputDeviceName : DeviceName(OutputDevice);
        try
        {
            MicDevice.ItemsSource = AudioSettingsDevices.Catalog(true, input);
            OutputDevice.ItemsSource = AudioSettingsDevices.Catalog(false, output);
        }
        catch (Exception)
        {
            MicDevice.ItemsSource = new[] { new AudioDeviceChoice(input ?? "", input ?? "По умолчанию в Windows", false) };
            OutputDevice.ItemsSource = new[] { new AudioDeviceChoice(output ?? "", output ?? "По умолчанию в Windows", false) };
        }
        MicDevice.SelectedValue = input ?? AudioSettingsDevices.Default;
        OutputDevice.SelectedValue = output ?? AudioSettingsDevices.Default;
    }

    private async Task RunDeviceTest(bool input)
    {
        var choice = (input ? MicDevice : OutputDevice).SelectedItem as AudioDeviceChoice;
        if (choice?.Available != true)
        {
            Status("Устройство недоступно. Обновите список или проверьте настройки Windows.", true);
            return;
        }
        sounds.Stop();
        stopAutomatic?.Invoke();
        double volume = OutputLevel.Value, gain = Gain.Value;
        bool noise = Noise.IsOn;
        var output = OutputDevice.SelectedItem as AudioDeviceChoice;
        if (output?.Available != true)
        {
            Status("Выберите доступное устройство воспроизведения.", true);
            return;
        }
        using var cancel = new CancellationTokenSource();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        deviceTest = cancel;
        deviceWork = finished.Task;
        Busy(true);
        MicDevice.IsEnabled = OutputDevice.IsEnabled = Gain.IsEnabled = Noise.IsEnabled = OutputLevel.IsEnabled = false;
        OtherMic.Visibility = TestMic.Visibility = Visibility.Collapsed;
        StopDeviceTest.Visibility = Visibility.Visible;
        Status(input ? "Говорите · запись 3 секунды" : "Проверка звука…", false);
        Volatile.Write(ref meter, 0);
        DispatcherQueueTimer? timer = null;
        if (input)
        {
            timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(100);
            timer.Tick += (_, _) => MicMeter.Value = Volatile.Read(ref meter);
            timer.Start();
        }
        bool completed = false;
        try
        {
            await audioOwner!.WithAudioProbe(authEpoch, async (media, ct) =>
            {
                if (!input) { await AudioSettingsDevices.TestOutput(choice.Id, volume, ct).ConfigureAwait(false); completed = true; return; }
                if (media != null && media is not VoiceRoom) throw new InvalidOperationException("Проверка в этом режиме недоступна.");
                await AudioSettingsDevices.TestInput(media as VoiceRoom, choice.Id, output.Id, gain, noise, volume,
                    level => Volatile.Write(ref meter, level),
                    () => DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!dialogClosed && deviceTest == cancel) Status("Слушайте запись…", false);
                    }), ct).ConfigureAwait(false);
                completed = true;
            }, cancel.Token);
            if (!dialogClosed) Status(!completed || cancel.IsCancellationRequested ? "Тест остановлен." :
                input ? "Запись воспроизведена." : "Проверочный сигнал отправлен на выбранный выход.", false);
        }
        catch (InvalidOperationException error)
        {
            if (!dialogClosed) Status(error.Message, true);
        }
        catch (Exception)
        {
            if (!dialogClosed) Status("Проверка не удалась. Проверьте устройство, разрешения Windows и текущее голосовое подключение.", true);
        }
        finally
        {
            timer?.Stop();
            MicMeter.Value = 0;
            StopDeviceTest.Visibility = Visibility.Collapsed;
            MicDevice.IsEnabled = OutputDevice.IsEnabled = Gain.IsEnabled = Noise.IsEnabled = OutputLevel.IsEnabled = true;
            OtherMic.Visibility = TestMic.Visibility = Visibility.Visible;
            deviceTest = null;
            deviceWork = null;
            Busy(false);
            finished.TrySetResult();
        }
    }

    private void StopDeviceTestClick(object sender, RoutedEventArgs args) => deviceTest?.Cancel();

    private async void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (deviceWork is { } test)
        {
            var deferral = args.GetDeferral();
            try { deviceTest?.Cancel(); await test; }
            finally { deferral.Complete(); }
        }
        else if (pending) args.Cancel = true;
    }

    internal async Task DrainForClose()
    {
        deviceTest?.Cancel();
        if (deviceWork is { } work) await work;
        if (!dialogClosed) Hide();
    }
}
