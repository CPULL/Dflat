# Runs the tests of this folder with the compiler and compares the result with the saved expected one.
#
#   .\run-tests.ps1                  run all the tests, show the ones that differ
#   .\run-tests.ps1 -Build           build the compiler first
#   .\run-tests.ps1 -Only a,b        run only these tests (names without .df)
#   .\run-tests.ps1 -Update          save what the tests give now as the expected result (check the diff in git before you trust it)
#   .\run-tests.ps1 -Verbose         accepted for old scripts: the first differing lines of a failed test are always printed
#   .\run-tests.ps1 -Jobs 2          how many compilers run at the same time (default 12); the tests that use files or processes
#                                    (Root.IO, ExecProcess) run one at a time, in a lane of their own beside the others
#
# Two kinds of test:
#  * tests\*.df are programs. The expected output is expected\<name>.txt: everything the program printed after the line "---- run ----"
#    of the compiler (so it ends with the exit code line). They are compiled and run with no input (an empty standard input).
#    A first line "// options: --release" (any compiler options) compiles that program with them.
#  * tests\errors\*.df are programs that must NOT compile. The expected result is errors\expected\<name>.txt: the error lines of the
#    compiler ("name.df(line): error: message", with no folder). A program that compiles is a failure.
#  * tests\projects\<name>\ are programs of several files (spec 16), each folder with its .dsprj: the expected output is
#    projects\expected\<name>.txt, as for the programs.
#  * tests\libraries\<name>\ are libraries (lib.df, spec 15.8): each is built to its binary and its interface; the expected result is
#    libraries\expected\<name>.dflib, the interface with its compiler line masked (the build must also report the binary).
#  * tests\projects\errors\<name>\ are projects that must NOT compile: projects\errors\expected\<name>.txt holds the error lines,
#    with the paths relative to the folder of the project and / as the separator.
# A test is "new" when it has no expected file yet: it is run and reported, and saved only with -Update.
# Exit code of this script: 0 when everything matches, 1 otherwise, 2 when the compiler is missing.

param(
  [switch]$Update,
  [switch]$Build,
  [switch]$Verbose,
  [string[]]$Only = @(),
  [int]$TimeoutSeconds = 180,
  [int]$Jobs = 12
)

$ErrorActionPreference = 'Stop'
$testsFolder = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Split-Path -Parent $testsFolder
$onWindows = [System.IO.Path]::DirectorySeparatorChar -eq '\'   # Windows PowerShell 5.1 has no $IsWindows
$compiler = Join-Path $project $(if ($onWindows) { 'bin/Debug/net10.0/dfcompiler.exe' } else { 'bin/Debug/net10.0/dfcompiler' })

if ($Build) {
  & dotnet build $project -nologo -v q
  if ($LASTEXITCODE -ne 0) { Write-Host 'build failed' -ForegroundColor Red; exit 2 }
}
if (-not (Test-Path $compiler)) {
  Write-Host "compiler not found: $compiler (run with -Build)" -ForegroundColor Red
  exit 2
}

# clang, found once here: without it on PATH every compiler searched the Visual Studio folder (about 0.7 s each, and the searches
# slowed each other down when many ran together); the compilers get it through DFLAT_CC (a --cc option or a project's cc still win)
$clang = $env:DFLAT_CC
if (-not $clang) {
  $onPath = Get-Command $(if ($onWindows) { 'clang.exe' } else { 'clang' }) -ErrorAction SilentlyContinue
  if ($onPath) { $clang = $onPath.Source }
}
if (-not $clang -and $onWindows) {
  foreach ($root in @($env:ProgramFiles, ${env:ProgramFiles(x86)})) {
    if (-not $root) { continue }
    $vs = Join-Path $root 'Microsoft Visual Studio'
    if (Test-Path $vs) {
      $found = Get-ChildItem $vs -Recurse -Filter clang.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match 'Llvm\\x64\\bin' } | Sort-Object FullName -Descending | Select-Object -First 1
      if ($found) { $clang = $found.FullName; break }
    }
    $llvm = Join-Path $root 'LLVM\bin\clang.exe'
    if (Test-Path $llvm) { $clang = $llvm; break }
  }
}

# the empty standard input of the programs: with no BOM, which .NET writes from the input encoding when it closes the pipe
# (ConsoleStream, stdlib 6.8.6, reads every byte)
[Console]::InputEncoding = New-Object System.Text.UTF8Encoding($false)

# starts the compiler on a file; its output is read while it runs
function Start-Compiler([string]$file, [string]$option) {
  $info = New-Object System.Diagnostics.ProcessStartInfo
  $info.FileName = $compiler
  if ($clang) { $info.EnvironmentVariables['DFLAT_CC'] = $clang }
  $info.Arguments = if ($file) { '"' + $file + '" ' + $option } else { $option }   # no file: a batch, the files are in the option
  $info.UseShellExecute = $false
  $info.RedirectStandardInput = $true
  $info.RedirectStandardOutput = $true
  $info.RedirectStandardError = $true
  $info.StandardOutputEncoding = [System.Text.Encoding]::UTF8
  $info.StandardErrorEncoding = [System.Text.Encoding]::UTF8
  $info.CreateNoWindow = $true
  $process = [System.Diagnostics.Process]::Start($info)
  $process.StandardInput.Close()
  return @{
    Process = $process
    OutTask = $process.StandardOutput.ReadToEndAsync()
    ErrTask = $process.StandardError.ReadToEndAsync()
    Started = [DateTime]::Now
  }
}

# the standard output and error of a finished compiler, or $null after a timeout (the process is killed)
function Get-CompilerResult($running) {
  if ($running.TimedOut) { return $null }
  return @{ Out = $running.OutTask.Result; Err = $running.ErrTask.Result }
}

# runs the compilers of the tests, at most $limit at the same time; the $serial tests run one at a time beside them (in their own
# lane, so they never overlap each other); each test gets its finished run in .Run
function Invoke-Pool($tests, [int]$limit, $serial) {
  $queue = New-Object System.Collections.Queue
  foreach ($test in $tests) { $queue.Enqueue($test) }
  $serialQueue = New-Object System.Collections.Queue
  foreach ($test in $serial) { $serialQueue.Enqueue($test) }
  $active = New-Object System.Collections.ArrayList
  $serialActive = $null
  while ($queue.Count -gt 0 -or $serialQueue.Count -gt 0 -or $active.Count -gt 0) {
    if ($null -eq $serialActive -and $serialQueue.Count -gt 0) {
      $serialActive = $serialQueue.Dequeue()
      $serialActive.Running = Start-Compiler $serialActive.Path $serialActive.Option
      [void]$active.Add($serialActive)
    }
    $parallelCount = $active.Count - $(if ($null -ne $serialActive) { 1 } else { 0 })
    while ($queue.Count -gt 0 -and $parallelCount -lt $limit) {
      $test = $queue.Dequeue()
      $test.Running = Start-Compiler $test.Path $test.Option
      [void]$active.Add($test)
      $parallelCount++
    }
    $finished = @()
    foreach ($test in $active) {
      $running = $test.Running
      if ($running.Process.HasExited) {
        $finished += $test
      } elseif (([DateTime]::Now - $running.Started).TotalSeconds -gt $TimeoutSeconds) {
        try { $running.Process.Kill() } catch { }
        $running.TimedOut = $true
        $finished += $test
      }
    }
    if ($finished.Count -eq 0) { Start-Sleep -Milliseconds 10; continue }
    foreach ($test in $finished) {
      if (-not $test.Running.TimedOut) { $test.Running.Process.WaitForExit() }   # the output has been read to the end
      $test.Run = Get-CompilerResult $test.Running
      [void]$active.Remove($test)
      if ($test -eq $serialActive) { $serialActive = $null }
    }
  }
}

# a program: what it printed
function Read-Program($run) {
  if ($null -eq $run) { return @{ Ok = $false; Text = "TIMEOUT after $TimeoutSeconds seconds" } }
  $text = $run.Out
  $marker = $text.IndexOf('---- run ----')
  if ($marker -lt 0) {
    $all = $text + "`n" + $run.Err
    $errors = ($all -split "`r?`n" | Where-Object { $_ -match 'error' } | Select-Object -First 5) -join "`n"
    return @{ Ok = $false; Text = "COMPILE ERROR`n$errors" }
  }
  # the lines of the standard output after the marker (the warnings of the compilers are not part of it)
  $printed = $text.Substring($marker + '---- run ----'.Length)
  return @{ Ok = $true; Text = ($printed -replace "`r`n", "`n").Trim("`n") }
}

# a program that must not compile: the error lines, without the folder of the file
function Read-ErrorProgram($run) {
  if ($null -eq $run) { return @{ Ok = $false; Text = "TIMEOUT after $TimeoutSeconds seconds" } }
  $all = $run.Out + "`n" + $run.Err
  $lines = @()
  foreach ($line in ($all -split "`r?`n")) {
    if ($line -match '([^\\/]+\.df\(\d+(?:,\d+)?\): error: .*)$') { $lines += $Matches[1] }
    elseif ($line -match '^(Only the first \d+ errors are shown)') { $lines += $Matches[1] }   # after the errors of the parser (Parser.MaxErrors)
  }
  if ($lines.Count -eq 0) { return @{ Ok = $false; Text = 'NO ERROR (the program compiled)' } }
  return @{ Ok = $true; Text = ($lines -join "`n") }
}

# a project that must not compile: the error lines, with the paths relative to its folder
function Read-ErrorProject($run, [string]$folder) {
  if ($null -eq $run) { return @{ Ok = $false; Text = "TIMEOUT after $TimeoutSeconds seconds" } }
  $all = $run.Out + "`n" + $run.Err
  $lines = @()
  foreach ($line in ($all -split "`r?`n")) {
    # the compiler versions (the one of a library interface, the one of the compiler) are masked: they change with every build
    if ($line -match 'error: ') { $lines += (($line.Replace($folder + [System.IO.Path]::DirectorySeparatorChar, '').Replace($folder, '').Replace('\', '/')).Trim() -replace '\d+\.\d+\.\d+alpha', '<version>') }
  }
  if ($lines.Count -eq 0) { return @{ Ok = $false; Text = 'NO ERROR (the project compiled)' } }
  return @{ Ok = $true; Text = ($lines -join "`n") }
}

# a library: its interface (.dflib or .dfpack), the compiler version masked, when the build wrote it and the binary
function Read-Library($run) {
  if ($null -eq $run) { return @{ Ok = $false; Text = "TIMEOUT after $TimeoutSeconds seconds" } }
  $all = $run.Out + "`n" + $run.Err
  $interface = if ($all -match 'Interface: (.+\.(dflib|dfpack))') { $Matches[1].Trim() } else { $null }
  $binary = if ($all -match 'Library: (.+)') { $Matches[1].Trim() } else { $null }
  $packed = $null -ne $interface -and $interface.EndsWith('.dfpack')   # a .dfpack holds its binaries: no Library: line
  if ($null -eq $interface -or -not (Test-Path $interface) -or (-not $packed -and ($null -eq $binary -or -not (Test-Path $binary)))) {
    $errors = ($all -split "`r?`n" | Where-Object { $_ -match 'error' } | Select-Object -First 5) -join "`n"
    return @{ Ok = $false; Text = "BUILD FAILED`n$errors" }
  }
  $text = if ($packed) { Read-Dfc $interface } else { [System.IO.File]::ReadAllText($interface, [System.Text.Encoding]::UTF8) }
  $text = ($text -replace "`r`n", "`n").Trim("`n")
  return @{ Ok = $true; Text = ($text -replace '(?m)^ compiler: .*$', ' compiler: <version>') }
}

# a .dfpack (spec 15.8) as text: its header and its interface, the sizes masked (they change with the compiler), the binaries left out
function Read-Dfc([string]$path) {
  $bytes = [System.IO.File]::ReadAllBytes($path)
  $at = 0
  $lines = New-Object System.Collections.ArrayList
  $next = {
    $end = [Array]::IndexOf($bytes, [byte]10, $script:dfcAt)
    $line = [System.Text.Encoding]::UTF8.GetString($bytes, $script:dfcAt, $end - $script:dfcAt)
    $script:dfcAt = $end + 1
    $line
  }
  $script:dfcAt = 0
  [void]$lines.Add((& $next))
  $size = [int]((& $next) -split ' ')[1]
  [void]$lines.Add('interface <n>')
  [void]$lines.Add([System.Text.Encoding]::UTF8.GetString($bytes, $script:dfcAt, $size).TrimEnd("`n"))
  $script:dfcAt += $size
  $targets = & $next
  [void]$lines.Add($targets)
  for ($i = 0; $i -lt [int]($targets -split ' ')[1]; $i++) { [void]$lines.Add(((& $next) -replace ' \d+ [0-9a-f]{64}$', ' <n> <sha-256>')) }
  return ($lines -join "`n")
}

$passed = 0; $failed = @(); $new = @(); $saved = 0

function Test-One([string]$name, [hashtable]$result, [string]$expectedFile) {
  if ($Update) {
    if (-not $result.Ok) {
      Write-Host ("SKIP  {0}: {1}" -f $name, ($result.Text -split "`n")[0]) -ForegroundColor Yellow
      $script:failed += $name
      return
    }
    New-Item -ItemType Directory -Force (Split-Path -Parent $expectedFile) | Out-Null
    [System.IO.File]::WriteAllText($expectedFile, $result.Text + "`n", (New-Object System.Text.UTF8Encoding($false)))
    $script:saved++
    Write-Host ("SAVED {0}" -f $name) -ForegroundColor DarkGray
    return
  }
  if (-not (Test-Path $expectedFile)) {
    $script:new += $name
    Write-Host ("NEW   {0}  (no expected file: run with -Update after checking the result)" -f $name) -ForegroundColor Yellow
    return
  }
  $expected = ([System.IO.File]::ReadAllText($expectedFile, [System.Text.Encoding]::UTF8) -replace "`r`n", "`n").Trim("`n")
  if ($result.Ok -and $result.Text -ceq $expected) {
    $script:passed++
    Write-Host ("pass  {0}" -f $name) -ForegroundColor DarkGreen
    return
  }
  $script:failed += $name
  Write-Host ("FAIL  {0}" -f $name) -ForegroundColor Red
  # always: the log of the automatic build must say which line differs
  if ($true) {
    $got = $result.Text -split "`n"
    $want = $expected -split "`n"
    $shown = 0
    for ($i = 0; $i -lt [Math]::Max($got.Count, $want.Count) -and $shown -lt 4; $i++) {
      $g = if ($i -lt $got.Count) { $got[$i] } else { '<missing>' }
      $w = if ($i -lt $want.Count) { $want[$i] } else { '<missing>' }
      if ($g -cne $w) {
        Write-Host ("      line {0}: expected [{1}]" -f ($i + 1), $w)
        Write-Host ("      line {0}: got      [{1}]" -f ($i + 1), $g)
        $shown++
      }
    }
  }
}

$programs = Get-ChildItem $testsFolder -Filter '*.df' | Sort-Object Name
$errorPrograms = @()
if (Test-Path (Join-Path $testsFolder 'errors')) {
  $errorPrograms = Get-ChildItem (Join-Path $testsFolder 'errors') -Filter '*.df' | Sort-Object Name
}
$librariesFolder = Join-Path $testsFolder 'libraries'
$libraries = @()
if (Test-Path $librariesFolder) {
  $libraries = Get-ChildItem $librariesFolder -Directory | Where-Object { $_.Name -ne 'expected' } | Sort-Object Name
}
$projectsFolder = Join-Path $testsFolder 'projects'
$projects = @()
$errorProjects = @()
if (Test-Path $projectsFolder) {
  $projects = Get-ChildItem $projectsFolder -Directory | Where-Object { $_.Name -notin @('errors', 'expected') } | Sort-Object Name
  if (Test-Path (Join-Path $projectsFolder 'errors')) {
    $errorProjects = Get-ChildItem (Join-Path $projectsFolder 'errors') -Directory | Where-Object { $_.Name -ne 'expected' } | Sort-Object Name
  }
}
if ($Only.Count -gt 0) {
  $programs = $programs | Where-Object { $Only -contains $_.BaseName }
  $errorPrograms = $errorPrograms | Where-Object { $Only -contains $_.BaseName }
  $projects = $projects | Where-Object { $Only -contains $_.Name }
  $libraries = $libraries | Where-Object { $Only -contains $_.Name }
  $errorProjects = $errorProjects | Where-Object { $Only -contains $_.Name }
}

# every test: its name, what the compiler runs on, how its output is read and where its expected result is
$all = New-Object System.Collections.ArrayList
foreach ($test in $programs) {
  # a first line "// options: --release" adds compiler options to this test
  $firstLine = Get-Content -LiteralPath $test.FullName -TotalCount 1
  $extra = if ($firstLine -match '^//\s*options:\s*(.+)$') { ' ' + $Matches[1].Trim() } else { '' }
  [void]$all.Add(@{ Name = $test.BaseName; Path = $test.FullName; Option = $extra.Trim() + ' --run'; Kind = 'program'
    Expected = (Join-Path $testsFolder ('expected/' + $test.BaseName + '.txt')) })
}
foreach ($test in $errorPrograms) {
  [void]$all.Add(@{ Name = 'errors/' + $test.BaseName; Path = $test.FullName; Option = '--emit-c'; Kind = 'error'
    Expected = (Join-Path $testsFolder ('errors/expected/' + $test.BaseName + '.txt')) })
}
foreach ($test in $projects) {
  [void]$all.Add(@{ Name = 'projects/' + $test.Name; Path = $test.FullName; Option = '--run'; Kind = 'program'
    Expected = (Join-Path $projectsFolder ('expected/' + $test.Name + '.txt')) })
}
foreach ($test in $libraries) {
  # a library built with embed-binaries gives a .dfpack: its expected text is <name>.dfpack.txt
  $packedLibrary = @(Get-ChildItem $test.FullName -Filter '*.dsprj' | Where-Object { (Get-Content $_.FullName) -match '^\s*embed-binaries\s*=\s*true' }).Count -gt 0
  [void]$all.Add(@{ Name = 'libraries/' + $test.Name; Path = $test.FullName; Option = ''; Kind = 'library'
    Expected = (Join-Path $librariesFolder ('expected/' + $test.Name + $(if ($packedLibrary) { '.dfpack.txt' } else { '.dflib' }))) })
}
foreach ($test in $errorProjects) {
  [void]$all.Add(@{ Name = 'projects/errors/' + $test.Name; Path = $test.FullName; Option = '--emit-c'; Kind = 'errorProject'
    Expected = (Join-Path $projectsFolder ('errors/expected/' + $test.Name + '.txt')) })
}

# the libraries of the libdirs folders of the projects (spec 15.8, 22): a program links a compiled library, so every included folder with a lib.df is built
# first, before any project runs; a library that does not build is a failed test (the projects that include it fail too)
$prebuilt = New-Object System.Collections.ArrayList
$seenLibraries = @{}
foreach ($test in @($projects) + @($errorProjects)) {
  foreach ($projectFile in Get-ChildItem $test.FullName -Filter '*.dsprj') {
    foreach ($line in Get-Content $projectFile.FullName) {
      if ($line -notmatch '^\s*libdirs\s*=\s*(.+?)\s*$') { continue }
      $folder = [System.IO.Path]::GetFullPath((Join-Path $test.FullName $Matches[1]))
      if ($seenLibraries.ContainsKey($folder) -or -not (Test-Path (Join-Path $folder 'lib.df'))) { continue }
      $seenLibraries[$folder] = $true
      # a library without its own .dsprj (the fallback name of spec 16) is built from its lib.df
      $target = if (Get-ChildItem $folder -Filter '*.dsprj') { $folder } else { Join-Path $folder 'lib.df' }
      [void]$prebuilt.Add(@{ Name = 'prebuilt ' + $folder.Substring($projectsFolder.Length + 1).Replace('\', '/'); Path = $target; Option = ''; Kind = 'library' })
    }
  }
}
# a library test with extra-targets.txt (one target per line) is first built for those targets: its own build then adds its target to
# the same .dflib / .dfpack (spec 15.8)
foreach ($test in $libraries) {
  $extra = Join-Path $test.FullName 'extra-targets.txt'
  if (-not (Test-Path $extra)) { continue }
  foreach ($targetName in (Get-Content $extra | Where-Object { $_.Trim() -ne '' })) {
    [void]$prebuilt.Add(@{ Name = 'prebuilt libraries/' + $test.Name + ' for ' + $targetName.Trim(); Path = $test.FullName; Option = '--target ' + $targetName.Trim(); Kind = 'library' })
  }
}
if ($prebuilt.Count -gt 0) {
  Invoke-Pool $prebuilt ([Math]::Max(1, $Jobs)) @()
  foreach ($library in $prebuilt) {
    $built = Read-Library $library.Run
    if (-not $built.Ok) {
      $failed += $library.Name
      Write-Host ("FAIL  {0}: {1}" -f $library.Name, ($built.Text -replace "`n", ' | ')) -ForegroundColor Red
    }
  }
}

# a program that uses files or processes may clash with another one that runs at the same time: those run one at a time
function Test-Serial($test) {
  if ($test.Kind -ne 'program') { return $false }
  $sources = if (Test-Path $test.Path -PathType Container) { Get-ChildItem $test.Path -Filter '*.df' -Recurse } else { Get-Item $test.Path }
  foreach ($source in $sources) {
    if ((Get-Content -Raw $source.FullName) -match 'Root\.IO|ExecProcess') { return $true }
  }
  return $false
}
# the programs and projects that must not compile never reach clang: their time is the start of the compiler. They go in batches, one
# compiler for many of them (--check-each), so .NET starts once per batch; the output of each is split back to its test below
$checks = @($all | Where-Object { $_.Kind -in @('error', 'errorProject') })
$batches = @()
if ($checks.Count -gt 0) {
  $size = [Math]::Min(60, [Math]::Max(1, [Math]::Ceiling($checks.Count / [Math]::Max(1, $Jobs))))
  for ($start = 0; $start -lt $checks.Count; $start += $size) {
    $members = @($checks[$start..([Math]::Min($start + $size, $checks.Count) - 1)])
    $option = '--check-each ' + (($members | ForEach-Object { '"' + $_.Path + '"' }) -join ' ')
    $batches += @{ Name = 'batch'; Path = ''; Option = $option; Kind = 'batch'; Members = $members }
  }
}
$parallel = @($all | Where-Object { $_.Kind -notin @('error', 'errorProject') -and -not (Test-Serial $_) }) + $batches
$serial = @($all | Where-Object { Test-Serial $_ })
Invoke-Pool $parallel ([Math]::Max(1, $Jobs)) $serial
foreach ($batch in $batches) {
  foreach ($member in $batch.Members) { $member.Run = $null }   # a batch that timed out: its tests report the timeout
  if ($null -eq $batch.Run) { continue }
  $current = $null
  $text = New-Object System.Text.StringBuilder
  foreach ($line in ($batch.Run.Out -split "`r?`n")) {
    if ($line.StartsWith('==== exit ')) {
      if ($current) { $current.Run = @{ Out = $text.ToString(); Err = '' } }
      $current = $null
      continue
    }
    if ($line.StartsWith('==== ')) {
      $path = $line.Substring(5)
      $current = $batch.Members | Where-Object { $_.Path -eq $path } | Select-Object -First 1
      [void]$text.Clear()
      continue
    }
    if ($current) { [void]$text.AppendLine($line) }
  }
}

# a multitasking program gives its threads some time: on a busy or small machine that can be too little. One that does not match runs again,
# alone, up to two times; a test that needed it says so
function Test-Tasks($test) {
  if ($test.Kind -ne 'program') { return $false }
  $sources = if (Test-Path $test.Path -PathType Container) { Get-ChildItem $test.Path -Filter '*.df' -Recurse } else { Get-Item $test.Path }
  foreach ($source in $sources) {
    if ((Get-Content -Raw $source.FullName) -match 'import Root\.Tasks') { return $true }
  }
  return $false
}
$again = @()
if (-not $Update) {
  foreach ($test in $all) {
    if ($test.Kind -ne 'program' -or -not (Test-Path $test.Expected)) { continue }
    $wanted = ([System.IO.File]::ReadAllText($test.Expected, [System.Text.Encoding]::UTF8) -replace "`r`n", "`n").Trim("`n")
    for ($try = 2; $try -le 3; $try++) {
      $result = Read-Program $test.Run
      if (($result.Ok -and $result.Text -ceq $wanted) -or -not (Test-Tasks $test)) { break }
      Invoke-Pool @($test) 1 @()
      $result = Read-Program $test.Run
      if ($result.Ok -and $result.Text -ceq $wanted) { $again += "$($test.Name) (run $try)" }
    }
  }
}

foreach ($test in $all) {
  $result = switch ($test.Kind) {
    'program' { Read-Program $test.Run }
    'error' { Read-ErrorProgram $test.Run }
    'errorProject' { Read-ErrorProject $test.Run $test.Path }
    'library' { Read-Library $test.Run }
  }
  Test-One $test.Name $result $test.Expected
}

Write-Host ''
if ($Update) {
  Write-Host ("saved {0} expected results, skipped {1}" -f $saved, $failed.Count)
  exit 0
}
Write-Host ("{0} passed, {1} failed, {2} new" -f $passed, $failed.Count, $new.Count)
if ($again.Count -gt 0) { Write-Host ('passed only when run again, alone: ' + ($again -join ', ')) -ForegroundColor Yellow }
if ($failed.Count -gt 0) { Write-Host ('failed: ' + ($failed -join ', ')) -ForegroundColor Red }
if ($failed.Count -gt 0 -or $new.Count -gt 0) { exit 1 }
exit 0
