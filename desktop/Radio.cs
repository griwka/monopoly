using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

[assembly: AssemblyTitle("Alo")]
[assembly: AssemblyProduct("Alo")]
[assembly: AssemblyDescription("Голосовая связь для игровой компании")]
[assembly: AssemblyVersion("1.2.0.0")]

internal class RadioWindow : Form {
    const string Local = "https://radio.invalid/";
    const string Endpoint = "https://94.141.103.161:8443";
    WebView2 view;
    readonly X509Certificate2 root;
    readonly Dictionary<string,string> mime = new Dictionary<string,string> {
        {"alo-interactions.js","text/javascript"},{"alo-interactions.css","text/css"},{"kit.js","text/javascript"},{"kit-assets.js","text/javascript"},{"rnnoise.wasm","application/wasm"},{"noise-nodes.js","text/javascript"},{"rnnoise-worklet.js","text/javascript"},{"sound.js","text/javascript; charset=utf-8"},{"index.html","text/html; charset=utf-8"},{"app.js","text/javascript; charset=utf-8"},
        {"style.css","text/css"},{"manifest.json","application/json"},{"icon.png","image/png"}
    };
    static Stream Resource(string name) { return Assembly.GetExecutingAssembly().GetManifestResourceStream(name); }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr handle,int attribute,ref int value,int size);
    [DllImport("user32.dll", EntryPoint="GetWindowLongW")]
    static extern int GetWindowStyle(IntPtr handle,int index);
    [DllImport("user32.dll", EntryPoint="SetWindowLongW")]
    static extern int SetWindowStyle(IntPtr handle,int index,int style);
    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr handle,IntPtr after,int x,int y,int width,int height,uint flags);
    int savedStyle;
    Rectangle savedBounds;
    FormWindowState savedState;
    void ExpandPlayer(bool expand) {
        if(expand == (savedStyle != 0)) return;
        if(expand) {
            var display = Screen.FromHandle(Handle).Bounds;
            savedState = WindowState;
            savedBounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            WindowState = FormWindowState.Normal;
            savedStyle = GetWindowStyle(Handle,-16);
            SetWindowStyle(Handle,-16,savedStyle & ~0x00CF0000);
            SetWindowPos(Handle,IntPtr.Zero,display.X,display.Y,display.Width,display.Height,0x24);
        } else {
            SetWindowStyle(Handle,-16,savedStyle);
            var r = savedBounds;
            SetWindowPos(Handle,IntPtr.Zero,r.X,r.Y,r.Width,r.Height,0x24);
            savedStyle = 0;
            WindowState = savedState;
        }
    }

    readonly Dictionary<string,string> downloads = new Dictionary<string,string>();
    readonly HashSet<string> saving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static string SafeFileName(string name) {
        foreach(char ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch,'_');
        name = name.Substring(0,Math.Min(name.Length,150)).Trim().TrimEnd('.');
        if(name.Length == 0) return "Вложение";
        if(System.Text.RegularExpressions.Regex.IsMatch(name,@"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]) *(\.|$)",System.Text.RegularExpressions.RegexOptions.IgnoreCase)) name = "_" + name;
        return name;
    }
    void HandleDownload(object sender, CoreWebView2DownloadStartingEventArgs e) {
        var core = (CoreWebView2)sender;
        var operation = e.DownloadOperation;
        e.Handled = true;
        string name;
        if(!downloads.TryGetValue(operation.Uri,out name)) { e.Cancel = true; return; }
        downloads.Remove(operation.Uri);
        try {
            string folder = core.Profile.DefaultDownloadFolderPath;
            string path = Path.Combine(folder,name);
            for(int i=1;File.Exists(path) || Directory.Exists(path) || saving.Contains(path);i++)
                path = Path.Combine(folder,Path.GetFileNameWithoutExtension(name)+" ("+i+")"+Path.GetExtension(name));
            e.ResultFilePath = path;
            saving.Add(path);
            operation.StateChanged += delegate {
                if(operation.State == CoreWebView2DownloadState.InProgress) return;
                saving.Remove(path);
                if(!view.IsDisposed) core.PostWebMessageAsString(operation.State == CoreWebView2DownloadState.Completed ?
                    "notice:Сохранено в папку загрузок: "+Path.GetFileName(path) : "notice:Не удалось сохранить файл. Проверь место в папке загрузок.");
            };
        } catch(Exception) {
            e.Cancel = true;
            core.PostWebMessageAsString("notice:Не удалось сохранить файл в папку загрузок.");
        }
    }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        int dark=1, titleColor=0x202019;
        DwmSetWindowAttribute(Handle,20,ref dark,sizeof(int));
        DwmSetWindowAttribute(Handle,35,ref titleColor,sizeof(int));
    }

    NotifyIcon tray;
    readonly Dictionary<string,Icon> trayIcons = new Dictionary<string,Icon>();
    void SetTray(string state) {
        if(tray==null || !trayIcons.ContainsKey(state)) return;
        tray.Icon=trayIcons[state];
        tray.Text="Alo · "+new Dictionary<string,string>{{"online","На связи"},{"offline","Нет связи"},{"muted","Микрофон выключен"},{"in-call","В голосовом канале"},{"streaming","Показ экрана"}}[state];
    }
    void InitTray() {
        foreach(string state in new[]{"online","offline","muted","in-call","streaming"})
            using(var data=Resource("tray-"+state+".ico")) trayIcons[state]=new Icon(data);
        var menu=new ContextMenuStrip();
        Action restore=()=>{Show();if(WindowState==FormWindowState.Minimized)WindowState=FormWindowState.Normal;Activate();};
        menu.Items.Add("Открыть Alo",null,(s,e)=>restore());
        menu.Items.Add("Скрыть в трей",null,(s,e)=>Hide());
        menu.Items.Add("Выйти",null,(s,e)=>Close());
        tray=new NotifyIcon{ContextMenuStrip=menu};
        SetTray("offline");tray.Visible=true;tray.DoubleClick+=(s,e)=>restore();
        FormClosed+=(s,e)=>{tray.Visible=false;tray.Dispose();menu.Dispose();foreach(var icon in trayIcons.Values)icon.Dispose();};
    }
    readonly bool testWindow;
    protected override bool ShowWithoutActivation { get { return testWindow; } }
    public RadioWindow(bool testWindow) {
        this.testWindow = testWindow;
        if(!testWindow)InitTray();
        Icon=Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        BackColor=Color.FromArgb(32,32,39);
        Text = "Alo"; Width = 1120; Height = 760; MinimumSize = new Size(720,480);
        StartPosition = FormStartPosition.CenterScreen;
        if(testWindow) {
            var monitor = Screen.AllScreens.FirstOrDefault(x=>x.DeviceName.EndsWith(@"\DISPLAY2",StringComparison.OrdinalIgnoreCase))
                       ?? Screen.AllScreens.FirstOrDefault(x=>!x.Primary);
            if(monitor == null) throw new InvalidOperationException("Для оконной проверки подключи второй монитор.");
            var area = monitor.WorkingArea;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(Math.Min(Width,area.Width),Math.Min(Height,area.Height));
            Location = new Point(area.Left+(area.Width-Width)/2,area.Top+(area.Height-Height)/2);
        }
        using (var stream = Resource("radio.root"))
        using (var data = new MemoryStream()) {
            stream.CopyTo(data); root = new X509Certificate2(data.ToArray());
        }
        Shown += async delegate {
            try { await Initialize(); }
            catch(Exception ex) {
                string reason = ex is WebView2RuntimeNotFoundException
                    ? "Установи Microsoft Edge WebView2 Runtime и открой Alo снова."
                    : "Не удалось создать окно Alo. Код ошибки: 0x" + ex.HResult.ToString("X8") + "\n" + ex.Message;
                MessageBox.Show(this,reason,Text); Close();
            }
        };
    }
    async Task OpenView(string runtime, string profile) {
        var env = await CoreWebView2Environment.CreateAsync(runtime,profile);
        view = new WebView2 { Dock = DockStyle.Fill };
        Controls.Add(view);
        try { await view.EnsureCoreWebView2Async(env); }
        catch { Controls.Remove(view); view.Dispose(); throw; }
    }

    static IEnumerable<string> OtherInstalledRuntimes(string current) {
        var rootFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                                      "Microsoft","EdgeWebView","Application");
        if (!Directory.Exists(rootFolder)) yield break;
        var versions = new SortedList<Version,string>();
        foreach (string path in Directory.GetDirectories(rootFolder)) {
            Version version;
            string name = Path.GetFileName(path);
            if (name != current && Version.TryParse(name,out version) &&
                File.Exists(Path.Combine(path,"msedgewebview2.exe"))) versions[version] = path;
        }
        foreach (string path in versions.Values.Reverse()) yield return path;
    }

    async Task Initialize() {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SquadRadio","Profile");
        Exception startupError = null;
        try { await OpenView(null,folder); }
        catch (Exception ex) {
            if (ex.HResult != unchecked((int)0x8007139F)) throw;
            startupError = ex;
        }
        if (startupError != null) {
            var current = CoreWebView2Environment.GetAvailableBrowserVersionString().Split(' ')[0];
            foreach (string runtime in OtherInstalledRuntimes(current)) {
                // A failed controller can briefly keep the browser process and profile open.
                foreach (int delayMs in new[] { 400, 1200, 2400 }) {
                    await Task.Delay(delayMs);
                    try { await OpenView(runtime,folder); startupError = null; break; }
                    catch (Exception retry) {
                        if (retry.HResult != unchecked((int)0x8007139F)) throw;
                        startupError = retry;
                    }
                }
                if (startupError == null) break;
            }
            if (startupError != null) throw startupError;
        }
        var core = view.CoreWebView2;
        if(testWindow) {
            core.IsMuted=true;
            string downloadsFolder = Path.Combine(core.Environment.UserDataFolder,"TestDownloads");
            Directory.CreateDirectory(downloadsFolder);
            core.Profile.DefaultDownloadFolderPath=downloadsFolder;
        }
        core.Settings.IsStatusBarEnabled=false;
        core.Settings.AreBrowserAcceleratorKeysEnabled=false;
        core.DownloadStarting+=HandleDownload;
        core.WebMessageReceived+=(s,e)=>{
            if(!e.Source.StartsWith(Local,StringComparison.Ordinal)) return;
            string message=e.TryGetWebMessageAsString();
            if(message=="notify:call" || message=="notify:message"){
                if(tray!=null && !ContainsFocus)tray.ShowBalloonTip(3000,"Alo",message=="notify:call"?"Входящий звонок":"Новое сообщение",ToolTipIcon.Info);
                return;
            }
            if(message.StartsWith("tray:",StringComparison.Ordinal)){SetTray(message.Substring(4));return;}
            if(message=="stream:expand" || message=="stream:restore") ExpandPlayer(message=="stream:expand");
            else if(message.StartsWith("save\n",StringComparison.Ordinal)) {
                string[] fields=message.Split(new[]{'\n'},3);
                Guid blobId;
                string prefix="blob:"+Local;
                if(fields.Length!=3 || !fields[1].StartsWith(prefix,StringComparison.Ordinal) ||
                   !Guid.TryParseExact(fields[1].Substring(prefix.Length),"D",out blobId)) return;
                downloads[fields[1]]=SafeFileName(fields[2]);
                core.PostWebMessageAsString("ready:"+fields[1]);
            }
        };
        core.NavigationStarting+=(s,e)=>{if(e.Uri.StartsWith(Local,StringComparison.Ordinal)){ExpandPlayer(false);downloads.Clear();}};
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.NavigationStarting += (s,e) => { if(!e.Uri.StartsWith(Local,StringComparison.Ordinal)) e.Cancel = true; };
        core.NewWindowRequested += (s,e) => { e.Handled = true; };
        core.AddWebResourceRequestedFilter(Local+"*",CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += HandleResource;
        core.Navigate(Local);
    }
    bool Verify(object sender,X509Certificate cert,X509Chain supplied,SslPolicyErrors errors) {
        if(cert==null || supplied==null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors)!=0) return false;
        using(var chain = new X509Chain()) {
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
            chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1"));
            foreach(X509ChainElement item in supplied.ChainElements) chain.ChainPolicy.ExtraStore.Add(item.Certificate);
            chain.ChainPolicy.ExtraStore.Add(root);
            if(!chain.Build(new X509Certificate2(cert))) return false;
            return root.Equals(chain.ChainElements[chain.ChainElements.Count-1].Certificate);
        }
    }
    async Task<CoreWebView2WebResourceResponse> Forward(CoreWebView2WebResourceRequest source, string path) {
        var req = (HttpWebRequest)WebRequest.Create(Endpoint + path);
        req.Method="POST"; req.AllowAutoRedirect=false; req.Proxy=null;
        req.ContentType="application/json"; req.ServerCertificateValidationCallback=Verify;
        if(source.Headers.Contains("Authorization")) req.Headers["Authorization"]=source.Headers.GetHeader("Authorization");
        using(var output=await req.GetRequestStreamAsync()) await source.Content.CopyToAsync(output);
        HttpWebResponse result;
        try { result=(HttpWebResponse)await req.GetResponseAsync(); }
        catch(WebException e) { result=e.Response as HttpWebResponse; if(result==null) throw; }
        using(result) {
            var buffer=new MemoryStream();
            using(var input=result.GetResponseStream()) await input.CopyToAsync(buffer);
            buffer.Position=0;
            return Reply(buffer,(int)result.StatusCode,"application/json; charset=utf-8");
        }
    }
    CoreWebView2WebResourceResponse Reply(Stream body,int code,string type) {
        return view.CoreWebView2.Environment.CreateWebResourceResponse(body,code,code==200?"OK":"Error","Content-Type: "+type+"\r\nCache-Control: no-store");
    }
    async void HandleResource(object sender,CoreWebView2WebResourceRequestedEventArgs e) {
        var deferral=e.GetDeferral();
        try {
            string path=new Uri(e.Request.Uri).AbsolutePath;
            if(path.StartsWith("/api/",StringComparison.Ordinal) && e.Request.Method=="POST")
                e.Response=await Forward(e.Request,path);
            else {
                string file=path=="/"?"index.html":path.Substring(1);
                e.Response=mime.ContainsKey(file)?Reply(Resource("ui."+file),200,mime[file]):Reply(null,404,"text/plain");
            }
        } catch(Exception) {
            var bytes=Encoding.UTF8.GetBytes("{\"error\":\"Не удалось подключиться к серверу Alo по IP.\"}");
            if(!view.IsDisposed) e.Response=Reply(new MemoryStream(bytes),503,"application/json; charset=utf-8");
        } finally { deferral.Complete(); }
    }
    [STAThread]
    static int Main(string[] args) {
        ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
        Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
        bool testWindow=Array.IndexOf(args,"--test-window")>=0;
        if(testWindow && (Screen.AllScreens.Length<2 || String.IsNullOrEmpty(Environment.GetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER")))) return 2;
        Application.Run(new RadioWindow(testWindow));
        return 0;
    }
}
