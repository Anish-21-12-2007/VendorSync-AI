$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) { throw 'Install the Visual Studio Desktop development with C++ workload.' }
$vcvars = Join-Path $vs 'VC\Auxiliary\Build\vcvars64.bat'
Push-Location $PSScriptRoot
try {
    & cmd.exe /d /c "call ""$vcvars"" && cl.exe /nologo /std:c++17 /EHsc /W4 /O2 /MT watcher.cpp /Fe:vendorsync_watcher.exe"
    if ($LASTEXITCODE) { throw "MSVC failed with exit code $LASTEXITCODE" }
} finally { Pop-Location }
