// ============================================================================
// CabPlay 中文语音增强 · 启动器
//
// 设计原则：
//   1. 绝不写死盘符或路径 —— 所有位置都是运行时发现的
//   2. 先找“必然存在的痕迹”，再逐级退化到全盘搜索、手动指路
//   3. 找到一次就记住；之后官方更新 → 点一次 → 补丁打回去 → 仍用官方快捷方式启动
//
// 编译（.NET Framework 自带 csc，见 build.ps1）：
//   csc /target:winexe /codepage:65001 /out:CabPlayVoice.exe /win32icon:icon.ico
//       /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll
//       Launcher.cs
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    internal const string Title = "CabPlay 语音增强";
    internal const string ExeName = "CabPlay.exe";
    internal const string AsarRel = @"resources\app.asar";
    internal const string ScriptName = "apply-patch.js";

    internal static string BaseDir
    {
        get { return AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'); }
    }

    // --quiet：不弹窗（自动化/批量时用），结果看退出码
    internal static bool Silent;

    [STAThread]
    static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Options opt = new Options(args);
        Silent = opt.Quiet;
        Tracer tracer = new Tracer(Path.Combine(BaseDir, "launcher-resolve.log"), opt.Trace || opt.DryRun);

        string cab = Resolve(opt, tracer);
        tracer.Flush();

        if (opt.DryRun)
        {
            Environment.ExitCode = cab == null ? 2 : 0;
            return;
        }

        if (cab == null)
        {
            using (LocateForm f = new LocateForm())
            {
                if (f.ShowDialog() != DialogResult.OK || string.IsNullOrEmpty(f.Result)) return;
                cab = AppPath(f.Result);
            }
        }

        if (!LooksLikeCabPlay(cab)) return;

        SaveConfig(cab);

        int rc = 0;
        string output = "";

        if (!opt.NoPatch)
        {
            if (!File.Exists(Path.Combine(BaseDir, ScriptName)))
            {
                Warn("缺少 " + ScriptName + "，无法打补丁。\n\n请把启动器的全部文件放在同一个文件夹里（不要只复制 exe）。");
                return;
            }
            rc = RunPatch(cab, out output);
        }

        string ver = VersionFromOutput(output);
        Environment.ExitCode = rc;

        switch (rc)
        {
            case 0:
                if (CabPlayRunning())
                {
                    Info("语音增强已就绪" + (ver == null ? "" : "（版本 " + ver + "）") + "。\n\n" +
                         "CabPlay 正在运行：请完全退出后重新打开，补丁才会生效。");
                    return;
                }
                if (opt.PatchOnly)
                {
                    Info("语音增强已就绪" + (ver == null ? "" : "（版本 " + ver + "）") + "。\n\n" +
                         "现在可以直接用官方 CabPlay 打开（桌面快捷方式 / 开始菜单），\n" +
                         "界面和语音都会是中文版。\n\n" +
                         "官方下次更新后，再点一次这个程序即可恢复。");
                    return;
                }
                Launch(cab);
                return;

            case 5:
                if (!opt.Elevated && Elevate(opt)) return;
                Warn("没有权限写入 CabPlay 的 app.asar。\n\n" +
                     "CabPlay 可能装在受保护的位置（例如 Program Files）。\n" +
                     "请右键这个程序 →「以管理员身份运行」。");
                return;

            case 6:
                Warn("app.asar 正被占用，写入失败。\n\n" +
                     "请完全退出 CabPlay（托盘图标也要退出）后重新运行本程序。");
                return;

            case 2:
                Warn("找到了 CabPlay 目录，但里面缺东西：\n" + cab +
                     "\n\n请确认该目录里同时有 CabPlay.exe 和 resources 文件夹。");
                return;

            case 3:
                Warn("app.asar 结构不符合预期，可能不是完整的 CabPlay，或者已被别的插件改过。\n\n" +
                     "建议改用官方 zip 重新解压一份。\n\n" + Head(output));
                return;

            case 4:
                Warn("官方已更新，语音增强需要重新适配。\n\n" +
                     "现在仍是「官方原版」（没有中文语音增强）。\n\n" +
                     "把启动器目录里的 patch-log.txt 发给我，就能重新适配。\n\n" + Head(output));
                if (opt.PatchOnly) return;
                Launch(cab);
                return;

            default:
                Warn("打补丁时出错（退出码 " + rc + "）。\n\n" +
                     "日志已写到 patch-log.txt。\n\n" + Head(output));
                return;
        }
    }

    // =----------------------------------------------------------------------=
    //  定位：一次比一次更费时，但换盘、换目录、免安装都能命中
    // =----------------------------------------------------------------------=

    static string Resolve(Options opt, Tracer tracer)
    {
        // --scan：跳过所有快速探测，只验证“全盘兜底”这一层
        if (opt.ForceScan)
        {
            string only = FullScan(null, null);
            tracer.Add(only == null ? "全盘搜索 : 未找到" : "全盘搜索 -> " + only);
            return LooksLikeCabPlay(only) ? AppPath(only) : null;
        }

        List<KeyValuePair<string, Func<string>>> steps = new List<KeyValuePair<string, Func<string>>>();
        steps.Add(Step("参数 / 拖入", delegate { return FromArgs(opt); }));
        steps.Add(Step("CABPLAY_DIR", FromEnv));
        steps.Add(Step("记住的位置", FromConfig));
        steps.Add(Step("CabPlay 实例记录", FromInstanceJson));
        steps.Add(Step("注册表卸载项", FromRegistry));
        steps.Add(Step("快捷方式", FromShortcuts));
        steps.Add(Step("CabPlay 日志", FromAppLog));
        steps.Add(Step("兼容性记录", FromAppCompat));
        steps.Add(Step("正在运行的进程", FromRunning));
        steps.Add(Step("启动器附近", FromNearby));
        steps.Add(Step("常见目录", FromDefaults));

        foreach (KeyValuePair<string, Func<string>> s in steps)
        {
            string v = null;
            try { v = s.Value(); }
            catch (Exception ex) { tracer.Add(s.Key + " : 异常 " + ex.Message); continue; }

            if (LooksLikeCabPlay(v))
            {
                string full = AppPath(v);
                tracer.Add(s.Key + " -> " + full);
                return full;
            }
            if (!string.IsNullOrEmpty(v)) tracer.Add(s.Key + " : 命中但不是 CabPlay（" + v + "）");
        }

        tracer.Add("NOT_FOUND");
        return null;
    }

    static KeyValuePair<string, Func<string>> Step(string name, Func<string> f)
    {
        return new KeyValuePair<string, Func<string>>(name, f);
    }

    internal static bool LooksLikeCabPlay(string dir)
    {
        if (string.IsNullOrEmpty(dir)) return false;
        try
        {
            return File.Exists(Path.Combine(dir, ExeName))
                && File.Exists(Path.Combine(dir, AsarRel));
        }
        catch { return false; }
    }

    static string AppPath(string dir)
    {
        try { return Path.GetFullPath(dir); } catch { return dir; }
    }

    // 把“用户给的任意东西”变成安装目录：目录 / exe / 快捷方式 / app.asar
    internal static string DirFromPath(string p)
    {
        if (string.IsNullOrEmpty(p)) return null;
        try
        {
            p = Environment.ExpandEnvironmentVariables(p.Trim().Trim('"', ' '));
            if (Directory.Exists(p)) return AppPath(p);
            if (!File.Exists(p)) return null;

            string ext = Path.GetExtension(p).ToLowerInvariant();
            if (ext == ".lnk")
            {
                string target = ResolveShortcut(p);
                return string.IsNullOrEmpty(target) ? null : Path.GetDirectoryName(target);
            }

            string dir = Path.GetDirectoryName(p);
            if (string.Equals(Path.GetFileName(p), "app.asar", StringComparison.OrdinalIgnoreCase))
                dir = Path.GetDirectoryName(dir);
            return dir;
        }
        catch { return null; }
    }

    static string FromArgs(Options opt)
    {
        if (!string.IsNullOrEmpty(opt.DirArg)) return opt.DirArg;
        if (!string.IsNullOrEmpty(opt.Hint)) return DirFromPath(opt.Hint);
        return null;
    }

    static string FromEnv()
    {
        return Environment.GetEnvironmentVariable("CABPLAY_DIR");
    }

    // CabPlay 每次启动都写 %APPDATA%\CabPlay\instance.json，里面有它自己的绝对路径。
    // 安装版、免安装版都有这一条，比注册表可靠得多。
    static string FromInstanceJson()
    {
        string p = Path.Combine(AppDataDir(), "CabPlay", "instance.json");
        if (!File.Exists(p)) return null;

        string s;
        try { s = File.ReadAllText(p, Encoding.UTF8); } catch { return null; }

        string exe = JsonString(s, "exe");
        if (!string.IsNullOrEmpty(exe))
        {
            string d = SafeDir(exe);
            if (LooksLikeCabPlay(d)) return d;
        }

        string asar = JsonString(s, "dir");
        if (!string.IsNullOrEmpty(asar))
        {
            string d = SafeDir(SafeDir(asar));
            if (LooksLikeCabPlay(d)) return d;
        }
        return null;
    }

    static string FromRegistry()
    {
        foreach (string d in RegistryCandidates()) if (LooksLikeCabPlay(d)) return d;
        return null;
    }

    // 不认死 GUID：按 DisplayName 里有 CabPlay 来找，
    // 并且 HKCU/HKLM × 32/64 位视图全查（NSIS 写的键常在 WOW6432Node 下）
    static List<string> RegistryCandidates()
    {
        List<string> hits = new List<string>();
        RegistryHive[] hives = new RegistryHive[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine };
        RegistryView[] views = new RegistryView[] { RegistryView.Registry64, RegistryView.Registry32 };
        string[] rels = new string[]
        {
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall",
            @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        };

        foreach (RegistryHive hive in hives)
        {
            foreach (RegistryView view in views)
            {
                RegistryKey root = null;
                try { root = RegistryKey.OpenBaseKey(hive, view); }
                catch { continue; }

                try
                {
                    foreach (string rel in rels)
                    {
                        RegistryKey un = null;
                        try { un = root.OpenSubKey(rel); }
                        catch { un = null; }
                        if (un == null) continue;

                        try
                        {
                            foreach (string name in un.GetSubKeyNames())
                            {
                                RegistryKey k = null;
                                try { k = un.OpenSubKey(name); }
                                catch { k = null; }
                                if (k == null) continue;

                                try
                                {
                                    string dn = k.GetValue("DisplayName") as string;
                                    if (string.IsNullOrEmpty(dn)) continue;
                                    if (dn.IndexOf("CabPlay", StringComparison.OrdinalIgnoreCase) < 0) continue;

                                    AddCandidate(hits, k.GetValue("InstallLocation") as string, false);
                                    AddCandidate(hits, k.GetValue("DisplayIcon") as string, true);
                                    AddCandidate(hits, k.GetValue("UninstallString") as string, true);
                                }
                                catch { }
                                finally { k.Dispose(); }
                            }
                        }
                        catch { }
                        finally { un.Dispose(); }
                    }
                }
                finally { root.Dispose(); }
            }
        }
        return hits;
    }

    static void AddCandidate(List<string> hits, string raw, bool isFile)
    {
        if (string.IsNullOrEmpty(raw)) return;
        try
        {
            string s = raw.Trim();
            if (s.StartsWith("\""))
            {
                int e = s.IndexOf('"', 1);
                s = e > 1 ? s.Substring(1, e - 1) : s.Trim('"');
            }
            else
            {
                int c = s.IndexOf(',');
                if (c > 0) s = s.Substring(0, c);
                s = s.Trim();
            }
            if (!File.Exists(s) && !Directory.Exists(s)) return;

            string dir = isFile ? (File.Exists(s) ? Path.GetDirectoryName(s) : s) : s;
            if (!string.IsNullOrEmpty(dir)) hits.Add(dir);
        }
        catch { }
    }

    static string FromShortcuts()
    {
        List<string> roots = new List<string>();
        AddDir(roots, Environment.GetFolderPath(Environment.SpecialFolder.Programs));
        AddDir(roots, Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms));
        AddDir(roots, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        AddDir(roots, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));

        foreach (string root in roots)
        {
            List<string> lnks = new List<string>();
            try
            {
                foreach (string f in Directory.GetFiles(root, "*.lnk", SearchOption.AllDirectories))
                    lnks.Add(f);
            }
            catch { }

            // 名字里带 CabPlay 的优先，减少 COM 调用次数
            lnks.Sort(delegate (string x, string y)
            {
                bool bx = Path.GetFileName(x).IndexOf("CabPlay", StringComparison.OrdinalIgnoreCase) >= 0;
                bool by = Path.GetFileName(y).IndexOf("CabPlay", StringComparison.OrdinalIgnoreCase) >= 0;
                return by.CompareTo(bx);
            });

            foreach (string lnk in lnks)
            {
                string target = ResolveShortcut(lnk);
                if (string.IsNullOrEmpty(target)) continue;
                string d = Path.GetDirectoryName(target);
                if (LooksLikeCabPlay(d)) return d;
            }
        }
        return null;
    }

    static void AddDir(List<string> list, string d)
    {
        if (string.IsNullOrEmpty(d)) return;
        foreach (string x in list) if (string.Equals(x, d, StringComparison.OrdinalIgnoreCase)) return;
        list.Add(d);
    }

    static string ResolveShortcut(string lnk)
    {
        object shell = null;
        object sc = null;
        try
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            if (t == null) return null;
            shell = Activator.CreateInstance(t);
            sc = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
            if (sc == null) return null;
            return sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) as string;
        }
        catch { return null; }
        finally
        {
            if (sc != null) { try { Marshal.ReleaseComObject(sc); } catch { } }
            if (shell != null) { try { Marshal.ReleaseComObject(shell); } catch { } }
        }
    }

    // 日志里的栈回溯会带出 app.asar 的完整路径
    static string FromAppLog()
    {
        string p = Path.Combine(AppDataDir(), "CabPlay", "app.log");
        string text;
        try
        {
            if (!File.Exists(p)) return null;
            text = File.ReadAllText(p, Encoding.UTF8);
        }
        catch { return null; }

        MatchCollection ms = Regex.Matches(text, @"([A-Za-z]:\\[^\r\n""']*?)\\resources\\app\.asar");
        for (int i = ms.Count - 1; i >= 0; i--) // 取最后一条（最近一次运行）
        {
            string d = ms[i].Groups[1].Value;
            if (LooksLikeCabPlay(d)) return d;
        }
        return null;
    }

    // Windows 自己记着“运行过的程序”的完整路径
    static string FromAppCompat()
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store"))
            {
                if (k == null) return null;
                foreach (string name in k.GetValueNames())
                {
                    if (name.Length < 11) continue;
                    if (!name.EndsWith("\\" + ExeName, StringComparison.OrdinalIgnoreCase)) continue;
                    string d = Path.GetDirectoryName(name);
                    if (LooksLikeCabPlay(d)) return d;
                }
            }
        }
        catch { }
        return null;
    }

    static string FromRunning()
    {
        try
        {
            foreach (Process p in Process.GetProcessesByName("CabPlay"))
            {
                try
                {
                    string f = p.MainModule.FileName;
                    if (!string.IsNullOrEmpty(f))
                    {
                        string d = Path.GetDirectoryName(f);
                        if (LooksLikeCabPlay(d)) return d;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return null;
    }

    // 启动器所在目录、上一级、上两级，各向下搜 3 层
    static string FromNearby()
    {
        List<string> roots = new List<string>();
        string b = BaseDir;
        roots.Add(b);
        DirectoryInfo di = Directory.GetParent(b);
        for (int i = 0; i < 2 && di != null; i++)
        {
            roots.Add(di.FullName);
            di = di.Parent;
        }

        foreach (string root in roots)
        {
            string hit = Bfs(root, 3, 6000);
            if (hit != null) return hit;
        }
        return null;
    }

    static string Bfs(string root, int maxDepth, int maxDirs)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return null;

        int visited = 0;
        Queue<KeyValuePair<string, int>> q = new Queue<KeyValuePair<string, int>>();
        q.Enqueue(new KeyValuePair<string, int>(root, 0));

        while (q.Count > 0 && visited < maxDirs)
        {
            KeyValuePair<string, int> cur = q.Dequeue();
            visited++;

            try { if (LooksLikeCabPlay(cur.Key)) return cur.Key; } catch { }
            if (cur.Value >= maxDepth) continue;

            string[] subs;
            try { subs = Directory.GetDirectories(cur.Key); } catch { continue; }

            foreach (string s in subs)
            {
                if (SkipDir(Path.GetFileName(s))) continue;
                try
                {
                    if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                q.Enqueue(new KeyValuePair<string, int>(s, cur.Value + 1));
            }
        }
        return null;
    }

    static string FromDefaults()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        List<string> cands = new List<string>();
        cands.Add(Path.Combine(local, @"Programs\CabPlay"));

        // 免安装版常被放成 %LOCALAPPDATA%\Programs\CabPlay-x.y.z
        try
        {
            string progs = Path.Combine(local, "Programs");
            if (Directory.Exists(progs))
            {
                foreach (string d in Directory.GetDirectories(progs))
                    if (Path.GetFileName(d).IndexOf("cabplay", StringComparison.OrdinalIgnoreCase) >= 0) cands.Add(d);
            }
        }
        catch { }

        cands.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CabPlay"));
        cands.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "CabPlay"));

        foreach (string c in cands) if (LooksLikeCabPlay(c)) return c;
        return null;
    }

    static string AppDataDir()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    }

    static string SafeDir(string p)
    {
        try
        {
            if (string.IsNullOrEmpty(p)) return null;
            return Path.GetDirectoryName(p.TrimEnd('\\'));
        }
        catch { return null; }
    }

    static string JsonString(string json, string key)
    {
        try
        {
            Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
            if (!m.Success) return null;
            return Regex.Unescape(m.Groups[1].Value);
        }
        catch { return null; }
    }

    // =----------------------------------------------------------------------=
    //  全盘兜底搜索（只在前面全部落空时才会跑）
    // =----------------------------------------------------------------------=

    static readonly string[] SkipNames = new string[]
    {
        "$recycle.bin", "system volume information", "node_modules", ".git",
        "winsxs", "installer", "driverstore", "assembly", "servicing",
        "temp", "tmp", "cache", "appdata", "recovery", "perflogs",
        "windows", "programdata",
    };

    internal static bool SkipDir(string name)
    {
        if (string.IsNullOrEmpty(name)) return true;
        string n = name.ToLowerInvariant();
        foreach (string s in SkipNames) if (n == s) return true;
        return false;
    }

    internal static string FullScan(Action<int, string> progress, Func<bool> cancelled)
    {
        Stopwatch sw = Stopwatch.StartNew();
        int visited = 0;

        DriveInfo[] drives;
        try { drives = DriveInfo.GetDrives(); } catch { return null; }

        foreach (DriveInfo drv in drives)
        {
            try
            {
                if (drv.DriveType != DriveType.Fixed && drv.DriveType != DriveType.Removable) continue;
                if (!drv.IsReady) continue;
            }
            catch { continue; }

            string root;
            try { root = drv.RootDirectory.FullName; } catch { continue; }

            Queue<KeyValuePair<string, int>> q = new Queue<KeyValuePair<string, int>>();
            q.Enqueue(new KeyValuePair<string, int>(root, 0));

            while (q.Count > 0)
            {
                if (cancelled != null && cancelled()) return null;
                if (visited > 400000 || sw.Elapsed.TotalSeconds > 300) return null;

                KeyValuePair<string, int> cur = q.Dequeue();
                visited++;

                if (progress != null && (visited & 0x7F) == 0) progress(visited, cur.Key);

                try { if (LooksLikeCabPlay(cur.Key)) return cur.Key; } catch { }
                if (cur.Value >= 8) continue;

                string[] subs;
                try { subs = Directory.GetDirectories(cur.Key); } catch { continue; }

                foreach (string s in subs)
                {
                    if (SkipDir(Path.GetFileName(s))) continue;
                    try
                    {
                        if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch { continue; }
                    q.Enqueue(new KeyValuePair<string, int>(s, cur.Value + 1));
                }
            }
        }
        return null;
    }

    // =----------------------------------------------------------------------=
    //  记住位置（优先放在启动器旁边；放不下就放 %APPDATA%）
    // =----------------------------------------------------------------------=

    static string ConfigPath()
    {
        string local = Path.Combine(BaseDir, "launcher.ini");
        try
        {
            File.AppendAllText(local, "");
            return local;
        }
        catch
        {
            string dir = Path.Combine(AppDataDir(), "CabPlayVoice");
            try { Directory.CreateDirectory(dir); } catch { }
            return Path.Combine(dir, "launcher.ini");
        }
    }

    static string FromConfig()
    {
        string[] candidates = new string[]
        {
            Path.Combine(BaseDir, "launcher.ini"),
            Path.Combine(AppDataDir(), "CabPlayVoice", "launcher.ini"),
        };

        foreach (string p in candidates)
        {
            try
            {
                if (!File.Exists(p)) continue;
                string v = File.ReadAllText(p, Encoding.UTF8).Trim().Trim('"', ' ');
                if (LooksLikeCabPlay(v)) return v;
            }
            catch { }
        }
        return null;
    }

    static void SaveConfig(string dir)
    {
        try { File.WriteAllText(ConfigPath(), dir, new UTF8Encoding(false)); } catch { }
    }

    // =----------------------------------------------------------------------=
    //  打补丁 / 启动
    // =----------------------------------------------------------------------=

    static int RunPatch(string cab, out string output)
    {
        output = "";
        int rc = 9;

        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(cab, ExeName));
            psi.Arguments = "\"" + Path.Combine(BaseDir, ScriptName) + "\" \"--dir=" + cab + "\"";
            psi.EnvironmentVariables["ELECTRON_RUN_AS_NODE"] = "1";
            psi.WorkingDirectory = cab;
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            using (Process p = Process.Start(psi))
            {
                System.Threading.Tasks.Task<string> err = p.StandardError.ReadToEndAsync();
                output = p.StandardOutput.ReadToEnd();
                try { output += err.Result; } catch { }

                if (!p.WaitForExit(180000))
                {
                    try { p.Kill(); } catch { }
                    output += Environment.NewLine + "[启动器] 补丁超时（180 秒），已中止。";
                    rc = 9;
                }
                else
                {
                    rc = p.ExitCode;
                }
            }
        }
        catch (Exception ex)
        {
            output = ex.Message;
            rc = 9;
        }

        try { File.WriteAllText(Path.Combine(BaseDir, "patch-log.txt"), output, new UTF8Encoding(true)); } catch { }
        return rc;
    }

    static bool Elevate(Options opt)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath);
            string a = opt.Rebuild();
            psi.Arguments = (a.Length > 0 ? a + " " : "") + "--elevated";
            psi.UseShellExecute = true;
            psi.Verb = "runas";
            psi.WorkingDirectory = BaseDir;
            Process.Start(psi);
            return true;
        }
        catch { return false; }
    }

    static bool CabPlayRunning()
    {
        try { return Process.GetProcessesByName("CabPlay").Length > 0; }
        catch { return false; }
    }

    static void Launch(string cab)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(cab, ExeName));
            psi.UseShellExecute = true;
            psi.WorkingDirectory = cab;
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            Warn("启动 CabPlay 失败：\n" + ex.Message + "\n\n你可以手动打开：\n" + cab);
        }
    }

    static string VersionFromOutput(string output)
    {
        if (string.IsNullOrEmpty(output)) return null;
        Match m = Regex.Match(output, @"当前版本:\s*([0-9A-Za-z\.\-]+)");
        return m.Success ? m.Groups[1].Value : null;
    }

    static string Head(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Trim();
        return s.Length > 900 ? s.Substring(0, 900) + "\n…（完整日志见 patch-log.txt）" : "---- 日志 ----\n" + s;
    }

    internal static void Info(string msg)
    {
        if (Silent) return;
        MessageBox.Show(msg, Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    internal static void Warn(string msg)
    {
        if (Silent) return;
        MessageBox.Show(msg, Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
}

// ===========================================================================
//  参数
// ===========================================================================
sealed class Options
{
    public bool DryRun;
    public bool Trace;
    public bool Elevated;
    public bool PatchOnly;
    public bool NoPatch;
    public bool ForceScan;
    public bool Quiet;
    public string DirArg;
    public string Hint;

    public Options(string[] args)
    {
        if (args == null) return;
        foreach (string raw in args)
        {
            if (raw == null) continue;
            string a = raw.Trim();
            if (a.Length == 0) continue;

            if (!a.StartsWith("--", StringComparison.Ordinal))
            {
                // 把 exe / 快捷方式 / 文件夹直接拖到 CabPlayVoice.exe 上
                if (Hint == null) Hint = a;
                continue;
            }

            int eq = a.IndexOf('=');
            string key = (eq < 0 ? a : a.Substring(0, eq)).ToLowerInvariant();
            string val = eq < 0 ? null : a.Substring(eq + 1).Trim('"', ' ');

            switch (key)
            {
                case "--dry-run": DryRun = true; break;
                case "--trace": Trace = true; break;
                case "--elevated": Elevated = true; break;
                case "--patch-only": PatchOnly = true; break;
                case "--no-patch": NoPatch = true; break;
                case "--scan": ForceScan = true; break;
                case "--quiet": Quiet = true; break;
                case "--dir": DirArg = val; break;
            }
        }
    }

    public string Rebuild()
    {
        StringBuilder sb = new StringBuilder();
        if (PatchOnly) sb.Append("--patch-only ");
        if (Trace) sb.Append("--trace ");
        if (DryRun) sb.Append("--dry-run ");
        if (NoPatch) sb.Append("--no-patch ");
        if (Quiet) sb.Append("--quiet ");
        if (!string.IsNullOrEmpty(DirArg)) sb.Append("--dir=\"").Append(DirArg).Append("\" ");
        return sb.ToString().Trim();
    }
}

// ===========================================================================
//  解析过程记录（--trace / --dry-run 时写 launcher-resolve.log）
// ===========================================================================
sealed class Tracer
{
    readonly string _path;
    readonly bool _on;
    readonly List<string> _lines = new List<string>();

    public Tracer(string path, bool on)
    {
        _path = path;
        _on = on;
    }

    public void Add(string line)
    {
        if (_on) _lines.Add(line);
    }

    public void Flush()
    {
        if (!_on) return;
        try
        {
            File.WriteAllText(_path, string.Join(Environment.NewLine, _lines.ToArray()) + Environment.NewLine,
                new UTF8Encoding(false));
        }
        catch { }
    }
}

// ===========================================================================
//  “找不到”时的人工指路窗口：拖入 / 自动搜索 / 手动选择
// ===========================================================================
sealed class LocateForm : Form
{
    public string Result;

    readonly Label _lbl;
    readonly ProgressBar _bar;
    readonly Button _btnScan;
    readonly Button _btnBrowse;

    volatile bool _cancel;
    volatile bool _scanning;
    Thread _worker;

    public LocateForm()
    {
        Text = Program.Title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 330);
        Font = SystemFonts.MessageBoxFont;
        AllowDrop = true;

        Label head = new Label();
        head.Text = "没有自动找到 CabPlay";
        head.Font = new Font(Font.FontFamily, 12f, FontStyle.Bold);
        head.SetBounds(18, 16, 520, 26);
        Controls.Add(head);

        Label tip = new Label();
        tip.Text = "为了让别人换了盘、换了目录也不用改代码，这里不会假设任何路径。\n请用下面任意一种方式告诉它一次（只需一次）：";
        tip.SetBounds(18, 50, 524, 40);
        Controls.Add(tip);

        Panel drop = new Panel();
        drop.SetBounds(18, 98, 524, 110);
        drop.BorderStyle = BorderStyle.FixedSingle;
        drop.BackColor = Color.FromArgb(248, 248, 248);
        Controls.Add(drop);

        Label dropText = new Label();
        dropText.Text = "把 CabPlay.exe 或桌面快捷方式\n拖到这里";
        dropText.TextAlign = ContentAlignment.MiddleCenter;
        dropText.Dock = DockStyle.Fill;
        drop.Controls.Add(dropText);

        _bar = new ProgressBar();
        _bar.SetBounds(18, 218, 524, 14);
        _bar.Style = ProgressBarStyle.Continuous;
        _bar.Visible = false;
        Controls.Add(_bar);

        _lbl = new Label();
        _lbl.SetBounds(18, 216, 524, 40);
        _lbl.AutoEllipsis = true;
        Controls.Add(_lbl);

        _btnScan = new Button();
        _btnScan.Text = "自动全盘搜索(&S)";
        _btnScan.SetBounds(18, 272, 150, 30);
        _btnScan.Click += delegate { StartScan(); };
        Controls.Add(_btnScan);

        _btnBrowse = new Button();
        _btnBrowse.Text = "手动选择文件夹(&B)…";
        _btnBrowse.SetBounds(180, 272, 170, 30);
        _btnBrowse.Click += delegate { Browse(); };
        Controls.Add(_btnBrowse);

        Button btnExit = new Button();
        btnExit.Text = "退出(&X)";
        btnExit.SetBounds(440, 272, 102, 30);
        btnExit.Click += delegate { _cancel = true; DialogResult = DialogResult.Cancel; Close(); };
        Controls.Add(btnExit);

        DragEnter += OnDragEnter;
        DragDrop += OnDragDrop;
        FormClosing += delegate { _cancel = true; };
        drop.AllowDrop = true;
        drop.DragEnter += OnDragEnter;
        drop.DragDrop += OnDragDrop;
        dropText.AllowDrop = true;
        dropText.DragEnter += OnDragEnter;
        dropText.DragDrop += OnDragDrop;
    }

    void OnDragEnter(object sender, DragEventArgs e)
    {
        if (_scanning) return;
        if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy;
    }

    void OnDragDrop(object sender, DragEventArgs e)
    {
        if (_scanning) return;
        string[] files = null;
        try { files = (string[])e.Data.GetData(DataFormats.FileDrop); }
        catch { }
        if (files == null || files.Length == 0) return;

        for (int i = 0; i < files.Length; i++)
        {
            string dir = Program.DirFromPath(files[i]);
            if (Program.LooksLikeCabPlay(dir))
            {
                Result = dir;
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
        }

        Program.Warn("拖进来的东西不是 CabPlay 安装目录。\n\n" +
                     "需要的是含有 CabPlay.exe 和 resources 文件夹的那个目录，\n" +
                     "或者它的 CabPlay.exe / 桌面快捷方式。");
    }

    void Browse()
    {
        using (FolderBrowserDialog dlg = new FolderBrowserDialog())
        {
            dlg.Description = "选择 CabPlay 所在的文件夹（里面有 CabPlay.exe）";
            dlg.ShowNewFolderButton = false;
            if (dlg.ShowDialog() != DialogResult.OK) return;

            string dir = Program.DirFromPath(dlg.SelectedPath);
            if (Program.LooksLikeCabPlay(dir))
            {
                Result = dir;
                DialogResult = DialogResult.OK;
                Close();
                return;
            }
            Program.Warn("这个文件夹里没有 CabPlay。\n\n" +
                         "请选 CabPlay 的安装目录（例如 …\\Programs\\CabPlay），\n" +
                         "它应该同时含有 CabPlay.exe 和 resources 文件夹。");
        }
    }

    void StartScan()
    {
        if (_scanning) return;
        _scanning = true;
        _cancel = false;

        _btnScan.Enabled = false;
        _btnBrowse.Enabled = false;
        _bar.Visible = true;
        _bar.Style = ProgressBarStyle.Marquee;
        _bar.MarqueeAnimationSpeed = 30;
        _lbl.Text = "正在搜索所有硬盘…（可以在下面点「退出」随时中止）";

        _worker = new Thread(delegate ()
        {
            string hit = null;
            try { hit = Program.FullScan(Report, delegate { return _cancel; }); }
            catch { }

            try
            {
                if (IsDisposed || !IsHandleCreated) return;
                BeginInvoke((Action)delegate
                {
                    _scanning = false;
                    _bar.Style = ProgressBarStyle.Continuous;
                    _bar.Visible = false;

                    if (Program.LooksLikeCabPlay(hit))
                    {
                        Result = hit;
                        DialogResult = DialogResult.OK;
                        Close();
                        return;
                    }

                    _btnScan.Enabled = true;
                    _btnBrowse.Enabled = true;
                    if (_cancel)
                    {
                        _lbl.Text = "已中止。";
                        return;
                    }
                    _lbl.Text = "没有搜索到。";
                    Program.Warn("全盘搜索没有找到 CabPlay。\n\n" +
                                 "可能它装在移动硬盘/网络位置，或者还没解压。\n" +
                                 "请用「手动选择文件夹」或把 CabPlay.exe 拖进来。");
                });
            }
            catch { }
        });

        _worker.IsBackground = true;
        _worker.Start();
    }

    void Report(int dirs, string current)
    {
        try
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke((Action)delegate
            {
                if (_scanning) _lbl.Text = "已检查 " + dirs + " 个文件夹…\n" + ShortenPath(current);
            });
        }
        catch { }
    }

    static string ShortenPath(string p)
    {
        if (string.IsNullOrEmpty(p)) return "";
        return p.Length <= 70 ? p : "…" + p.Substring(p.Length - 69);
    }
}
