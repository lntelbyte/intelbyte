# Builds IntelByteSim.exe (harmless stealer-behaviour simulator) into .\out
$ErrorActionPreference = 'Stop'
$Here = $PSScriptRoot
$Out = Join-Path $Here 'out'
New-Item -ItemType Directory -Force -Path $Out | Out-Null

$Csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $Csc)) { $Csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $Csc)) { throw 'csc.exe not found' }

& $Csc /nologo /optimize /target:winexe /platform:anycpu `
  "/out:$(Join-Path $Out 'IntelByteSim.exe')" `
  /reference:System.dll /reference:System.Core.dll `
  /reference:System.Management.dll /reference:System.Windows.Forms.dll `
  (Join-Path $Here 'StealerSim.cs')
if ($LASTEXITCODE -ne 0) { throw 'build failed' }
Write-Host "Built: $(Join-Path $Out 'IntelByteSim.exe')"
