# Keeps the app alive: starts it again when it ends by itself. Started by start-guard.ps1, stopped by stop-guard.ps1.
$root = Split-Path $PSScriptRoot -Parent
$live = Join-Path $root 'data\live'
$stop = Join-Path $live 'stop'
Set-Location $root
while (-not (Test-Path $stop)) {
    $log = Join-Path $live 'app.log'
    if ((Test-Path $log) -and (Get-Item $log).Length -gt 5MB) { Move-Item $log "$log.old" -Force }
    "$(Get-Date -Format s) starting" | Out-File $log -Append -Encoding utf8
    $p = Start-Process (Join-Path $live 'app\hbrak-frontier.exe') 'ui --guard --no-browser --no-color' -WorkingDirectory $root -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $live 'out.log') -RedirectStandardError (Join-Path $live 'err.log')
    $p.Id | Out-File (Join-Path $live 'app.pid') -Encoding ascii
    $p.WaitForExit()
    "$(Get-Date -Format s) ended" | Out-File $log -Append -Encoding utf8
    if (-not (Test-Path $stop)) { Start-Sleep 5 }
}
