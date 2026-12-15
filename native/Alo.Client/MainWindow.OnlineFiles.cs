using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Alo.Client.Models;
using Alo.Client.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Windows.Storage.Pickers;

namespace Alo.Client;

public sealed partial class MainWindow
{
    private sealed class TransferRow(Guid id, FileOperation kind, StackPanel view, TextBlock status, ProgressBar progress, Button cancel)
    {
        internal Guid Id { get; } = id;
        internal FileOperation Kind { get; } = kind;
        internal StackPanel View { get; } = view;
        internal TextBlock Status { get; } = status;
        internal ProgressBar Progress { get; } = progress;
        internal Button Cancel { get; } = cancel;
        internal CancellationTokenSource Stop { get; } = new();
        internal bool Finished { get; set; }
    }

    private readonly Dictionary<Guid, TransferRow> fileRows = [];
    private readonly Dictionary<MessageKey, (AttachmentInfo Attachment, WriteableBitmap Image)> filePreviews = [];
    private StackPanel? fileShelf;
    private ScrollViewer? fileShelfScroll;
    private ContentDialog? openFilePreview;
    private bool filePickerOpen;

    private void InitializeFileShelf()
    {
        fileShelf = new StackPanel { Spacing = 6, Margin = new Thickness(12, 4, 12, 4) };
        fileShelfScroll = new ScrollViewer
        {
            Content = fileShelf, MaxHeight = 155, Visibility = Visibility.Collapsed
        };
        OnlineFeedbackHost.Children.Insert(OnlineFeedbackHost.Children.IndexOf(Feedback), fileShelfScroll);
    }

    private async Task PickOnlineFiles()
    {
        if (filePickerOpen || !SocialReady || OnlineState.Selected is not { } target) return;
        var intent = CaptureSocialIntent();
        var reply = onlineReply;
        long draft = draftRevision;
        if (reply.HasValue && target.Kind == ConversationKind.Channel)
        {
            Notify("Отмените ответ перед отправкой файла в канал.", true);
            return;
        }
        try
        {
            var selected = await PickFilesFromSystem();
            if (selected.Count == 0 || closed || !intent.IsCurrent(OnlineState, socialIntent)) return;
            if (selected.Count > FilePolicy.MaxOutstanding)
                Notify("За один раз можно добавить до восьми файлов.", true);
            List<Task<bool>> accepted = [];
            foreach (var file in selected.Take(FilePolicy.MaxOutstanding))
            {
                if (closed || !intent.IsCurrent(OnlineState, socialIntent)) break;
                long length;
                try { length = file.Length; }
                catch (Exception error) when (error is IOException or COMException or UnauthorizedAccessException or OverflowException)
                {
                    if (!closed && intent.IsCurrent(OnlineState, socialIntent))
                        AddFailedFileRow(file.Name, "Не удалось узнать размер файла.");
                    continue;
                }
                if (closed || !intent.IsCurrent(OnlineState, socialIntent)) break;
                var row = AddFileRow(file.Name, FileOperation.Upload);
                var spec = new UploadSpec(intent.Epoch, target, reply, file.Name, length, token =>
                {
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult<Stream>(new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                        FileOptions.Asynchronous | FileOptions.SequentialScan));
                });
                accepted.Add(CompleteUpload(row, spec));
            }
            var outcomes = await Task.WhenAll(accepted);
            if (outcomes.Length == selected.Count && outcomes.Length != 0 && outcomes.All(result => result) && !closed &&
                draft == draftRevision && intent.IsCurrent(OnlineState, socialIntent) && onlineReply == reply)
                ClearOnlineReply();
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!closed && intent.IsCurrent(OnlineState, socialIntent)) Notify("Не удалось выбрать файлы.", true);
        }
    }

    private async Task<IReadOnlyList<FileInfo>> PickFilesFromSystem()
    {
        filePickerOpen = true;
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            picker.FileTypeFilter.Add("*");
            App.RecordStartup("M06 file picker opening");
            var selected = await picker.PickMultipleFilesAsync();
            App.RecordStartup($"M06 file picker returned {selected?.Count ?? 0}");
            return selected?.Select(file => new FileInfo(file.Path)).ToArray() ?? [];
        }
        finally { filePickerOpen = false; }
    }

    private async Task<string?> PickFolderFromSystem()
    {
        filePickerOpen = true;
        try
        {
            var picker = new FolderPicker(AppWindow.Id);
            App.RecordStartup("M06 folder picker opening");
            var selected = await picker.PickSingleFolderAsync();
            App.RecordStartup(selected == null ? "M06 folder picker cancelled" : "M06 folder picker selected");
            return selected?.Path;
        }
        finally { filePickerOpen = false; }
    }

    private async Task<bool> CompleteUpload(TransferRow row, UploadSpec spec)
    {
        var result = await authorization!.UploadAsync(row.Id, spec, ReportFileProgress, row.Stop.Token);
        FinishFileRow(row, result);
        return result.Outcome == FileOutcome.Success;
    }

    private FrameworkElement OnlineAttachmentCard(MessageKey key, AttachmentInfo attachment)
    {
        var content = new StackPanel { Spacing = 6 };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        heading.Children.Add(new Image { Width = 27, Height = 27,
            Source = ImageFrom($"Icons/04-file-types/{FilePolicy.Icon(attachment.Name)}.png") });
        var filename = Label(FilePolicy.DisplayName(attachment.Name), "AloName");
        ToolTipService.SetToolTip(filename, filename.Text);
        heading.Children.Add(filename);
        content.Children.Add(heading);
        content.Children.Add(Label(FileBytes(attachment.Bytes)));
        if (FilePolicy.IsExecutableName(attachment.Name))
            content.Children.Add(Label("Этот файл может запускать код."));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var save = ActionButton("Скачать файл", async () => await SaveOnlineFile(key, attachment));
        AutomationProperties.SetName(save, "Скачать файл: " + filename.Text);
        buttons.Children.Add(save);
        if (PreviewPolicy.SupportsName(attachment.Name))
        {
            var preview = ActionButton("Предпросмотр", async () => await PreviewOnlineFile(key, attachment));
            AutomationProperties.SetName(preview, "Предпросмотр: " + filename.Text);
            buttons.Children.Add(preview);
        }
        content.Children.Add(buttons);
        return new Border { Child = content, Padding = new Thickness(10), Background = B("AloPanel"),
            CornerRadius = new CornerRadius(10), HorizontalAlignment = HorizontalAlignment.Stretch };
    }

    private async Task SaveOnlineFile(MessageKey key, AttachmentInfo attachment)
    {
        if (!SocialReady || filePickerOpen || OnlineState.Selected != key.Conversation) return;
        var intent = CaptureSocialIntent();
        try
        {
            var folder = await PickFolderFromSystem();
            if (folder == null || closed || !intent.IsCurrent(OnlineState, socialIntent)) return;
            var row = AddFileRow(attachment.Name, FileOperation.Download);
            var task = authorization!.DownloadAsync(row.Id, new(intent.Epoch, key, attachment, folder),
                ReportFileProgress, row.Stop.Token);
            FinishFileRow(row, await task);
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!closed && intent.IsCurrent(OnlineState, socialIntent)) Notify("Не удалось выбрать папку.", true);
        }
    }

    private async Task PreviewOnlineFile(MessageKey key, AttachmentInfo attachment)
    {
        if (!SocialReady || onlineDialogOpen || OnlineState.Selected != key.Conversation ||
            fileRows.Values.Any(row => row.Kind == FileOperation.Preview && !row.Finished)) return;
        var intent = CaptureSocialIntent();
        WriteableBitmap image;
        if (filePreviews.TryGetValue(key, out var cached) && cached.Attachment == attachment)
            image = cached.Image;
        else
        {
            var row = AddFileRow(attachment.Name, FileOperation.Preview);
            var result = await authorization!.DownloadAsync(row.Id, new(intent.Epoch, key, attachment, "", Preview: true),
                ReportFileProgress, row.Stop.Token, ImageAttachmentPreview.DecodeAsync);
            FinishFileRow(row, result);
            if (result.Preview is not { } pixels || closed || !intent.IsCurrent(OnlineState, socialIntent) ||
                !OnlineState.Histories.TryGetValue(key.Conversation, out var history) ||
                !history.Any(message => message.Key == key && message.Attachment == attachment)) return;
            image = new WriteableBitmap(pixels.Width, pixels.Height);
            using (var buffer = image.PixelBuffer.AsStream()) buffer.Write(pixels.Bytes);
            image.Invalidate();
            if (filePreviews.Count >= 4) filePreviews.Remove(filePreviews.Keys.First());
            filePreviews[key] = (attachment, image);
        }
        var visual = new Image { Source = image, MaxHeight = 430, MaxWidth = 540 };
        var dialog = Dialog(FilePolicy.DisplayName(attachment.Name), visual, "Готово");
        openFilePreview = dialog;
        try { await ShowOnlineDialog(dialog); }
        finally { if (ReferenceEquals(openFilePreview, dialog)) openFilePreview = null; }
    }

    private void PruneFilePreviews(IReadOnlyCollection<MessageSnapshot> history)
    {
        foreach (var key in filePreviews.Keys.Where(key => !history.Any(row =>
                     row.Key == key && row.Attachment == filePreviews[key].Attachment)).ToArray())
            filePreviews.Remove(key);
    }

    private TransferRow AddFileRow(string name, FileOperation kind)
    {
        foreach (var prior in fileRows.Values.Where(row => row.Finished).Take(Math.Max(0, fileRows.Count - 7)).ToArray())
        {
            fileRows.Remove(prior.Id);
            fileShelf!.Children.Remove(prior.View);
        }
        var label = kind switch { FileOperation.Upload => "Отправка", FileOperation.Download => "Скачивание", _ => "Предпросмотр" };
        var status = Label("В очереди");
        var progress = new ProgressBar();
        var line = new StackPanel { Margin = new Thickness(6), Spacing = 2 };
        line.Children.Add(Label($"{label}: {FilePolicy.DisplayName(name)}", "AloName"));
        line.Children.Add(status);
        line.Children.Add(progress);
        var cancel = new Button { Content = "Отменить передачу", Style = S("AloButton") };
        line.Children.Add(cancel);
        var row = new TransferRow(Guid.NewGuid(), kind, line, status, progress, cancel);
        cancel.Click += (_, _) =>
        {
            row.Cancel.IsEnabled = false;
            row.Status.Text = "Отменяем передачу…";
            row.Stop.Cancel();
        };
        fileRows.Add(row.Id, row);
        fileShelf!.Children.Add(line);
        fileShelfScroll!.Visibility = Visibility.Visible;
        return row;
    }

    private void AddFailedFileRow(string name, string message)
    {
        var row = AddFileRow(name, FileOperation.Upload);
        FinishFileRow(row, new(row.Id, OnlineState.AuthEpoch, FileOutcome.Failed, "local_error", message));
    }

    private void ReportFileProgress(TransferProgress signal) => DispatcherQueue.TryEnqueue(() =>
    {
        if (closed || OnlineState.AuthEpoch != signal.AuthEpoch || !fileRows.TryGetValue(signal.OperationId, out var row)
            || row.Finished) return;
        var count = FileBytes(signal.Bytes) + (signal.Total is long total ? $" / {FileBytes(total)}" : "");
        row.Status.Text = signal.Phase switch
        {
            FilePhase.Preparing => "Открываем файл",
            FilePhase.Sending => $"Передано в HTTP: {count}",
            FilePhase.Receiving => $"Получено по HTTP: {count}",
            FilePhase.Confirming => $"Ожидаем подтверждение сервера · {count}",
            FilePhase.Saving => row.Kind == FileOperation.Preview ? "Проверяем изображение" : "Проверяем и сохраняем файл",
            _ => "В очереди"
        };
        row.Progress.IsIndeterminate = signal.Total is null || signal.Phase is FilePhase.Confirming or FilePhase.Saving;
        row.Progress.Value = signal.Total is > 0 ? Math.Min(100, 100d * signal.Bytes / signal.Total.Value) : 0;
    });

    private void FinishFileRow(TransferRow row, TransferResult result)
    {
        row.Stop.Dispose();
        if (closed || OnlineState.AuthEpoch != result.AuthEpoch || !fileRows.ContainsKey(row.Id) || row.Finished) return;
        row.Finished = true;
        row.Cancel.Visibility = row.Progress.Visibility = Visibility.Collapsed;
        row.Status.Text = result.Message + (result.SavedPath is { } path ? " " + Path.GetFileName(path) : "");
        if (result.Outcome == FileOutcome.Success && row.Kind != FileOperation.Preview && SocialSoundsEnabled &&
            OnlineState.Account?.ServerStatus != "Не беспокоить") _ = PlayEvent("file-complete");
    }

    private void ClearFilePreviews()
    {
        foreach (var row in fileRows.Values.Where(row => row.Kind == FileOperation.Preview && !row.Finished))
            row.Stop.Cancel();
        filePreviews.Clear();
        openFilePreview?.Hide();
    }

    private void ClearFileShelf()
    {
        ClearFilePreviews();
        foreach (var row in fileRows.Values.Where(row => !row.Finished)) row.Stop.Cancel();
        fileRows.Clear();
        fileShelf?.Children.Clear();
        if (fileShelfScroll != null) fileShelfScroll.Visibility = Visibility.Collapsed;
    }

    private static string FileBytes(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024d * 1024):0.##} МиБ" :
        bytes >= 1024 ? $"{bytes / 1024d:0.##} КиБ" : $"{bytes} байт";
}
