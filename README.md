# ShotFrame

A small recording overlay for [OBS Studio](https://obsproject.com) on Windows.
It shows you what OBS is recording, and it makes it hard to stop or pause a take
by accident.

![ShotFrame badge states](docs/media/1.0.0-badges.png)

- **Recording badge.** The live scene name, and while OBS records, a pulsing red dot and
  the running time. When the recording is paused, the badge turns amber and
  pulses, and the frame lines turn amber too.
- **Safe record keys.** One press starts a recording. To stop or pause, you must
  press the key **twice** within two seconds. After the first press the badge says
  *Press again to stop*.
- **Frame guide.** On a screen wider than 16:9 (an ultrawide, say), it dims the
  strips outside the centred 16:9 area, so you can see what is in the shot.
- **Camera outline.** It outlines the camera bubble of the live scene, so you
  know what it covers.
- **Never recorded.** Every overlay window is click-through, never takes focus,
  and is excluded from screen capture.
- **Light.** One 80 KB `.exe` file. It needs no installer and no runtime to download
  (it uses the .NET Framework 4 built into Windows 10 and 11). It uses about 13 MB
  of memory, and well under 1% CPU when idle.
- **Tray icon.** A thin-line icon that matches the Windows 11 tray. Its dot turns red
  while recording and becomes amber bars when paused.

## Install

1. Download `ShotFrame.exe` from the [latest release](https://github.com/Virus7976/obs-overlay/releases/latest).
2. Put it in a folder of its own, for example `Documents\ShotFrame`.
3. Run it. Windows may say *"Windows protected your PC"* because the file is not
   code-signed. Choose **More info**, then **Run anyway**.

On its first run, ShotFrame adds itself to the Start menu. After that,
`Ctrl+Alt+Shift+B` opens it from anywhere. If ShotFrame is already running, the
same key shows the frame. It also starts OBS if OBS is not running.

You will find it in the system tray. A left click shows or hides the frame. A right
click opens the menu: open the recordings folder, settings, *Start with Windows*,
and exit.

### OBS setup

ShotFrame talks to OBS through **obs-websocket**. It is built into OBS 28 and later.

1. In OBS, open **Tools > WebSocket Server Settings**.
2. Tick **Enable WebSocket server**.

That is all. ShotFrame reads the port and password from OBS's own settings.

Turn off OBS's own record and pause hotkeys (**Settings > Hotkeys**) so that
ShotFrame owns those keys. Otherwise, a key you press in another app can still stop
or pause your recording through OBS.

## Keys

| Keys | What it does |
| --- | --- |
| `Ctrl+Alt+Shift+R` | Start recording. While recording, press **twice** to stop |
| `Ctrl+Alt+Shift+P` | While recording, press **twice** to pause. While paused, press **once** to resume |
| `Ctrl+Alt+F` | Show or hide the frame guide. While recording, the badge stays on screen |
| `Ctrl+Alt+C` | Turn the camera bubble on or off in every scene where it is a bubble |
| `Ctrl+Alt+Shift+O` | Open the recordings folder with the newest video selected |
| `Ctrl+Alt+Shift+B` | Open ShotFrame from anywhere (a key on the Start menu shortcut) |

You can change each key in the settings. If another app already uses a key,
ShotFrame tells you on start.

## Settings

Choose **Settings** in the tray menu. This opens `settings.ini` in Notepad. Each line
has a comment that says what it does. Save the file, then choose **Reload settings**.

The settings you will most likely change:

- `camerasource`: the name of your camera source in OBS. The default is `Webcam`.
  The camera outline and the camera key look for this name.
- `cameraextras`: items whose names start with this text are turned on and off
  with the camera, for example a border around the bubble.
- `frame`: `auto` dims the side strips on screens wider than 16:9. `full` means
  OBS records the whole screen, so there are no strips.

The settings are stored in `%APPDATA%\ShotFrame`. To keep them next to the exe
instead (a portable setup), put a `settings.ini` beside `ShotFrame.exe`.

## Notes

- The frame guide is for the **primary** display.
- The camera outline assumes that your display capture fills the OBS canvas,
  scaled to fit the recorded area.
- On Windows 11, ShotFrame asks once for its tray icon to show on the taskbar
  instead of in the hidden overflow menu. If you hide it later, it stays hidden.

## Build from source

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

You do not need Visual Studio. The script uses the C# compiler that comes with
Windows, and it writes `dist\ShotFrame.exe` and the release zip.

`ShotFrame.exe --render <folder>` draws every badge state to PNG files without
opening a window.

## Licence

MIT. See [LICENSE](LICENSE).
