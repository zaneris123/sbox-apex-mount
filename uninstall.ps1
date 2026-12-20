# Removes the <sbox>\mounts\ApexLegends junction made by install.ps1. Only the link is removed; this folder is untouched.
param(
	[string]$SboxDir = "C:\Program Files (x86)\Steam\steamapps\common\sbox"
)

$ErrorActionPreference = "Stop"
$link = Join-Path (Join-Path $SboxDir "mounts") "ApexLegends"

if (-not (Test-Path -LiteralPath $link)) {
	Write-Host "Not installed: $link does not exist."
	exit 0
}

$item = Get-Item -LiteralPath $link -Force
if ($item.LinkType -ne "Junction") {
	throw "$link is not a junction; not removing it."
}

# Directory.Delete without recursion removes the junction itself. (Remove-Item -Recurse on a junction can delete
# the target's files in Windows PowerShell 5.1.)
[System.IO.Directory]::Delete($link, $false)
Write-Host "Uninstalled: removed $link"
