using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class Bootstrap : Form
{
    private readonly Label status = new Label { AutoSize = false, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
    private readonly ProgressBar progress = new ProgressBar { Dock = DockStyle.Fill, Style = ProgressBarStyle.Marquee };
    private readonly Button retry = new Button { Dock = DockStyle.Fill, Text = "Повторить", Visible = false };
    private CancellationTokenSource cancellation;

    [STAThread]
    private static void Main()
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new Bootstrap());
    }

    private Bootstrap()
    {
        Text = "Установка Alo";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(420, 160);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        BackColor = Color.FromArgb(39, 39, 49);
        ForeColor = Color.FromArgb(245, 240, 246);
        Font = new Font("Segoe UI", 10);
        retry.FlatStyle = FlatStyle.Flat;
        retry.BackColor = Color.FromArgb(255, 191, 137);
        retry.ForeColor = BackColor;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), RowCount = 3, ColumnCount = 1 };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        layout.Controls.Add(status, 0, 0);
        layout.Controls.Add(progress, 0, 1);
        layout.Controls.Add(retry, 0, 2);
        Controls.Add(layout);
        Shown += async (sender, args) => await Download();
        retry.Click += async (sender, args) => await Download();
        FormClosing += (sender, args) =>
        {
            if (cancellation == null) return;
            args.Cancel = true;
            cancellation.Cancel();
        };
    }

    private async Task Download()
    {
        if (cancellation != null) return;
        cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var token = cancellation.Token;
        string folder = Path.Combine(Path.GetTempPath(), "Alo-Download-" + Guid.NewGuid().ToString("N"));
        string target = Path.Combine(folder, "Alo-Setup-Offline.exe");
        bool launched = false;
        retry.Visible = false;
        progress.Style = ProgressBarStyle.Marquee;
        status.Text = "Подключаемся к серверу Alo…";
        try
        {
            Directory.CreateDirectory(folder);
            using (var handler = new HttpClientHandler { AllowAutoRedirect = false })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) })
            using (var response = await client.GetAsync(AloPackage.Url, HttpCompletionOption.ResponseHeadersRead, token))
            {
                if (response.StatusCode != HttpStatusCode.OK ||
                    response.Content.Headers.ContentLength.GetValueOrDefault(AloPackage.Bytes) != AloPackage.Bytes)
                    throw new InvalidDataException("Сервер не предоставил эту версию Alo.");
                progress.Style = ProgressBarStyle.Blocks;
                progress.Value = 0;
                using (var source = await response.Content.ReadAsStreamAsync())
                using (var destination = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true))
                using (var checksum = SHA256.Create())
                {
                    var buffer = new byte[128 * 1024];
                    long bytes = 0;
                    int count;
                    while ((count = await source.ReadAsync(buffer, 0, buffer.Length, token)) != 0)
                    {
                        bytes += count;
                        if (bytes > AloPackage.Bytes) throw new InvalidDataException("Получен лишний объём данных.");
                        await destination.WriteAsync(buffer, 0, count, token);
                        checksum.TransformBlock(buffer, 0, count, null, 0);
                        int percent = (int)(bytes * 100 / AloPackage.Bytes);
                        if (progress.Value != percent)
                        {
                            progress.Value = percent;
                            status.Text = "Скачиваем Alo… " + percent + "%";
                        }
                    }
                    checksum.TransformFinalBlock(new byte[0], 0, 0);
                    if (bytes != AloPackage.Bytes || !string.Equals(
                        BitConverter.ToString(checksum.Hash).Replace("-", ""), AloPackage.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Загрузка повреждена. Скачайте пакет повторно.");
                }
            }
            token.ThrowIfCancellationRequested();
            using (var child = Process.Start(new ProcessStartInfo(target, "--downloaded") { UseShellExecute = false }))
                launched = child != null;
            if (!launched) throw new IOException("Не удалось открыть мастер установки.");
        }
        catch (OperationCanceledException) { status.Text = "Загрузка прервана."; }
        catch (HttpRequestException) { status.Text = "Не удалось связаться с сервером Alo. Проверьте подключение и повторите."; }
        catch (Exception error) { status.Text = error.Message; }
        finally
        {
            cancellation.Dispose();
            cancellation = null;
            if (!launched)
            {
                try { File.Delete(target); Directory.Delete(folder); } catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                progress.Value = 0;
                progress.Style = ProgressBarStyle.Blocks;
                retry.Visible = true;
            }
        }
        if (launched) Close();
    }
}
