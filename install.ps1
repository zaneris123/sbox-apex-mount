# Links this project into s&box's mounts folder, so the engine compiles it as a mount at startup.
# Creates a directory junction <sbox>\mounts\ApexLegends -> this folder. Undo with uninstall.ps1.
param(
	[string]$SboxDir = "C:\Program Files (x86)\Steam\steamapps\common\sbox"
)

$ErrorActionPreference = "Stop"
$project = $PSScriptRoot
$mounts = Join-Path $SboxDir "mounts"
$link = Join-Path $mounts "ApexLegends"

if (-not (Test-Path -LiteralPath (Join-Path $project ".sbproj"))) {
	throw "No .sbproj in $project."
}
if (-not (Test-Path -LiteralPath $mounts)) {
	throw "No mounts folder at $mounts. Pass -SboxDir with the s&box install folder."
}

if (Test-Path -LiteralPath $link) {
	$item = Get-Item -LiteralPath $link -Force
	if ($item.LinkType -eq "Junction" -and (@($item.Target)[0].TrimEnd('\') -ieq $project.TrimEnd('\'))) {
		Write-Host "Already installed: $link -> $project"
		exit 0
	}
	throw "$link already exists and is not a junction to this project. Remove it first."
}

New-Item -ItemType Junction -Path $link -Target $project | Out-Null
Write-Host "Installed: $link -> $project"
Write-Host "Restart s&box to compile the mount."
