// The Dflat extension: the debug type "dflat" (spec 19.4). The debugging itself is done by CodeLLDB (vadimcn.vscode-lldb), with the
// Dflat debug adapter in between (dflatDebug.js). The language server (nativecompiler --lsp, written in Dflat) gives the errors as you type.
'use strict';

const vscode = require('vscode');
const fs = require('fs');
const path = require('path');
const { DflatDebugSession } = require('./dflatDebug');
const { LanguageClient } = require('vscode-languageclient/node');

const CODELLDB = 'vadimcn.vscode-lldb';

let client = null;

function activate(context) {
  context.subscriptions.push(
    vscode.debug.registerDebugConfigurationProvider('dflat', new DflatConfigurationProvider()),
    vscode.debug.registerDebugAdapterDescriptorFactory('dflat', new DflatAdapterFactory()));
  startLanguageServer();
}

function deactivate() {
  return client ? client.stop() : undefined;
}

// the language server: the setting dflat.languageServerPath, then the nativecompiler of a Dflat repository in the workspace
// (Compiler/nativeCompiler/build.<os>-<cpu>), then nativecompiler on the PATH; it runs with --lsp on its standard input and output
function findLanguageServer() {
  const setting = vscode.workspace.getConfiguration('dflat').get('languageServerPath');
  if (setting) {
    return setting;
  }
  const exe = process.platform === 'win32' ? 'nativecompiler.exe' : 'nativecompiler';
  const os = process.platform === 'win32' ? 'win' : process.platform === 'darwin' ? 'osx' : 'linux';
  for (const workspace of vscode.workspace.workspaceFolders ?? []) {
    const candidate = path.join(workspace.uri.fsPath, 'Compiler', 'nativeCompiler', `build.${os}-${process.arch}`, exe);
    if (fs.existsSync(candidate)) {
      return candidate;
    }
  }
  return 'nativecompiler';
}

function startLanguageServer() {
  if (!vscode.workspace.getConfiguration('dflat').get('languageServer', true)) {
    return;
  }
  const command = findLanguageServer();
  client = new LanguageClient('dflat', 'Dflat language server', { command, args: ['--lsp'] }, {
    documentSelector: [{ scheme: 'file', language: 'dflat' }, { scheme: 'untitled', language: 'dflat' }]
  });
  client.start().catch(error => {
    vscode.window.showWarningMessage(`The Dflat language server (${command}) does not start: ${error.message}. Set dflat.languageServerPath, or dflat.languageServer to false.`);
    client = null;
  });
}

// the compiler: the launch configuration, then the setting dflat.compilerPath, then the compiler of a Dflat repository in the
// workspace (Compiler/dfcompiler/bin/Debug/net10.0), then dfcompiler on the PATH
function findCompiler(config, folder) {
  if (config.compiler) {
    return config.compiler;
  }
  const setting = vscode.workspace.getConfiguration('dflat', folder).get('compilerPath');
  if (setting) {
    return setting;
  }
  const exe = process.platform === 'win32' ? 'dfcompiler.exe' : 'dfcompiler';
  for (const workspace of vscode.workspace.workspaceFolders ?? []) {
    const candidate = path.join(workspace.uri.fsPath, 'Compiler', 'dfcompiler', 'bin', 'Debug', 'net10.0', exe);
    if (fs.existsSync(candidate)) {
      return candidate;
    }
  }
  return 'dfcompiler';
}

class DflatConfigurationProvider {
  // F5 without a launch.json: debug the open .df file
  resolveDebugConfiguration(folder, config) {
    if (!config.type && !config.request && !config.name) {
      const editor = vscode.window.activeTextEditor;
      if (!editor || editor.document.languageId !== 'dflat') {
        return undefined;
      }
      config.type = 'dflat';
      config.name = 'Dflat: debug current file';
      config.request = 'launch';
      config.program = '${file}';
    }
    if (!vscode.extensions.getExtension(CODELLDB)) {
      vscode.window.showErrorMessage('Debugging Dflat needs the CodeLLDB extension (vadimcn.vscode-lldb).');
      return undefined;
    }
    config.program = config.program || '${file}';
    config.compiler = findCompiler(config, folder);
    return config;
  }
}

class DflatAdapterFactory {
  createDebugAdapterDescriptor() {
    const codelldb = vscode.extensions.getExtension(CODELLDB);
    return new vscode.DebugAdapterInlineImplementation(new DflatInlineAdapter(codelldb.extensionPath));
  }
}

// the adapter that VS Code talks to, inside the extension
class DflatInlineAdapter {
  constructor(codelldbFolder) {
    this.emitter = new vscode.EventEmitter();
    this.onDidSendMessage = this.emitter.event;
    this.session = new DflatDebugSession({ codelldbFolder }, message => this.emitter.fire(message));
    this.started = this.session.start().catch(error => {
      this.emitter.fire({ seq: 0, type: 'event', event: 'output', body: { category: 'stderr', output: `CodeLLDB does not start: ${error.message}\n` } });
      this.emitter.fire({ seq: 0, type: 'event', event: 'terminated', body: {} });
    });
  }

  handleMessage(message) {
    this.session.fromVsCode(message);   // the messages wait in a queue until CodeLLDB is connected
  }

  dispose() {
    this.session.stop();
    this.emitter.dispose();
  }
}

module.exports = { activate, deactivate };
