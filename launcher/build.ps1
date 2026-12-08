# 编译 CabPlayVoice.exe（用 .NET Framework 自带的 csc，不需要装任何 SDK）
# 用法：右键「使用 PowerShell 运行」，或在本目录执行  .\build.ps1

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location -LiteralPath $here

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $csc)) { throw '找不到 csc.exe（需要 .NET Framework 4.x）' }

$cscArgs = @(
    '/nologo'
    '/target:winexe'
    '/codepage:65001'          # 源码是 UTF-8 无 BOM，必须显式指定，否则中文会乱码
    '/optimize+'
    "/out:$here\CabPlayVoice.exe"
    '/r:System.dll'
    '/r:System.Core.dll'
    '/r:System.Drawing.dll'
    '/r:System.Windows.Forms.dll'
)

if (Test-Path -LiteralPath "$here\icon.ico") { $cscArgs += "/win32icon:$here\icon.ico" }
$cscArgs += "$here\Launcher.cs"

& $csc $cscArgs
if ($LASTEXITCODE -ne 0) { throw "编译失败（csc 退出码 $LASTEXITCODE）" }

Get-Item -LiteralPath "$here\CabPlayVoice.exe" | ForEach-Object {
    '编译完成: {0}  ({1:N0} 字节)' -f $_.Name, $_.Length
}
