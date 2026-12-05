# BlueHop

AirPods-style automatic switching for **any** Bluetooth headphones, across Windows PCs and Android phones.

Start playing something on another device and your headphones move there. The device that had them pauses
and lets go, and the new one connects. A call coming in on the phone pulls them over too. Headphones without
multipoint are handed over (disconnect, then connect). Headphones that already have multipoint stay connected
to both devices, and BlueHop just pauses the other device so the headphones follow the new sound.

## Screenshots

| Windows 11 taskbar flyout | Android (Material You, light / dark / settings / setup) |
|---|---|
| <img src="docs/windows-flyout.png" width="300"> | <img src="docs/android.png" width="560"> |

## How it works

Every device runs BlueHop, and the devices reach each other three ways at once. Bluetooth is the main one, the
same idea Apple uses for AirPods (Continuity: short Bluetooth LE advertisements that nearby devices simply hear,
with iCloud as the fallback); Wi-Fi and the internet are backups:

| Path | When it's used | Speed |
|---|---|---|
| **Bluetooth between your devices** (main) | Devices near each other; works with no network at all | Fast, no connection to set up |
| **Same Wi-Fi / network** (backup) | Devices on one network (UDP port 47810) | Fast |
| **Internet relay** (backup) | Different networks, phone on mobile data, anywhere with internet | About 1 s extra |

Every message is signed with your **pair code** (HMAC-SHA256), so other people's BlueHop devices are ignored. A
message goes out on every available path and the receiver drops the copies. Each device in the list shows a ✓ or ✗
for Bluetooth, Wi-Fi and Internet, so you can see which ways it is reachable right now. The marks follow changes within a
second or two: each device says in its Bluetooth beacon and hellos whether it still has a local network and an
internet relay connection; a device that loses its network shows ✗ at once; and the relay connection is checked by
watching our own messages come back (a silent dead connection is reconnected within ~5 s instead of ~100 s).

* Bluetooth beacons: each device constantly advertises a 24-byte signed beacon (manufacturer data) saying whether
  it is playing, on a call, and which headphones it has. A handoff ("I want them", "released", "busy") is put in the
  beacon for 5 s. Nothing has to connect, so there is nothing to fail; every nearby device in the group just hears it.
  The format is in `windows/Beacon.cs` (identical in `Beacon.kt`). Devices also keep a GATT link for the full status
  (device names, headphone lists) every 1–5 min. Some older PC Bluetooth adapters can only send ("Send only" in Settings).
* Internet: the devices meet on an [ntfy](https://ntfy.sh) topic named from a hash of the pair code. Every message is
  AES-256-GCM encrypted with a key from the pair code, so the relay only sees ciphertext; messages are sent with
  `Cache: no` so the server doesn't keep them. The free ntfy.sh server allows a few messages a minute, so status
  it is used only for devices nothing else reaches (see Battery). Use your own ntfy server by setting `RelayServer` in
  `%LOCALAPPDATA%\BlueHop\settings.json`. Each of the three ways (Wi-Fi, Bluetooth, internet) can be switched off in Settings; at least one stays on.

### Battery

Like Apple's Continuity, BlueHop is cheap while nothing is happening and fast around a switch:

* **Idle** (phone screen off and nothing playing; PC not playing): Bluetooth scanning runs in low-power mode inside
  the Bluetooth chip (only our own devices wake the phone), the beacon goes out once a second instead of 10 times,
  Wi-Fi isn't kept awake, hellos go every 15 s (phone) / 10 s (PC), and the app checks things every 2 s (phone) /
  4 s (PC) instead of several times a second.
* **Active** (screen on, sound starting or playing, a call, or a switch message just arrived): everything goes back
  to full speed at once. Android tells BlueHop when an app starts playing or a call rings, so nothing has to poll.
  Handoff beacons go out every 100 ms for 5 s, which a phone in low-power scanning still hears.
* **Internet relay only when needed:** like iCloud for AirPods, the relay is used only for devices that Bluetooth and
  Wi-Fi can't reach (hello every 5–10 min, handoffs immediately), not as a heartbeat. The free ntfy.sh server allows
  250 messages a day per internet address; BlueHop keeps 50 of them for handoffs and stops when the server says the
  limit is reached (Settings shows when it's back). Nearby devices show Internet ✓ when both are connected to the relay.
* Each hello says how often the next one will come, so the other devices keep the ✓ marks right in both modes.

| Event | What happens |
|---|---|
| Sound plays here for ~1.5 s and the headphones are on another device | That device pauses and lets go, this one connects. It doesn't matter whether the other device is playing: the newest sound wins, like AirPods. The device that lost them shows a quiet "moved to …" notice; tap it to take them back |
| Sound plays here but no device has the headphones (switched off, in the case, away) | One invisible connect try (no icon change, no notification). If they don't answer, the next try waits 20 s, then 40 s, 80 s… up to 10 min; sound starting after a minute of silence gets one try straight away, and the wait resets once the headphones show up anywhere |
| The other device's sound can't be paused (keeps playing after it lost the headphones) | It doesn't pull them back until its sound stops and starts again (no ping-pong) |
| A call starts on the phone (ringing or in a call), or on the PC (an app opens the microphone: Teams, Zoom, WhatsApp…) | That device takes the headphones and the other one pauses |
| A call is already going on one device when something starts on the other (a second call, a video) | The ongoing call keeps the headphones. The other device shows a quiet "is on a call" notice; tapping it takes them anyway |
| Tray-icon click / "Headphones here" Quick Settings tile | Take them now |

After every switch a small pop-up (Windows, bottom right) or notification (Android) says whether it worked
("Buds switched to this PC" ✓ or "Couldn't switch …" ✗) and disappears after 4 s.

The tray icon / status-bar icon shows the state on its own:

| Icon | Meaning |
|---|---|
| Headphones with a green ✓ | Headphones are connected here |
| Faded headphones with a blue → | Headphones are on another of your devices |
| Amber circling arrows | Switching right now |
| Faded headphones with a red ! | Can't reach any of your other devices |
| Faded headphones | No headphones connected anywhere |

* **Windows** connects and disconnects headphones the same way the Connect/Disconnect buttons in Windows Settings
  do (the Bluetooth audio driver's one-shot reconnect/disconnect property). Some drivers ignore that request; Intel's
  Bluetooth audio offload, for one, accepts the disconnect but does nothing. When the link hasn't changed after 2–3 s,
  BlueHop switches the device's audio services (A2DP, and hands-free if the device has it) off, which drops the link,
  and back on to connect it again. It remembers what it switched off (`%LOCALAPPDATA%\BlueHop\services-off.txt`), so
  the next connect turns them back on even after a restart. It pauses playback through Windows' media controls first.
* **Android** has no public API for this. BlueHop first tries the phone's hidden profile connect/disconnect
  (works on many phones up to Android 12). If that's blocked, it briefly **restarts Bluetooth**: switching Bluetooth
  off releases the headphones, and switching it back on makes the phone reconnect them. A smartwatch or car
  connected to the phone drops for a few seconds when that happens. The restart is used only when another device
  has just let go of the headphones or you tapped *Use on this phone*. While you're playing on the phone speaker and
  the headphones are away, BlueHop only makes a gentle connect try every 15 s and never restarts Bluetooth. Only apps targeting Android 12L (SDK 32) are
  still allowed to toggle Bluetooth, so the APK is sideload-only (Google Play requires a newer target).

## Install

**Windows:** download `BlueHop-Windows-0.6.2.zip` (6.6 MB) from [Releases](https://github.com/ganpatig/BlueHop/releases), unzip it anywhere and run `BlueHop.exe`. It uses the
[.NET Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) 10 or newer; if a PC doesn't have it, Windows
shows a link to install it (`winget install Microsoft.DotNet.DesktopRuntime.10`). The first start opens Settings with your pair code and turns on start-with-Windows. Click **Allow** next to
*Network access* to add the firewall rule (UDP 47810, local network only). After that BlueHop lives in the taskbar
corner: click the headphones icon for the flyout, right-click for a quick menu.

**Android:** install `BlueHop-0.6.2.apk` from [Releases](https://github.com/ganpatig/BlueHop/releases), type the pair code from the PC, allow "Nearby devices", and tap
**Allow** on *Keep BlueHop running*. Optional: Settings → *Add Quick Settings tile*.

**More PCs:** every device in a group shares one pair code. On the second laptop open Settings → *Join your other
devices*, type the code shown on the first PC (or on the phone) and click **Join**.

The headphones must be paired with every device (once, in normal Bluetooth settings). The devices don't need to share
a network: nearby devices also talk over Bluetooth, and any devices with internet talk through the relay.

## Limits

* Switching takes about 2–5 s (one device disconnects, the other connects). With multipoint headphones it's instant.
* iPhone/iPad can't take part: iOS gives apps no control over Bluetooth connections.
* Detecting sound on Windows uses the default output's level, so a long notification sound can count as playback.
  Turn off "Switch automatically" in the tray menu to switch only by hand.

## Build

* Windows (WPF, Fluent theme): `cd windows && dotnet publish -c Release -r win-x64 -o ../dist/BlueHop-Windows`
  (a folder, not single-file: WPF's DirectWrite part can't load from a single-file bundle)
  * `BlueHop.exe --list | --connect <name|MAC> | --disconnect <name|MAC>`: test the Bluetooth control from a console.
* Android (Jetpack Compose, Material 3): `cd android && ./gradlew assembleDebug :app:testDebugUnitTest`.
  `adb shell am start -n dev.bluehop/.MainActivity --ez demo true` shows sample data for screenshots.
* Android unit tests check the packet format
  and the Bluetooth beacon against vectors produced by `BlueHop.exe --vector` and `--beacon-vector`.

Logs: `%LOCALAPPDATA%\BlueHop\bluehop.log` on Windows, `adb logcat -s BlueHop` on Android.
