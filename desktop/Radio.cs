using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal class RadioWindow : Form {
    const string Local = "https://radio.invalid/";
    const string Endpoint = "https://94.141.103.161:8443";
    WebView2 view;
    readonly X509Certificate2 root;
    readonly Dictionary<string,string> mime = new Dictionary<string,string> {
        {"sound.js","text/javascript; charset=utf-8"},{"index.html","text/html; charset=utf-8"},{"app.js","text/javascript; charset=utf-8"},
        {"style.css","text/css"},{"manifest.json","application/json"},{"icon.png","image/png"}
    };
    static Stream Resource(string name) { return Assembly.GetExecutingAssembly().GetManifestResourceStream(name); }

    public RadioWindow() {
        Text = "Рация"; Width = 1120; Height = 760; MinimumSize = new Size(720,480);
        StartPosition = FormStartPosition.CenterScreen;
        using (var stream = Resource("radio.root"))
        using (var data = new MemoryStream()) {
            stream.CopyTo(data); root = new X509Certificate2(data.ToArray());
        }
        Shown += async delegate {
            try { await Initialize(); }
            catch(Exception ex) {
                string reason = ex is WebView2RuntimeNotFoundException
                    ? "Установи Microsoft Edge WebView2 Runtime и открой Рацию снова."
                    : "Не удалось создать окно Рации. Код ошибки: 0x" + ex.HResult.ToString("X8") + "\n" + ex.Message;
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
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.NavigationStarting += (s,e) => { if(!e.Uri.StartsWith(Local,StringComparison.Ordinal)) e.Cancel = true; };
        core.NewWindowRequested += (s,e) => { e.Handled = true; };
        core.AddWebResourceRequestedFilter(Local+"*",CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += HandleResource;
        string start = Local;
        var privateFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"Radio-private.url");
        if(File.Exists(privateFile)) {
            foreach(var line in File.ReadAllLines(privateFile)) {
                var match = System.Text.RegularExpressions.Regex.Match(line,@"^URL=https://[^/]+/#access=([a-f0-9]{48})$");
                if(match.Success) start += "#access=" + match.Groups[1].Value;
            }
        }
        core.Navigate(start);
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
            var bytes=Encoding.UTF8.GetBytes("{\"error\":\"Не удалось подключиться к серверу Рации по IP.\"}");
            if(!view.IsDisposed) e.Response=Reply(new MemoryStream(bytes),503,"application/json; charset=utf-8");
        } finally { deferral.Complete(); }
    }
    [STAThread]
    static void Main() {
        ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
        Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new RadioWindow());
    }
}
