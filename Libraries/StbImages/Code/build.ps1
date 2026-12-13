# Builds the stbimages library in this folder: first the C shim (..\Native\build.ps1), then stbimages.dflib and <target>\stbimages.lib, which
# stay next to lib.df, where the compiler looks for them (spec 15.8). stbcodec.dfbind in ..\Native is built by the compiler when it is
# missing or older (spec 22). A program finds the library through its libdirs (the folder above, or this one).
param([string]$Compiler = (Join-Path $PSScriptRoot '..\..\..\Compiler\dfcompiler\bin\Debug\net10.0\dfcompiler.exe'))
& (Join-Path $PSScriptRoot '..\Native\build.ps1')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $Compiler $PSScriptRoot
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Library files in $PSScriptRoot"
