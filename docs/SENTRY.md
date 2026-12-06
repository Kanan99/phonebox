# Sentry

Sentry turns a paired Android phone into a motion camera and sensor for while you are away from your desk. The phone
watches with its camera, takes a still photo when something moves (or when you ask for one), warns when it is picked up
or moved, and reports its light, proximity and battery readings. It sends all of it to the PhoneBox agent on your
computer, which keeps the events and photos, shows them on the panels, can run your rules on them and, if you want,
passes them on over MQTT. There is no live video, and the computer must be running: the phone talks only to the agent.

```
phone (camera, sensors) ──USB or Wi-Fi──▶ PhoneBox agent ──▶ panels (Sentry widget, notifications)
                                              │
                                              ├──▶ your rules (sentry-motion, sentry-tamper)
                                              ├──▶ an MQTT broker, if you turn it on (Home Assistant and others)
                                              └──▶ your other devices through Tailscale (the agent's own API)
```

## Set it up

1. Update the agent and the PhoneBox app on the phone. Sentry needs a phone with a Wi-Fi key of its own (pairing over
   USB or with the QR code gives one; an older pairing is traded for one by the updated app). The old shared Wi-Fi key
   proves no device, so it opens none of Sentry: the phone is told so (403) and stops its camera.
2. On the computer, open **Settings › General › Sentry** and turn on **Use paired phones as motion cameras**. Save.
3. On the phone, add a **Sentry** widget to a page (leave **Phone** empty, or write `this`, for this phone) and tap
   **Arm** on the phone itself. The first time, the app explains why it needs the camera and Android asks for it.
   Declined, nothing starts and the widget says why; after **Don't ask again** only Android's settings can allow it
   (**Settings › Apps › PhoneBox › Permissions › Camera**).
4. Android then shows a lasting notification, "PhoneBox Sentry is armed", with a **Disarm** button, for as long as the
   camera watches. Point the phone at what you want to watch and leave it on its charger.

The first arm has to be on the phone itself (see [Android's limits](#the-phones-side-and-androids-limits)). After that,
arm and disarm from the phone's widget, from another phone's widget (set its **Phone** option to the device id that
**Settings › General › Sentry** lists for the phone), from MQTT, or from your own scripts on this computer (below).

### Settings

| Setting | Default | What it does |
|---|---|---|
| Motion sensitivity | 50 | 1 to 100: the higher, the smaller a change counts as motion. The phone counts the share of the picture that changed: about 25 % at 1, 3 % at 50 and 0.4 % at 100. A change of the whole picture's brightness (a lamp switched on, a cloud) is ignored. |
| Seconds between two alerts | 30 | 5 to 3600: the shortest time between two motion alerts (and between two tamper alerts) of one phone. The agent enforces it too and drops what comes sooner. |
| Take a photo on motion | on | The phone sends a photo with each motion alert. |
| Warn when an armed phone is moved | on | The phone's accelerometer raises a tamper alert when the phone is moved or picked up for about 0.4 seconds while armed, at most once every 30 seconds. Off: tamper alerts are ignored. |
| Camera | front | The front camera (the screen's side, which faces the room on a desk panel) or the back one. |
| Events kept per phone | 200 | 10 to 1000. The oldest goes first. |
| Photos kept per phone | 20 | 1 to 100. The oldest goes first. |
| Show a notification on the panels | on | A banner on every panel for motion and tamper (see [Notifications](#notifications)). |
| MQTT: publish, retain the latest photo, commands, topic prefix | off, off, off, `phonebox/sentry` | See [MQTT and Home Assistant](#mqtt-and-home-assistant). |

The card also lists the phones that ran Sentry with their device ids, each with **Forget**, which deletes that phone's log and photos from
this computer.

## What the phone sends, and what the agent does with it

- **Motion**: counted only while the phone is armed and not within the cooldown of the previous one. It goes into the
  log, raises the notification, holds the `sentry-motion` rule trigger for 15 seconds and is published over MQTT.
- **Tamper**: the same, while **Warn when an armed phone is moved** is on.
- **Armed / disarmed**: the phone reports what it really does (it may fail to start its camera, or be disarmed on the
  phone itself), and the agent follows it.
- **Light, proximity, battery**: they update the phone's readings (shown in the status and published over MQTT at most
  once a minute) but are not kept in the log, which they would flood.
- **Error**: kept in the log with its short text.
- **Photos**: JPEGs of at most 1.5 MB, stored as they came.

Each phone may send 60 events and 20 photos a minute; more are refused (429) until the minute is over. At most 32
phones are kept; **Forget** one to make room.

## Notifications

With **Show a notification on the panels** on, motion shows "Motion at *phone*" (a warning) and tamper "*phone* was
moved" (an error) on every panel, like a webhook's notify. The screen is woken, except during the night screen's hours
(**Settings › Display › Night**), when the banner waits for the next touch. The name is the one **Settings › Phones**
gives the phone, else its model.

## Rules

Two rule triggers react to Sentry: **Sentry sees motion** (`sentry-motion`) and **a Sentry phone is moved**
(`sentry-tamper`). **Match** limits them to phones whose device id is the text or whose name contains it
(`hall|garage`); empty means any phone. `{detail}` is "motion at *phone*" or "*phone* was moved". A rule can show a page,
notify, push a value or run a shortcut, for example turn on a lamp through Home Assistant or MQTT.

## Remote viewing through Tailscale

The agent's API serves Sentry to this computer and to your paired phones; that is how you reach it from elsewhere:

- **From a phone**: pair it with this computer over Wi-Fi with Tailscale running on both (see the main guide). Its
  Sentry widget then works anywhere Tailscale reaches, showing any phone's state, latest photo and events, with Arm,
  Disarm and Take photo for itself.
- **From this computer**: scripts with the local key (`local-key` next to `config.json`, sent as `X-PhoneBox-Local`).

Do not put a proxy in front of the local port to reach it from another device: see [SECURITY.md](../SECURITY.md).

### The API

| Request | Who | What it does |
|---|---|---|
| `GET /api/sentry/status` | this computer, phones | Every phone: `device`, `name`, `model`, `armed`, `online`, `lastSeen`, `lastEvent`, `battery`, `light`, `proximity`, `snapshotCount`, `latestSnapshotAt`, `snapshotRequest` |
| `GET /api/sentry/events?device=<id>&limit=50` | this computer, phones | The log, newest first (every phone's without `device`); `limit` 1 to 1000 |
| `GET /api/sentry/snapshot/latest?device=<id>`, `GET /api/sentry/snapshot/<n>?device=<id>` | this computer, phones | A photo as `image/jpeg` (`n` 0 is the latest); 404 when there is none. Headers `X-Sentry-At`, `X-Sentry-Reason`, `X-Sentry-Device` |
| `POST /api/sentry/arm`, `/disarm`, `/snapshot` with `?device=<id>` | this computer (every phone without `device`), a phone (only itself) | Arm, disarm, or ask for a photo. Answers `{ "devices": [...] }` |
| `POST /api/sentry/forget?device=<id>` | this computer only | Deletes the phone's log and photos |
| `GET /api/sentry/state`, `POST /api/sentry/event`, `POST /api/sentry/snapshot?reason=…` with a JPEG | the phone's Sentry service | Its own state: `enabled`, `armed`, `sensitivity`, `cooldownSec`, `snapshotOnMotion`, `tamperAlert`, `camera`, `snapshotRequest`; an event `{ type, at, value?, detail? }` (at most 4 KB); a photo (`image/jpeg`, at most 1.5 MB; `reason=request` with the request's `id`, or an empty `id` for a photo taken on the phone) |

```sh
KEY=$(cat ~/.config/PhoneBox/local-key)            # Linux; see SECURITY.md for Windows and macOS
curl -s -H "X-PhoneBox-Local: $KEY" http://127.0.0.1:8765/api/sentry/status
curl -s -X POST -H "X-PhoneBox-Local: $KEY" http://127.0.0.1:8765/api/sentry/arm
curl -s -H "X-PhoneBox-Local: $KEY" -o latest.jpg "http://127.0.0.1:8765/api/sentry/snapshot/latest?device=<id>"
```

The webhook key opens none of these: it only sends (push, notify, goto, refresh). Photos are never served without a
key, and the panel's picture cookie does not open them.

## MQTT and Home Assistant

Sentry uses the broker set in **Settings › General › MQTT** ([MQTT.md](MQTT.md)), with its rules: the broker's
certificate is always checked, and a login travels without TLS only to a broker on this computer, the local network or
Tailscale. Both directions are off until you turn them on in **Settings › General › Sentry**.

With **Publish state, events and photos** on, the agent publishes, under the prefix (`phonebox/sentry` by default) and
the phone's device id:

| Topic | Retained | Payload |
|---|---|---|
| `<prefix>/<device>/state` | yes | `armed`, `disarmed` or `offline` (nothing heard from the phone for a minute) |
| `<prefix>/<device>/event` | no | `{"type":"motion","at":…,"value":0.42,"detail":…,"device":…,"receivedAt":…}`, each event (QoS 1) |
| `<prefix>/<device>/snapshot` | only with **Retain the latest photo** | the JPEG (QoS 1) |
| `<prefix>/<device>/sensors` | yes | `{"battery":…,"light":…,"proximity":…,"at":…}`, at most once a minute |

The state and the sensors are sent again with every new connection; events and photos that come while the broker is
unreachable are dropped.

With **Take arm, disarm and photo commands from MQTT** on, the agent subscribes to `<prefix>/+/cmd` and takes `arm`,
`disarm` or `snapshot` (nothing else, at most 16 bytes) for a phone that has run Sentry. A retained command is ignored,
so one left on the broker does not act again at every reconnect: publish commands without the retain flag.
**Whoever can publish to the broker can arm and disarm your phones**, and whoever can subscribe sees the photos: use a
broker with TLS, a login, and an access list that allows only you on these topics.

### Home Assistant

With the Mosquitto add-on as the broker, a few lines in `configuration.yaml` (replace `cam01` with the phone's device id):

```yaml
mqtt:
  binary_sensor:
    - name: "Hall phone armed"
      state_topic: "phonebox/sentry/cam01/state"
      payload_on: "armed"
      payload_off: "disarmed"
  sensor:
    - name: "Hall phone battery"
      state_topic: "phonebox/sentry/cam01/sensors"
      value_template: "{{ value_json.battery }}"
      unit_of_measurement: "%"
  image:
    - name: "Hall phone photo"
      image_topic: "phonebox/sentry/cam01/snapshot"
      content_type: "image/jpeg"
  button:
    - name: "Hall phone take photo"
      command_topic: "phonebox/sentry/cam01/cmd"
      payload_press: "snapshot"
  switch:
    - name: "Hall phone Sentry"
      state_topic: "phonebox/sentry/cam01/state"
      command_topic: "phonebox/sentry/cam01/cmd"
      state_on: "armed"
      state_off: "disarmed"
      payload_on: "arm"
      payload_off: "disarm"
```

An automation on `phonebox/sentry/cam01/event` (a `trigger: mqtt` with `value_json.type == 'motion'`) can then notify
your phone through the Home Assistant app, with the photo.

## Privacy

- Sentry is off by default, and nothing is kept for a phone while it is off.
- The camera is used only while the phone is armed, or for the one photo you ask for, with Android's lasting
  notification showing. The phone sends still photos (on motion, on tamper or on request), never video or sound.
- On the phone the photos are held only in memory, at most 3 waiting while the computer is out of reach (the oldest go
  first), and they go only to the paired computer, over the existing USB or Wi-Fi link with the phone's own key.
- On this computer events and photos are stored only in the `sentry` folder next to `config.json`: one folder per
  phone, named by a hash of its id, readable only by your user (0700 folders and 0600 files on macOS and Linux; your
  profile's permissions on Windows). They are bounded by **Events kept** and **Photos kept**, and **Forget** deletes a
  phone's.
- They are shown to your paired phones (over USB or the pinned, keyed Wi-Fi connection) and to this computer's
  signed-in settings page and scripts with the local key. They leave for elsewhere only through MQTT, when you turn it
  on.
- The log never contains the text a phone sends with an event; it notes arming, disarming and alerts with the phone's
  name.
- Mind the people you film: a camera in a shared home or a workplace can need their consent.

## The phone's side and Android's limits

- **Starting the camera**: Android 14 and later let an app start a camera service only while the app is on screen. So
  the first arm is a tap on the phone itself, with the panel showing. After that, arming from the computer or MQTT
  works while the panel is open or the service already runs; a phone whose panel is closed and whose service is
  stopped cannot start its camera, and shows as not armed once it reports so.
- **How a command arrives**: the agent tells the panels on its push channel at once, and each phone then reads its own
  state (`GET /api/sentry/state`, also every 10 seconds while the service runs). A disarm or a photo request reaches a
  running service within 10 seconds at most.
- **Disarming on the phone**: the notification's **Disarm** button, the widget, Sentry turned off on the computer, or
  Android stopping the service all disarm the phone, and it tells the agent, which then shows it disarmed.
- **The detector**: CameraX analyses about 4 small frames a second against a running background, ignores the first
  seconds after arming while the exposure settles, and waits the cooldown between two alerts. Photos are at most 1600
  pixels on the long side and 1.5 MB.
- **Battery**: the camera streams while armed and the screen may stay on with the panel: keep the phone plugged in.
  PhoneBox holds no wakelock of its own. Some manufacturers stop background services aggressively: exempt PhoneBox
  from battery optimisation. Battery care (**Settings › General**) works as usual.
- **Out of reach**: while the computer cannot be reached the phone stays armed and keeps a few events and up to 3
  photos, which it sends when the computer answers again; the oldest go first.
- **Clocks**: the phone's own clock is kept in each event (`at`) next to the agent's (`receivedAt`); the agent orders
  the log and judges "offline" (nothing for a minute) by its own.
