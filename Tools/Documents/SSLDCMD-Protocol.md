# SSLDCMD — SoftSled Command Channel Protocol (v1, design)

Status: stage 1 (hello/ping/get) + app launching IMPLEMENTED (2026-11-16);
set/other actions/subscribe still design. Transport spike confirmed 2026-11-16
(`Tools/SsldCmdTest`: host → session 36 on `EH-Tcp#1` → `ACK:hello`).

## 1. Purpose and scope

Let software on the WMC host — chiefly a WMC Extras add-in running in the
extender's session — query and change SoftSled client behaviour (zoom, A/V
sync, display options, …) and get notified of client state changes.

Out of scope: anything WMC already owns (navigation, playback control, volume
via avctrl), arbitrary config writes, credentials, file access.

## 2. Transport

* RDP **static virtual channel** `SSLDCMD` (7-char limit), registered by the
  client at connect. Negotiated on the extender's `EH-Tcp` listener (confirmed).
* Host side opens it with `WTSVirtualChannelOpen(WTS_CURRENT_SERVER_HANDLE,
  sessionId, "SSLDCMD")`. An add-in inside the extender session uses
  `WTS_CURRENT_SESSION`; elevated tools elsewhere use the Mcx session id.
* **Detection:** on a real Xbox / Linksys extender (or an old SoftSled) the
  open fails (`err=1`). That *is* the "not a SoftSled client" signal — the
  add-in must hide its UI then, never error.
* **Chunking:** the client receives each host write fully reassembled (FreeRDP
  first/last flags). The host does **not**: `WTSVirtualChannelRead` returns
  ≤1600-byte chunks. Every message therefore carries its own length (§3) and
  the host library reassembles. One SoftSled `VirtualChannelWrite` = one message.
* Max message size: 64 KiB (both directions). Larger → reject / drop.

## 3. Framing

Little-endian, 16-byte fixed header, then body.

| Off | Size | Field       | Notes |
|----:|-----:|-------------|-------|
| 0   | 4    | magic       | ASCII `SSLD` |
| 4   | 1    | version     | `1` |
| 5   | 1    | type        | 1 = Request, 2 = Response, 3 = Event |
| 6   | 2    | flags       | reserved, send 0, ignore on receive |
| 8   | 4    | requestId   | chosen by requester, echoed in Response; 0 for Event |
| 12  | 4    | bodyLength  | bytes of body following the header |

**Body** = UTF-8 text, `\n`-separated lines:

* **Request:** line 1 = command name; following lines = `key=value`.
* **Response:** line 1 = `ok` or `error <code> <message>`; then `key=value`.
* **Event:** line 1 = event name; then `key=value`.

Values are raw to end-of-line (no escaping; `\n` and `\r` are illegal in
values). Keys are lowercase dotted (`avsync.trimms`… see §5 — canonical
spelling is case-insensitive on receive). Unknown keys in Responses/Events
**must be ignored** (forward compatibility).

Why text-in-binary-frame: the header gives reliable reassembly and request
matching; the text body stays readable in `[ssldcmd]` logs and needs no JSON
library on a .NET 4.0 host.

Requests with a bad magic/version get `error 6` (if parseable) or are dropped
and logged.

## 4. Commands (host → client)

| Command      | Request keys                 | Response keys |
|--------------|------------------------------|---------------|
| `hello`      | `protocol=1`, `app=<name>`   | `protocol`, `product=SoftSled`, `version`, `arch` (x64/x86), `commands` (csv), `actions` (csv), `settings` (csv), `events` (csv) |
| `apps`       | —                            | `count`, then per app i: `app.<i>.id`, `app.<i>.name`, `app.<i>.fav` (true/false: show on Start menu), `app.<i>.tile` (tile content hash); `running` (id or empty) |
| `tile`       | `id` (app id or `_all` = the All-apps tile), `variant` (`focus`/`inactive`), `offset` | `hash`, `total` (PNG bytes), `offset`, `data` (base64, about 1 KiB raw per piece, so that each reply fits one 1600-byte channel packet: a Win7 host silently loses part of longer replies that arrive quickly). Repeat with offset += chunk until offset == total. 640×360 PNG; inactive = dimmed greyscale |
| `get`        | `keys=<csv>` (omit = all readable) | one `key=value` per key |
| `set`        | one or more `key=value`      | the resulting value of each key + `<key>.applied=now\|nextmedia\|reconnect` |
| `action`     | `name=<action>` + args       | action-specific |
| `subscribe`  | `events=<csv>` (empty = none) | `events=<csv actually subscribed>` |
| `ping`       | —                            | — (`ok`) |

`set` is **all-or-nothing**: validate every key first; if any fails, apply
none and return the first error with `key=<offending key>`.

### Actions (v1)

| `name=`              | Args              | Effect |
|----------------------|-------------------|--------|
| `avsync.nudge`       | `deltams=<int>`   | same as Ctrl+] / Ctrl+[ (`NudgeAvSync`); returns `avsync.trimms` |
| `display.togglefullscreen` | —           | same as F11 (transient, not persisted) |
| `osd.message`        | `text=`, `ms=` (default 3000, max 10000) | show a short toast over the session (lets the add-in confirm actions on the TV) |
| `diag.mark`          | `text=`           | write a marker line into the SoftSled log (for correlating host-side tests) |
| `app.launch`         | `id=`             | **implemented.** Start a configured local app (§4.1); returns `pid` (0 = untracked, e.g. URL), `name`. Errors: 3 unknown id (`key=id`), 4 start failed, 7 another app is in front |

### 4.1 Local app launching

The client keeps a user-managed list (`SoftSledConfig.LaunchableApps`, edited
on SoftSled's Settings > Apps page): id (8 hex), name, path (exe / .lnk /
script / URL), arguments, working dir, "step aside while running". The host
can only list (`apps`) and launch **by id** — never supply a path — so it can't
run arbitrary programs on the client.

While an app with "step aside" runs, SoftSled minimizes WITHOUT dropping the
RDP session, and stops forwarding remote input to WMC (Raw Input is
INPUTSINK). It comes back when the app exits (if it ran ≥5 s — quicker exits
are treated as launcher stubs), when the user restores it by hand, or on the
remote's Green button. Host side: the SoftSled Features add-in (`Tools/WmcAddIn`):
* **Start-menu strip** ("Extender Apps"). Win7 lists strips only from HKLM, so
  install.ps1 registers the empty strip for all users; a Background entry
  point at Media Center startup writes each extender's TILES per user (HKCU
  Extensibility Entry Points + Categories, same layout RegisterMCEApp uses,
  written directly to avoid its install prompt; tile order = TimeStamp order): favourites (or all
  apps if none), max 5 tiles; with more apps than fit, 4 + an "All apps" tile.
  Tiles cached at `%LOCALAPPDATA%\SoftSled\Tiles\<id>-<hash>-f|i.png` and
  registered with `ImageUrl`/`InactiveImageUrl`; rewritten only when they
  change, and Media Center's refresh event is signalled (else: next connect).
* **All apps page** (MCML, from the strip's last tile or Extras): wrapping grid,
  greyscale → colour on focus, OK launches.
* Add-in log: `%LOCALAPPDATA%\SoftSled\addin.log` of the extender user.

## 5. Settings registry (v1 whitelist)

Only these keys exist. Anything else → `error 2`. `RdpLoginPassword`, paths,
pairing state etc. are never exposed.

| Key                        | Type / range              | R/W | Applies   | Backing |
|----------------------------|---------------------------|-----|-----------|---------|
| `avsync.trimms`            | int −3000..3000           | RW  | now (per media, resets on next media — by design, see A/V-sync notes) | `_extSyncController` live trim |
| `avsync.baselinems`        | int −3000..3000           | RW  | nextmedia, persisted | `AudioSyncOffsetMs` |
| `video.jitterbufferms`     | int 0..2000               | RW  | nextmedia, persisted | `VideoJitterBufferMs` |
| `video.zoom`               | `auto\|normal\|stretchsides\|stretchtopbottom\|dynamic` | RW | now, session only | `auto` = follow WMC's zoom signal (`OnZoomModeChanged`); others override `VideoImage.Stretch` until set back to `auto` or session end |
| `video.acceleration3d`     | bool                      | RW  | reconnect, persisted | `Enable3DAcceleration` |
| `display.fullscreen`       | bool                      | RW  | now, session only | `ShellWindow.ApplyFullScreen` |
| `display.overscan`         | bool                      | RW  | now if cheap else reconnect, persisted | `EnableOverscanMargin` |
| `audio.uisounds`           | bool                      | RW  | now, persisted | `EnableUiSounds` |
| `playback.state`           | `idle\|playing\|paused`   | R   | — | media controller |
| `playback.codec`           | string (e.g. `H264`)      | R   | — | controller |
| `playback.fps`             | number                    | R   | — | controller |
| `avsync.contentoffsetms`   | int                       | R   | — | B57 content offset (diagnostic) |
| `session.resolution`       | `WxH`                     | R   | — | RDP framebuffer size |
| `app.running`              | app id or empty           | R   | — | AppLauncher |

Bools are `true`/`false`. Writes to R keys → `error 5`. A playback key read
with nothing playing returns an empty value, not an error.

"Persisted" = written to config via `SoftSledConfigManager` (same as the
settings page). "Session only" = forgotten on disconnect.

## 6. Events (client → host, only after `subscribe`)

| Event              | Keys |
|--------------------|------|
| `playback.changed` | `playback.state`, `playback.codec`, `playback.fps` |
| `avsync.changed`   | `avsync.trimms` (fired on nudge from any source, and on per-media reset) |
| `video.zoomchanged`| `video.zoom`, `wmc=<mode WMC signalled>` |
| `setting.changed`  | `key`, `value` (a whitelisted setting changed via the local settings page) |

Subscriptions are per channel lifetime; reset on disconnect.

## 7. Error codes

| Code | Meaning |
|-----:|---------|
| 1 | unknown command / action |
| 2 | unknown key |
| 3 | bad value (type or range) |
| 4 | not available now (e.g. no media controller) |
| 5 | read-only |
| 6 | unsupported protocol version / malformed frame |
| 7 | busy / rate-limited |
| 9 | internal error (message has detail; full trace in client log) |

## 8. Versioning

* `version` in the header and `protocol` in `hello` are the same number.
* Additive changes (new command, setting, event, response key) do **not**
  bump the version — discover them via `hello`'s csv lists.
* Changing the meaning/format of anything existing bumps it. The client
  answers `hello` with the highest version both sides support; v1 clients
  reject other versions with `error 6`.

## 9. Client implementation notes (SoftSled)

* New `Components/VirtualChannel/VirtualChannelSsldCmdHandler.cs`, same shape
  as the other handlers (`ProcessData(byte[])`, `VirtualChannelSend` event),
  replacing the spike echo in `ExtenderSessionControl`.
* `DataReceived` fires on the FreeRDP thread: parse there, but marshal any
  UI/WPF work (zoom, fullscreen, toast) to the Dispatcher and send the
  Response **after** the apply completes. Never block the FreeRDP thread on
  the Dispatcher (`BeginInvoke` + respond from the UI callback).
* Settings registry = a table of `{key, type, range, readOnly, applies,
  getter, setter}` so `hello`/`get`/validation all come from one place.
* Logging: `[ssldcmd]` lines behind a new `LogSsldCmdChannel` toggle (default
  off), like the other per-channel toggles; errors always logged.
* Rate limit: >2000 requests/s → `error 7` (protects against a runaway add-in).
* Optional kill switch: config `EnableHostCommands` (default on) — when off,
  don't register the channel at all, so the add-in sees "not SoftSled".

## 10. Host library

Single file `SsldClient.cs`, .NET 4.0, no dependencies (shared by the test
tool and the add-in):

* `SsldClient.TryOpen(int sessionId = WTS_CURRENT_SESSION)` → null if the
  channel isn't there.
* Background reader thread: reassembles chunks by header, routes Responses
  to waiters by `requestId`, raises `EventReceived` for Events.
* `Response Request(string command, IDictionary<string,string> args, int timeoutMs = 2000)`
  plus helpers `Get`, `Set`, `Action`, `Subscribe`.
* `SsldCmdTest` becomes a CLI over it: `hello`, `get [keys]`, `set k=v …`,
  `action name k=v …`, `watch` (subscribe + print events).

Security: the channel is reachable only by processes in the extender session
or admins on the host (WTS permissions), and the client exposes only the
whitelist above — no config paths, credentials or file I/O.

## 11. Suggested build order

1. Framing + `hello`/`ping`/`get` + `SsldClient` + CLI (proves the plumbing).
2. `set` for `avsync.trimms`, `video.zoom`, `display.fullscreen`, then the
   persisted settings.
3. Actions (`osd.message` needs a small toast element in the session view).
4. `subscribe` + events.
5. The WMC add-in (MCML) — separate project; first confirms it can open the
   channel as the `Mcx1-<host>` user (still unverified).
