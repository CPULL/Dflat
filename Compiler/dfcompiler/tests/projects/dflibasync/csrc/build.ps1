# Builds the static libraries of dfasync.c for the tests (run from this folder): libs/win-x64/dfasync.lib and, when clang has the Linux
# headers (a sysroot), libs/linux-x64/libdfasync.a. dflat.h comes with the compiler (spec 22.9)
$bin = 'C:\Program Files\Microsoft Visual Studio\18\Community\VC\Tools\Llvm\x64\bin'
$include = Join-Path $PSScriptRoot '..\..\..\..\include'
$tmp = New-Item -ItemType Directory -Force (Join-Path $env:TEMP 'dfasync-build')
& "$bin\clang.exe" --target=x86_64-pc-windows-msvc -O2 -I $include -c dfasync.c -o "$tmp\win.o"
& "$bin\llvm-lib.exe" "/out:..\libs\win-x64\dfasync.lib" "$tmp\win.o"
& "$bin\clang.exe" --target=x86_64-unknown-linux-gnu -O2 -fPIC -I $include -c dfasync.c -o "$tmp\linux.o" 2>$null
if ($LASTEXITCODE -eq 0) {
  & "$bin\llvm-ar.exe" rcs "..\libs\linux-x64\libdfasync.a" "$tmp\linux.o"
} else {
  Write-Host 'linux-x64 skipped: clang has no Linux headers here'
}
