using System;
using System.IO;
using System.Text;
using System.Drawing;
using System.Windows.Forms;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

[assembly: AssemblyTitle("日序")]
[assembly: AssemblyProduct("日序 · myBlogs")]
[assembly: AssemblyVersion("1.0.0.0")]

internal static class Program {
    public static byte[] Asset(string name) {
        using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        using (var result = new MemoryStream()) {
            if (source == null) throw new FileNotFoundException(name);
            source.CopyTo(result);
            return result.ToArray();
        }
    }
    private static string Digest(byte[] content) {
        using (var hash = SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(content)).Replace("-","");
    }
    private static Assembly Resolve(object sender, ResolveEventArgs args) {
        string name = new AssemblyName(args.Name).Name;
        if (name != "Microsoft.Web.WebView2.Core" && name != "Microsoft.Web.WebView2.WinForms") return null;
        return Assembly.Load(Asset(name + ".dll"));
    }
    [STAThread]
    private static void Main() {
        AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        string root = AppDomain.CurrentDomain.BaseDirectory;
        string key = Digest(Encoding.UTF8.GetBytes(root.ToUpperInvariant())).Substring(0,20);
        bool owner;
        using (var instance = new Mutex(true, @"Local\myblogs-" + key, out owner)) {
            if (!owner) return;
            try {
                var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyBlogs", key);
                var records = new Records(root,profile);
                // A standalone EXE can restore missing site files without replacing an existing build.
                string page = Path.Combine(root, "index.html");
                string marker = Path.Combine(root, ".nojekyll");
                if (!File.Exists(page)) Records.Write(page, Encoding.UTF8.GetString(Asset("index.html")));
                if (!File.Exists(marker)) Records.Write(marker, "");
                byte[] loader = Asset("WebView2Loader.dll");
                string directory = Path.Combine(profile,"runtime",Digest(loader).Substring(0,16));
                string path = Path.Combine(directory, "WebView2Loader.dll");
                Directory.CreateDirectory(directory);
                Records.RejectLink(path);
                if (!File.Exists(path) || Digest(File.ReadAllBytes(path)) != Digest(loader)) File.WriteAllBytes(path,loader);
                if (Digest(File.ReadAllBytes(path)) != Digest(loader)) throw new IOException("界面组件校验失败。");
                Launch(records,profile,directory);
            } catch (Exception error) { MessageBox.Show(error.Message,"日序未能启动"); }
        }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Launch(Records records,string profile,string directory) {
        CoreWebView2Environment.SetLoaderDllFolderPath(directory);
        Application.Run(new PlannerWindow(records,profile));
    }
}

internal sealed class PlannerWindow : Form {
    const string Home = "https://myblogs.invalid/";
    readonly WebView2 browser = new WebView2();
    readonly GitSync git;
    readonly Records files;
    readonly string profile;
    bool ready, closing, exit;
    readonly System.Windows.Forms.Timer closeTimer = new System.Windows.Forms.Timer { Interval = 30000 };

    public PlannerWindow(Records records,string storage) {
        files = records;
        git = new GitSync(files);
        profile = storage;
        Text = "日序 · myBlogs";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        BackColor = Color.FromArgb(241,243,237);
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(600,470);
        var screen = Screen.PrimaryScreen.WorkingArea;
        Size = new Size(Math.Min(screen.Width,1270),Math.Min(screen.Height,860));
        browser.Dock = DockStyle.Fill;
        browser.DefaultBackgroundColor = BackColor;
        browser.AllowExternalDrop = false;
        Controls.Add(browser);
        Shown += Start;
        FormClosing += OnClosingWindow;
        closeTimer.Tick += delegate { closeTimer.Stop(); if (closing) Unsaved(); };
    }
    private async void Start(object sender, EventArgs args) {
        try {
            var environment = await CoreWebView2Environment.CreateAsync(null,Path.Combine(profile,"view"));
            if (IsDisposed) return;
            await browser.EnsureCoreWebView2Async(environment);
            var web = browser.CoreWebView2;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.AreDefaultContextMenusEnabled = false;
            web.Settings.AreBrowserAcceleratorKeysEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            web.Settings.IsWebMessageEnabled = true;
            web.NavigationStarting += (s,e) => { e.Cancel = e.Uri != Home; };
            web.NewWindowRequested += (s,e) => { e.Handled = true; };
            web.PermissionRequested += (s,e) => { e.State = CoreWebView2PermissionState.Deny; };
            string source = Encoding.UTF8.GetString(Program.Asset("index.html")).Replace("<html lang=", "<html data-myblogs-app lang=");
            byte[] page = Encoding.UTF8.GetBytes(source);
            web.AddWebResourceRequestedFilter("*",CoreWebView2WebResourceContext.All,CoreWebView2WebResourceRequestSourceKinds.All);
            web.WebResourceRequested += (s,e) => {
                if (e.Request.Uri == Home && e.ResourceContext == CoreWebView2WebResourceContext.Document) {
                    e.Response = environment.CreateWebResourceResponse(new MemoryStream(page),200,"OK",
                        "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; img-src data:; form-action 'none'; base-uri 'none'; frame-ancestors 'none'");
                } else {
                    e.Response = environment.CreateWebResourceResponse(null,404,"Not Found","Content-Type: text/plain");
                }
            };
            web.WebMessageReceived += Receive;
            web.Navigate(Home);
        } catch (Exception ex) {
            if (!IsDisposed) {
                browser.Visible = false;
                Controls.Add(new Label {Text="无法载入桌面界面。请检查 WebView2 运行时。\n" + ex.Message, Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleCenter});
            }
        }
    }
    private async void Receive(object sender, CoreWebView2WebMessageReceivedEventArgs args) {
        if (args.Source != Home || IsDisposed || browser.CoreWebView2.Source != Home) return;
        Request req = null;
        object response;
        try {
            req = Records.Json().Deserialize<Request>(args.WebMessageAsJson);
            if (req == null || String.IsNullOrEmpty(req.action)) return;
            ready = true;
            if (req.action == "close" || req.action == "stay") {
                if (!closing) return;
                closeTimer.Stop();
                BeginInvoke(new Action(() => {
                    if (req.action == "close") {exit=true; Close();}
                    else Unsaved();
                }));
                return;
            }
            object value = req.action.StartsWith("git.",StringComparison.Ordinal)
                ? await Task.Run(() => git.Handle(req))
                : files.Handle(req);
            response = new { id=req.id, result=value };
        } catch (Exception ex) {
            if (req == null) return;
            response = new { id=req.id, error=ex.Message };
        }
        if (!IsDisposed && !exit && browser.CoreWebView2 != null)
            browser.CoreWebView2.PostWebMessageAsJson(Records.Json().Serialize(response));
    }
    private void Unsaved() {
        closing = false;
        if (MessageBox.Show(this,"尚有修改未确认写入，仍要退出吗？","日序",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2) == DialogResult.Yes) {
            exit = true;
            Close();
        }
    }
    private void OnClosingWindow(object sender, FormClosingEventArgs e) {
        if (!ready || exit) return;
        e.Cancel = true;
        if (closing) return;
        closing = true;
        closeTimer.Start();
        browser.CoreWebView2.PostWebMessageAsJson("{\"action\":\"closing\"}");
    }
}
