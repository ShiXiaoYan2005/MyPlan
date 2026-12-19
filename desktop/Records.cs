using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Linq;
using System.Collections.Generic;

internal sealed class Request {
    public int id { get; set; }
    public string action { get; set; }
    public string path { get; set; }
    public string text { get; set; }
    public string previous { get; set; }
}

internal sealed class Records {
    internal const string Pending = ".myblogs-pending.json";
    internal const string History = "operations.jsonl";
    internal readonly string Root, Data, Settings;
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    internal Records(string root, string profile) {
        Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        Data = Path.Combine(Root, "data");
        Settings = Path.Combine(profile, "sync.json");
        Directory.CreateDirectory(profile);
        RejectLink(Data);
        Directory.CreateDirectory(Data);
    }
    public static JavaScriptSerializer Json() {
        return new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
    }
    public static void RejectLink(string path) {
        if ((File.Exists(path) || Directory.Exists(path)) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("请使用普通文件和目录，数据路径中存在链接。");
    }
    public static bool ValidName(string path) {
        return path == "tasks.json" || path == "memos.json" || path == "index.json" ||
            path == History || Regex.IsMatch(path ?? "", @"\Adaily/[0-9]{4}/(0[1-9]|1[0-2])\.json\z");
    }
    private string Resolve(string file) {
        if (!ValidName(file) && file != Pending) throw new IOException("无效的数据路径。");
        string path = Data;
        RejectLink(path);
        foreach (string part in file.Split('/')) {
            path = Path.Combine(path, part);
            RejectLink(path);
        }
        return path;
    }
    public string[] Months() {
        RejectLink(Data);
        string daily = Path.Combine(Data, "daily");
        RejectLink(daily);
        var keys = new List<string>();
        if (Directory.Exists(daily)) foreach (string folder in Directory.GetDirectories(daily)) {
            string year = Path.GetFileName(folder);
            if (!Regex.IsMatch(year, @"\A[0-9]{4}\z")) continue;
            RejectLink(folder);
            foreach (string path in Directory.GetFiles(folder, "*.json")) {
                string file = Path.GetFileName(path);
                if (!ValidName("daily/" + year + "/" + file)) continue;
                RejectLink(path);
                keys.Add(year + "-" + file.Substring(0, 2));
            }
        }
        keys.Sort(StringComparer.Ordinal);
        return keys.ToArray();
    }
    public IEnumerable<string> DataFiles() {
        foreach (var name in new[] {"tasks.json", "memos.json", "index.json", History})
            if (File.Exists(Resolve(name))) yield return "data/" + name;
        foreach (var key in Months()) yield return "data/daily/" + key.Replace('-', '/') + ".json";
    }
    public static void Write(string path, string content) {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllText(temp, content, Utf8);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        } finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public object Handle(Request request) {
        switch (request.action) {
            case "months": return Months();
            case "read":
                var input = Resolve(request.path);
                return File.Exists(input) ? File.ReadAllText(input, Utf8) : null;
        }
        switch (request.action) {
            case "write":
                if (request.path == History || String.IsNullOrEmpty(request.text)) throw new IOException("无效的写入请求。");
                Write(Resolve(request.path), request.text);
                return null;
            case "append":
                string log = Resolve(History);
                string previous = File.Exists(log) ? File.ReadAllText(log, Utf8) : "";
                if (previous != request.previous) throw new IOException("日志已被其他程序改动，请重试。");
                Write(log, previous + request.text);
                return null;
            case "done":
                File.Delete(Resolve(Pending));
                return null;
            default: throw new InvalidOperationException("未知操作。");
        }
    }
}
