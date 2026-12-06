// The Dflat extension: the debug type "dflat" (spec 19.4). The debugging itself is done by CodeLLDB (vadimcn.vscode-lldb), with the
// Dflat debug adapter in between (dflatDebug.js).
'use strict';

const vscode = require('vscode');
const fs = require('fs');
const path = require('path');
const { DflatDebugSession } = require('./dflatDebug');

const CODELLDB = 'vadimcn.vscode-lldb';

function activate(context) {
  context.subscriptions.push(
    vscode.debug.registerDebugConfigurationProvider('dflat', new DflatConfigurationProvider()),
    vscode.debug.registerDebugAdapterDescriptorFactory('dflat', new DflatAdapterFactory()));
}

function deactivate() {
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
