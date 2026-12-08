param(
    [string]$GameRoot = "C:\Program Files (x86)\Steam\steamapps\common\Captain of Industry",
    [switch]$Deploy
)

$ErrorActionPreference = "Stop"
$workspace = Split-Path -Parent $PSScriptRoot
$project = $workspace
$managed = Join-Path $GameRoot "Captain of Industry_Data\Managed"
$vswhere = "C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild/**/Bin/MSBuild.exe'
if (-not $msbuild) { throw "Visual Studio Build Tools were not found" }
$csc = Join-Path (Split-Path -Parent $msbuild) "Roslyn\csc.exe"
if (-not (Test-Path $csc)) { throw "Roslyn compiler not found: $csc" }

$outDir = Join-Path $project "bin\Release\net48"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$references = @(
    "Mafi.dll", "Mafi.Core.dll", "Mafi.Base.dll", "Mafi.Unity.dll",
    "UnityEngine.CoreModule.dll", "UnityEngine.InputLegacyModule.dll",
    "UnityEngine.AnimationModule.dll", "UnityEngine.UIElementsModule.dll",
    "UnityEngine.ParticleSystemModule.dll", "UnityEngine.PhysicsModule.dll", "UnityEngine.UI.dll",
    "netstandard.dll", "System.dll", "System.Core.dll"
) | ForEach-Object { "-reference:$(Join-Path $managed $_)" }
$sources = Get-ChildItem -Path $project -Filter "*.cs" | ForEach-Object { $_.FullName }
$arguments = @(
    "-nologo", "-target:library", "-langversion:latest", "-optimize+",
    "-out:$(Join-Path $outDir 'LandfillShip.dll')"
) + $references + "-reference:$(Join-Path $project 'Libs\0Harmony.dll')" + $sources
& $csc $arguments
if ($LASTEXITCODE -ne 0) { throw "Compilation failed with exit code $LASTEXITCODE" }

$dist = Join-Path $workspace "dist\LandfillShip"
if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory -Force -Path $dist | Out-Null
Copy-Item (Join-Path $outDir "LandfillShip.dll") $dist
Copy-Item (Join-Path $project "Libs\0Harmony.dll") $dist
Copy-Item (Join-Path $project "manifest.json") $dist
Copy-Item (Join-Path $project "thumbnail.png") $dist
Copy-Item (Join-Path $project "LICENSE") (Join-Path $dist "LICENSE.txt")
Copy-Item (Join-Path $project "Libs\0Harmony.LICENSE.txt") $dist

# Prebuilt AssetBundles of the mod (made by the Unity editor scripts DredgerBundleBuild / DepotBundleBuild).
$unityBundles = Join-Path $workspace "AssetBundles"
$bundles = @(Get-ChildItem -Path $unityBundles -Filter "dredger_t4_game_*" -File | Where-Object { $_.Extension -ne ".manifest" })
if ($bundles.Count -ne 1) { throw "Expected exactly one dredger AssetBundle, found $($bundles.Count)" }
# Landfill depot visuals (DepotBundleBuild): yard module, depot extras, empty yard crane.
foreach ($prefix in @("landfillyard_", "landfilldepotextras_", "yardcrane_", "icons_", "dredger_t4_h2_game_")) {
    $found = @(Get-ChildItem -Path $unityBundles -Filter "$prefix*" -File | Where-Object { $_.Extension -ne ".manifest" })
    if ($found.Count -ne 1) { throw "Expected exactly one $prefix* AssetBundle, found $($found.Count)" }
    $bundles += $found[0]
}
$bundleDist = Join-Path $dist "AssetBundles"
New-Item -ItemType Directory -Force -Path $bundleDist | Out-Null
foreach ($b in $bundles) { Copy-Item $b.FullName $bundleDist }
Set-Content -Path (Join-Path $bundleDist "mafi_bundles.manifest") -Value ($bundles | ForEach-Object { $_.Name }) -Encoding ascii

# Translations (tools/landfill_translations.py): the game reads <mod root>/Translations/<language>.json.
$translations = Join-Path $project "Translations"
if (Test-Path $translations) { Copy-Item $translations (Join-Path $dist "Translations") -Recurse }

$version = (Get-Content (Join-Path $project "manifest.json") -Raw | ConvertFrom-Json).version
$archive = Join-Path $workspace "LandfillShip_$version.zip"
Compress-Archive -Path $dist -DestinationPath $archive -Force

if ($Deploy) {
    $mods = Join-Path $env:APPDATA "Captain of Industry\Mods"
    $installed = Join-Path $mods "LandfillShip"
    New-Item -ItemType Directory -Force -Path $installed | Out-Null
    Copy-Item (Join-Path $dist "*") $installed -Recurse -Force
    Copy-Item $archive (Join-Path $mods "LandfillShip_$version.zip") -Force
    Write-Host "Installed LandfillShip $version. Restart the game to load it."
}
Write-Host "Built: $(Join-Path $outDir 'LandfillShip.dll')"
Write-Host "Archive: $archive"
