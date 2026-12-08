# CabPlay 语音增强启动器
$ErrorActionPreference = 'Continue'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\41601c43-6000-5b58-9039-bbdfb3baa6da'
$ini = Join-Path $here 'launcher.ini'
$cab = $null
if (Test-Path $ini) { $cab = (Get-Content -LiteralPath $ini -Raw).Trim() }
if (-not $cab -or -not (Test-Path (Join-Path $cab 'CabPlay.exe'))) {
  $cab = (Get-ItemProperty -Path $key -ErrorAction SilentlyContinue).InstallLocation
}
if (-not $cab -or -not (Test-Path (Join-Path $cab 'CabPlay.exe'))) {
  # 启动器目录、上一级、上两级，各向下找 3 层（兼容 …\CabPlay-1.24.0\CabPlay）
  $roots = @($here, (Split-Path -Parent $here), (Split-Path -Parent (Split-Path -Parent $here)))
  foreach ($r in $roots) {
    if (-not $r -or -not (Test-Path $r)) { continue }
    if (Test-Path (Join-Path $r 'CabPlay.exe')) { $cab = $r; break }
    $hit = Get-ChildItem -LiteralPath $r -Directory -Recurse -Depth 2 -ErrorAction SilentlyContinue |
           Where-Object { Test-Path (Join-Path $_.FullName 'CabPlay.exe') -and (Test-Path (Join-Path $_.FullName 'resources\app.asar')) } |
           Select-Object -First 1
    if ($hit) { $cab = $hit.FullName; break }
  }
}
if (-not $cab -or -not (Test-Path (Join-Path $cab 'CabPlay.exe'))) {
  $def = Join-Path $env:LOCALAPPDATA 'Programs\CabPlay'
  if (Test-Path (Join-Path $def 'CabPlay.exe')) { $cab = $def }
}
if (-not $cab -or -not (Test-Path (Join-Path $cab 'CabPlay.exe'))) {
  Write-Host "[错误] 找不到 CabPlay 安装目录。" -ForegroundColor Red
  Write-Host "请先安装 CabPlay，或在 launcher.ini 里写入 CabPlay 的目录。" -ForegroundColor Yellow
  Read-Host "按回车退出"
  exit 1
}
try { Set-Content -LiteralPath $ini -Value $cab -Encoding UTF8 } catch {}
Write-Host "=========================================="
Write-Host "   CabPlay 语音增强启动器"
Write-Host "   $cab"
Write-Host "=========================================="
Write-Host ""
Write-Host "[检查语音增强版本...]"
$env:ELECTRON_RUN_AS_NODE = '1'
$out = & (Join-Path $cab 'CabPlay.exe') (Join-Path $here 'apply-patch.js') "--dir=$cab" 2>&1 | Out-String
$rc = $LASTEXITCODE
$env:ELECTRON_RUN_AS_NODE = $null
$out.Trim() | Write-Host
$out | Set-Content -Path (Join-Path $here 'patch-log.txt') -Encoding UTF8
Write-Host ""
if ($rc -ne 0) {
  Write-Host "==========================================" -ForegroundColor Yellow
  Write-Host " [提示] 官方已更新，语音增强需要重新适配！" -ForegroundColor Yellow
  Write-Host " 官方代码可能大改，无法自动打补丁。" -ForegroundColor Yellow
  Write-Host " 现在将以「官方原版」启动（无语音增强）。" -ForegroundColor Yellow
  Write-Host " 需要增强：把 patch-log.txt 发给 AI 重新适配。" -ForegroundColor Yellow
  Write-Host "==========================================" -ForegroundColor Yellow
  Read-Host "按回车继续启动"
}
Write-Host "[启动 CabPlay...]"
Start-Process (Join-Path $cab 'CabPlay.exe')
Start-Sleep -Milliseconds 1500