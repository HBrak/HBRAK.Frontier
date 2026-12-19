# Builds the app into data\live and starts it on its own: it goes on when this window or any other program closes.
param([switch]$NoBuild)
$root = Split-Path $PSScriptRoot -Parent
$live = Join-Path $root 'data\live'
New-Item -ItemType Directory -Force $live | Out-Null
& (Join-Path $PSScriptRoot 'stop-guard.ps1')
if (-not $NoBuild) {
    dotnet publish (Join-Path $root 'src\HBRAK.Frontier.App') -c Release -o (Join-Path $live 'app') -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw 'The build failed; nothing was started.' }
}
Remove-Item (Join-Path $live 'stop') -ErrorAction SilentlyContinue
$loop = Join-Path $PSScriptRoot 'guard-loop.ps1'
$r = Invoke-CimMethod Win32_Process -MethodName Create -Arguments @{ CommandLine = "powershell.exe -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$loop`""; CurrentDirectory = $root }
if ($r.ReturnValue -ne 0) { throw "Could not start (code $($r.ReturnValue))." }
$r.ProcessId | Out-File (Join-Path $live 'loop.pid') -Encoding ascii
for ($i = 0; $i -lt 40; $i++) { Start-Sleep 1; $o = Get-Content (Join-Path $live 'out.log') -ErrorAction SilentlyContinue; if ($o -match '^Open ') { $o -match '^Open '; break } }
