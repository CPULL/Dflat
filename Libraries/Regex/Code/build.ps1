# Builds the Regex library in this folder: regex.dflib and <target>\regex.lib stay next to lib.df, where the compiler looks for them
# (spec 15.8). A program finds the library through its libdirs (the folder above, or this one); the compiler also rebuilds it when it is
# missing or older than lib.df or regex.dsprj.
param([string]$Compiler = (Join-Path $PSScriptRoot '..\..\..\Compiler\dfcompiler\bin\Debug\net10.0\dfcompiler.exe'))
& $Compiler $PSScriptRoot
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Library files in $PSScriptRoot"
