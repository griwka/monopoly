using Alo.Client.Models;
using Alo.Client.Services;
using Alo.Client.Services.Streaming;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Alo.Client.Controls;

public sealed partial class SourcePicker : ContentDialog
{
    private readonly IAloCommands? commands;
    private readonly CaptureOptions? current;
    private readonly IReadOnlyDictionary<string, SourceDescriptor>? catalog;
    private readonly Func<CaptureOptions, SourceLease, CancellationToken, Task<UiResult>>? apply;
    private readonly CaptureSource[] sources;
    private readonly StreamImage preview;
    private readonly StreamEncoderMode encoder;
    private CancellationTokenSource? previewStop, submission;
    private Task? previewJob;
    private TaskCompletionSource? submissionDone;
    private bool pending;
    private static readonly CaptureSource[] DemoSources =
    [
        new("monitor-1","Монитор 1","1920 × 1080 · основной","ms-appx:///Assets/Sources/source-1.png",true),
        new("monitor-2","Монитор 2","2560 × 1440 · дополнительный","ms-appx:///Assets/Sources/source-2.png",true),
        new("window-1","Alo","Окно приложения","ms-appx:///Assets/Sources/source-3.png",false),
        new("window-2","Браузер","Окно приложения","ms-appx:///Assets/Sources/source-4.png",false),
        new("camera-1","Камера (демо)","Условный видеовход","ms-appx:///Assets/Sources/source-5.png",false,true)
    ];

    public SourcePicker(IAloCommands commands, CaptureOptions? current = null, SettingsState? preferences = null)
        : this(commands, current, preferences, null, null) { }

    internal SourcePicker(CaptureOptions? current, SettingsState preferences, IReadOnlyList<SourceDescriptor> catalog,
        Func<CaptureOptions, SourceLease, CancellationToken, Task<UiResult>> apply)
        : this(null, current, preferences, catalog, apply) { }

    private SourcePicker(IAloCommands? commands, CaptureOptions? current, SettingsState? preferences,
        IReadOnlyList<SourceDescriptor>? catalog, Func<CaptureOptions, SourceLease, CancellationToken, Task<UiResult>>? apply)
    {
        this.commands = commands;
        this.current = current;
        this.catalog = catalog?.ToDictionary(item => item.Id, StringComparer.Ordinal);
        this.apply = apply;
        encoder = current?.Encoder ?? preferences?.StreamEncoder ?? StreamEncoderMode.Auto;
        sources = catalog == null ? DemoSources : catalog.Select(ToPickerItem).ToArray();
        InitializeComponent();
        preview = new(RealPreviewImage);
        if (catalog != null)
        {
            PickerHint.Text = "Предпросмотр виден только вам. Системный звук может включать голоса и уведомления.";
            Denied.Visibility = Vanished.Visibility = Visibility.Collapsed;
            PreviewButton.Visibility = Visibility.Visible;
        }
        if (current != null) { Title = "Сменить источник"; PrimaryButtonText = "Применить"; }
        SourceFilter.SelectedIndex = current?.SourceId.StartsWith("window-") == true ? 1 :
            current?.SourceId.StartsWith("camera-") == true ? 2 : 0;
        Fill(current?.SourceId);
        Quality.SelectedItem = current?.Resolution ?? preferences?.Resolution ?? "1080p";
        Rate.SelectedItem = (current?.Fps ?? preferences?.Fps ?? 60).ToString();
        UpdateBitrate();
        var rate = (current?.BitrateMbps ?? preferences?.Bitrate)?.ToString();
        if (rate != null && Bitrate.Items.Contains(rate)) Bitrate.SelectedItem = rate;
        Audio.IsOn = current?.IncludeAudio ?? preferences?.ShareAudio ?? false;
        Closing += (_, args) =>
        {
            if (pending) { args.Cancel = true; submission?.Cancel(); }
        };
        Closed += (_, _) => previewStop?.Cancel();
    }

    public CaptureOptions? Result { get; private set; }
    public string? SourceName { get; private set; }

    private static CaptureSource ToPickerItem(SourceDescriptor source)
    {
        string icon = source.Kind switch { SourceKind.Monitor => "screen-share", SourceKind.Window => "window-select", _ => "camera" };
        return new(source.Id, source.Name, source.Detail, $"ms-appx:///Assets/Icons/02-voice-stream/{icon}.png",
            source.Kind == SourceKind.Monitor, source.Kind == SourceKind.Camera);
    }

    private void QualityChanged(object sender, SelectionChangedEventArgs e) => UpdateBitrate();

    private void UpdateBitrate()
    {
        if (Bitrate == null || Quality?.SelectedItem is not string resolution || Rate?.SelectedItem is not string fps) return;
        var values = SettingsRules.Rates(resolution, int.Parse(fps)).Select(rate => rate.ToString()).ToArray();
        var selected = Bitrate.SelectedItem as string;
        Bitrate.ItemsSource = values;
        Bitrate.SelectedItem = values.Contains(selected) ? selected : values.FirstOrDefault();
    }

    private void Fill(string? preferred)
    {
        if (Sources == null || SourceFilter == null) return;
        var list = sources.Where(x => SourceFilter.SelectedIndex switch
        { 0 => x.Monitor, 1 => !x.Monitor && !x.Camera, _ => x.Camera }).ToArray();
        Sources.ItemsSource = list;
        Sources.SelectedItem = list.FirstOrDefault(x => x.Id == preferred) ?? list.FirstOrDefault();
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs e) => Fill((Sources?.SelectedItem as CaptureSource)?.Id);

    private void SourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectionLabel == null) return;
        previewStop?.Cancel();
        var selected = Sources.SelectedItem as CaptureSource;
        SelectionLabel.Text = selected is null ? "Нет доступных источников" : "Выбран: " + selected.Name;
        IsPrimaryButtonEnabled = selected != null && !pending;
        if (PreviewButton != null) PreviewButton.IsEnabled = selected != null && !pending;
    }

    private void SetPending(bool value)
    {
        pending = value;
        Pending.IsActive = value;
        Pending.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        IsPrimaryButtonEnabled = !value && Sources.SelectedItem != null;
        PreviewButton.IsEnabled = !value && Sources.SelectedItem != null;
        SourceFilter.IsEnabled = Sources.IsEnabled = Quality.IsEnabled = Rate.IsEnabled = Bitrate.IsEnabled =
            Audio.IsEnabled = Denied.IsEnabled = Vanished.IsEnabled = !value;
    }

    private async void PreviewClick(object sender, RoutedEventArgs args)
    {
        if (pending || catalog == null || Sources.SelectedItem is not CaptureSource item ||
            !catalog.TryGetValue(item.Id, out var descriptor)) return;
        PreviewButton.IsEnabled = false;
        try
        {
            await StopPreview();
            if ((Sources.SelectedItem as CaptureSource)?.Id != item.Id) return;
            previewStop = new();
            previewJob = ShowPreview(descriptor, previewStop.Token);
        }
        finally { PreviewButton.IsEnabled = !pending && Sources.SelectedItem != null; }
    }

    private async Task ShowPreview(SourceDescriptor descriptor, CancellationToken token)
    {
        try
        {
            ErrorBar.IsOpen = false;
            await using var opened = await descriptor.OpenAsync(token);
            using var first = CancellationTokenSource.CreateLinkedTokenSource(token);
            first.CancelAfter(TimeSpan.FromSeconds(6));
            var image = await opened.ReadAsync(first.Token);
            while (!token.IsCancellationRequested)
            {
                var thumbnail = await Task.Run(() => LiveStream.Thumbnail(image), token);
                token.ThrowIfCancellationRequested();
                preview.Paint(thumbnail);
                if (RealPreviewImage.Visibility == Visibility.Collapsed)
                {
                    RealPreviewImage.Visibility = Visibility.Visible;
                    SelectionLabel.Text = "Предпросмотр готов";
                    App.RecordStartup($"M09 preview ready: {descriptor.Kind} {image.Width}x{image.Height}");
                }
                await Task.Delay(125, token);
                image = await opened.ReadAsync(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            App.RecordStartup($"M09 preview failed: {descriptor.Kind} {ex.GetType().Name} 0x{ex.HResult:X8}");
            ErrorBar.Message = "Предпросмотр недоступен. Проверьте источник и разрешения Windows.";
            ErrorBar.IsOpen = true;
        }
        finally
        {
            preview.Paint(null);
            RealPreviewImage.Visibility = Visibility.Collapsed;
        }
    }

    internal async Task StopPreview()
    {
        var stop = previewStop;
        var job = previewJob;
        stop?.Cancel();
        if (job != null) await job;
        if (ReferenceEquals(previewStop, stop))
        {
            previewStop = null;
            previewJob = null;
            stop?.Dispose();
        }
    }

    internal async Task DrainForClose()
    {
        submission?.Cancel();
        var completion = submissionDone?.Task;
        await StopPreview();
        if (completion != null) await completion;
        if (IsLoaded) Hide();
    }

    private async void Confirm(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (Sources.SelectedItem is not CaptureSource source || pending ||
            Quality.SelectedItem is not string resolution || Rate.SelectedItem is not string fps || Bitrate.SelectedItem is not string rate) return;
        var deferral = args.GetDeferral();
        using var operation = new CancellationTokenSource();
        submission = operation;
        var completed = submissionDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            ErrorBar.IsOpen = false;
            var options = new CaptureOptions(source.Id, resolution, int.Parse(fps), Audio.IsOn, int.Parse(rate), encoder);
            SetPending(true);
            SelectionLabel.Text = catalog == null ? "Подключение (демо)…" : "Подготавливаем источник…";
            UiResult response;
            if (catalog != null && apply != null)
            {
                await StopPreview();
                if (!catalog.TryGetValue(source.Id, out var descriptor)) return;
                await using var lease = new SourceLease(await descriptor.OpenAsync(operation.Token));
                response = await apply(options, lease, operation.Token);
            }
            else
            {
                var failure = Denied.IsChecked == true ? "permission_denied" : Vanished.IsChecked == true ? "source_lost" : null;
                response = await commands!.ExecuteAsync(new(current == null ? UiAction.StartShare : UiAction.ChangeShare,
                    Capture: options, DemoFailure: failure), operation.Token);
            }
            if (!response.Success)
            {
                ErrorBar.Message = response.Message;
                ErrorBar.IsOpen = true;
                return;
            }
            Result = options;
            SourceName = source.Name;
            args.Cancel = false;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.RecordStartup($"M09 source failed: {ex.GetType().Name} 0x{ex.HResult:X8}");
            ErrorBar.Message = "Не удалось открыть выбранный источник. Проверьте разрешения Windows.";
            ErrorBar.IsOpen = true;
        }
        finally
        {
            submission = null;
            SetPending(false);
            if (args.Cancel) SelectionLabel.Text = "Выбран: " + source.Name;
            deferral.Complete();
            submissionDone = null;
            completed.TrySetResult();
        }
    }
}
