# Compares the output of the Dflat compiler (nativecompiler) with the one of the C# compiler (dfcompiler) on every .df file of
# dfcompiler/tests, after the preprocessor (the files with ##if, ##define ... included): the tokens, or with -Ast the syntax trees.
# The error messages of the files that fail are compared too.
#   .\compare.ps1                 the tokens of all the files, a summary and the first differences
#   .\compare.ps1 -Ast            the syntax trees
#   .\compare.ps1 -Ast -Show 10   print up to 10 differences
param([switch]$Ast, [int]$Show = 5)
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$exe = if ([System.IO.Path]::DirectorySeparatorChar -eq '\') { '.exe' } else { '' }
$csharp = Join-Path $here "../dfcompiler/bin/Debug/net10.0/dfcompiler$exe"
$native = Join-Path $here "build.win-x64/nativecompiler$exe"
if (-not (Test-Path $native)) { $native = Join-Path $here "build.linux-x64/nativecompiler$exe" }
$tests = Join-Path $here '../dfcompiler/tests'
$mode = if ($Ast) { '--ast' } else { '--tokens' }

function Invoke-Tool([string]$tool, [string[]]$arguments) {
  $info = New-Object System.Diagnostics.ProcessStartInfo $tool
  $info.Arguments = ($arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
  $info.RedirectStandardOutput = $true
  $info.RedirectStandardError = $true
  $info.UseShellExecute = $false
  $p = [System.Diagnostics.Process]::Start($info)
  $out = $p.StandardOutput.ReadToEndAsync()
  $err = $p.StandardError.ReadToEnd()
  $p.WaitForExit()
  return "$($out.Result)$err---- exit $($p.ExitCode)"
}

$files = Get-ChildItem $tests -Recurse -Filter *.df | Where-Object { $_.FullName -notmatch '[\\/](\.compilation|build\.[^\\/]+)[\\/]' }
$same = 0; $different = @()
foreach ($file in $files) {
  $a = Invoke-Tool $csharp @($mode, $file.FullName)
  $b = Invoke-Tool $native @($mode, $file.FullName)
  if ($a -ceq $b) { $same++ } else { $different += , @($file.FullName, $a, $b) }
}
"$mode`: same $same, different $($different.Count)"
foreach ($d in ($different | Select-Object -First $Show)) {
  ''
  "DIFFERENT $($d[0])"
  $la = $d[1] -split "`n"; $lb = $d[2] -split "`n"
  for ($i = 0; $i -lt [Math]::Max($la.Count, $lb.Count); $i++) {
    if ($la[$i] -cne $lb[$i]) {
      "  line $($i + 1)"
      "    C#:    $($la[$i])"
      "    Dflat: $($lb[$i])"
      break
    }
  }
}
