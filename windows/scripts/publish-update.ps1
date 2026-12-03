param([string]$Notes = '')
& (Join-Path $PSScriptRoot 'rebuild-installer-fast.ps1') -Publish -Notes $Notes
