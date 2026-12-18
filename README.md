# xEmulator

Fast, ad-free Windows Android game launcher built on the official Android Emulator (WHPX + Vulkan/OpenGL hardware GPU acceleration), designed for playing Android games on PC in **True Borderless Fullscreen** or **Maximized Window**.

> **Fresh PC setup:** Follow the [xEmulator Setup Guide](Guide.md) to install virtualization support, Android Studio/SDK, create an AVD, clone, build, and configure the launcher.

## Highlights

- **True Fullscreen & Maximized Window (`F11`)**: Switch seamlessly between zero-chrome borderless fullscreen (16:9 1080p landscape, no black bars, hidden side toolbar) and a dark-themed maximized window anytime.
- **Instant Quick Boot**: Uses Android Emulator Quick Boot snapshots to resume your gaming session in seconds, with automatic state save on exit.
- **AMD + NVIDIA Hardware Acceleration**: Tuned for AMD Ryzen (WHPX virtualization) + NVIDIA discrete GPUs (`-gpu host`), including one-click Windows High-Performance GPU pinning so the emulator always runs on your NVIDIA GPU instead of integrated graphics.
- **Mouse-as-Thumbs Ergonomics**:
  - Left-click, hold, and drag map directly to zero-latency thumb tap, long-press, and swipe.
  - `Ctrl + Drag` for two-thumb pinch-to-zoom.
  - Mouse Side Button 1 (`Back`) / Right-Click → Android Back, Side Button 2 → Android Home.
  - Optional **Two-Thumb Keyboard Overlay (`F9`)**: Use `WASD` as a left-thumb virtual joystick + customizable screen tap/swipe bindings while your mouse acts as your right thumb.
- **Auto-Hiding Floating Gaming HUD**: Hover the top center edge (or press `Alt+G`) for one-click Back, Home, Apps, Fullscreen/Maximized toggle, Keymap toggle, Volume, Screenshot, Save Snapshot, and Return to Launcher.
- **Game Library & APK Installer**: Launch installed games with one click, open Google Play Store, or drag-and-drop `.apk` files directly onto the launcher.

## Build

```powershell
.\.build.ps1          # Release build (default)
.\.build.ps1 -Run     # Build and launch
```

All user preferences (SDK path, AVD tuning, favorites, keymaps) are stored locally in `%LOCALAPPDATA%\xEmulator\settings.json`.
