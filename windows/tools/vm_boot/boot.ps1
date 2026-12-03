$ErrorActionPreference = 'Continue'
$DistDir   = 'C:\Users\WDAGUtilityAccount\Desktop\IntelByte_Dist'
$ChromeSrc = 'C:\Users\WDAGUtilityAccount\Desktop\Chrome_Bin'
$BraveSrc  = 'C:\Users\WDAGUtilityAccount\Desktop\Brave_Bin'
$Desktop   = 'C:\Users\WDAGUtilityAccount\Desktop'
$AppDir    = Join-Path $env:LOCALAPPDATA 'Programs\IntelByte'

for ($i = 0; $i -lt 20; $i++) {
    if (Test-Path (Join-Path $DistDir 'IntelByte\IntelByte.exe')) { break }
    Start-Sleep -Milliseconds 500
}

function Make-Lnk([string]$lnkPath, [string]$target, [string]$workDir) {
    try {
        $wsh = New-Object -ComObject WScript.Shell
        $sc = $wsh.CreateShortcut($lnkPath)
        $sc.TargetPath = $target
        $sc.WorkingDirectory = $workDir
        $sc.IconLocation = "$target,0"
        $sc.Save()
    } catch {}
}

# Copy host Chrome & Brave binaries (program files only, fresh empty sandbox profiles)
if (Test-Path (Join-Path $ChromeSrc 'Application\chrome.exe')) {
    $chromeDst = 'C:\Program Files\Google\Chrome'
    New-Item -ItemType Directory -Path 'C:\Program Files\Google' -Force | Out-Null
    Copy-Item $ChromeSrc $chromeDst -Recurse -Force
    $chromeExe = Join-Path $chromeDst 'Application\chrome.exe'
    Make-Lnk (Join-Path $Desktop 'Google Chrome.lnk') $chromeExe (Split-Path $chromeExe -Parent)
    Make-Lnk 'C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Google Chrome.lnk' $chromeExe (Split-Path $chromeExe -Parent)
}

if (Test-Path (Join-Path $BraveSrc 'Application\brave.exe')) {
    $braveDst = 'C:\Program Files\BraveSoftware\Brave-Browser'
    New-Item -ItemType Directory -Path 'C:\Program Files\BraveSoftware' -Force | Out-Null
    Copy-Item $BraveSrc $braveDst -Recurse -Force
    $braveExe = Join-Path $braveDst 'Application\brave.exe'
    Make-Lnk (Join-Path $Desktop 'Brave.lnk') $braveExe (Split-Path $braveExe -Parent)
    Make-Lnk 'C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Brave.lnk' $braveExe (Split-Path $braveExe -Parent)
}

# Copy IntelByte-Setup.exe + install & launch IntelByte + Admin Guard
if (Test-Path (Join-Path $DistDir 'IntelByte-Setup.exe')) {
    Copy-Item (Join-Path $DistDir 'IntelByte-Setup.exe') (Join-Path $Desktop 'IntelByte-Setup.exe') -Force
}

if (Test-Path (Join-Path $DistDir 'IntelByte')) {
    if (Test-Path $AppDir) { Remove-Item $AppDir -Recurse -Force -ErrorAction SilentlyContinue }
    New-Item -ItemType Directory -Path (Split-Path $AppDir -Parent) -Force | Out-Null
    Copy-Item (Join-Path $DistDir 'IntelByte') $AppDir -Recurse -Force
    $Exe = Join-Path $AppDir 'IntelByte.exe'
    Start-Process -FilePath $Exe -ArgumentList '--install-guard' -Wait -WindowStyle Hidden
    Start-Process -FilePath $Exe -WorkingDirectory $AppDir
}
