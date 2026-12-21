// PopGuy helper: gives the PopGuy app what a Wayland client can't do by itself: see mouse button presses and
// releases anywhere on the desktop, know the focused window, read the PRIMARY selection, and send the copy and paste
// keys to the focused window.
//
// Transport: a unix socket, never the session bus. A same-user BecomeMonitor listener (dbus-monitor) sees unicast
// signals and method replies on the session bus, and gets a copy of every fd passed in a message (spike 1.7).
// The socket is $XDG_RUNTIME_DIR/popguy/shell-helper.sock (directory 0700, checked with lstat); one JSON object per
// line, at most 64 KiB per line both ways (the contract: PopGuy.Linux.Core/Shell/ShellHelperContract.cs).
//
// Peer check on every connection: the peer's pid (SO_PEERCRED) is the pid of the unique name that owns
// dinh.thi.PopGuy on the session bus (GetConnectionUnixProcessID), and the basename of /proc/<pid>/exe is PopGuy,
// both before and after the bus calls (a peer that execs another program while the check runs is refused).
// Anything else gets {"error":"AccessDenied"} and is closed. At most 8 connections wait for this check; more are
// closed at once, and one still unchecked after 3 s is closed. One client at a time: a newly verified connection
// replaces the current one. The client is dropped when dinh.thi.PopGuy vanishes or changes owner.
//
// What the check is worth: it keeps out other users (the socket directory is 0700) and programs that do not try to
// pose as PopGuy. It is NOT a boundary against same-user code that deliberately poses as PopGuy (a binary named
// PopGuy that claims dinh.thi.PopGuy while the app is not running): such code runs as this user and could also
// rewrite this extension, which lives in the user's own extensions folder. That is why the key injection is limited
// to three chords and there is no way to type text, take a screenshot, read a title or activate a window.
//
// Nothing runs while no client is connected: no poll, no signal connection, no virtual keyboard.
//
// Lines from the client:
//   {"id":<integer>,"method":"GetPointer"|"GetFocusedWindow"|"ReadPrimary"}
//   {"id":<integer>,"method":"SendKeys","key":"ctrl+c"|"ctrl+v"|"ctrl+shift+v"}
// Lines to the client:
//   {"hello":"PopGuy helper","version":1,"t":<t>}              first line once the peer check passed
//   {"error":"AccessDenied"}                                    then the connection is closed
//   {"id":<id>,"result":<result>,"t":<t>}                       GetPointer: {"x","y","monitor"}
//                                                               GetFocusedWindow: {"window":<window>|null}
//                                                               ReadPrimary: {"text"} (at most 10240 UTF-8 bytes)
//                                                                 or {"tooLarge":true} (no text key)
//                                                               SendKeys: {} once sent (after any held modifier is
//                                                                 released; still held after 1 s: "Failed", nothing sent)
//   {"id":<id>|null,"error":"BadRequest"|"UnknownMethod"|"KeyNotAllowed"|"Failed"}
//   {"signal":"ButtonPressed"|"ButtonReleased","button":"left"|"right"|"middle","x","y","t"}
//   {"signal":"PrimaryOwnerChanged"|"ClipboardOwnerChanged","hasOwner":<bool>,"buttonDown":<bool>,"t"}
//   {"signal":"FocusChanged","window":<window>|null,"t"}
// <window> = {"id","pid","wmClass"}: no title. Positions are in logical pixels.
// <t> = GLib.get_monotonic_time(): CLOCK_MONOTONIC in microseconds.
//
// Button edges come from a button-mask poll, never from the owner-changed events alone: in Firefox and Ptyxis the
// PRIMARY owner changes after the button is released (spike 2.4). The owner-changed signals are reported as they
// are, with the button state at that moment; the app decides what they mean.
//
// The shell disables extensions on the lock screen: the socket goes away and the app reconnects after unlock.
import Gio from 'gi://Gio';
import GLib from 'gi://GLib';
import Meta from 'gi://Meta';
import Clutter from 'gi://Clutter';
import St from 'gi://St';
import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';

const APP_NAME = 'dinh.thi.PopGuy';
const EXE_NAME = 'PopGuy';
const HELLO_NAME = 'PopGuy helper';
const PROTOCOL_VERSION = 1;
const POLL_MS = 40;
const MAX_QUEUE = 1024;
const BUS_TIMEOUT_MS = 2000;
const MAX_PENDING = 8; // connections waiting for the peer check
const VERIFY_TIMEOUT_S = 3;
const MAX_LINE_BYTES = 64 * 1024; // both directions, newline excluded
const MAX_PRIMARY_BYTES = 10 * 1024; // UTF-8 bytes of a ReadPrimary text
const MAX_READS = 4; // ReadPrimary requests in flight
const MAX_WMCLASS = 256;
const READ_CHUNK = 4096;
const LOG = 'PopGuy helper:';

// GNOME 50 (measured in spike 1.7): BUTTON2_MASK is the right button and BUTTON3_MASK the middle one.
const BUTTONS = [
    ['left', Clutter.ModifierType.BUTTON1_MASK],
    ['right', Clutter.ModifierType.BUTTON2_MASK],
    ['middle', Clutter.ModifierType.BUTTON3_MASK],
];
const BUTTONS_MASK = BUTTONS.reduce((all, [, mask]) => all | mask, 0);

// Modifiers the user may still hold from the hotkey that asked for the keys (Ctrl+Alt+Shift+P): sent on top of them,
// the virtual Ctrl+C would arrive as Ctrl+Alt+Shift+C. Lock and NumLock (MOD2) are not held keys and are ignored.
const HELD_MODIFIERS = Clutter.ModifierType.SHIFT_MASK | Clutter.ModifierType.CONTROL_MASK |
    Clutter.ModifierType.MOD1_MASK | Clutter.ModifierType.MOD4_MASK | Clutter.ModifierType.SUPER_MASK |
    Clutter.ModifierType.HYPER_MASK | Clutter.ModifierType.META_MASK;
const RELEASE_POLL_MS = 10;
const RELEASE_WAIT_MS = 1000; // then the keys are not sent and the request fails

// The whole key allowlist: modifiers first, then the key. Nothing else can be sent, whatever the request says.
const KEYS = new Map([
    ['ctrl+c', [Clutter.KEY_Control_L, Clutter.KEY_c]],
    ['ctrl+v', [Clutter.KEY_Control_L, Clutter.KEY_v]],
    ['ctrl+shift+v', [Clutter.KEY_Control_L, Clutter.KEY_Shift_L, Clutter.KEY_v]],
]);

const encoder = new TextEncoder();
const decoder = new TextDecoder('utf-8', {fatal: true});

function busCall(method, args, type, cancellable) {
    return new Promise((resolve, reject) => Gio.DBus.session.call('org.freedesktop.DBus', '/org/freedesktop/DBus',
        'org.freedesktop.DBus', method, args, new GLib.VariantType(type), Gio.DBusCallFlags.NONE, BUS_TIMEOUT_MS,
        cancellable, (bus, res) => {
            try {
                resolve(bus.call_finish(res).deepUnpack()[0]);
            } catch (e) {
                reject(e);
            }
        }));
}

// One socket connection: an asynchronous write queue (capped, so a stuck app can't block or grow the shell) and a
// line reader that never buffers more than one line cap.
class Client {
    constructor(conn, onClosed) {
        this.conn = conn;
        this.owner = null;
        this.closed = false;
        this.verifyId = 0; // the extension's peer-check timeout source, 0 when none
        this._onClosed = onClosed;
        this._out = conn.get_output_stream();
        this._queue = [];
        this._writing = false;
        this._closeWhy = null;
        this._cancel = new Gio.Cancellable();
    }

    send(obj) {
        if (this.closed || this._closeWhy)
            return;
        if (this._queue.length >= MAX_QUEUE) {
            this.close('queue full');
            return;
        }
        let bytes = encoder.encode(JSON.stringify(obj));
        if (bytes.length > MAX_LINE_BYTES) {
            // Never expected (every reply is bounded), but the cap is the cap: answer an error instead.
            console.error(`${LOG} reply over ${MAX_LINE_BYTES} bytes dropped`);
            bytes = encoder.encode(JSON.stringify({id: typeof obj.id === 'number' ? obj.id : null, error: 'Failed'}));
        }
        const line = new Uint8Array(bytes.length + 1);
        line.set(bytes);
        line[bytes.length] = 0x0A;
        this._queue.push(line);
        this._flush();
    }

    // Sends obj, then closes once it is written.
    sendAndClose(obj, why) {
        this.send(obj);
        this._closeWhy = why;
        this._flush();
    }

    _flush() {
        if (this._writing || this.closed)
            return;
        if (!this._queue.length) {
            if (this._closeWhy)
                this.close(this._closeWhy);
            return;
        }
        this._writing = true;
        const bytes = this._queue.shift();
        this._out.write_bytes_async(new GLib.Bytes(bytes), GLib.PRIORITY_DEFAULT, this._cancel, (stream, res) => {
            this._writing = false;
            let written;
            try {
                written = stream.write_bytes_finish(res);
            } catch (e) {
                this.close(`write: ${e.message}`);
                return;
            }
            if (written < bytes.length)
                this._queue.unshift(bytes.subarray(written));
            this._flush();
        });
    }

    // Splits the input into lines and calls onLine(bytes) for each (bytes is a copy, newline excluded). A line over
    // MAX_LINE_BYTES is dropped up to its newline and onTooLong() is called instead.
    readLines(onLine, onTooLong) {
        const input = this.conn.get_input_stream();
        let parts = [];
        let size = 0;
        let discarding = false;
        const take = bytes => {
            if (discarding || !bytes.length)
                return;
            if (size + bytes.length > MAX_LINE_BYTES) {
                discarding = true;
                parts = [];
                size = 0;
                return;
            }
            parts.push(bytes.slice());
            size += bytes.length;
        };
        const next = () => input.read_bytes_async(READ_CHUNK, GLib.PRIORITY_DEFAULT, this._cancel, (stream, res) => {
            let chunk;
            try {
                chunk = stream.read_bytes_finish(res).toArray();
            } catch (e) {
                this.close(`read: ${e.message}`);
                return;
            }
            if (!chunk.length) {
                this.close('eof');
                return;
            }
            let start = 0;
            for (let i = 0; i < chunk.length && !this.closed; i++) {
                if (chunk[i] !== 0x0A)
                    continue;
                take(chunk.subarray(start, i));
                start = i + 1;
                if (discarding) {
                    discarding = false;
                    onTooLong();
                } else {
                    const line = new Uint8Array(size);
                    let at = 0;
                    for (const p of parts) {
                        line.set(p, at);
                        at += p.length;
                    }
                    parts = [];
                    size = 0;
                    onLine(line);
                }
            }
            if (this.closed)
                return;
            take(chunk.subarray(start));
            next();
        });
        next();
    }

    close(why) {
        if (this.closed)
            return;
        this.closed = true;
        this._queue = [];
        this._cancel.cancel();
        try {
            this.conn.close(null);
        } catch (e) {
            // Already closed by the peer.
        }
        this._onClosed(this, why);
    }
}

export default class PopGuyHelper extends Extension {
    enable() {
        this._client = null;
        this._pending = new Set();
        this._cancel = new Gio.Cancellable();
        this._pollId = 0;
        this._buttons = 0;
        this._selection = null;
        this._ownerId = 0;
        this._focusId = 0;
        this._focus = null;
        this._keyboard = null;
        this._reads = 0;
        try {
            const dir = GLib.build_filenamev([GLib.get_user_runtime_dir(), 'popguy']);
            checkDir(dir, true);
            const path = GLib.build_filenamev([dir, 'shell-helper.sock']);
            removeFile(path); // a stale socket from a shell that ended without disable()
            this._service = new Gio.SocketService();
            this._service.add_address(Gio.UnixSocketAddress.new(path), Gio.SocketType.STREAM,
                Gio.SocketProtocol.DEFAULT, null);
            this._path = path;
            checkSocket(path);
            this._incomingId = this._service.connect('incoming', (service, conn) => {
                this._incoming(conn);
                return true;
            });
            this._service.start();
            this._watchId = Gio.bus_watch_name(Gio.BusType.SESSION, APP_NAME, Gio.BusNameWatcherFlags.NONE,
                (bus, name, owner) => {
                    if (this._client && this._client.owner !== owner)
                        this._client.close('name owner changed');
                },
                () => {
                    // Also on an owner change (before the appeared handler), and for connections still verifying.
                    for (const client of [...this._pending])
                        client.close('name vanished');
                    this._client?.close('name vanished');
                });
        } catch (e) {
            this.disable();
            throw e;
        }
    }

    disable() {
        this._cancel?.cancel();
        for (const client of [...this._pending ?? []]) {
            this._stopVerifyTimer(client);
            client.close('disabled');
        }
        this._client?.close('disabled');
        this._stopEvents();
        if (this._watchId)
            Gio.bus_unwatch_name(this._watchId);
        if (this._service) {
            if (this._incomingId)
                this._service.disconnect(this._incomingId);
            this._service.stop();
            this._service.close();
        }
        if (this._path)
            removeFile(this._path);
        this._client = null;
        this._pending = null;
        this._cancel = null;
        this._service = null;
        this._incomingId = 0;
        this._watchId = 0;
        this._path = null;
    }

    _incoming(conn) {
        if (this._pending.size >= MAX_PENDING) {
            console.log(`${LOG} ${MAX_PENDING} connections already wait for the peer check: closed a new one`);
            try {
                conn.close(null);
            } catch (e) {
                // Already closed by the peer.
            }
            return;
        }
        const client = new Client(conn, (c, why) => this._closed(c, why));
        this._pending.add(client);
        client.verifyId = GLib.timeout_add_seconds(GLib.PRIORITY_DEFAULT, VERIFY_TIMEOUT_S, () => {
            client.verifyId = 0;
            if (!client.closed) {
                console.log(`${LOG} peer check not done within ${VERIFY_TIMEOUT_S} s: closed`);
                client.close('verify timeout');
            }
            return GLib.SOURCE_REMOVE;
        });
        this._verify(client);
    }

    _stopVerifyTimer(client) {
        if (client.verifyId) {
            GLib.source_remove(client.verifyId);
            client.verifyId = 0;
        }
    }

    async _verify(client) {
        let detail = 'pid ?', ok = false;
        try {
            const pid = client.conn.get_socket().get_credentials().get_unix_pid();
            detail = `pid ${pid}`;
            const exe = GLib.file_read_link(`/proc/${pid}/exe`);
            detail = `pid ${pid} exe ${exe}`;
            if (GLib.path_get_basename(exe) === EXE_NAME) {
                const owner = await busCall('GetNameOwner', new GLib.Variant('(s)', [APP_NAME]), '(s)',
                    this._cancel);
                const ownerPid = await busCall('GetConnectionUnixProcessID', new GLib.Variant('(s)', [owner]),
                    '(u)', this._cancel);
                client.owner = owner;
                // Read again: the peer may have exec'd another program while the bus calls ran.
                const exeAfter = GLib.file_read_link(`/proc/${pid}/exe`);
                if (exeAfter !== exe)
                    detail += ` then exe ${exeAfter}`;
                ok = ownerPid === pid && exeAfter === exe && GLib.path_get_basename(exeAfter) === EXE_NAME;
            }
        } catch (e) {
            detail += ` (${e.message})`;
        }
        if (client.closed) // disable() ran, or the peer went away, while the bus calls were pending
            return;
        if (!ok) {
            console.log(`${LOG} ${detail}: AccessDenied`);
            client.sendAndClose({error: 'AccessDenied'}, 'denied');
            return;
        }
        this._pending.delete(client);
        this._stopVerifyTimer(client);
        this._client?.close('replaced');
        this._client = client;
        client.send({hello: HELLO_NAME, version: PROTOCOL_VERSION, t: GLib.get_monotonic_time()});
        client.readLines(
            line => this._handle(client, line),
            () => client.send({id: null, error: 'BadRequest'}));
        this._startEvents();
    }

    _closed(client, why) {
        this._pending?.delete(client);
        this._stopVerifyTimer(client);
        if (client !== this._client)
            return;
        console.log(`${LOG} client closed (${why})`);
        this._client = null;
        this._stopEvents();
    }

    // Decodes one request line and answers it. Anything that is not exactly a known request is refused and never
    // acted on: a "text" field (or any text-like input) is refused, the key must be one of KEYS, byte for byte.
    _handle(client, bytes) {
        let req;
        try {
            req = JSON.parse(decoder.decode(bytes));
        } catch (e) {
            client.send({id: null, error: 'BadRequest'});
            return;
        }
        if (req === null || typeof req !== 'object' || Array.isArray(req)) {
            client.send({id: null, error: 'BadRequest'});
            return;
        }
        const id = Number.isSafeInteger(req.id) ? req.id : null;
        if (id === null || typeof req.method !== 'string' || Object.hasOwn(req, 'text')) {
            client.send({id, error: 'BadRequest'});
            return;
        }
        const reply = result => client.send({id, result, t: GLib.get_monotonic_time()});
        try {
            switch (req.method) {
            case 'GetPointer':
                reply(this._pointer());
                break;
            case 'GetFocusedWindow':
                reply({window: describe(global.display.get_focus_window())});
                break;
            case 'ReadPrimary':
                this._readPrimary(client, id);
                break;
            case 'SendKeys':
                if (typeof req.key !== 'string' || !KEYS.has(req.key)) {
                    client.send({id, error: 'KeyNotAllowed'});
                    break;
                }
                this._sendKeysWhenReleased(client, id, KEYS.get(req.key), reply);
                break;
            default:
                client.send({id, error: 'UnknownMethod'});
            }
        } catch (e) {
            console.error(`${LOG} ${req.method}: ${e.message}`);
            client.send({id, error: 'Failed'});
        }
    }

    _pointer() {
        const [x, y] = global.get_pointer();
        return {x, y, monitor: global.display.get_current_monitor()};
    }

    _readPrimary(client, id) {
        if (this._reads >= MAX_READS) {
            client.send({id, error: 'Failed'});
            return;
        }
        this._reads++;
        St.Clipboard.get_default().get_text(St.ClipboardType.PRIMARY, (clipboard, text) => {
            this._reads--;
            const t = GLib.get_monotonic_time();
            const value = text ?? '';
            if (encoder.encode(value).length > MAX_PRIMARY_BYTES)
                client.send({id, result: {tooLarge: true}, t});
            else
                client.send({id, result: {text: value}, t});
        });
    }

    // Sends the keys once no modifier is held (at once when none is), then replies. Still held after RELEASE_WAIT_MS:
    // nothing is sent and the request fails. One wait at a time; it ends with the client (_stopEvents).
    _sendKeysWhenReleased(client, id, keyvals, reply) {
        const send = () => {
            try {
                this._sendKeys(keyvals);
                reply({});
            } catch (e) {
                console.error(`${LOG} SendKeys: ${e.message}`);
                client.send({id, error: 'Failed'});
            }
        };
        if ((global.get_pointer()[2] & HELD_MODIFIERS) === 0) {
            send();
            return;
        }
        if (this._releaseWaitId) {
            client.send({id, error: 'Failed'});
            return;
        }
        const deadline = GLib.get_monotonic_time() + RELEASE_WAIT_MS * 1000;
        this._releaseWaitId = GLib.timeout_add(GLib.PRIORITY_DEFAULT, RELEASE_POLL_MS, () => {
            if (client !== this._client) {
                this._releaseWaitId = 0;
                return GLib.SOURCE_REMOVE;
            }
            if ((global.get_pointer()[2] & HELD_MODIFIERS) === 0) {
                this._releaseWaitId = 0;
                send();
                return GLib.SOURCE_REMOVE;
            }
            if (GLib.get_monotonic_time() >= deadline) {
                this._releaseWaitId = 0;
                client.send({id, error: 'Failed'});
                return GLib.SOURCE_REMOVE;
            }
            return GLib.SOURCE_CONTINUE;
        });
    }

    // Presses the keys in order, releases them in reverse. Whatever happens, every pressed key is released.
    _sendKeys(keyvals) {
        if (!this._keyboard) {
            const backend = global.stage.context?.get_backend?.() ?? Clutter.get_default_backend();
            this._keyboard = backend.get_default_seat().create_virtual_device(Clutter.InputDeviceType.KEYBOARD_DEVICE);
        }
        const pressed = [];
        try {
            for (const keyval of keyvals) {
                this._keyboard.notify_keyval(GLib.get_monotonic_time(), keyval, Clutter.KeyState.PRESSED);
                pressed.push(keyval);
            }
        } finally {
            for (const keyval of pressed.reverse())
                this._keyboard.notify_keyval(GLib.get_monotonic_time(), keyval, Clutter.KeyState.RELEASED);
        }
    }

    _startEvents() {
        if (this._pollId)
            return;
        // A button already held when the client connects is not a press.
        this._buttons = global.get_pointer()[2] & BUTTONS_MASK;
        this._pollId = GLib.timeout_add(GLib.PRIORITY_DEFAULT, POLL_MS, () => {
            this._poll();
            return GLib.SOURCE_CONTINUE;
        });
        this._selection = global.display.get_selection();
        this._ownerId = this._selection.connect('owner-changed', (selection, type, source) => {
            this._ownerChanged(type, source);
        });
        this._focus = global.display.get_focus_window();
        this._focusId = global.display.connect('notify::focus-window', () => this._focusChanged());
    }

    _stopEvents() {
        if (this._releaseWaitId) {
            GLib.source_remove(this._releaseWaitId);
            this._releaseWaitId = 0;
        }
        if (this._pollId) {
            GLib.source_remove(this._pollId);
            this._pollId = 0;
        }
        if (this._ownerId) {
            this._selection?.disconnect(this._ownerId);
            this._ownerId = 0;
        }
        this._selection = null;
        if (this._focusId) {
            global.display.disconnect(this._focusId);
            this._focusId = 0;
        }
        this._focus = null;
        this._keyboard = null;
    }

    _poll() {
        const [x, y, mods] = global.get_pointer();
        const buttons = mods & BUTTONS_MASK;
        for (const [button, mask] of BUTTONS) {
            const was = this._buttons & mask, now = buttons & mask;
            if (now !== was)
                this._client?.send({signal: now ? 'ButtonPressed' : 'ButtonReleased', button, x, y,
                    t: GLib.get_monotonic_time()});
        }
        this._buttons = buttons;
    }

    _ownerChanged(type, source) {
        let signal;
        if (type === Meta.SelectionType.SELECTION_PRIMARY)
            signal = 'PrimaryOwnerChanged';
        else if (type === Meta.SelectionType.SELECTION_CLIPBOARD)
            signal = 'ClipboardOwnerChanged';
        else
            return;
        // Report a press that the poll has not seen yet before the owner change, so the app sees them in order.
        this._poll();
        this._client?.send({signal, hasOwner: source !== null && source !== undefined,
            buttonDown: (global.get_pointer()[2] & BUTTONS_MASK) !== 0, t: GLib.get_monotonic_time()});
    }

    _focusChanged() {
        const w = global.display.get_focus_window();
        if (w === this._focus)
            return;
        this._focus = w;
        this._client?.send({signal: 'FocusChanged', window: describe(w), t: GLib.get_monotonic_time()});
    }
}

// {"id","pid","wmClass"} or null. No title, ever.
function describe(w) {
    if (!w)
        return null;
    const pid = w.get_pid();
    return {
        id: w.get_id(),
        pid: Number.isSafeInteger(pid) && pid > 0 ? pid : 0,
        wmClass: (w.get_wm_class() ?? '').replace(/[\u0000-\u001f\u007f-\u009f]/g, '').slice(0, MAX_WMCLASS),
    };
}

function ownUid() {
    const [, bytes] = GLib.file_get_contents('/proc/self/status');
    const m = /^Uid:\s+(\d+)/m.exec(decoder.decode(bytes));
    if (!m)
        throw new Error('cannot read own uid');
    return Number(m[1]);
}

function lstat(path) {
    return Gio.File.new_for_path(path).query_info('standard::type,unix::uid,unix::mode',
        Gio.FileQueryInfoFlags.NOFOLLOW_SYMLINKS, null);
}

// The socket directory must be a real directory (not a symlink) owned by this user with mode 0700. With create, a
// missing one is made first. Checked before and after the mode is set.
function checkDir(dir, create) {
    if (create && GLib.mkdir_with_parents(dir, 0o700) !== 0)
        throw new Error(`cannot create ${dir}`);
    const uid = ownUid();
    const check = () => {
        const info = lstat(dir);
        if (info.get_file_type() !== Gio.FileType.DIRECTORY || info.get_attribute_uint32('unix::uid') !== uid)
            throw new Error(`${dir} is not a directory of this user`);
        return info;
    };
    check();
    // mkdir_with_parents leaves an existing directory's mode alone.
    Gio.File.new_for_path(dir).set_attribute_uint32('unix::mode', 0o700, Gio.FileQueryInfoFlags.NOFOLLOW_SYMLINKS, null);
    const info = check();
    if ((info.get_attribute_uint32('unix::mode') & 0o7777) !== 0o700)
        throw new Error(`${dir} is not mode 0700`);
}

// The bound socket must be a socket owned by this user, then it is made owner-only.
function checkSocket(path) {
    const uid = ownUid();
    const info = lstat(path);
    if ((info.get_attribute_uint32('unix::mode') & 0o170000) !== 0o140000 || info.get_attribute_uint32('unix::uid') !== uid)
        throw new Error(`${path} is not a socket of this user`);
    Gio.File.new_for_path(path).set_attribute_uint32('unix::mode', 0o600, Gio.FileQueryInfoFlags.NOFOLLOW_SYMLINKS, null);
}

function removeFile(path) {
    try {
        Gio.File.new_for_path(path).delete(null);
    } catch (e) {
        if (!e.matches(Gio.IOErrorEnum, Gio.IOErrorEnum.NOT_FOUND))
            console.error(`${LOG} cannot remove ${path}: ${e.message}`);
    }
}
