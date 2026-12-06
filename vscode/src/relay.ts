import * as vscode from 'vscode';
import * as net from 'net';
import * as dns from 'dns';

// Waiting for the X16 while VS Code is open, so it can dial in before a debug session starts (the debug adapter
// only runs during a session). The X16's connection is held, with anything it sends kept, and a session's adapter
// is given a local port to connect to instead: it's sent "X16RELAY <the X16's address>\n", then everything from
// the X16, and the two are joined. When the session ends the X16's connection is dropped too, so it dials straight
// back in and is held again for the next one.

export class X16Relay implements vscode.Disposable {
    private server: net.Server | undefined;
    private x16: net.Socket | undefined;
    private kept: Buffer[] = [];
    private keep = (data: Buffer) => { this.kept.push(data); };
    private address = '';
    private name = '';
    private inSession = false;
    private readonly waiting: ((x16: net.Socket) => void)[] = [];
    private readonly status = vscode.window.createStatusBarItem(vscode.StatusBarAlignment.Left, 0);
    private port = 0;

    /** Whether the X16 can be waited for here; when not (eg the port's in use), sessions wait for it themselves. */
    listening = false;

    constructor() {
        this.status.command = 'x16remote.openSdCard';
    }

    start(port: number) {
        this.stop();
        this.port = port;
        const server = net.createServer(socket => this.accept(socket));
        server.on('error', e => {
            this.listening = false;
            this.server = undefined;
            this.show('$(debug-disconnect) X16', `Not waiting for the X16 here: port ${port} is in use (${e.message}), eg by another VS Code window or the x16remote tool. Debug sessions wait for it themselves.`);
        });
        server.listen(port, () => {
            this.listening = true;
            this.showState();
        });
        this.server = server;
    }

    stop() {
        this.listening = false;
        this.server?.close();
        this.server = undefined;
        this.x16?.destroy();
        this.x16 = undefined;
        this.status.hide();
    }

    dispose() {
        this.stop();
        this.status.dispose();
    }

    private accept(socket: net.Socket) {
        if (this.x16) {
            socket.destroy();       // one X16 at a time
            return;
        }
        socket.setNoDelay(true);
        this.x16 = socket;
        this.kept = [];
        this.address = (socket.remoteAddress ?? '').replace(/^::ffff:/, '');
        this.name = this.address;
        socket.on('data', this.keep);
        socket.on('error', () => socket.destroy());
        socket.on('close', () => {
            if (this.x16 !== socket)
                return;
            this.x16 = undefined;
            this.kept = [];
            this.inSession = false;
            this.showState();
        });
        this.showState();
        // its name on the network, if it has one, for telling machines apart
        dns.promises.reverse(this.address).then(names => {
            if (this.x16 === socket && names[0]) {
                this.name = `${names[0]} (${this.address})`;
                this.showState();
            }
        }).catch(() => { /* the address will do */ });

        const session = this.waiting.shift();
        if (session)
            session(socket);
    }

    /** A local port for a session's adapter to connect to, which gets the X16's connection when there is one. */
    async portForSession(): Promise<number> {
        const local = net.createServer();
        await new Promise<void>(resolve => local.listen(0, '127.0.0.1', resolve));
        const port = (local.address() as net.AddressInfo).port;
        local.once('connection', adapter => {
            local.close();
            this.join(adapter);
        });
        setTimeout(() => local.close(), 120_000);  // the session never started
        return port;
    }

    private join(adapter: net.Socket) {
        adapter.setNoDelay(true);
        const connect = (x16: net.Socket) => {
            this.inSession = true;
            this.showState();
            x16.removeListener('data', this.keep);
            adapter.write(`X16RELAY ${this.address}\n`);
            for (const data of this.kept)
                adapter.write(data);
            this.kept = [];
            x16.pipe(adapter);
            adapter.pipe(x16);
            // the session's over: drop the X16 too, so it dials straight back in for the next one
            adapter.on('close', () => x16.destroy());
            adapter.on('error', () => x16.destroy());
            x16.on('close', () => adapter.destroy());
        };
        if (this.x16 && !this.inSession) {
            connect(this.x16);
            return;
        }
        this.waiting.push(connect);
        adapter.on('close', () => {
            const at = this.waiting.indexOf(connect);
            if (at >= 0)
                this.waiting.splice(at, 1);
        });
        adapter.on('error', () => adapter.destroy());
    }

    private showState() {
        if (!this.listening)
            return;
        if (!this.x16)
            this.show('$(broadcast) X16', `Waiting for the X16 to dial this PC on port ${this.port}: run DEBUG.PRG on it.`);
        else if (this.inSession)
            this.show(`$(debug) X16: ${this.name}`, `Debugging on ${this.name}.`);
        else
            this.show(`$(plug) X16: ${this.name}`, `${this.name} is connected and waiting. Press F5 to debug on it, or click for its SD card.`);
    }

    private show(text: string, tooltip: string) {
        this.status.text = text;
        this.status.tooltip = tooltip;
        this.status.show();
    }
}
