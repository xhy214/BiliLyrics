$ErrorActionPreference = 'Stop'

$installer = (Resolve-Path setup-output/BiliLyrics-Setup-win-x64.exe).Path
$installDir = Join-Path $env:RUNNER_TEMP 'BiliLyrics Install Test'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$exe = Join-Path $installDir 'BiliLyrics.exe'

function Invoke-Installer {
    $result = Start-Process $installer -ArgumentList @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/DIR=`"$installDir`""
    ) -Wait -PassThru
    if ($result.ExitCode -ne 0) {
        throw "The installer exited with code $($result.ExitCode)."
    }
}

function Wait-ForMainWindow($app) {
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        $app.Refresh()
        if ($app.HasExited) {
            throw "BiliLyrics exited during startup with code $($app.ExitCode)."
        }
        if ($app.MainWindowHandle -ne [IntPtr]::Zero -and $app.MainWindowTitle -eq 'BiliLyrics') {
            return
        }
        Start-Sleep -Milliseconds 500
    }
    throw 'The BiliLyrics main window did not open within 20 seconds.'
}

Invoke-Installer
if ((Get-ItemProperty $runKey).BiliLyrics -ne "`"$exe`" --autostart") {
    throw "First install did not enable silent startup. Registry value: '$((Get-ItemProperty $runKey).BiliLyrics)'."
}

$app = Start-Process $exe -PassThru
try {
    Wait-ForMainWindow $app
    Write-Host 'The installed app opened its main window.'
} finally {
    if (-not $app.HasExited) {
        Stop-Process -Id $app.Id
        if (-not $app.WaitForExit(10000)) { throw 'BiliLyrics did not stop.' }
    }
}

$app = Start-Process $exe -ArgumentList '--autostart' -PassThru
try {
    Start-Sleep -Seconds 3
    $app.Refresh()
    if ($app.HasExited -or $app.MainWindowHandle -ne [IntPtr]::Zero) {
        throw 'Autostart did not remain active with the main window hidden.'
    }
    $manualLaunch = Start-Process $exe -Wait -PassThru
    if ($manualLaunch.ExitCode -ne 0) {
        throw 'Manual launch failed to reopen the tray instance.'
    }
    Wait-ForMainWindow $app
    Write-Host 'Manual launch reopened the existing tray instance.'
} finally {
    if (-not $app.HasExited) {
        Stop-Process -Id $app.Id
        if (-not $app.WaitForExit(10000)) { throw 'BiliLyrics did not stop.' }
    }
}

Remove-ItemProperty $runKey BiliLyrics
Invoke-Installer
if ((Get-ItemProperty $runKey).BiliLyrics) {
    throw 'An upgrade re-enabled disabled autostart.'
}

$uninstall = Start-Process (Join-Path $installDir 'unins000.exe') -ArgumentList @(
    '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
) -Wait -PassThru
if ($uninstall.ExitCode -ne 0 -or (Test-Path $exe)) {
    throw 'Uninstall did not remove the app.'
}
Write-Host 'Install, silent startup, upgrade preference, and uninstall passed.'
