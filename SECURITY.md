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
webhook key; none of those count as the phone. This keeps other users of the computer, sandboxed apps and containers on
the loopback away from the settings' secrets, commands and prompts; programs running as your own user can read the key,
as they can read `config.json`.

Do not put a proxy in front of the local port to reach it from another device. A proxy that serves it on the network
gives every device there the settings page and, with a signed-in browser or a key it adds itself, everything behind it,
so anyone on that network can add a command widget that runs any command; a proxy that also marks itself as the phone
(`X-PhoneBox-App`) lets them answer Claude Code permission prompts. It weakens the checks that keep web
pages away, too: a rewritten `Host` lets DNS rebinding through, and the `Sec-Fetch-Site` check no longer helps for
browsers that do not send it or for a proxy that drops it, as a hand-written WebSocket relay often does. To use
PhoneBox from another device, pair it over Wi-Fi or Tailscale instead.
