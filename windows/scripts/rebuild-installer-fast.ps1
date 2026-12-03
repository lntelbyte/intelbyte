# Fast rebuild: recompile launcher + installer from current source, reusing the
# already-populated dist\IntelByte (node_modules + node). No npm ci / no download.
# Pass -Publish to auto-bump the patch version and publish a GitHub Release so all
# installed IntelByte copies auto-update automatically.
param(
  [switch]$BumpVersion,
  [switch]$Publish,
  [string]$Notes = ''
)
$ErrorActionPreference = 'Stop'
$WindowsRoot = Split-Path $PSScriptRoot -Parent
$DistRoot    = Join-Path $WindowsRoot 'dist\IntelByte'
$ExePath     = Join-Path $DistRoot 'IntelByte.exe'
$PayloadZip  = Join-Path $WindowsRoot 'dist\payload.zip'
$InstallerExe= Join-Path $WindowsRoot 'dist\IntelByte-Setup.exe'
$DesktopExe  = Join-Path ([Environment]::GetFolderPath('Desktop')) 'IntelByte-Setup.exe'

$LauncherAsm  = Join-Path $WindowsRoot 'launcher\AssemblyInfo.cs'
$InstallerAsm = Join-Path $WindowsRoot 'installer\AssemblyInfo.cs'
$asmText = Get-Content $LauncherAsm -Raw
$verMatch = [regex]::Match($asmText, 'AssemblyInformationalVersion\("(\d+)\.(\d+)\.(\d+)"\)')
if (-not $verMatch.Success) { throw "Could not read version from $LauncherAsm" }
$maj = [int]$verMatch.Groups[1].Value
$min = [int]$verMatch.Groups[2].Value
$pat = [int]$verMatch.Groups[3].Value
if ($BumpVersion -or $Publish) {
  $pat++
  $newVer = "$maj.$min.$pat"
  Write-Host ("0/5  Bumping version -> v{0}..." -f $newVer)
  foreach ($af in @($LauncherAsm, $InstallerAsm)) {
    $t = Get-Content $af -Raw
    $t = [regex]::Replace($t, 'AssemblyVersion\("\d+\.\d+\.\d+\.\d+"\)', ('AssemblyVersion("' + $newVer + '.0")'))
    $t = [regex]::Replace($t, 'AssemblyFileVersion\("\d+\.\d+\.\d+\.\d+"\)', ('AssemblyFileVersion("' + $newVer + '.0")'))
    $t = [regex]::Replace($t, 'AssemblyInformationalVersion\("\d+\.\d+\.\d+"\)', ('AssemblyInformationalVersion("' + $newVer + '")'))
    [System.IO.File]::WriteAllText($af, $t, [System.Text.UTF8Encoding]::new($false))
  }
} else {
  $newVer = "$maj.$min.$pat"
}

$Csc = Join-Path ${env:WINDIR} 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $Csc)) { $Csc = Join-Path ${env:WINDIR} 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $Csc)) { throw 'csc.exe not found.' }

Write-Host '1/5  Preparing logo assets...'
& (Join-Path $WindowsRoot 'scripts\prepare-logo.ps1')
$Font = Join-Path $WindowsRoot 'launcher\SpecialElite-Regular.ttf'
if (-not (Test-Path $Font)) {
  Write-Host '      Downloading Special Elite font...'
  curl.exe -L -o $Font 'https://github.com/google/fonts/raw/main/apache/specialelite/SpecialElite-Regular.ttf'
}
if (-not (Test-Path $Font)) { throw 'Missing detective font: launcher\SpecialElite-Regular.ttf' }
$Man = Join-Path $WindowsRoot 'launcher\intelbyte.manifest'
Write-Host '2/5  Compiling launcher (IntelByte.exe) from current source...'
$Ico = Join-Path $WindowsRoot 'launcher\intelbyte.ico'
$Png = Join-Path $WindowsRoot 'launcher\intelbyte-logo.png'
$Mark = Join-Path $WindowsRoot 'launcher\intelbyte-logo-source.png'
$InterReg = Join-Path $WindowsRoot 'launcher\Inter-Regular.ttf'
$InterMed = Join-Path $WindowsRoot 'launcher\Inter-Medium.ttf'
$InterSb  = Join-Path $WindowsRoot 'launcher\Inter-SemiBold.ttf'
$LauncherSrc = @(Get-ChildItem (Join-Path $WindowsRoot 'launcher\*.cs') | ForEach-Object { $_.FullName })
& $Csc /nologo /optimize /target:winexe /platform:anycpu /out:$ExePath `
  /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
  /reference:System.Core.dll `
  /reference:System.Management.dll `
  "/win32icon:$Ico" `
  "/win32manifest:$Man" `
  "/resource:$Ico,intelbyte.ico" `
  "/resource:$Png,intelbyte-logo.png" `
  "/resource:$Mark,intelbyte-mark.png" `
  "/resource:$Font,SpecialElite-Regular.ttf" `
  "/resource:$InterReg,Inter-Regular.ttf" `
  "/resource:$InterMed,Inter-Medium.ttf" `
  "/resource:$InterSb,Inter-SemiBold.ttf" `
  $LauncherSrc
if ($LASTEXITCODE -ne 0) { throw 'launcher compile failed' }
Write-Host ("      launcher size: {0} bytes" -f (Get-Item $ExePath).Length)

Write-Host '3/5  Syncing app source, then rebuilding payload.zip...'
$AppDir = Join-Path $DistRoot 'app'
foreach ($item in @('bin', 'src')) {
  $src = Join-Path $WindowsRoot $item
  $dst = Join-Path $AppDir $item
  if (-not (Test-Path $src)) { throw "Missing $src" }
  if (Test-Path $dst) { Remove-Item $dst -Recurse -Force }
  Copy-Item $src $dst -Recurse -Force
}
if (Test-Path $PayloadZip) { Remove-Item $PayloadZip -Force }
Compress-Archive -Path (Join-Path $DistRoot '*') -DestinationPath $PayloadZip -Force

Write-Host '4/5  Compiling IntelByte-Setup.exe (embedding new payload)...'
$FwDir = Split-Path $Csc
& $Csc /nologo /optimize /target:winexe /platform:anycpu /out:$InstallerExe `
  /reference:System.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll `
  "/reference:$(Join-Path $FwDir 'System.IO.Compression.dll')" `
  "/reference:$(Join-Path $FwDir 'System.IO.Compression.FileSystem.dll')" `
  "/win32icon:$Ico" `
  "/resource:$PayloadZip,IntelByteSetup.Payload.zip" `
  "/resource:$Mark,IntelByteSetup.Mark.png" `
  "/resource:$InterReg,IntelByteSetup.Inter-Regular.ttf" `
  "/resource:$InterMed,IntelByteSetup.Inter-Medium.ttf" `
  "/resource:$InterSb,IntelByteSetup.Inter-SemiBold.ttf" `
  (Join-Path $WindowsRoot 'installer\Program.cs') `
  (Join-Path $WindowsRoot 'installer\InstallerForm.cs') `
  (Join-Path $WindowsRoot 'installer\InstallerChrome.cs') `
  (Join-Path $WindowsRoot 'installer\AssemblyInfo.cs')
if ($LASTEXITCODE -ne 0) { throw 'installer compile failed' }

Write-Host '5/5  Copying to Desktop...'
Copy-Item $InstallerExe $DesktopExe -Force
$sizeMb = [math]::Round((Get-Item $DesktopExe).Length / 1MB, 1)
Write-Host ''
Write-Host ("Done. IntelByte-Setup.exe v{0}  ({1} MB)  ->  {2}" -f $newVer, $sizeMb, $DesktopExe)

if ($Publish) {
  $gh = Get-Command gh -ErrorAction SilentlyContinue
  if (-not $gh) { throw 'GitHub CLI (gh.exe) not found in PATH.' }
  $tag = "v$newVer"
  $relNotes = if ([string]::IsNullOrWhiteSpace($Notes)) { "IntelByte $tag automatic update release." } else { $Notes }
  Write-Host ("6/6  Publishing GitHub Release {0} to lntelbyte/intelbyte (auto-update)..." -f $tag)
  & $gh.Source release create $tag $InstallerExe --repo lntelbyte/intelbyte --title "IntelByte $tag" --notes $relNotes --latest
  if ($LASTEXITCODE -ne 0) { throw "gh release create $tag failed" }
  Write-Host ("Published {0} -> all IntelByte installations will auto-update." -f $tag)
}
