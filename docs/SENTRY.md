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
arm and disarm from the phone's own widget, from MQTT, or from this computer (a browser panel's widget or your own
scripts, below). A widget on another phone can show this one (set its **Phone** option to the device id that
**Settings › General › Sentry** lists for the phone), but only to view it: the computer takes arm, disarm and photo
commands from a phone for that phone itself only, so such a widget has no buttons.

### Settings

| Setting | Default | What it does |
|---|---|---|
| Motion sensitivity | 50 | 1 to 100: the higher, the smaller a change counts as motion. The phone counts the share of the picture that changed: about 25 % at 1, 3 % at 50 and 0.4 % at 100. A change of the whole picture's brightness (a lamp switched on, a cloud) is ignored. |
| Seconds between two alerts | 30 | 5 to 3600: the shortest time between two motion alerts (and between two tamper alerts) of one phone. The agent enforces it too and drops what comes sooner, by the phone's clock (see [Clocks](#the-phones-side-and-androids-limits)), so alerts the phone kept while the computer was out of reach still count when they arrive together. |
| Take a photo on motion | on | The phone sends a photo with each motion alert. |
| Warn when an armed phone is moved | on | The phone's accelerometer raises a tamper alert when the phone is moved or picked up for about 0.4 seconds while armed, at most once every 30 seconds. Off: tamper alerts are ignored. |
| Camera | front | The front camera (the screen's side, which faces the room on a desk panel) or the back one. |
| Events kept per phone | 200 | 10 to 1000. The oldest goes first; a lower number applies when it is saved. |
| Photos kept per phone | 20 | 1 to 100. The oldest goes first; a lower number deletes the extra photos from the disk when it is saved. |
| Show a notification on the panels | on | A banner on every panel for motion and tamper (see [Notifications](#notifications)). |
| MQTT: publish, retain the latest photo, commands, topic prefix | off, off, off, `phonebox/sentry` | See [MQTT and Home Assistant](#mqtt-and-home-assistant). |

The card also lists the phones that ran Sentry with their device ids, each with **Forget**, which deletes that phone's log and photos from
this computer.

## What the phone sends, and what the agent does with it

- **Motion**: counted only while the phone is armed and not within the cooldown of the previous one. It goes into the
  log, raises the notification, holds the `sentry-motion` rule trigger for 15 seconds and is published over MQTT.
- **Tamper**: the same, while **Warn when an armed phone is moved** is on.
- **Armed / disarmed**: the phone reports what it really does (it may fail to start its camera, Android may refuse the
  camera permission, or it may be disarmed on the phone itself), and the agent follows it. One exception keeps a late
  report from undoing a later decision: a report that is older (by the phone's clock, more than 10 seconds) than the
  last arm or disarm command is ignored. So a disarm made on the phone while the computer was out of reach undoes an arm
  sent before it, but not one sent after it.
- **Light, proximity, battery**: they update the phone's readings (shown in the status and published over MQTT at most
  once a minute) but are not kept in the log, which they would flood. The phone sends light and battery at most once a
  minute and proximity at most once in 5 seconds; a change held back meanwhile goes when that time is over.
- **Error**: kept in the log with its short text.
- **Photos**: JPEGs of at most 1.5 MB, stored as they came. Each stored photo also enters the log as a `snapshot` entry
  (the agent's own, with its reason, `motion`, `tamper` or `request`, as the detail).

Each phone may send 60 events, 30 sensor readings and 20 photos a minute; more are refused (429) until the minute is
over. The readings have a share of their own, so a sensor cannot crowd out the alerts. At most 32 phones are kept;
**Forget** one to make room.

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
  Disarm and Take photo for itself only (another phone's widget is view-only there).
- **From this computer**: scripts with the local key (`local-key` next to `config.json`, sent as `X-PhoneBox-Local`).

Do not put a proxy in front of the local port to reach it from another device: see [SECURITY.md](../SECURITY.md).

### The API

| Request | Who | What it does |
|---|---|---|
| `GET /api/sentry/status` | this computer, phones | Every phone: `device`, `name`, `model`, `armed`, `online`, `lastSeen`, `lastEvent`, `battery`, `light`, `proximity`, `snapshotCount`, `latestSnapshotAt`, `snapshotRequest`. `lastSeen` is the last request of any kind from the phone over USB or Wi-Fi (its panel's too), `online` that it came within a minute |
| `GET /api/sentry/events?device=<id>&limit=50` | this computer, phones | The log, newest first (every phone's without `device`); `limit` 1 to 1000. The types the phone sends, plus `snapshot` for each stored photo (its reason in `detail`) |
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
| `<prefix>/<device>/state` | yes | `armed`, `disarmed` or `offline` (no request from the phone, its Sentry service or its panel, for a minute) |
| `<prefix>/<device>/event` | no | `{"type":"motion","at":…,"value":0.42,"detail":…,"device":…,"receivedAt":…}`, each event (QoS 1) |
| `<prefix>/<device>/snapshot` | only with **Retain the latest photo** | the JPEG (QoS 1) |
| `<prefix>/<device>/sensors` | yes | `{"battery":…,"light":…,"proximity":…,"at":…}`, at most once a minute |

The state and the sensors are sent again with every new connection; events and photos that come while the broker is
unreachable are dropped.

A retained message stays on the broker until it is replaced or emptied, so the agent empties (an empty retained message)
what it retained once it should not be there any more: the photo when **Retain the latest photo** is turned off; the
state, the sensors and the photo of a phone you **Forget**; all three of every phone when publishing or Sentry is turned
off; and all three under the old prefix when the prefix changes. A change made while the broker is out of reach is
caught up with on the next connection. What remains on the broker is what the agent cannot know of: a change made while
the agent was not running, a broker you moved away from, or MQTT turned off altogether in **Settings › General › MQTT**.
Clear those on the broker (in Mosquitto, publish an empty retained message to the topic: `mosquitto_pub -r -n -t <topic>`).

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
  Android stopping the service all disarm the phone, and it tells the agent, which then shows it disarmed. When the
  computer cannot be reached, the phone keeps that disarm (also across a restart of the app) and sends it first when
  the computer answers again, from the service or from the panel; until the computer took it, the panel does not arm
  the camera on the computer's word, which still says "armed" from before.
- **When arming fails**: a camera permission refused, or Android refusing to start the camera service, is reported to
  the agent as a disarm with the reason, so it does not show the phone armed with nothing watching. The phone's own
  widget shows what its camera really does.
- **The detector**: CameraX analyses about 4 small frames a second against a running background, ignores the first
  seconds after arming while the exposure settles, and waits the cooldown between two alerts. Photos are at most 1600
  pixels on the long side and 1.5 MB.
- **Battery**: the camera streams while armed and the screen may stay on with the panel: keep the phone plugged in.
  PhoneBox holds no wakelock of its own. Some manufacturers stop background services aggressively: exempt PhoneBox
  from battery optimisation. Battery care (**Settings › General**) works as usual.
- **Out of reach**: while the computer cannot be reached the phone stays armed and keeps a few dozen alerts, the latest
  light, proximity and battery reading, and up to 3 photos, which it sends when the computer answers again; the oldest
  go first.
- **Offline**: the agent shows a phone offline when nothing came from it for a minute, its panel's requests included;
  the panel checks in every half minute while it is on screen. A disarmed phone whose panel is closed shows offline.
- **Clocks**: the phone's own clock is kept in each event (`at`) next to the agent's (`receivedAt`); the agent orders
  the log and judges "offline" by its own. The cooldown between alerts, and whether an armed or disarmed report came
  before or after a command, go by the phone's clock while it is believable (at most a minute ahead of the computer's
  and a day behind); otherwise by the agent's.
