# Opens the control page. Starts the guarded app first when it is not running.
$live = Join-Path (Split-Path $PSScriptRoot -Parent) 'data\live'
function Test-App { $f = Join-Path $live 'app.pid'; if (-not (Test-Path $f)) { return $false }; $p = Get-Process -Id ([int](Get-Content $f)) -ErrorAction SilentlyContinue; return [bool]($p -and $p.ProcessName -eq 'hbrak-frontier') }
try {
    if (-not (Test-App)) {
        if (Test-Path (Join-Path $live 'app\hbrak-frontier.exe')) { & (Join-Path $PSScriptRoot 'start-guard.ps1') -NoBuild | Out-Null }
        else { & (Join-Path $PSScriptRoot 'start-guard.ps1') | Out-Null }
    }
    $m = Select-String -Path (Join-Path $live 'out.log') -Pattern 'http://\S+' | Select-Object -First 1
    if (-not $m) { throw 'The app did not give a page address.' }
    Start-Process $m.Matches[0].Value
} catch {
    Add-Type -AssemblyName System.Windows.Forms
    [void][Windows.Forms.MessageBox]::Show("Frontier could not be opened: $($_.Exception.Message)", 'Frontier')
}
