# Ends the app that start-guard.ps1 started. The ship stays where it is, and nobody watches it any more.
$live = Join-Path (Split-Path $PSScriptRoot -Parent) 'data\live'
if (-not (Test-Path $live)) { return }
'' | Out-File (Join-Path $live 'stop') -Encoding ascii
# first the polite way: the app ends a flight and gives the control of the ship back
$appFile = Join-Path $live 'app.pid'
if (Test-Path $appFile) { $a = Get-Process -Id ([int](Get-Content $appFile)) -ErrorAction SilentlyContinue; if ($a -and $a.ProcessName -eq 'hbrak-frontier') { $a.WaitForExit(40000) | Out-Null } }
foreach ($f in 'app.pid', 'loop.pid') {
    $file = Join-Path $live $f
    if (-not (Test-Path $file)) { continue }
    $p = Get-Process -Id ([int](Get-Content $file)) -ErrorAction SilentlyContinue
    if ($p -and $p.ProcessName -in 'hbrak-frontier', 'powershell') { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; $p.WaitForExit(5000) | Out-Null }
    Remove-Item $file
}
