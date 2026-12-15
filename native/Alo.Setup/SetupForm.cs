using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using Alo.Setup.Core;
namespace Alo.Setup;

internal sealed class SetupForm : Form
{
    private static readonly Color Bg = ColorTranslator.FromHtml("#272731"), Side = ColorTranslator.FromHtml("#22222C"), PanelColor = ColorTranslator.FromHtml("#34343F"), Accent = ColorTranslator.FromHtml("#FFBF89"), Ink = ColorTranslator.FromHtml("#F5F0F6"), Muted = ColorTranslator.FromHtml("#B6A9BD"), Error = ColorTranslator.FromHtml("#F28B91");
    private readonly Label heading = new(), description = new(), status = new(), steps = new();
    private readonly TextBox path = new();
    private readonly CheckBox desktop = new() { Text = "Создать ярлык на рабочем столе", Checked = true, AutoSize = true };
    private readonly CheckBox launch = new() { Text = "Запустить Alo после установки", Checked = true, AutoSize = true };
    private readonly Button browse = new(), back = new(), next = new();
    private readonly ProgressBar progress = new() { Minimum = 0, Maximum = 100, Dock = DockStyle.Fill };
    private readonly FlowLayoutPanel options = new() { FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill, AutoScroll = true };
    private readonly TableLayoutPanel pathRow = new() { ColumnCount = 2, RowCount = 1, Height = 44, Width = 430 };
    private int page; private CancellationTokenSource? cancel; private InstallResult? installed; private bool busy;
    private readonly Deployment deployment;
    public SetupForm(Deployment deployment)
    {
        this.deployment = deployment;
        Text = "Установка Alo"; StartPosition = FormStartPosition.CenterScreen; ClientSize = new(850, 540); MinimumSize = new(790, 520);
        AutoScaleDimensions = new SizeF(96,96); AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10); BackColor = Bg; ForeColor = Ink; Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = System.Windows.Forms.Padding.Empty, Padding = System.Windows.Forms.Padding.Empty };
        root.ColumnStyles.Add(new(SizeType.Absolute, 245)); root.ColumnStyles.Add(new(SizeType.Percent,100)); Controls.Add(root);
        var rail = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Side, Padding = new(28), ColumnCount = 1, RowCount = 5, Margin = System.Windows.Forms.Padding.Empty };
        rail.RowStyles.Add(new(SizeType.Absolute, 115)); rail.RowStyles.Add(new(SizeType.Absolute, 54)); rail.RowStyles.Add(new(SizeType.Absolute, 56)); rail.RowStyles.Add(new(SizeType.Percent,100)); rail.RowStyles.Add(new(SizeType.Absolute, 40));
        using (var logo = Assembly.GetExecutingAssembly().GetManifestResourceStream("Alo.Setup.Logo.png")!)
        using (var im = Image.FromStream(logo)) rail.Controls.Add(new PictureBox { Image = new Bitmap(im), SizeMode = PictureBoxSizeMode.Zoom, Dock = DockStyle.Fill },0,0);
        rail.Controls.Add(LabelFor("Alo",30,Accent,true),0,1); rail.Controls.Add(LabelFor("На связи без шума.",11,Muted),0,2);
        steps.Dock = DockStyle.Fill; steps.ForeColor = Accent; steps.TextAlign = ContentAlignment.MiddleLeft; rail.Controls.Add(steps,0,3);
        rail.Controls.Add(LabelFor("WINDOWS  •  x64",9,Muted),0,4); root.Controls.Add(rail,0,0);
        var content = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(32,32,32,20), ColumnCount = 1, RowCount = 5, Margin = System.Windows.Forms.Padding.Empty };
        content.RowStyles.Add(new(SizeType.Absolute,60)); content.RowStyles.Add(new(SizeType.Absolute,82)); content.RowStyles.Add(new(SizeType.Percent,100)); content.RowStyles.Add(new(SizeType.Absolute,70)); content.RowStyles.Add(new(SizeType.Absolute,52));
        heading.Font = new Font("Segoe UI",24,FontStyle.Bold); heading.Dock = DockStyle.Fill; heading.ForeColor = Ink;
        description.Dock = DockStyle.Fill; description.ForeColor = Muted;
        status.Dock = DockStyle.Fill; status.ForeColor = Muted;
        content.Controls.Add(heading,0,0); content.Controls.Add(description,0,1); content.Controls.Add(options,0,2); content.Controls.Add(status,0,3);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        StyleButton(next,"Далее",true,150); StyleButton(back,"Закрыть",false,125); buttons.Controls.Add(next); buttons.Controls.Add(back); content.Controls.Add(buttons,0,4); root.Controls.Add(content,1,0);
        path.Text = deployment.DefaultRoot; path.BackColor = PanelColor; path.ForeColor = Ink; path.BorderStyle = BorderStyle.FixedSingle; path.Dock = DockStyle.Fill; path.AccessibleName = "Папка установки Alo";
        if (deployment.TestDirectory != null) launch.Checked = false;
        pathRow.ColumnStyles.Add(new(SizeType.Percent,100)); pathRow.ColumnStyles.Add(new(SizeType.Absolute,105)); pathRow.Controls.Add(path,0,0); StyleButton(browse,"Обзор…",false,100); pathRow.Controls.Add(browse,1,0);
        browse.Click += (_,_) => { using var f = new FolderBrowserDialog { Description = "Выберите пустую папку для Alo", UseDescriptionForTitle = true }; if (f.ShowDialog(this) == DialogResult.OK) path.Text = f.SelectedPath; };
        launch.CheckedChanged += (_,_) => { if(page==3) next.Text=launch.Checked?"Запустить Alo":"Готово"; };
        next.Click += async (_,_) => await Advance(); back.Click += (_,_) => GoBack();
        content.Resize += (_,_) => { pathRow.Width = Math.Max(240,options.ClientSize.Width-10); progress.Width = Math.Max(220,options.ClientSize.Width-12); };
        FormClosing += (_,e) => { if(busy) { e.Cancel = true; cancel?.Cancel(); status.Text = "Остановка установки…"; } };
        ShowPage(0);
    }
    private static Label LabelFor(string value,float size,Color color,bool bold=false) => new() { Text=value, Font=new Font("Segoe UI",size,bold?FontStyle.Bold:FontStyle.Regular), ForeColor=color, Dock=DockStyle.Fill, AutoEllipsis=true, TextAlign=ContentAlignment.MiddleLeft };
    private static void StyleButton(Button button,string title,bool primary,int width)
    {
        button.Text=title; button.Width=width; button.Height=40; button.FlatStyle=FlatStyle.Flat; button.FlatAppearance.BorderColor=primary?Accent:ColorTranslator.FromHtml("#514854"); button.BackColor=primary?Accent:PanelColor; button.ForeColor=primary?ColorTranslator.FromHtml("#30272A"):Ink; button.Font=new Font("Segoe UI",10,FontStyle.Bold); button.UseVisualStyleBackColor=false;
    }
    private void AddText(string text) => options.Controls.Add(new Label { Text=text, ForeColor=Ink, AutoSize=true, MaximumSize=new Size(Math.Max(220,options.ClientSize.Width-16),0), Margin=new Padding(0,0,0,14) });
    private void ShowPage(int p,string? failure=null)
    {
        page=p; options.Controls.Clear(); status.ForeColor=Muted; status.Text=""; next.Enabled=true; back.Enabled=true; back.Text=p==0||p>=3?"Закрыть":"Назад";
        steps.Text=p==4?"01  Приветствие\n\n02  Параметры\n\n03  Установка\n\n!    Ошибка":$"{(p==0?"●":"○")}  01  Приветствие\n\n{(p==1?"●":"○")}  02  Параметры\n\n{(p==2?"●":"○")}  03  Установка\n\n{(p==3?"●":"○")}  04  Готово";
        switch(p)
        {
            case 0: heading.Text="Будь на связи."; description.Text="Сообщения, звонки и трансляции в одном приложении. Установите Alo для текущего пользователя."; AddText("Windows x64 • нативный клиент WinUI 3"); AddText("Для входа и общения подключитесь к интернету."); next.Text="Далее →"; break;
            case 1: heading.Text="Параметры установки"; description.Text="Выберите пустую папку или прежнюю папку Alo. Ярлык в меню «Пуск» создаётся автоматически."; pathRow.Width=Math.Max(240,options.ClientSize.Width-10); options.Controls.Add(pathRow); desktop.ForeColor=Ink; options.Controls.Add(desktop); AddText("Существующие управляемые ярлыки обновляются. Настройки Alo не удаляются."); next.Text="Установить"; break;
            case 2: heading.Text="Устанавливаем Alo"; description.Text="Распаковываем проверенный пакет клиента и создаём ярлыки Windows."; progress.Value=0; progress.Dock=DockStyle.None; progress.Width=Math.Max(240,options.ClientSize.Width-12); progress.Height=22; options.Controls.Add(progress); next.Text="Установка…"; next.Enabled=false; back.Text="Отмена"; break;
            case 3: heading.Text="Alo готов!"; description.Text="Клиент установлен. Теперь можно открыть Alo из меню «Пуск»."; AddText(installed?.Executable??""); launch.ForeColor=Ink; options.Controls.Add(launch); next.Text="Готово"; next.Text=launch.Checked?"Запустить Alo":"Готово"; break;
            case 4: heading.Text="Не удалось установить"; description.Text="Исправьте указанную причину и повторите установку. Существующие версии и настройки не удалены."; status.ForeColor=Error; status.Text=failure??"Установка прервана."; next.Text="Повторить"; break;
        }
        AcceptButton=next;
    }
    private void GoBack() { if(busy){cancel?.Cancel(); status.Text="Остановка установки…";return;} if(page==1)ShowPage(0);else Close(); }
    private async Task Advance()
    {
        if(busy)return;
        if(page==0||page==4){ShowPage(1);return;}
        if(page==3){if(launch.Checked && installed!=null) {try{Process.Start(new ProcessStartInfo(installed.Executable){WorkingDirectory=installed.ReleaseDirectory,UseShellExecute=true});}catch(Exception e){status.ForeColor=Error;status.Text="Не удалось запустить Alo: "+e.Message;return;}}Close();return;}
        if(page!=1)return;
        var root=path.Text.Trim(); var addDesktop=desktop.Checked;
        ShowPage(2); busy=true; cancel=new CancellationTokenSource();
        try
        {
            using var lease = deployment.Lock();
            deployment.ValidateRoot(root);
            var assembly=Assembly.GetExecutingAssembly();
            using var payload=assembly.GetManifestResourceStream("Alo.Setup.Payload.zip")??throw new InvalidOperationException("Пакет клиента отсутствует. Запустите build.ps1 для сборки полного установщика.");
            using var hash=assembly.GetManifestResourceStream("Alo.Setup.Payload.sha256")??throw new InvalidOperationException("Нет контрольной суммы пакета.");
            using var reader=new StreamReader(hash); var expected=reader.ReadToEnd();
            var report=new Progress<int>(v=>{if(page==2){progress.Value=Math.Max(progress.Value,Math.Clamp(v,0,100));status.Text=$"Выполнено {progress.Value}%";}});
            var token=cancel.Token;
            var result=await Task.Run(()=>PayloadInstaller.Install(payload,expected,root,report,token),token);
            // COM shortcuts run on the UI STA, after extraction. Cancellation before this point leaves a complete unused release.
            try
            {
                token.ThrowIfCancellationRequested();
                deployment.Activate(result, addDesktop);
            }
            catch
            {
                PayloadInstaller.RemoveRelease(result.Root, result.ReleaseDirectory);
                throw;
            }
            installed=result; progress.Value=100; ShowPage(3);
        }
        catch(OperationCanceledException){ShowPage(4,"Установка отменена. Можно повторить.");}
        catch(Exception e){ShowPage(4,e.Message);}
        finally{busy=false;cancel.Dispose();cancel=null;}
    }
}

