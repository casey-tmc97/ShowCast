# Builds ShowCastAjaAdapter.dll (x64 Release) and copies it to <repo>\AJA\ so the
# ShowCast build/publish picks it up. Requires Visual Studio (Build Tools) with the C++ workload.
#
#   pwsh Native/ShowCastAjaAdapter/build.ps1                       # libajantv2 ntv2_18_0_0
#   pwsh Native/ShowCastAjaAdapter/build.ps1 -NtV2Tag ntv2_17_6_0  # match an older AJA driver
param(
    [string]$NtV2Tag = "ntv2_18_0_0",
    [string]$NtV2SourceDir = ""
)
$ErrorActionPreference = "Stop"

$here     = $PSScriptRoot
$repo     = Resolve-Path (Join-Path $here "..\..")
$buildDir = Join-Path $here "build"
$outDir   = Join-Path $repo "AJA"

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (-not $vs) { throw "Visual Studio with the C++ x64 toolset was not found." }

$cmake = Get-Command cmake -ErrorAction SilentlyContinue
$cmake = if ($cmake) { $cmake.Source } else { Join-Path $vs "Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe" }
if (-not (Test-Path $cmake)) { throw "cmake not found (install it or the VS 'C++ CMake tools' component)." }

$configure = @("-S", $here, "-B", $buildDir, "-A", "x64", "-DAJA_NTV2_TAG=$NtV2Tag")
if ($NtV2SourceDir) { $configure += "-DAJA_NTV2_SOURCE_DIR=$NtV2SourceDir" }

& $cmake @configure
if ($LASTEXITCODE) { throw "CMake configure failed." }
& $cmake --build $buildDir --config Release --target ShowCastAjaAdapter --parallel
if ($LASTEXITCODE) { throw "Build failed." }

New-Item -ItemType Directory -Force $outDir | Out-Null
Copy-Item (Join-Path $buildDir "Release\ShowCastAjaAdapter.dll") $outDir -Force
Write-Host "Built $outDir\ShowCastAjaAdapter.dll (libajantv2 $NtV2Tag)"
