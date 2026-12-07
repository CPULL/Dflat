# DFlat for Visual Studio Code

DFlat language support for Visual Studio Code.

This extension provides a complete development experience for DFlat, including syntax highlighting, code completion, IntelliSense documentation, compiler diagnostics, and interactive debugging.

Supported platforms: Windows x64 and Linux x64.

## Features

- Syntax highlighting
- Code completion
- IntelliSense documentation for documented symbols
- Hover information
- Go to definition
- Document outline
- Errors as you type (syntax errors for now)
- Interactive debugging: press F5 on a .df file to build it with `--debug` and debug it
- Breakpoints
- Variable inspection
- Object inspection
- Watch expressions

## Screenshots

### IntelliSense and Documentation

![IntelliSense](images/intellisense.png)

Code completion and inline documentation for DFlat symbols.

### Interactive Debugging

![Debugger](images/debugger.png)

Debug DFlat applications with breakpoints, watches, variable inspection, object inspection, and execution control directly from Visual Studio Code.

## Prerequisites

The language server is included in the extension: highlighting, completion, hover, go to definition and errors as you type work right after installing it.

To build and debug DFlat programs, also install:

- The DFlat compiler
- Clang
- The CodeLLDB extension (vadimcn.vscode-lldb), for debugging: it is installed automatically with this extension

## Installing DFlat

The DFlat language, compiler, documentation, and source code are available on GitHub.

Prebuilt compiler packages are available for Windows and Linux.

## Installing Clang

DFlat currently uses Clang as its backend compiler. Ensure Clang is installed and available from the command line.

- Windows: the LLVM installer from https://llvm.org, or `winget install LLVM.LLVM`
- Ubuntu: `sudo apt install clang`

## Configuring the Extension

After installing the compiler, open the Settings, search for `dflat`, and set **Dflat: Compiler Path** (`dflat.compilerPath`) to the DFlat executable.

Examples:

Windows:

    C:\DFlat\dfcompiler.exe

Linux:

    /home/user/dflat/dfcompiler

You may need to reload Visual Studio Code after changing the configuration.

## Getting Started

1. Install the DFlat compiler.
2. Install Clang.
3. Install this extension (CodeLLDB comes with it).
4. Configure the path to the DFlat compiler.
5. Open a .df source file.

The extension will automatically provide syntax highlighting, code completion, IntelliSense, diagnostics, and debugging support.

## Resources

- GitHub Repository: https://github.com/CPULL/Dflat
- Compiler Releases: https://github.com/CPULL/Dflat/releases
- Documentation: https://github.com/CPULL/Dflat/tree/main/Specs

## Issues and Feedback

Bug reports, suggestions, and feature requests are welcome through the GitHub repository.
