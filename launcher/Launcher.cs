using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program
{
    // electron-builder 生成的卸载键（由 App-ID 得出，见 updater.js）
    const string AppId = "41601c43-6000-5b58-9039-bbdfb3baa6da";

    [STAThread]
    static void Main(string[] args)
    {
        bool dryRun = Array.Exists(args, a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
        bool asked = false;
        string cab = ResolveCabPlay(args, dryRun, ref asked);

        if (dryRun)
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "launcher-resolve.log"),
                    (cab == null ? "NOT_FOUND" : cab) + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch { }
            Environment.Exit(cab == null ? 2 : 0);
        }

        if (cab == null)
        {
            MessageBox.Show(
                "没有找到 CabPlay。\n\n" +
                "请先安装（或解压）CabPlay，然后可以在这个启动器里选择它的安装文件夹\n" +
                "（文件夹里应该有 CabPlay.exe 和 resources 文件夹）。",
                "CabPlay 语音增强", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        // 找到就记住，下次直接命中
        SaveConfig(cab);

        string here = AppDomain.CurrentDomain.BaseDirectory;
        string script = Path.Combine(here, "apply-patch.js");
        string log = Path.Combine(here, "patch-log.txt");
        string output = "";
        int rc = 0;

        if (File.Exists(script))
        {
            try
            {
                var psi = new ProcessStartInfo(Path.Combine(cab, "CabPlay.exe"));
                psi.Arguments = "\"" + script + "\" \"--dir=" + cab + "\"";
                psi.EnvironmentVariables["ELECTRON_RUN_AS_NODE"] = "1";
                psi.WorkingDirectory = cab;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                using (var p = Process.Start(psi))
                {
                    output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    rc = p.ExitCode;
                }
            }
            catch (Exception ex) { output = ex.Message; rc = 9; }
            try { File.WriteAllText(log, output, new UTF8Encoding(true)); } catch { }
        }

        if (rc != 0)
        {
            MessageBox.Show(
                "官方已更新，语音增强需要重新适配！\n\n" +
                "现在将以「官方原版」启动（没有语音增强）。\n\n" +
                "需要增强：把 patch-log.txt 发给我重新适配。\n\n" +
                "---- 日志 ----\n" + (output.Length > 800 ? output.Substring(0, 800) + "…" : output),
                "CabPlay 语音增强", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(cab, "CabPlay.exe")) { UseShellExecute = true, WorkingDirectory = cab });
        }
        catch { }
    }

    // ---------- 目录解析：精确 → 附近搜索 → 常见位置 → 问用户 ----------

    static bool LooksLikeCabPlay(string dir)
    {
        return !string.IsNullOrEmpty(dir)
            && File.Exists(Path.Combine(dir, "CabPlay.exe"))
            && File.Exists(Path.Combine(dir, "resources", "app.asar"));
    }

    static string ResolveCabPlay(string[] args, bool dryRun, ref bool asked)
    {
        var steps = new Func<string>[]
        {
            () => FromArgs(args),
            FromEnv,
            FromConfig,
            FromRegistry,
            FromRunning,
            FromNearby,
            FromUserFolders,
            FromDefaults,
        };

        foreach (var step in steps)
        {
            string v = null;
            try { v = step(); } catch { }
            if (LooksLikeCabPlay(v)) return Path.GetFullPath(v);
        }

        if (dryRun) return null;

        string picked = AskUser();
        asked = picked != null;
        if (picked != null)
        {
            SaveConfig(picked);
            return picked;
        }
        return null;
    }

    static string FromArgs(string[] args)
    {
        if (args == null) return null;
        foreach (var a in args)
            if (a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
                return a.Substring(6).Trim('"', ' ');
        return null;
    }

    static string FromEnv()
    {
        return Environment.GetEnvironmentVariable("CABPLAY_DIR");
    }

    static string FromRegistry()
    {
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            try
            {
                using (var root = RegistryKey.OpenBaseKey(hive, RegistryView.Default))
                using (var k = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppId))
                {
                    if (k != null)
                    {
                        var v = k.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrEmpty(v)) return v.Trim('"');
                    }
                }
            }
            catch { }
        }
        return null;
    }

    // 启动器所在目录、上一级、上两级，向下搜 3 层
    // 覆盖「解压成 CabPlay-1.24.0\CabPlay」这种隔了一层的布局
    static string FromNearby()
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        var roots = new List<string>();
        roots.Add(baseDir);
        var d = Directory.GetParent(baseDir);
        int up = 0;
        while (d != null && up < 2) { roots.Add(d.FullName); d = d.Parent; up++; }

        foreach (var root in roots)
        {
            string hit = Bfs(root, 3, 4000);
            if (hit != null) return hit;
        }
        return null;
    }

    // 桌面 / 下载 / 文档：解压后常见的位置，浅搜两层
    static string FromUserFolders()
    {
        var folders = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + @"\Downloads",
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        foreach (var f in folders)
        {
            string hit = Bfs(f, 2, 2000);
            if (hit != null) return hit;
        }
        return null;
    }

    static string Bfs(string root, int maxDepth, int maxDirs)
    {
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return null;
        int visited = 0;
        var q = new Queue<KeyValuePair<string, int>>();
        q.Enqueue(new KeyValuePair<string, int>(root, 0));
        while (q.Count > 0 && visited < maxDirs)
        {
            var cur = q.Dequeue();
            visited++;
            try { if (LooksLikeCabPlay(cur.Key)) return cur.Key; } catch { }
            if (cur.Value >= maxDepth) continue;
            string[] subs;
            try { subs = Directory.GetDirectories(cur.Key); } catch { continue; }
            foreach (var s in subs)
            {
                try
                {
                    if ((File.GetAttributes(s) & FileAttributes.ReparsePoint) != 0) continue; // 防止符号链接绕圈
                }
                catch { continue; }
                var name = Path.GetFileName(s);
                if (name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("$Recycle.Bin", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)
                    || name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                q.Enqueue(new KeyValuePair<string, int>(s, cur.Value + 1));
            }
        }
        return null;
    }

    static string FromRunning()
    {
        foreach (var p in Process.GetProcessesByName("CabPlay"))
        {
            try { return Path.GetDirectoryName(p.MainModule.FileName); }
            catch { }
        }
        return null;
    }

    static string FromDefaults()
    {
        foreach (var c in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\CabPlay"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CabPlay"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "CabPlay"),
        })
            if (LooksLikeCabPlay(c)) return c;
        return null;
    }

    // ---------- 记住用户的选择 ----------

    static string ConfigPath()
    {
        var local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "launcher.ini");
        try
        {
            File.AppendAllText(local, "");   // 目录可写就放在启动器旁边（便携）
            return local;
        }
        catch
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CabPlayVoice");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "launcher.ini");
        }
    }

    static string FromConfig()
    {
        try
        {
            var p = ConfigPath();
            if (!File.Exists(p)) return null;
            return File.ReadAllText(p, Encoding.UTF8).Trim();
        }
        catch { return null; }
    }

    static void SaveConfig(string dir)
    {
        try { File.WriteAllText(ConfigPath(), dir, new UTF8Encoding(false)); } catch { }
    }

    static string AskUser()
    {
        using (var dlg = new FolderBrowserDialog())
        {
            dlg.Description = "没有自动找到 CabPlay，请选择 CabPlay 所在的文件夹（里面有 CabPlay.exe）";
            dlg.ShowNewFolderButton = false;
            if (dlg.ShowDialog() != DialogResult.OK) return null;

            var dir = dlg.SelectedPath;
            if (!LooksLikeCabPlay(dir) && File.Exists(Path.Combine(dir, "app.asar")))
                dir = Path.GetDirectoryName(dir);              // 用户点进了 resources
            else if (!LooksLikeCabPlay(dir) && File.Exists(Path.Combine(dir, "resources", "app.asar")))
                dir = Path.GetDirectoryName(dir);              // 用户点进了 resources/resources

            if (LooksLikeCabPlay(dir)) return dir;

            MessageBox.Show(
                "这个文件夹里没有 CabPlay.exe。\n\n请选择 CabPlay 的安装目录（例如 …\\Programs\\CabPlay）。",
                "CabPlay 语音增强", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
    }
}
