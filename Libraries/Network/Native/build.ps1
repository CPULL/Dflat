# Builds the C shim netcore.c into the static libraries bound by sockets.dfbind, in this folder: win-x64\netcore.lib and
# linux-x64\libnetcore.a. Needs: the clang of Visual Studio (or clang in the PATH) with llvm-lib; for linux-x64, WSL with clang and ar
# (the sockets need the headers of a C library, which the clang of Windows does not have).
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$src = Join-Path $here 'netcore.c'
if (-not (Test-Path $src)) { Write-Host 'no netcore.c yet: nothing to build'; exit 0 }

$clang = (Get-Command clang.exe -ErrorAction SilentlyContinue).Source
if (-not $clang) {
  $vs = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio\*\*\VC\Tools\Llvm\x64\bin\clang.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1
  if ($vs) { $clang = $vs.FullName }
}
if (-not $clang) { throw 'clang not found' }
$bin = Split-Path $clang
$tmp = New-Item -ItemType Directory -Force (Join-Path $env:TEMP 'netcore-build')
$include = Join-Path $here '..\..\..\Compiler\dfcompiler\include'   # dflat.h: the promise sources of the async calls (spec 22.9)

New-Item -ItemType Directory -Force (Join-Path $here 'win-x64') | Out-Null
& $clang --target=x86_64-pc-windows-msvc -O2 -I $include -c $src -o "$tmp\win.o" -D_CRT_SECURE_NO_WARNINGS
if ($LASTEXITCODE -ne 0) { throw 'clang failed (win-x64)' }
& "$bin\llvm-lib.exe" "/out:$(Join-Path $here 'win-x64\netcore.lib')" "$tmp\win.o"
if ($LASTEXITCODE -ne 0) { throw 'llvm-lib failed' }

New-Item -ItemType Directory -Force (Join-Path $here 'linux-x64') | Out-Null
$built = $false
if (Get-Command wsl.exe -ErrorAction SilentlyContinue) {
  $wslHere = (& wsl.exe -e wslpath -a ($here.Replace('\', '/'))).Trim()
  & wsl.exe -e sh -c "cd '$wslHere' && clang -O2 -fPIC -I ../../../Compiler/dfcompiler/include -c netcore.c -o /tmp/netcore-linux.o && ar rcs linux-x64/libnetcore.a /tmp/netcore-linux.o"
  $built = $LASTEXITCODE -eq 0
}
if ($built) { Write-Host "built $(Join-Path $here 'win-x64\netcore.lib') and linux-x64\libnetcore.a" }
else { Write-Host "built $(Join-Path $here 'win-x64\netcore.lib'); linux-x64 skipped: no WSL with clang and ar" }
