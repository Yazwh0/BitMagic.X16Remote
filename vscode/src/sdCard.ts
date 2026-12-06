import * as vscode from 'vscode';
import * as path from 'path';

// The real X16's SD card in VS Code. The debug adapter does the work (custom request "x16Files", through
// the stub's KERNAL file commands); this shows it as an "X16 SD Card" view in the Explorer, and as x16sd:
// documents that open, edit and save like any other file.
//
// It needs an x16remote session with the X16 connected and nothing part way through on it. "X16 Remote:
// Open the X16's SD Card" starts one that connects without running anything.

export const scheme = 'x16sd';

interface Entry { name: string; isDirectory: boolean; size: number; modified?: number | null; }
interface FilesResponse { ok: boolean; code?: number; message?: string; entries?: Entry[]; entry?: Entry | null; data?: string; }

/** The session the SD card goes through, and whether it can be used now. */
class Connection {
    session: vscode.DebugSession | undefined;
    available = false;
    reason: string | undefined;
    /** Which X16: its name on the network, or its address. */
    x16: string | undefined;

    private readonly changed = new vscode.EventEmitter<void>();
    readonly onDidChange = this.changed.event;

    set(session: vscode.DebugSession | undefined, available: boolean, reason?: string, x16?: string) {
        this.session = session;
        this.available = available;
        this.reason = reason;
        this.x16 = session ? x16 : undefined;
        vscode.commands.executeCommand('setContext', 'x16remote.sdCardConnected', !!session && available);
        this.changed.fire();
    }

    async request(operation: string, args: Record<string, unknown> = {}): Promise<FilesResponse> {
        if (!this.session)
            throw vscode.FileSystemError.Unavailable('No X16 is connected. Run "X16 Remote: Open the X16\'s SD Card".');
        const response = await this.session.customRequest('x16Files', { operation, ...args }) as FilesResponse;
        if (!response.ok) {
            const message = response.message ?? 'The X16 couldn\'t do that.';
            switch (response.code) {
                case 550: throw vscode.FileSystemError.FileNotFound(message);
                case 553: throw vscode.FileSystemError.NoPermissions(message);
                default: throw vscode.FileSystemError.Unavailable(message);
            }
        }
        return response;
    }
}

const sdPath = (uri: vscode.Uri) => uri.path || '/';
const parentOf = (p: string) => p.lastIndexOf('/') <= 0 ? '/' : p.slice(0, p.lastIndexOf('/'));
const join = (folder: string, name: string) => folder === '/' ? `/${name}` : `${folder}/${name}`;
export const uriFor = (p: string) => vscode.Uri.from({ scheme, path: p });

class SdCardFileSystem implements vscode.FileSystemProvider {
    private readonly changed = new vscode.EventEmitter<vscode.FileChangeEvent[]>();
    readonly onDidChangeFile = this.changed.event;

    constructor(private readonly connection: Connection) { }

    /** Tells VS Code (and the view) that something on the card changed. */
    fire(...events: vscode.FileChangeEvent[]) { this.changed.fire(events); }

    watch(): vscode.Disposable { return new vscode.Disposable(() => { }); }

    async stat(uri: vscode.Uri): Promise<vscode.FileStat> {
        const p = sdPath(uri);
        if (p === '/')
            return { type: vscode.FileType.Directory, ctime: 0, mtime: 0, size: 0 };
        const { entry } = await this.connection.request('stat', { path: p });
        if (!entry)
            throw vscode.FileSystemError.FileNotFound(uri);
        return toStat(entry);
    }

    async readDirectory(uri: vscode.Uri): Promise<[string, vscode.FileType][]> {
        const { entries } = await this.connection.request('list', { path: sdPath(uri) });
        return (entries ?? []).map(e => [e.name, e.isDirectory ? vscode.FileType.Directory : vscode.FileType.File]);
    }

    async readFile(uri: vscode.Uri): Promise<Uint8Array> {
        const { data } = await this.connection.request('read', { path: sdPath(uri) });
        return Buffer.from(data ?? '', 'base64');
    }

    async writeFile(uri: vscode.Uri, content: Uint8Array, options: { create: boolean; overwrite: boolean }): Promise<void> {
        const p = sdPath(uri);
        let exists = true;
        try { await this.stat(uri); } catch { exists = false; }
        if (!exists && !options.create)
            throw vscode.FileSystemError.FileNotFound(uri);
        if (exists && !options.overwrite)
            throw vscode.FileSystemError.FileExists(uri);
        await withTransfer(`Writing ${path.posix.basename(p)} to the X16 (${content.length} bytes)`,
            () => this.connection.request('write', { path: p, data: Buffer.from(content).toString('base64') }));
        this.fire({ type: exists ? vscode.FileChangeType.Changed : vscode.FileChangeType.Created, uri });
    }

    async delete(uri: vscode.Uri): Promise<void> {
        const p = sdPath(uri);
        const stat = await this.stat(uri);
        await this.connection.request(stat.type === vscode.FileType.Directory ? 'rmdir' : 'delete', { path: p });
        this.fire({ type: vscode.FileChangeType.Deleted, uri });
    }

    async rename(oldUri: vscode.Uri, newUri: vscode.Uri): Promise<void> {
        await this.connection.request('rename', { path: sdPath(oldUri), newPath: sdPath(newUri) });
        this.fire({ type: vscode.FileChangeType.Deleted, uri: oldUri }, { type: vscode.FileChangeType.Created, uri: newUri });
    }

    async createDirectory(uri: vscode.Uri): Promise<void> {
        await this.connection.request('mkdir', { path: sdPath(uri) });
        this.fire({ type: vscode.FileChangeType.Created, uri });
    }
}

function toStat(entry: Entry): vscode.FileStat {
    const when = entry.modified ?? 0;
    return { type: entry.isDirectory ? vscode.FileType.Directory : vscode.FileType.File, ctime: when, mtime: when, size: entry.size };
}

/** The WiFi card manages a few KB a second, so anything big gets a notification. */
function withTransfer<T>(title: string, work: () => Thenable<T>): Thenable<T> {
    return vscode.window.withProgress({ location: vscode.ProgressLocation.Notification, title }, work);
}

class Item extends vscode.TreeItem {
    constructor(readonly sdPath: string, readonly entry: Entry) {
        super(entry.name, entry.isDirectory ? vscode.TreeItemCollapsibleState.Collapsed : vscode.TreeItemCollapsibleState.None);
        this.resourceUri = uriFor(sdPath);
        this.contextValue = entry.isDirectory ? 'x16Folder' : 'x16File';
        if (!entry.isDirectory) {
            this.description = `${entry.size} bytes`;
            this.command = { command: 'vscode.open', title: 'Open', arguments: [this.resourceUri] };
        }
        const when = entry.modified ? new Date(entry.modified).toLocaleString() : undefined;
        this.tooltip = `${sdPath}${entry.isDirectory ? '' : `\n${entry.size} bytes`}${when ? `\n${when}` : ''}`;
    }
}

/** A message in place of the card's contents, eg why it can't be shown. */
class Note extends vscode.TreeItem {
    constructor(text: string, tooltip?: string) {
        super(text, vscode.TreeItemCollapsibleState.None);
        this.tooltip = tooltip ?? text;
        this.contextValue = 'x16Note';
    }
}

class SdCardTree implements vscode.TreeDataProvider<Item | Note>, vscode.TreeDragAndDropController<Item | Note> {
    readonly dropMimeTypes = ['text/uri-list', 'application/vnd.code.tree.x16remote.sdcard'];
    readonly dragMimeTypes = ['application/vnd.code.tree.x16remote.sdcard'];

    private readonly changed = new vscode.EventEmitter<Item | Note | undefined>();
    readonly onDidChangeTreeData = this.changed.event;

    constructor(private readonly connection: Connection, private readonly files: SdCardFileSystem) {
        connection.onDidChange(() => this.refresh());
        files.onDidChangeFile(() => this.refresh());
    }

    refresh() { this.changed.fire(undefined); }

    getTreeItem(item: Item | Note) { return item; }

    async getChildren(item?: Item | Note): Promise<(Item | Note)[]> {
        if (item instanceof Note)
            return [];
        if (!this.connection.session)
            return [];      // the view's welcome text says how to connect
        if (!this.connection.available)
            return [new Note(this.connection.reason ?? 'The SD card can\'t be used yet.')];
        const folder = item?.sdPath ?? '/';
        try {
            const { entries } = await this.connection.request('list', { path: folder });
            return (entries ?? [])
                .sort((a, b) => Number(b.isDirectory) - Number(a.isDirectory) || a.name.localeCompare(b.name))
                .map(e => new Item(join(folder, e.name), e));
        } catch (e) {
            return [new Note(`Couldn't list ${folder}: ${e instanceof Error ? e.message : e}`)];
        }
    }

    handleDrag(source: readonly (Item | Note)[], data: vscode.DataTransfer) {
        const paths = source.filter((s): s is Item => s instanceof Item).map(s => s.sdPath);
        data.set('application/vnd.code.tree.x16remote.sdcard', new vscode.DataTransferItem(paths));
    }

    /** Files dropped from the PC (Explorer, or the OS) are copied in; items dragged within the card move. */
    async handleDrop(target: Item | Note | undefined, data: vscode.DataTransfer) {
        const folder = target instanceof Item ? (target.entry.isDirectory ? target.sdPath : parentOf(target.sdPath)) : '/';
        const within = data.get('application/vnd.code.tree.x16remote.sdcard');
        if (within) {
            for (const from of within.value as string[]) {
                const to = join(folder, path.posix.basename(from));
                if (to !== from)
                    await reportErrors(() => this.files.rename(uriFor(from), uriFor(to)));
            }
            return;
        }
        const list = await data.get('text/uri-list')?.asString();
        if (!list)
            return;
        const uris = list.split(/\r?\n/).filter(l => l && !l.startsWith('#')).map(l => vscode.Uri.parse(l.trim()));
        await upload(this.files, uris, folder);
    }
}

async function reportErrors(work: () => Thenable<unknown>) {
    try {
        await work();
    } catch (e) {
        vscode.window.showErrorMessage(`X16 Remote: ${e instanceof Error ? e.message : e}`);
    }
}

/** Copies files from the PC into a folder on the card. Folders are skipped. */
async function upload(files: SdCardFileSystem, uris: vscode.Uri[], folder: string) {
    for (const uri of uris) {
        await reportErrors(async () => {
            const stat = await vscode.workspace.fs.stat(uri);
            if (stat.type & vscode.FileType.Directory) {
                vscode.window.showWarningMessage(`X16 Remote: ${path.basename(uri.path)} is a folder; copy its files instead.`);
                return;
            }
            const content = await vscode.workspace.fs.readFile(uri);
            await files.writeFile(uriFor(join(folder, path.basename(uri.path))), content, { create: true, overwrite: true });
        });
    }
}

export function register(context: vscode.ExtensionContext, startSession: () => Thenable<boolean>) {
    const connection = new Connection();
    const files = new SdCardFileSystem(connection);
    const tree = new SdCardTree(connection, files);
    connection.set(undefined, false);

    const view = vscode.window.createTreeView('x16remote.sdCard', { treeDataProvider: tree, dragAndDropController: tree, canSelectMany: true });
    // which X16 the card is on, beside the view's title
    connection.onDidChange(() => view.description = connection.x16 ? `on ${connection.x16}` : undefined);

    const folderOf = (item?: Item) => !item ? '/' : item.entry.isDirectory ? item.sdPath : parentOf(item.sdPath);

    context.subscriptions.push(
        view,
        vscode.workspace.registerFileSystemProvider(scheme, files, { isCaseSensitive: false }),

        // the adapter says when the card can be used: once the X16 has connected with nothing running
        vscode.debug.onDidReceiveDebugSessionCustomEvent(e => {
            if (e.session.type === 'x16remote' && e.event === 'x16SdCard')
                connection.set(e.session, !!e.body?.available, e.body?.reason, e.body?.x16);
        }),
        vscode.debug.onDidTerminateDebugSession(session => {
            if (session === connection.session)
                connection.set(undefined, false);
        }),

        vscode.commands.registerCommand('x16remote.openSdCard', async () => {
            if (connection.session) {
                await vscode.commands.executeCommand('x16remote.sdCard.focus');
                return;
            }
            if (await startSession())
                await vscode.commands.executeCommand('x16remote.sdCard.focus');
        }),
        vscode.commands.registerCommand('x16remote.sdCard.refresh', () => tree.refresh()),
        vscode.commands.registerCommand('x16remote.sdCard.upload', async (item?: Item) => {
            const picked = await vscode.window.showOpenDialog({ canSelectMany: true, openLabel: 'Copy to the X16', title: `Copy files to ${folderOf(item)} on the X16` });
            if (picked)
                await upload(files, picked, folderOf(item));
        }),
        vscode.commands.registerCommand('x16remote.sdCard.download', async (item?: Item) => {
            if (!item || item.entry.isDirectory)
                return;
            const target = await vscode.window.showSaveDialog({ title: `Save ${item.entry.name} from the X16`, defaultUri: vscode.Uri.file(item.entry.name) });
            if (!target)
                return;
            await reportErrors(async () => {
                const content = await withTransfer(`Reading ${item.entry.name} from the X16`, () => files.readFile(item.resourceUri!));
                await vscode.workspace.fs.writeFile(target, content);
            });
        }),
        vscode.commands.registerCommand('x16remote.sdCard.newFolder', async (item?: Item) => {
            const name = await vscode.window.showInputBox({ title: `New folder in ${folderOf(item)}`, validateInput: validName });
            if (name)
                await reportErrors(() => files.createDirectory(uriFor(join(folderOf(item), name.trim()))));
        }),
        vscode.commands.registerCommand('x16remote.sdCard.rename', async (item?: Item) => {
            if (!item)
                return;
            const name = await vscode.window.showInputBox({ title: `Rename ${item.entry.name}`, value: item.entry.name, validateInput: validName });
            if (name && name.trim() !== item.entry.name)
                await reportErrors(() => files.rename(item.resourceUri!, uriFor(join(parentOf(item.sdPath), name.trim()))));
        }),
        vscode.commands.registerCommand('x16remote.sdCard.delete', async (item?: Item, selected?: Item[]) => {
            const items = (selected?.length ? selected : item ? [item] : []).filter(i => i instanceof Item);
            if (items.length === 0)
                return;
            const what = items.length === 1 ? items[0].entry.name : `${items.length} items`;
            const answer = await vscode.window.showWarningMessage(`Delete ${what} from the X16's SD card? This can't be undone.`, { modal: true }, 'Delete');
            if (answer !== 'Delete')
                return;
            for (const i of items)
                await reportErrors(() => files.delete(i.resourceUri!));
        }),
    );
}

/** Names CMDR-DOS can hold: printable ASCII without the characters it gives a meaning to. */
function validName(value: string): string | undefined {
    const name = value.trim();
    if (!name)
        return 'A name, please';
    if (/[:,*?="/\\]/.test(name) || /[^ -~]/.test(name) || name.startsWith('@') || name.startsWith('$'))
        return 'Printable ASCII, without : , * ? = " / \\, and not starting with @ or $';
    return undefined;
}
