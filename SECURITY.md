# Security policy

Please report vulnerabilities through [GitHub private vulnerability reporting](https://github.com/ersinkoc/phonebox/security/advisories/new).
Include the affected version, operating system, connection mode (USB or paired Wi-Fi), reproduction steps and impact.
Do not include access tokens, pairing keys, calendar URLs or personal session transcripts.

Security fixes target the latest release. Install the latest agent and Android app together when a fix changes both sides.

PhoneBox can run shortcuts and control local applications. Keep the agent on loopback, its key-checked USB tunnel or its
authenticated, pinned-TLS Wi-Fi connection. Custom HTML widgets are sandboxed; they must use the documented widget messaging interface.

The local port (`127.0.0.1:8765`) answers only requests that carry the agent's local key (`X-PhoneBox-Local`, 32 random
bytes in the owner-only `local-key` file next to `config.json`) or a browser session token (`X-PhoneBox-Local-Session`).
A browser gets a session from a one-time login link valid for ten minutes (which hands the page a code good for thirty
seconds, traded for the token, so no token is left in the browser's history), or from the key pasted into the settings
page; the page keeps the token in its own storage, which is scoped to `127.0.0.1` and the port, and sends it as a
header. Before it does, the agent proves it is this PhoneBox: it answers a fresh random value with an HMAC keyed with the
session's hash, which only that agent stores (the sign-in box and the opener do the same with the key before they send
anything). This is checked before every request that carries the token, so another user's program that takes the port
while PhoneBox is down does not receive it from a tab left open; the page says so instead. Such a program would serve
pages on the same origin, though, and could read the stored token from them: so sessions do not outlive the agent. It
keeps only their hashes, in memory (at most 20), and every start ends them all. After PhoneBox restarts, sign in again
with the tray's or menu bar's Open Settings, a second start, the link printed in the terminal, or by pasting the key. It
is not a cookie: a browser sends a cookie for `127.0.0.1` to every port there, so another user's web server on the
loopback, opened once in the same browser, would collect it. Pictures the panel shows with `<img>` or a CSS
background cannot send a header: for those a separate HttpOnly, SameSite=Strict cookie, made from the session, opens
only `GET` of the panel's picture endpoints (shortcut and app icons, the wallpaper, media and Steam covers, radio and
Discord pictures); if another loopback server collects it, those pictures are all it shows. **Sign out all browsers**
(Settings › Advanced) ends every session and its picture cookie, and so does a restart; connections a session
still has open (the live stream, the trackpad's WebSocket) end with it. On Windows and macOS the
tray or menu bar icon and a second start of PhoneBox write the login link into an owner-only page in the config folder
and open that page, so the link never appears on a command line, which other users can read; on Linux, where the
browser is often a snap that cannot read that folder, the plain page opens and the link is printed on the terminal
only. The coding-agent hooks read the key from `local-auth.header` when they run. Without the key only the settings
page's static files, the Spotify sign-in's return and a bare `/api/info` answer, and the webhook endpoints take the
webhook key for sending only; none of those count as the phone. The webhook key (here and over Wi-Fi) opens
`POST`/`PUT /api/push/<key>`, `POST /api/notify`, `POST /api/goto/…` and `POST /api/refresh`: it cannot read or delete
pushed values, which can be MQTT sensor readings, takes `?token=` only on those sends, and cannot write a key that MQTT
fills (403). This keeps other users of the computer, sandboxed apps and containers on
the loopback away from the settings' secrets, commands and prompts; programs running as your own user can read the key,
as they can read `config.json`.

The coding-agent hooks (Claude Code, Codex, WorkBuddy, Cursor, Pi) make sure they reach this PhoneBox before they send the
key or the tool call, because any program, another user's included, can listen on `127.0.0.1:8765` while PhoneBox is
not running, and an answer from it would allow or rewrite the call. On Linux and macOS they use a Unix socket instead of
the port, `run/agent.sock` in the config folder (`agent-<port>.sock` for another `--port`), in a `run` folder that must
be the user's own and `0700` (PhoneBox makes it so, and refuses a folder that is a link, not private, or not the user's;
a config folder the group may write to, as umask 002 makes them, is closed first, and one that cannot be closed is
refused); no other user can create or open a file there, and a socket file left by a crash is replaced at the next
start. When no socket can be made, the hooks use TLS as on Windows. On Windows, and for hooks in WSL that reach the Windows agent, they use HTTPS on
a loopback port of their own (the local port plus two, `8767`, one more if that is the Wi-Fi port, the next free one if another program holds it;
any port is as safe, as the pin proves the agent) with the agent's
certificate, and pin its public key (`curl -k --pinnedpubkey sha256//…`: `-k` skips only the certificate authority, the
pin is checked anyway, before anything is sent); a program on that port has no private key to complete the handshake
with. curl.exe in Windows supports the pin from 7.58.1 (Windows 10 first shipped 7.55.1; updated Windows has 8.x), and an
older one fails without sending anything. Cursor's Windows hook (PowerShell) posts with curl.exe for the same reason,
and the Pi extension pins the key in Node or connects to the socket. Either listener serves only `POST /api/hooks/…`
with the local key, nothing else and nothing from a browser. A hook that cannot reach the agent this way prints nothing
and the coding agent asks in its own window, as with PhoneBox closed. Hooks installed by earlier versions are rewritten
at the next start (in a WSL distro once it runs).

Do not put a proxy in front of the local port to reach it from another device. A proxy that serves it on the network
gives every device there the settings page and, with a signed-in browser or a key it adds itself, everything behind it,
so anyone on that network can add a command widget that runs any command; a proxy that also marks itself as the phone
(`X-PhoneBox-App`) lets them answer Claude Code permission prompts. It weakens the checks that keep web
pages away, too: a rewritten `Host` lets DNS rebinding through, and the `Sec-Fetch-Site` check no longer helps for
browsers that do not send it or for a proxy that drops it, as a hand-written WebSocket relay often does. To use
PhoneBox from another device, pair it over Wi-Fi or Tailscale instead.

## Phone keys

Over Wi-Fi each Android phone has a key of its own: 32 random bytes handed over once, over the USB tunnel or in answer
to a one-time pairing code, over TLS pinned to the agent's certificate. The agent keeps only each key's SHA-256, in the
owner-only `phones.json` next to `config.json`, and finds a request's phone by the hash of its key (compared in fixed
time). The device id that phone's pages, widget permissions and the phone list go by comes from that record; what the
request names in `X-PhoneBox-Device` is replaced. **Revoke** (Settings › General › Wi-Fi & Tailscale, local port
only) refuses the key at once and ends that phone's open streams and WebSockets. A phone over USB is still known by the
id it sends: it holds the USB key, which proves the app on the phone plugged into this computer.

Phones paired before keys were per phone hold one shared key (`lan.token`). It keeps working while **Accept the old
shared key** is on (the default for now, since the agent cannot know which phones still hold it), and a phone using it
can trade it once for a key of its own (`POST /api/pair/upgrade`) without pairing again; the updated app does this on
its own. While the shared key is accepted, whoever holds a copy of it can do the same under any device id, so a trade
needs a device id, is refused for a device that already uses a key of its own, gives one key per device, and traded keys
have a limit of their own (16 of the 64). Turn the shared key off once Settings shows it unused: that ends what is
still open with it and revokes traded keys never used, but not traded keys in use (Settings shows how each key was
made, to revoke any you do not know); **New key (unpair phones)** replaces it and revokes every phone's key. A pairing
by QR code or over USB gets a key of its own only from an app that says it keeps one and names its device; an older app
gets the shared key while it is accepted, and is asked to update otherwise. A revoke that could not be written to
`phones.json` holds until a restart; Settings says so and the agent keeps trying to write it. The iOS app still receives the shared key while it is accepted: its USB cable link proves the computer
with an HMAC over the key the iPhone holds, which a hash cannot produce.

## How updates are checked

The agent updates itself and the phone app from the GitHub release named in Settings › General › Updates. Every file it
installs from there (the agent zip on Windows and Linux, the disk image on macOS, the phone app) must be listed in the
release's `SHA256SUMS-<version>.txt` and match it; a copy that does not match is deleted, fetched once more and then
refused. A release without that file, or whose file does not list the download, is never installed: the Updates card
says why. The checksum file comes from the same release as the files it lists, so it proves a download is complete and
unchanged on its way, not who published it. On top of that:

- macOS: the new `PhoneBox.app` must pass `codesign --verify` and be signed by the same identity as the running one.
- Android: the phone refuses an app signed with a different key, and the agent never uninstalls the app to force one.
- Windows and Linux: the zip has no signature of its own that the agent checks, so these rest on the checksum file and
  on access to the GitHub release. Every release also carries a build provenance attestation
  (`PhoneBox-<version>.intoto.jsonl`, also checkable with `gh attestation verify`), which the agent does not check.

A signature over the checksum file, made with a key that never leaves the maintainer, is prepared but off: the agent has
a hook for it (`UpdateService.SumsPublicKey` and `VerifySumsSignatureAsync`) and no key is built in, so it is skipped
with a note in the log. .NET 10 offers Ed25519 only inside its composite post-quantum signatures, not for minisign's
signatures, and PhoneBox does not add a crypto library for it, so the check itself is not written yet; once a key is
built in, an agent that cannot check the signature refuses the update rather than skip it. `release.yml` has the
matching signing step, commented out, with what the maintainer must do first.
