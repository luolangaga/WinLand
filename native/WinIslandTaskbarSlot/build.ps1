# Build the self-contained explorer helper DLL with MSVC.
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$vcvars = "C:\Program Files\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat"
if (-not (Test-Path $vcvars)) { throw "vcvars64 not found: $vcvars" }
$out = Join-Path $here "bin"
New-Item -ItemType Directory -Force -Path $out | Out-Null
$cmd = "`"$vcvars`" >nul && cl /nologo /LD /EHsc /O2 /std:c++17 /W3 /DUNICODE /D_UNICODE `"$here\WinIslandTaskbarSlot.cpp`" /Fe`"$out\WinIslandTaskbarSlot.dll`" /link /DEF:`"$here\WinIslandTaskbarSlot.def`" ole32.lib oleaut32.lib shell32.lib user32.lib /OUT:`"$out\WinIslandTaskbarSlot.dll`""
cmd /c $cmd
if ($LASTEXITCODE -ne 0) { throw "build failed" }
"built: $out\WinIslandTaskbarSlot.dll"