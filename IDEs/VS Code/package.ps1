# Makes the .vsix packages of the DFlat extension, one for each target, in packages/.
# Each package holds the language server of its target in server/:
#   win32-x64: Compiler/nativeCompiler/build.win-x64/nativecompiler.exe
#   linux-x64: Compiler/nativeCompiler/build.linux-x64/nativecompiler (build it in WSL or on Linux)
# Needs vsce: npm install -g @vscode/vsce
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$builds = Join-Path $here '..\..\Compiler\nativeCompiler'
$targets = @(
  @{ Target = 'win32-x64'; Binary = 'build.win-x64\nativecompiler.exe' },
  @{ Target = 'linux-x64'; Binary = 'build.linux-x64\nativecompiler' }
)
$server = Join-Path $here 'server'
$output = Join-Path $here 'packages'
New-Item -ItemType Directory -Force $output | Out-Null
$version = (Get-Content (Join-Path $here 'package.json') -Raw | ConvertFrom-Json).version
Push-Location $here
try {
  foreach ($t in $targets) {
    $binary = Join-Path $builds $t.Binary
    if (-not (Test-Path $binary)) {
      throw "missing language server for $($t.Target): $binary"
    }
    if (Test-Path $server) { Remove-Item -Recurse -Force $server }
    New-Item -ItemType Directory $server | Out-Null
    Copy-Item $binary $server
    $vsix = Join-Path $output "dflat-language-support-$($t.Target)-$version.vsix"
    $ErrorActionPreference = 'Continue'   # vsce writes its warnings on the error output
    # the README images: vsce links them from the repository root, the extension is in IDEs/VS Code
    vsce package --target $t.Target --out $vsix --baseImagesUrl 'https://github.com/CPULL/Dflat/raw/HEAD/IDEs/VS%20Code'
    $ErrorActionPreference = 'Stop'
    if ($LASTEXITCODE -ne 0) { throw "vsce failed for $($t.Target)" }
  }
} finally {
  if (Test-Path $server) { Remove-Item -Recurse -Force $server }
  Pop-Location
}
