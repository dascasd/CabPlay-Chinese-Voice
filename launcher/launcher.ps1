# CabPlay 语音增强 · 命令行备用入口
#
# 这是给「不想用 GUI 启动器」或排查问题时用的控制台版本，
# 主入口仍然是 CabPlayVoice.exe。
#
# 用法：
#   powershell -ExecutionPolicy Bypass -File launcher.ps1
#   powershell -ExecutionPolicy Bypass -File launcher.ps1 -PatchOnly
#   powershell -ExecutionPolicy Bypass -File launcher.ps1 -Dir "D:\Games\CabPlay"
#
# 注意：这里同样不写死任何盘符，定位逻辑与 CabPlayVoice.exe 一致。

param(
    [switch]$PatchOnly,
    [string]$Dir
)

$ErrorActionPreference = 'Continue'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

function Test-CabPlay([string]$p) {
    if ([string]::IsNullOrWhiteSpace($p)) { return $false }
    try {
        return (Test-Path -LiteralPath (Join-Path $p 'CabPlay.exe')) -and
               (Test-Path -LiteralPath (Join-Path $p 'resources\app.asar'))
    } catch { return $false }
}

$script:found = $null
function Use([string]$p, [string]$why) {
    if ($script:found) { return }
    if (Test-CabPlay $p) { $script:found = (Resolve-Path -LiteralPath $p).Path; Write-Host "  [命中] $why → $script:found" }
}

# 1) 参数
if ($Dir) { Use $Dir '参数 -Dir' }

# 2) launcher.ini
foreach ($ini in @((Join-Path $here 'launcher.ini'), (Join-Path $env:APPDATA 'CabPlayVoice\launcher.ini'))) {
    if ($script:found) { break }
    if (Test-Path -LiteralPath $ini) {
        $v = (Get-Content -LiteralPath $ini -Raw).Trim().Trim('"')
        Use $v 'launcher.ini'
    }
}

# 3) CabPlay 自己写的 instance.json（跑过一次就一定有）
if (-not $script:found) {
    $inst = Join-Path $env:APPDATA 'CabPlay\instance.json'
    if (Test-Path -LiteralPath $inst) {
        try {
            $j = Get-Content -LiteralPath $inst -Raw | ConvertFrom-Json
            if ($j.exe) { Use (Split-Path -Parent $j.exe) 'instance.json (exe)' }
            if (-not $script:found -and $j.dir) { Use (Split-Path -Parent (Split-Path -Parent $j.dir)) 'instance.json (dir)' }
        } catch { }
    }
}

# 4) 注册表卸载项：HKCU/HKLM × 32/64 位视图，按 DisplayName 匹配，不认死 GUID
if (-not $script:found) {
    $rels = @('Software\Microsoft\Windows\CurrentVersion\Uninstall',
              'Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall')
    foreach ($hive in @([Microsoft.Win32.RegistryHive]::CurrentUser, [Microsoft.Win32.RegistryHive]::LocalMachine)) {
        if ($script:found) { break }
        foreach ($view in @([Microsoft.Win32.RegistryView]::Registry64, [Microsoft.Win32.RegistryView]::Registry32)) {
            if ($script:found) { break }
            try { $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey($hive, $view) } catch { continue }
            try {
                foreach ($rel in $rels) {
                    if ($script:found) { break }
                    $un = $null
                    try { $un = $base.OpenSubKey($rel) } catch { }
                    if (-not $un) { continue }
                    try {
                        foreach ($n in $un.GetSubKeyNames()) {
                            if ($script:found) { break }
                            $k = $null
                            try { $k = $un.OpenSubKey($n) } catch { }
                            if (-not $k) { continue }
                            try {
                                $dn = $k.GetValue('DisplayName')
                                if (-not $dn -or $dn -notmatch 'CabPlay') { continue }
                                $loc = $k.GetValue('InstallLocation')
                                if ($loc) { Use ($loc.Trim('"')) '注册表 InstallLocation' }
                                if (-not $script:found) {
                                    foreach ($vn in @('DisplayIcon', 'UninstallString')) {
                                        $raw = $k.GetValue($vn)
                                        if (-not $raw) { continue }
                                        $s = $raw.Trim()
                                        if ($s.StartsWith('"')) {
                                            $e = $s.IndexOf('"', 1)
                                            if ($e -gt 1) { $s = $s.Substring(1, $e - 1) }
                                        } else {
                                            $c = $s.IndexOf(',')
                                            if ($c -gt 0) { $s = $s.Substring(0, $c) }
                                            $s = $s.Trim()
                                        }
                                        if (Test-Path -LiteralPath $s -PathType Leaf) {
                                            Use (Split-Path -Parent $s) "注册表 $vn"
                                        } elseif (Test-Path -LiteralPath $s -PathType Container) {
                                            Use $s "注册表 $vn"
                                        }
                                    }
                                }
                            } finally { if ($k) { $k.Dispose() } }
                        }
                    } finally { if ($un) { $un.Dispose() } }
                }
            } finally { if ($base) { $base.Dispose() } }
        }
    }
}

# 5) %APPDATA%\CabPlay\app.log 里记下的路径
if (-not $script:found) {
    $log = Join-Path $env:APPDATA 'CabPlay\app.log'
    if (Test-Path -LiteralPath $log) {
        $m = Select-String -LiteralPath $log -Pattern '([A-Za-z]:\\[^\r\n"'']*?)\\resources\\app\.asar' -AllMatches
        if ($m) {
            $cands = @($m.Matches | ForEach-Object { $_.Groups[1].Value })
            [array]::Reverse($cands)
            foreach ($c in $cands) { if (-not $script:found) { Use $c 'app.log' } }
        }
    }
}

# 6) 常见位置
foreach ($c in @(
    (Join-Path $env:LOCALAPPDATA 'Programs\CabPlay'),
    (Join-Path $env:ProgramFiles 'CabPlay'),
    (Join-Path ${env:ProgramFiles(x86)} 'CabPlay')
)) {
    if (-not $script:found) { Use $c '常见安装位置' }
}
if (-not $script:found) {
    $progs = Join-Path $env:LOCALAPPDATA 'Programs'
    if (Test-Path -LiteralPath $progs) {
        foreach ($d in Get-ChildItem -LiteralPath $progs -Directory -ErrorAction SilentlyContinue) {
            if (-not $script:found -and $d.Name -match 'CabPlay') { Use $d.FullName 'Programs 下按名匹配' }
        }
    }
}

# 7) 启动器附近（自身、上一级、上两级，各向下 3 层）
if (-not $script:found) {
    $roots = @($here, (Split-Path -Parent $here), (Split-Path -Parent (Split-Path -Parent $here)))
    foreach ($r in $roots) {
        if ($script:found) { break }
        if (-not $r -or -not (Test-Path -LiteralPath $r)) { continue }
        Use $r '启动器同目录'
        if (-not $script:found) {
            $hit = Get-ChildItem -LiteralPath $r -Directory -Recurse -Depth 2 -ErrorAction SilentlyContinue |
                   Where-Object { Test-CabPlay $_.FullName } | Select-Object -First 1
            if ($hit) { Use $hit.FullName '启动器附近' }
        }
    }
}

if (-not $script:found) {
    Write-Host "[错误] 没有自动找到 CabPlay。" -ForegroundColor Red
    Write-Host "  1) 双击 CabPlayVoice.exe，用拖拽/全盘搜索/手动选择指一次路；" -ForegroundColor Yellow
    Write-Host "  2) 或者把 CabPlay 目录写进 launcher.ini；" -ForegroundColor Yellow
    Write-Host "  3) 或者执行  launcher.ps1 -Dir `"D:\...\CabPlay`"。" -ForegroundColor Yellow
    Read-Host "按回车退出"
    exit 2
}

$cab = $script:found
try { Set-Content -LiteralPath (Join-Path $here 'launcher.ini') -Value $cab -Encoding UTF8 } catch { }

Write-Host "== CabPlay 语音增强 =="
Write-Host "   $cab"
Write-Host ""

$env:ELECTRON_RUN_AS_NODE = '1'
$out = & (Join-Path $cab 'CabPlay.exe') (Join-Path $here 'apply-patch.js') "--dir=$cab" 2>&1 | Out-String
$rc = $LASTEXITCODE
$env:ELECTRON_RUN_AS_NODE = $null

$out.Trim() | Write-Host
$out | Set-Content -LiteralPath (Join-Path $here 'patch-log.txt') -Encoding UTF8

switch ($rc) {
    0 {
        if ($PatchOnly) {
            Write-Host ""
            Write-Host "已就绪。现在可以直接用官方 CabPlay 打开（界面和语音都是中文版）。" -ForegroundColor Green
        } else {
            Write-Host ""
            Write-Host "启动 CabPlay…" -ForegroundColor Green
            Start-Process (Join-Path $cab 'CabPlay.exe')
        }
    }
    5 { Write-Host "没有写入权限：请以管理员身份运行。" -ForegroundColor Yellow; Read-Host "按回车退出" }
    6 { Write-Host "app.asar 被占用：请完全退出 CabPlay 后重试。" -ForegroundColor Yellow; Read-Host "按回车退出" }
    4 { Write-Host "官方已更新，需要重新适配。把 patch-log.txt 发出来即可。" -ForegroundColor Yellow; Read-Host "按回车退出" }
    default { Write-Host "打补丁失败（退出码 $rc），见 patch-log.txt。" -ForegroundColor Red; Read-Host "按回车退出" }
}
