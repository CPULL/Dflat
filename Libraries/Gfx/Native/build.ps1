# Builds stb_truetype (stb_truetype.c: the unchanged stb_truetype.h) into the static libraries bound by ..\Libs\stbtruetype.dfbind:
# ..\Libs\win-x64\stbtruetype.lib and ..\Libs\linux-x64\libstbtruetype.a (cross built with no linux sysroot). Needs: the clang of
# Visual Studio (or clang in the PATH) with llvm-lib and llvm-ar. The shaders have their own script, embed_shaders.ps1.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$libs = Join-Path $here '..\Libs'

$clang = (Get-Command clang.exe -ErrorAction SilentlyContinue).Source
if (-not $clang) {
  $vs = Get-ChildItem 'C:\Program Files\Microsoft Visual Studio\*\*\VC\Tools\Llvm\x64\bin\clang.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1
  if ($vs) { $clang = $vs.FullName }
}
if (-not $clang) { throw 'clang not found' }
$bin = Split-Path $clang

$tmp = New-Item -ItemType Directory -Force (Join-Path $env:TEMP 'stbtruetype-build')
New-Item -ItemType Directory -Force (Join-Path $libs 'win-x64') | Out-Null
$src = Join-Path $here 'stb_truetype.c'

& $clang --target=x86_64-pc-windows-msvc -O2 -c $src -o "$tmp\win.o" -D_CRT_SECURE_NO_WARNINGS
if ($LASTEXITCODE -ne 0) { throw 'clang failed (win-x64)' }
& "$bin\llvm-lib.exe" "/out:$(Join-Path $libs 'win-x64\stbtruetype.lib')" "$tmp\win.o"
if ($LASTEXITCODE -ne 0) { throw 'llvm-lib failed' }

# linux-x64 with no linux sysroot: STBTT_NO_LIBC_HEADERS (stb_truetype.c) keeps every C library header out
New-Item -ItemType Directory -Force (Join-Path $libs 'linux-x64') | Out-Null
& $clang --target=x86_64-unknown-linux-gnu -O2 -fPIC -ffreestanding -DSTBTT_NO_LIBC_HEADERS -c $src -o "$tmp\linux.o"
if ($LASTEXITCODE -ne 0) { throw 'clang failed (linux-x64)' }
& "$bin\llvm-ar.exe" rcs (Join-Path $libs 'linux-x64\libstbtruetype.a') "$tmp\linux.o"
if ($LASTEXITCODE -ne 0) { throw 'llvm-ar failed' }

Write-Host "built $(Join-Path $libs 'win-x64\stbtruetype.lib') and linux-x64\libstbtruetype.a"
