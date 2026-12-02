# Changelog

## 1.0.0

![Badge states](https://raw.githubusercontent.com/Virus7976/obs-overlay/v1.0.0/docs/media/1.0.0-badges.png)

First release.

- A recording badge with a pulsing red dot and the running time. When paused, the badge and the frame lines turn amber and pulse.
- Safe record keys. Start takes one press. Stop and pause take two presses within two seconds, so a stray key cannot end or pause a take.
- A frame guide that dims the area outside the recorded 16:9 part of a wider screen.
- A camera bubble outline, and a key that turns the camera on or off across scenes.
- A key that opens the recordings folder with the newest video selected.
- Every overlay window is excluded from screen capture and lets clicks pass through.
- A Start menu shortcut with `Ctrl+Alt+Shift+B` and a *Start with Windows* switch.
- A tray icon in the thin-line style of the Windows 11 tray. Its dot turns red while recording and becomes amber bars when paused. Windows 11 shows it on the taskbar, not in the hidden overflow menu.
- Light: an 80 KB exe that uses about 13 MB of memory and well under 1% CPU when idle.
- Starts OBS if it is not running. Reads the OBS websocket port and password from OBS.
- One small exe with no installer. It uses the .NET Framework built into Windows.
