import * as vscode from 'vscode';
import * as fs from 'fs';
import * as os from 'os';
import * as path from 'path';
import { execFile } from 'child_process';
import * as sdCard from './sdCard';
import { X16Relay } from './relay';

// The debug adapter (C#) does the work: it builds the project, waits for the X16 to dial in over the
// WiFi card and talks DAP to VS Code. This starts it, and writes the debugger to an SD card.

function setting<T>(name: string, fallback: T): T {
    return vscode.workspace.getConfiguration('x16remote').get<T>(name) ?? fallback;
}

/** The first of these that exists: the packaged copy, then a development build next door. */
function firstExisting(candidates: string[]): string | undefined {
    return candidates.find(c => c && fs.existsSync(c));
}

function adapterPath(context: vscode.ExtensionContext): string | undefined {
    return firstExisting([
        setting('adapterPath', ''),
        context.asAbsolutePath(path.join('adapter', 'X16RemoteAdapter.dll')),
        path.join(context.extensionPath, '..', 'src', 'BitMagic.X16Remote.Adapter', 'bin', 'Debug', 'net10.0', 'X16RemoteAdapter.dll'),
    ]);
}

function stubFolder(context: vscode.ExtensionContext): string | undefined {
    const has = (folder: string) => fs.existsSync(path.join(folder, 'DEBUG.PRG')) ? folder : '';
    return firstExisting([
        has(context.asAbsolutePath('stub')),
        has(path.join(context.extensionPath, '..', 'x16', 'stub', 'app')),
    ]);
}

class AdapterFactory implements vscode.DebugAdapterDescriptorFactory {
    constructor(private readonly context: vscode.ExtensionContext) { }

    createDebugAdapterDescriptor(): vscode.ProviderResult<vscode.DebugAdapterDescriptor> {
        const adapter = adapterPath(this.context);
        if (!adapter) {
            vscode.window.showErrorMessage('X16 Remote: the debug adapter is missing. Build src/BitMagic.X16Remote.Adapter, or set x16remote.adapterPath.');
            return undefined;
        }
        return new vscode.DebugAdapterExecutable(setting('dotnetPath', 'dotnet'), [adapter]);
    }
}

class ConfigurationProvider implements vscode.DebugConfigurationProvider {
    constructor(private readonly relay: X16Relay, private readonly wait: () => Promise<boolean>) { }

    async resolveDebugConfiguration(folder: vscode.WorkspaceFolder | undefined, config: vscode.DebugConfiguration): Promise<vscode.DebugConfiguration | undefined> {
        // F5 with no launch.json: debug the folder's project.json, or the open .bmasm file
        if (!config.type && !config.request && !config.name) {
            const project = folder ? path.join(folder.uri.fsPath, 'project.json') : '';
            const editor = vscode.window.activeTextEditor;
            const program = project && fs.existsSync(project) ? project
                : editor?.document.languageId === 'bmasm' ? editor.document.fileName : '';
            if (!program) {
                vscode.window.showErrorMessage('X16 Remote: open a .bmasm file or a folder with a project.json to debug.');
                return undefined;
            }
            config.type = 'x16remote';
            config.request = 'launch';
            config.name = 'Debug on the X16';
            config.program = program;
        }

        config.port ??= setting('port', 6464);
        config.ioAccess ??= setting<string[]>('ioAccess', []);
        // waiting for the X16 in the background: the session gets its connection through a local port
        if (config.relay === undefined && config.port === setting('port', 6464)) {
            if (await this.wait())
                config.relay = await this.relay.portForSession();
            else if (setting('listen', true)) {
                // the session waits for the X16 itself, but won't get it while something else has it
                vscode.window.showWarningMessage(`X16 Remote: another VS Code window or the x16remote tool is already using port ${config.port}. If it has the X16, run "X16 Remote: Disconnect from the X16" in that window, or quit the tool.`);
            }
        }
        return config;
    }
}

/** This machine's IPv4 addresses, most likely first, for the X16 to dial. */
function localAddresses(): { label: string, description: string }[] {
    const found: { label: string, description: string }[] = [];
    for (const [name, addresses] of Object.entries(os.networkInterfaces())) {
        for (const a of addresses ?? []) {
            if (a.family === 'IPv4' && !a.internal)
                found.push({ label: a.address, description: name });
        }
    }
    const virtual = (d: string) => /vethernet|wsl|hyper-v|virtual|vpn|docker|loopback/i.test(d);
    found.sort((a, b) => Number(virtual(a.description)) - Number(virtual(b.description)));
    // worked out by the adapter: the name if the network's DNS knows it (so it keeps working when the
    // address changes), with the address as a fallback
    found.unshift({ label: automatic, description: `${os.hostname()} if your network knows the name, else this PC's address (recommended)` });
    found.splice(Math.min(2, found.length), 0, { label: os.hostname(), description: 'this PC\'s name, without checking your network knows it' });
    found.push({ label: '127.0.0.1', description: 'the emulator on this machine' });
    found.push({ label: typeOwn, description: 'a name or address of your own' });
    return found;
}

const typeOwn = 'Type one...';
const automatic = 'This PC';

/** Asks for the address the X16 should dial to reach this PC. */
async function pickHost(title: string): Promise<string | undefined> {
    const picked = await vscode.window.showQuickPick(localAddresses(), {
        title, placeHolder: 'Pick this PC\'s address on the X16\'s network',
    });
    if (!picked || picked.label !== typeOwn)
        return picked?.label;
    return vscode.window.showInputBox({
        title, prompt: 'A host name or IP address, eg mypc.lan or 192.168.1.10',
        validateInput: v => /^[!-~]{1,52}$/.test(v.trim()) && !v.includes(':') ? undefined : 'A name or address with no spaces, without the port',
    }).then(v => v?.trim());
}

/** Points an SD card that already has the debugger at another machine: DEBUG.PRG reads DEBUGHOST.TXT. */
async function setHost(context: vscode.ExtensionContext) {
    const folder = await vscode.window.showOpenDialog({
        canSelectFolders: true, canSelectFiles: false, canSelectMany: false,
        openLabel: 'Use this SD card', title: 'The SD card (or folder) with DEBUG.PRG on it',
    });
    if (!folder)
        return;
    const host = await pickHost('The address the X16 dials to reach this machine');
    if (!host)
        return;
    const adapter = adapterPath(context);
    if (!adapter) {
        vscode.window.showErrorMessage('X16 Remote: the debug adapter is missing; build it first.');
        return;
    }
    const args = [adapter, 'hostfile', folder[0].fsPath, '--port', `${setting('port', 6464)}`, ...hostArgs(host)];
    execFile(setting('dotnetPath', 'dotnet'), args, (error, stdout, stderr) => {
        if (error)
            vscode.window.showErrorMessage(`X16 Remote: couldn't write DEBUGHOST.TXT: ${stderr || error.message}`);
        else
            vscode.window.showInformationMessage(`X16 Remote: ${stdout.trim()} On the X16: LOAD "DEBUG.PRG" and RUN.`);
    });
}

/** The adapter works the address out itself when it isn't given one. */
function hostArgs(host: string): string[] {
    return host === automatic ? [] : ['--host', host];
}

async function deploy(context: vscode.ExtensionContext) {
    const adapter = adapterPath(context);
    const stub = stubFolder(context);
    if (!adapter || !stub) {
        vscode.window.showErrorMessage(`X16 Remote: ${!adapter ? 'the debug adapter' : 'the stub (DEBUG.PRG)'} is missing; build it first.`);
        return;
    }

    const destination = await vscode.window.showOpenDialog({
        canSelectFolders: true, canSelectFiles: false, canSelectMany: false,
        openLabel: 'Write the debugger here', title: 'The SD card, or a folder to copy to it',
    });
    if (!destination)
        return;

    const host = await pickHost('The address the X16 dials to reach this machine');
    if (!host)
        return;

    const port = setting('port', 6464);
    const bank = setting('bank', 63);
    const handler = setting('handlerAddress', '').trim();
    const args = [adapter, 'deploy', stub, destination[0].fsPath, '--bank', `${bank}`, '--port', `${port}`, ...hostArgs(host),
        ...(handler ? ['--handler', handler] : [])];
    execFile(setting('dotnetPath', 'dotnet'), args, (error, stdout, stderr) => {
        if (error)
            vscode.window.showErrorMessage(`X16 Remote: couldn't write the debugger: ${stderr || error.message}`);
        else
            vscode.window.showInformationMessage(`X16 Remote: ${stdout.trim()} On the X16: LOAD "DEBUG.PRG" and RUN.`);
    });
}

/** Whether this workspace debugs on the X16: it has a launch configuration that does. */
function hasLaunchConfiguration(): boolean {
    const scopes = [undefined, ...(vscode.workspace.workspaceFolders ?? []).map(f => f.uri)];
    return scopes.some(scope => {
        const found = vscode.workspace.getConfiguration('launch', scope).inspect<vscode.DebugConfiguration[]>('configurations');
        return [found?.workspaceValue, found?.workspaceFolderValue]
            .some(list => Array.isArray(list) && list.some(c => c?.type === 'x16remote'));
    });
}

export function activate(context: vscode.ExtensionContext) {
    // Waits for the X16 in the background, so it can connect before a session starts. Only in a window that uses it,
    // as no other window or program can have the X16 meanwhile: from when it's opened if the workspace has a launch
    // configuration for the X16, else from the first session, until it's disconnected.
    const relay = new X16Relay();
    let using = hasLaunchConfiguration();
    let disconnected = false;       // by the user, so only a new session starts it again
    const listen = async () => {
        if (using && setting('listen', true))
            return relay.start(setting('port', 6464));
        relay.stop();
        return false;
    };
    const wait = () => {
        using = true;
        disconnected = false;
        return listen();
    };
    listen();
    context.subscriptions.push(relay, vscode.workspace.onDidChangeConfiguration(e => {
        if (e.affectsConfiguration('launch') && !using && !disconnected)
            using = hasLaunchConfiguration();
        else if (!e.affectsConfiguration('x16remote.listen') && !e.affectsConfiguration('x16remote.port'))
            return;
        listen();
    }));
    context.subscriptions.push(
        vscode.commands.registerCommand('x16remote.disconnect', async () => {
            if (vscode.debug.activeDebugSession?.type === 'x16remote')
                await vscode.debug.stopDebugging(vscode.debug.activeDebugSession);
            using = false;
            disconnected = true;
            relay.stop();
        }),
    );

    context.subscriptions.push(
        vscode.debug.registerDebugAdapterDescriptorFactory('x16remote', new AdapterFactory(context)),
        vscode.debug.registerDebugConfigurationProvider('x16remote', new ConfigurationProvider(relay, wait)),
        vscode.commands.registerCommand('x16remote.deploy', () => deploy(context)),
        vscode.commands.registerCommand('x16remote.setHost', () => setHost(context)),
    );

    // taking the debugger off the X16: through the session that's connected, or one that connects just for it
    context.subscriptions.push(vscode.commands.registerCommand('x16remote.unload', async () => {
        const session = vscode.debug.activeDebugSession?.type === 'x16remote' ? vscode.debug.activeDebugSession : undefined;
        const answer = await vscode.window.showWarningMessage(
            'Unload the debugger from the X16? It goes back to BASIC, or a program that\'s stopped carries on without the debugger. Run DEBUG.PRG to load it again.',
            { modal: true }, 'Unload');
        if (answer !== 'Unload')
            return;
        if (!session) {
            await vscode.debug.startDebugging(vscode.workspace.workspaceFolders?.[0], {
                type: 'x16remote', request: 'launch', name: 'Unload the X16 Debugger', unload: true,
            });
            return;
        }
        try {
            const response = await session.customRequest('x16Unload');
            vscode.window.showInformationMessage(`X16 Remote: ${response?.message ?? 'unloaded.'}`);
        } catch (e) {
            vscode.window.showErrorMessage(`X16 Remote: couldn't unload: ${e instanceof Error ? e.message : e}`);
        }
    }));

    // the SD card view: a session that connects to the X16 and runs nothing
    sdCard.register(context, () => vscode.debug.startDebugging(vscode.workspace.workspaceFolders?.[0], {
        type: 'x16remote',
        request: 'launch',
        name: 'X16 SD Card',
        sdCard: true,
    }));
}

export function deactivate() { }
