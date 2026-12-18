# xEmulator Setup Guide

This guide explains how to prepare a fresh Windows PC, install the Android Emulator platform, clone xEmulator, build it, and create or select an Android virtual device for gaming.

- Project: https://github.com/xCONFLiCTiONx/xEmulator
- Releases: https://github.com/xCONFLiCTiONx/xEmulator/releases
- .NET 10 SDK: https://dotnet.microsoft.com/en-us/download/dotnet/10.0
- Git for Windows: https://git-scm.com/download/win
- Android Studio: https://developer.android.com/studio
- Android Emulator setup: https://developer.android.com/studio/run/emulator
- Android Virtual Device setup: https://developer.android.com/studio/run/managing-avds
- Windows Hypervisor Platform: https://learn.microsoft.com/en-us/windows/desktop/HyperV/enable-hyper-v
- Android platform tools / ADB: https://developer.android.com/tools/releases/platform-tools

## 1. What xEmulator is

xEmulator is a Windows launcher and gaming-focused interface for Google's official Android Emulator. It does not contain Android itself and does not replace Android Studio's SDK/emulator packages.

It is installed on a Windows PC. The Android device it runs is a virtual device (AVD) on that PC. It is not an Android phone app and does not need to be installed on a physical phone. You can use a physical phone separately to obtain APKs or test app behavior, but xEmulator's game session runs in the PC emulator.

## 2. PC requirements

- Windows 10/11 x64.
- CPU virtualization enabled in UEFI/BIOS.
- Windows Hypervisor Platform available and enabled.
- A compatible GPU and current graphics driver for hardware acceleration.
- Android Studio with Android SDK, Android Emulator, platform-tools and at least one system image.
- .NET 10 SDK to build xEmulator from source.

For best gaming performance, use a modern multi-core CPU, sufficient RAM, SSD storage and a supported discrete or integrated GPU. Performance depends on the Android system image, emulator configuration, host hardware and game compatibility.

## 3. Prepare Windows virtualization

1. Reboot into UEFI/BIOS and enable the processor virtualization option (Intel VT-x or AMD-V/SVM, depending on the CPU).
2. In Windows, open **Turn Windows features on or off**.
3. Enable **Windows Hypervisor Platform**.
4. Restart Windows if prompted.
5. Install current graphics drivers from the PC/GPU manufacturer.

Do not disable Windows security or virtualization features just to force a different emulator backend. If the emulator reports that hardware acceleration is unavailable, check firmware virtualization, the Windows feature state, and Android Emulator diagnostics first.

## 4. Install Android Studio and the emulator

1. Download and install [Android Studio](https://developer.android.com/studio).
2. Complete the first-run setup wizard.
3. Open **More Actions → SDK Manager** (or Settings → Languages & Frameworks → Android SDK).
4. In **SDK Platforms**, install an Android platform/system image compatible with the games you want to run.
5. In **SDK Tools**, install:
   - Android SDK Platform-Tools
   - Android Emulator
   - Android SDK Build-Tools
6. Open **Device Manager**.
7. Create an Android Virtual Device. Choose a device profile and system image appropriate for your games.
8. Start the AVD once from Android Studio to confirm the official emulator works before adding xEmulator.
9. Close the test session if you want xEmulator to manage launching it.

The SDK path is normally detected automatically when Android Studio uses its default Windows SDK location. If you use a custom SDK directory, note its path for xEmulator's settings.

## 5. Clone xEmulator

Install Git for Windows if necessary, then run:

```powershell
git clone https://github.com/xCONFLiCTiONx/xEmulator.git
Set-Location .\xEmulator
```

Alternatively, download a ZIP from the repository's **Code** menu. A Git clone is recommended for future updates.

## 6. Build and run

Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). Verify it is available:

```powershell
dotnet --info
```

Build and deploy the Release version:

```powershell
.\.build.ps1
```

Build and launch:

```powershell
.\.build.ps1 -Run
```

Clean previous build outputs before rebuilding:

```powershell
.\.build.ps1 -Clean -Run
```

The script builds the WPF application and deploys Release files under the current Windows user's local application programs directory. It does not install Android Studio, the Android SDK, an Android system image, or a virtual device; those are separate prerequisites from the Android Studio steps above.

## 7. First launch and configure the virtual device

1. Launch xEmulator.
2. Open its settings and confirm the Android SDK path points to the SDK installation containing `emulator\emulator.exe`.
3. Select or create the AVD you prepared in Android Studio.
4. Start the emulator and allow the first boot to complete.
5. Confirm that the game launcher can see the virtual Android device.
6. Install a game from Google Play inside the virtual device, or drag an APK onto xEmulator to install it.
7. Test keyboard/mouse controls and adjust the keymap for each game.

xEmulator stores its preferences, SDK path, AVD tuning, favorites and keymaps in the current user's local application data under `xEmulator\settings.json`. This is local configuration, not part of the Git repository. Back it up privately if you want to preserve custom mappings.

## 8. Gaming controls

- `F11`: switch between borderless fullscreen and maximized window.
- `F9`: toggle the optional two-thumb keyboard overlay.
- `Alt+G`: show the floating gaming HUD.
- Left mouse click/drag: touch, hold, swipe and long-press.
- `Ctrl` + drag: two-thumb pinch gesture.
- Right-click / mouse side button 1: Android Back.
- Mouse side button 2: Android Home.

Controls and available HUD actions can vary with the current app/window focus. Use the in-app keymap editor to customize game-specific touch positions and gestures.

## 9. Install APKs and use a physical phone

xEmulator installs APK files into its Android virtual device. Drag an APK file onto the launcher or use the built-in APK installer.

A physical Android phone is not required to run xEmulator. If you want to transfer an APK from a phone to the PC, use a USB file transfer method or another transfer method you trust, then install the copied APK into the virtual device. Do not assume that app data, purchases, DRM, Google Play integrity, or device-specific features will transfer to or work in an emulator.

For normal Android phone testing, use Android Studio/ADB with the physical device separately; xEmulator is a Windows-side launcher for virtual Android devices.

## 10. Updates and troubleshooting

Update the source checkout:

```powershell
git pull --ff-only
```

Then rebuild:

```powershell
.\.build.ps1 -Clean
```

Common checks:

- **No AVD found:** create one in Android Studio Device Manager and verify the SDK path in xEmulator.
- **Emulator will not start:** verify CPU virtualization in firmware and Windows Hypervisor Platform in Windows Features.
- **Slow graphics:** update the GPU driver, use a compatible system image, and check the emulator's graphics acceleration setting.
- **ADB cannot see a device:** start the AVD, then run `adb devices`; verify platform-tools is installed.
- **Game does not run:** some games depend on physical hardware, sensors, DRM, Play Integrity, ARM-only native libraries, or services not fully supported by the selected virtual device.
- **Build fails:** confirm the .NET 10 SDK is installed and run `dotnet --info` from a new PowerShell window.

For support, open a [GitHub issue](https://github.com/xCONFLiCTiONx/xEmulator/issues) and remove personal paths, device identifiers and account information from logs before posting.
