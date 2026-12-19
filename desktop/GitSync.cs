using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

internal sealed class SyncOptions {
    public string GitHub {get;set;}
    public string Gitee {get;set;}
    public string mode {get {return String.IsNullOrEmpty(GitHub) && String.IsNullOrEmpty(Gitee) ? "local" : "push";}}
    public string Url(string name) {
        if (name == "GitHub") return GitHub;
        if (name == "Gitee") return Gitee;
        throw new IOException("未知的托管平台。");
    }
}

internal class GitSync {
    private readonly Records store;
    private readonly object gate = new object();
    private readonly string exe;
    private volatile SyncOptions options;
    private bool initialized;
    private static readonly string[] Providers = {"GitHub", "Gitee"};
    private static readonly HashSet<string> ProjectFiles = new HashSet<string>(StringComparer.Ordinal) {
        "index.html", ".nojekyll", "日序.exe", ".gitignore", ".gitattributes", "package.json",
        "package-lock.json", "tsconfig.json", "vite.config.ts", "README.md", "LICENSE", "LICENSE.md"
    };

    // Use the same project boundary for new commits and for checking existing history before a push.
    private static bool ProjectPath(string path) {
        if (ProjectFiles.Contains(path)) return true;
        if (path.StartsWith("data/", StringComparison.Ordinal)) return Records.ValidName(path.Substring(5));
        if (!path.StartsWith("src/", StringComparison.Ordinal) && !path.StartsWith("desktop/", StringComparison.Ordinal))
            return false;
        if (path.Split('/').Any(part => part.StartsWith(".") || part == "node_modules" || part == "dist" ||
            part == "bin" || part == "obj" || part == "coverage")) return false;
        return !Regex.IsMatch(path, @"(^|/)(credentials|secrets?|id_rsa|id_ed25519)(\.|$)|\.local\.", RegexOptions.IgnoreCase)
            && Regex.IsMatch(path, @"\.(vue|html|ts|tsx|js|jsx|mjs|cjs|css|scss|less|cs|csproj|sln|ps1|manifest|json|md|txt|svg|png|ico|webp|jpg|woff2?)\z", RegexOptions.IgnoreCase);
    }

    public GitSync(Records records) {
        store = records;
        var candidates = new[] {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Git\cmd\git.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Git\cmd\git.exe")
        };
        exe = candidates.FirstOrDefault(File.Exists);
        options = Normalize(new SyncOptions());
    }

    private static string Remote(string name, string address) {
        string domain = name == "GitHub" ? @"github\.com" : name == "Gitee" ? @"gitee\.com" : null;
        string pattern = @"\A(?:https://" + domain + "/|git@" + domain + @":)[a-zA-Z0-9_-][a-zA-Z0-9._-]*/[a-zA-Z0-9_-][a-zA-Z0-9._-]*\z";
        if (domain == null || String.IsNullOrEmpty(address) || address.Length > 500 ||
            !Regex.IsMatch(address, pattern) || address.Contains(".."))
            throw new IOException("请填写对应平台的 HTTPS 或 SSH 仓库地址，地址中不能包含凭据。");
        return address;
    }
    private static SyncOptions Normalize(SyncOptions config) {
        if (config == null) throw new IOException("本机同步设置无法读取。");
        config.GitHub = String.IsNullOrEmpty(config.GitHub) ? "" : Remote("GitHub", config.GitHub);
        config.Gitee = String.IsNullOrEmpty(config.Gitee) ? "" : Remote("Gitee", config.Gitee);
        return config;
    }

    // Only fixed Git operations are exposed to the UI. No shell or command text from the page.
    protected virtual string Run(string args, bool network = false, bool interactive = false) {
        if (exe == null) throw new IOException("未检测到 Git for Windows，文件仍会保存到本机。");
        var start = new ProcessStartInfo(exe, "-c core.quotepath=false " + args) {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = store.Root,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var v in new[] {"GIT_DIR","GIT_WORK_TREE","GIT_INDEX_FILE","GIT_COMMON_DIR","GIT_OBJECT_DIRECTORY"})
            start.EnvironmentVariables.Remove(v);
        start.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
        if (!interactive) start.EnvironmentVariables["GCM_INTERACTIVE"] = "never";
        start.EnvironmentVariables["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes -o ConnectTimeout=8";
        using (var p = Process.Start(start)) {
            p.StandardInput.Close();
            var output = p.StandardOutput.ReadToEndAsync();
            var errors = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(interactive ? 105000 : network ? 16000 : 25000)) {
                try { p.Kill(); } catch {}
                throw new IOException("Git 连接或操作超时，请稍后重试。");
            }
            string text = output.Result.TrimEnd('\n','\r');
            string error = errors.Result.ToLowerInvariant();
            if (p.ExitCode == 0) return text;
            if (error.Contains("non-fast-forward") || error.Contains("rejected") || error.Contains("fetch first"))
                throw new IOException("远程分支有其他提交，请先核对历史。未强制推送。");
            if (error.Contains("identity unknown") || error.Contains("email address"))
                throw new IOException("请配置本机 Git 的 user.name 和 user.email。");
            if (error.Contains("index.lock")) throw new IOException("Git 仓库正在使用中，请稍后重试。");
            if (error.Contains("host key verification")) throw new IOException("SSH 主机尚未验证，请在 Git 中确认或改用 HTTPS。");
            if (error.Contains("authenticat") || error.Contains("denied") || error.Contains("403") || error.Contains("username"))
                throw new IOException("请在设置中重新连接，检查账号的仓库权限。");
            if (network) throw new IOException("无法连接仓库，请检查网络、地址和登录状态。");
            throw new IOException("本地 Git 操作失败，请检查分支、权限和仓库状态。");
        }
    }

    private void Prepare() {
        string meta = Path.Combine(store.Root, ".git");
        Records.RejectLink(meta);
        if (File.Exists(meta)) throw new IOException("当前为链接工作树，已暂停自动提交。");
        if (!Directory.Exists(meta)) {
            Run("init -b main");
            initialized = false;
            if (options.mode == "push") Bind(options);
        }
        if (!initialized) {
            string root = Path.GetFullPath(Run("rev-parse --show-toplevel"));
            if (!String.Equals(root, store.Root, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Git 工作目录与项目目录不一致。");
            initialized = true;
        }
        if (Run("branch --show-current") != "main") throw new IOException("当前不在 main 分支，未自动切换。");
        foreach (string name in new[] {"MERGE_HEAD","rebase-apply","rebase-merge","CHERRY_PICK_HEAD","REVERT_HEAD"})
            if (File.Exists(Path.Combine(meta,name)) || Directory.Exists(Path.Combine(meta,name)))
                throw new IOException("Git 有未完成的操作，已暂停自动提交。");
    }
    private static string[] Lines(string text) {
        return text.Split(new char[]{'\r','\n'}, StringSplitOptions.RemoveEmptyEntries);
    }
    private string Alias(string name, SyncOptions config) {
        string[] existing = Lines(Run("remote"));
        string address = config.Url(name);
        string fallback = name.ToLowerInvariant();
        string primary = config.GitHub != "" ? "GitHub" : "Gitee";
        foreach (var alias in new[] {"origin", fallback, "myblogs-" + fallback}) {
            if (!existing.Contains(alias)) continue;
            if (Run("remote get-url " + alias) == address && Run("remote get-url --push --all " + alias) == address)
                return alias;
        }
        if (!existing.Contains("origin") && name == primary) return "origin";
        if (!existing.Contains(fallback)) return fallback;
        if (!existing.Contains("myblogs-" + fallback)) return "myblogs-" + fallback;
        throw new IOException("远程别名已被占用，请检查本地 Git 配置。");
    }
    private void Bind(SyncOptions config) {
        // Manage only aliases created by this app and still pointing to their saved URL.
        foreach (var name in Providers) {
            string old = options.Url(name);
            if (old == "" || old == config.Url(name)) continue;
            string alias = Alias(name,options);
            if (!Lines(Run("remote")).Contains(alias)) continue;
            string marker = "remote." + alias + ".myblogs";
            if (Run("config --local --default no --get " + marker) != "yes") continue;
            if (config.Url(name) == "") Run("remote remove " + alias);
            else Run("remote set-url " + alias + " " + config.Url(name));
        }
        foreach (var name in Providers) {
            string url = config.Url(name);
            if (url == "") continue;
            string alias = Alias(name, config);
            if (!Lines(Run("remote")).Contains(alias)) {
                Run("remote add " + alias + " " + url);
                Run("config --local remote." + alias + ".myblogs yes");
            }
            if (Run("remote get-url --push --all " + alias) != url)
                throw new IOException("Git 推送地址与设置不一致，请检查远程配置。");
        }
    }

    private string Commit(string label) {
        Prepare();
        var files = Run("ls-files -z --cached --others --exclude-standard").Split('\0')
            .Where(ProjectPath).Distinct(StringComparer.Ordinal).ToArray();
        foreach (string name in files) {
            string path = store.Root;
            foreach (string part in name.Split('/')) {
                path = Path.Combine(path,part);
                Records.RejectLink(path);
            }
        }
        if (files.Length == 0) throw new IOException("还没有可提交的文件。");
        string paths = String.Join(" ", files.Select(file => "\":(literal)" + file + "\""));
        if (paths.Length > 28000) throw new IOException("待提交文件过多，请检查数据目录。");
        Run("add -A -- " + paths);
        if (Run("diff --cached --name-only -- " + paths) != "") {
            if (!Regex.IsMatch(label ?? "", @"\A[\u4E00-\u9FFF ·]{1,32}\z")) label = "更新记录";
            Run("commit --only -m \"日序 · " + label + "\" -- " + paths);
        }
        return Run("rev-parse --short HEAD");
    }

    private string Push(string provider, bool login) {
        SyncOptions snapshot = options;
        string url = Remote(provider, snapshot.Url(provider));
        string alias = Alias(provider, snapshot);
        if (Run("remote get-url --push --all " + alias) != url)
            throw new IOException("远程地址已更改，请重新保存设置。");
        // Refuse to send unrelated history if the user points the app at another repository.
        string head = Run("rev-parse --verify refs/heads/main");
        if (!Regex.IsMatch(head, @"\A[0-9a-f]{40,64}\z")) throw new IOException("main 没有有效提交。");
        var paths = Lines(Run("log -m " + head + " --format= --name-only --no-renames"));
        if (paths.Any(path => !ProjectPath(path)))
            throw new IOException("提交历史包含日序以外的文件，已暂停推送。");
        Run("ls-remote --heads " + alias + " refs/heads/main", true, login);
        if (snapshot != options) throw new IOException("设置已变更，本次推送取消。");
        Run("push " + alias + " " + head + ":refs/heads/main", true, login);
        if (alias == "origin" && Run("for-each-ref --format=%(upstream) refs/heads/main") == "")
            Run("branch --set-upstream-to=origin/main main");
        return "ok";
    }

    public object Handle(Request req) {
        if (req.action == "git.test") return Run("ls-remote --heads " + Remote(req.path,req.text) + " refs/heads/main", true, true);
        if (req.action == "git.check") return Run("ls-remote --heads " + Remote(req.path,options.Url(req.path)) + " refs/heads/main", true);
        if (req.action == "git.push" || req.action == "git.pushNow") return Push(req.path,req.action == "git.pushNow");
        lock (gate) {
            switch (req.action) {
                case "git.get":
                    if (File.Exists(store.Settings)) options = Normalize(Records.Json().Deserialize<SyncOptions>(File.ReadAllText(store.Settings)));
                    Prepare();
                    return options;
                case "git.set":
                    var next = Normalize(Records.Json().Deserialize<SyncOptions>(req.text));
                    Prepare();
                    Bind(next);
                    Records.Write(store.Settings, Records.Json().Serialize(next));
                    options = next;
                    return next;
                case "git.commit": return Commit(req.text);
                default: throw new IOException("未知 Git 操作。");
            }
        }
    }
}
