# party-companion 装法：在要玩游戏的那台 Windows 电脑上，用 PowerShell 跑
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Base https://你的中转地址 -Key 你在中转里设的 AGENT_KEY
# 它会把 PartyCompanion.cs 编译成 party-companion.exe，放进 %LOCALAPPDATA%\party-companion，开一个黑窗口连上中转。不开机自启（要的话自己把 start.bat 放进「启动」文件夹）。
param([Parameter(Mandatory=$true)][string]$Base, [Parameter(Mandatory=$true)][string]$Key)
$ErrorActionPreference = 'Stop'
try { [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12 } catch {}
$dir = Join-Path $env:LOCALAPPDATA 'party-companion'
New-Item -ItemType Directory -Force -Path $dir | Out-Null
Get-Process -Name 'party-companion' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
$utf8 = New-Object Text.UTF8Encoding $false
$conf = @{ base = $Base.TrimEnd('/'); key = $Key } | ConvertTo-Json -Compress
[IO.File]::WriteAllText("$dir\config.json", $conf, $utf8)
Copy-Item -Force (Join-Path $PSScriptRoot 'PartyCompanion.cs') "$dir\PartyCompanion.cs"
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { Write-Host 'csc.exe (.NET Framework 4) not found.'; return }
& $csc /nologo /codepage:65001 /optimize+ /out:"$dir\party-companion.exe" /r:System.Web.Extensions.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll "$dir\PartyCompanion.cs"
if (-not (Test-Path "$dir\party-companion.exe")) { Write-Host 'Build failed, see the red text above.'; return }
$bat = "@echo off`r`ntitle party-companion (close this window to stop)`r`ncd /d `"$dir`"`r`n:loop`r`nparty-companion.exe`r`nif errorlevel 7 goto end`r`ntimeout /t 5 /nobreak >nul`r`ngoto loop`r`n:end`r`npause`r`n"
[IO.File]::WriteAllText("$dir\start.bat", $bat, [Text.Encoding]::Default)
Start-Process -FilePath "$dir\start.bat"
Write-Host 'A window titled party-companion should open. Leave it open. F9 = stop / continue. Close it to take the hands away.'
