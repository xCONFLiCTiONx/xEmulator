using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using xEmulator.Models;

namespace xEmulator.Services;

/// <summary>
/// Polls Windows XInput (Xbox 360 / One / Series controllers) at 125 Hz and forwards
/// buttons, D-Pad, triggers, and analog sticks into Android as a real kernel-level
/// virtual Xbox One S controller (VID 0x045e, PID 0x02ea -> Vendor_045e_Product_02ea.kl)
/// over a single persistent `adb shell uinput -` stdin pipe (< 3ms latency).
/// </summary>
public sealed class XboxControllerService : IDisposable
{
    private readonly ViewportControllerService _viewport;
    private readonly EmulatorEngineService _engine;
    private readonly Func<AppSettings> _getSettings;

    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private Process? _uinputProcess;
    private StreamWriter? _uinputWriter;
    private readonly object _pipeLock = new();
    private volatile bool _reconnectRequested;

    public bool IsControllerConnected { get; private set; }
    public int ConnectedSlot { get; private set; } = -1;
    public bool IsVirtualPadActive { get; private set; }

    public event Action<bool, int, bool>? StatusChanged;
    public event Action<string>? Log;

    // XInput button bitmasks
    private const ushort XINPUT_DPAD_UP = 0x0001;
    private const ushort XINPUT_DPAD_DOWN = 0x0002;
    private const ushort XINPUT_DPAD_LEFT = 0x0004;
    private const ushort XINPUT_DPAD_RIGHT = 0x0008;
    private const ushort XINPUT_START = 0x0010;
    private const ushort XINPUT_BACK = 0x0020;
    private const ushort XINPUT_LEFT_THUMB = 0x0040;
    private const ushort XINPUT_RIGHT_THUMB = 0x0080;
    private const ushort XINPUT_LB = 0x0100;
    private const ushort XINPUT_RB = 0x0200;
    private const ushort XINPUT_GUIDE = 0x0400;
    private const ushort XINPUT_A = 0x1000;
    private const ushort XINPUT_B = 0x2000;
    private const ushort XINPUT_X = 0x4000;
    private const ushort XINPUT_Y = 0x8000;

    // Official Microsoft Xbox One S USB VID/PID -> loads /system/usr/keylayout/Vendor_045e_Product_02ea.kl
    public const string RegisterVirtualXboxJson =
        "{\"id\":1,\"type\":\"uinput\",\"command\":\"register\",\"name\":\"xEmulator Xbox Controller\"," +
        "\"vid\":1118,\"pid\":746,\"bus\":\"usb\"," +
        "\"configuration\":[" +
        "{\"type\":100,\"data\":[1,3]}," +
        "{\"type\":101,\"data\":[304,305,307,308,310,311,314,315,316,317,318]}," +
        "{\"type\":103,\"data\":[0,1,2,3,4,5,16,17]}" +
        "]," +
        "\"abs_info\":[" +
        "{\"code\":0,\"info\":{\"value\":0,\"minimum\":-32768,\"maximum\":32767,\"fuzz\":16,\"flat\":4096,\"resolution\":0}}," +
        "{\"code\":1,\"info\":{\"value\":0,\"minimum\":-32768,\"maximum\":32767,\"fuzz\":16,\"flat\":4096,\"resolution\":0}}," +
        "{\"code\":2,\"info\":{\"value\":0,\"minimum\":0,\"maximum\":255,\"fuzz\":0,\"flat\":0,\"resolution\":0}}," +
        "{\"code\":3,\"info\":{\"value\":0,\"minimum\":-32768,\"maximum\":32767,\"fuzz\":16,\"flat\":4096,\"resolution\":0}}," +
        "{\"code\":4,\"info\":{\"value\":0,\"minimum\":-32768,\"maximum\":32767,\"fuzz\":16,\"flat\":4096,\"resolution\":0}}," +
        "{\"code\":5,\"info\":{\"value\":0,\"minimum\":0,\"maximum\":255,\"fuzz\":0,\"flat\":0,\"resolution\":0}}," +
        "{\"code\":16,\"info\":{\"value\":0,\"minimum\":-1,\"maximum\":1,\"fuzz\":0,\"flat\":0,\"resolution\":0}}," +
        "{\"code\":17,\"info\":{\"value\":0,\"minimum\":-1,\"maximum\":1,\"fuzz\":0,\"flat\":0,\"resolution\":0}}" +
        "]}";

    private static readonly (ushort Mask, int EvKey)[] ButtonMap =
    {
        (XINPUT_A, 304),
        (XINPUT_B, 305),
        (XINPUT_X, 307),
        (XINPUT_Y, 308),
        (XINPUT_LB, 310),
        (XINPUT_RB, 311),
        (XINPUT_BACK, 314),
        (XINPUT_START, 315),
        (XINPUT_GUIDE, 316),
        (XINPUT_LEFT_THUMB, 317),
        (XINPUT_RIGHT_THUMB, 318),
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint dwPacketNumber;
        public XInputGamepad Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputVibration
    {
        public ushort wLeftMotorSpeed;
        public ushort wRightMotorSpeed;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "#100")]
    private static extern uint XInput14GetStateEx(uint dwUserIndex, out XInputState pState);

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInput14GetState(uint dwUserIndex, out XInputState pState);

    [DllImport("xinput1_4.dll", EntryPoint = "XInputSetState")]
    private static extern uint XInput14SetState(uint dwUserIndex, ref XInputVibration pVibration);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInput91GetState(uint dwUserIndex, out XInputState pState);

    [DllImport("xinput9_1_0.dll", EntryPoint = "XInputSetState")]
    private static extern uint XInput91SetState(uint dwUserIndex, ref XInputVibration pVibration);

    private static bool _useFallbackXInput;
    private static bool _useStandardXInput14;

    public XboxControllerService(
        ViewportControllerService viewport,
        EmulatorEngineService engine,
        Func<AppSettings> getSettings)
    {
        _viewport = viewport;
        _engine = engine;
        _getSettings = getSettings;
    }

    public void Start()
    {
        if (_cts != null) return;
        _cts = new CancellationTokenSource();
        _pollTask = Task.Run(() => PollLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        CloseVirtualPad();
        _cts?.Dispose();
        _cts = null;
    }

    public void ReconnectVirtualPad()
    {
        _reconnectRequested = true;
    }

    public async Task<bool> TestRumbleAsync()
    {
        int slot = ConnectedSlot >= 0 ? ConnectedSlot : FindFirstConnectedSlot();
        if (slot < 0) return false;
        TrySetVibration((uint)slot, 22000, 14000);
        await Task.Delay(200);
        TrySetVibration((uint)slot, 0, 0);
        return true;
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        ushort prevButtons = 0;
        int prevLx = 0, prevLy = 0, prevRx = 0, prevRy = 0;
        int prevLt = 0, prevRt = 0, prevHatX = 0, prevHatY = 0;
        bool wasPausedForFocus = false;
        var events = new List<int>(48);

        while (!ct.IsCancellationRequested)
        {
            var settings = _getSettings();

            // 1. Hot-plug scan if no controller currently locked
            if (ConnectedSlot < 0)
            {
                int found = FindFirstConnectedSlot();
                if (found >= 0)
                {
                    ConnectedSlot = found;
                    IsControllerConnected = true;
                    Log?.Invoke($"[GAMEPAD] Xbox controller connected (Player {found + 1}).");
                    NotifyStatus();
                    if (settings.XboxRumbleOnConnect)
                    {
                        _ = Task.Run(async () =>
                        {
                            TrySetVibration((uint)found, 14000, 10000);
                            await Task.Delay(110);
                            TrySetVibration((uint)found, 0, 0);
                        });
                    }
                }
                else
                {
                    if (IsVirtualPadActive) CloseVirtualPad();
                    await Task.Delay(400, ct);
                    continue;
                }
            }

            // 2. Poll locked XInput slot
            if (!TryGetState((uint)ConnectedSlot, out var state))
            {
                Log?.Invoke($"[GAMEPAD] Xbox controller disconnected (Player {ConnectedSlot + 1}).");
                ConnectedSlot = -1;
                IsControllerConnected = false;
                CloseVirtualPad();
                NotifyStatus();
                await Task.Delay(400, ct);
                continue;
            }

            // 3. Ensure virtual Android Xbox gamepad pipe is active when engine is running & enabled
            bool shouldBeActive = settings.EnableXboxController && _engine.State == EngineState.Running;
            if (_reconnectRequested)
            {
                _reconnectRequested = false;
                CloseVirtualPad();
            }

            if (!shouldBeActive)
            {
                if (IsVirtualPadActive) CloseVirtualPad();
                await Task.Delay(120, ct);
                continue;
            }

            if (!IsVirtualPadActive)
            {
                if (!OpenVirtualPad())
                {
                    await Task.Delay(1200, ct);
                    continue;
                }
                prevButtons = 0; prevLx = 0; prevLy = 0; prevRx = 0; prevRy = 0;
                prevLt = 0; prevRt = 0; prevHatX = 0; prevHatY = 0;
            }

            // 4. Focus safety: release held inputs when user switches away from emulator
            bool focused = !settings.XboxOnlyWhenFocused || _viewport.IsEmulatorFocused();
            if (!focused)
            {
                if (!wasPausedForFocus)
                {
                    wasPausedForFocus = true;
                    SendNeutralReset();
                    prevButtons = 0; prevLx = 0; prevLy = 0; prevRx = 0; prevRy = 0;
                    prevLt = 0; prevRt = 0; prevHatX = 0; prevHatY = 0;
                }
                await Task.Delay(60, ct);
                continue;
            }
            wasPausedForFocus = false;

            // 5. Compute delta evdev events
            var g = state.Gamepad;
            int deadzone = (int)(Math.Clamp(settings.XboxStickDeadzonePercent, 5, 35) / 100.0 * 32767.0);
            int lx = ApplyDeadzone(g.sThumbLX, deadzone);
            int ly = ApplyDeadzone(Math.Clamp(-(int)g.sThumbLY, -32768, 32767), deadzone);
            int rx = ApplyDeadzone(g.sThumbRX, deadzone);
            int ry = ApplyDeadzone(Math.Clamp(-(int)g.sThumbRY, -32768, 32767), deadzone);
            int lt = g.bLeftTrigger < 10 ? 0 : g.bLeftTrigger;
            int rt = g.bRightTrigger < 10 ? 0 : g.bRightTrigger;
            int hatX = ((g.wButtons & XINPUT_DPAD_RIGHT) != 0 ? 1 : 0) - ((g.wButtons & XINPUT_DPAD_LEFT) != 0 ? 1 : 0);
            int hatY = ((g.wButtons & XINPUT_DPAD_DOWN) != 0 ? 1 : 0) - ((g.wButtons & XINPUT_DPAD_UP) != 0 ? 1 : 0);

            events.Clear();
            ushort changedBtns = (ushort)(g.wButtons ^ prevButtons);
            if (changedBtns != 0)
            {
                foreach (var (mask, evKey) in ButtonMap)
                {
                    if ((changedBtns & mask) != 0)
                    {
                        events.Add(1); // EV_KEY
                        events.Add(evKey);
                        events.Add((g.wButtons & mask) != 0 ? 1 : 0);
                    }
                }
                prevButtons = g.wButtons;
            }

            if (ShouldEmitAxis(lx, prevLx)) { events.Add(3); events.Add(0); events.Add(lx); prevLx = lx; }
            if (ShouldEmitAxis(ly, prevLy)) { events.Add(3); events.Add(1); events.Add(ly); prevLy = ly; }
            if (lt != prevLt) { events.Add(3); events.Add(2); events.Add(lt); prevLt = lt; }
            if (ShouldEmitAxis(rx, prevRx)) { events.Add(3); events.Add(3); events.Add(rx); prevRx = rx; }
            if (ShouldEmitAxis(ry, prevRy)) { events.Add(3); events.Add(4); events.Add(ry); prevRy = ry; }
            if (rt != prevRt) { events.Add(3); events.Add(5); events.Add(rt); prevRt = rt; }
            if (hatX != prevHatX) { events.Add(3); events.Add(16); events.Add(hatX); prevHatX = hatX; }
            if (hatY != prevHatY) { events.Add(3); events.Add(17); events.Add(hatY); prevHatY = hatY; }

            if (events.Count > 0)
            {
                events.Add(0); events.Add(0); events.Add(0); // EV_SYN / SYN_REPORT
                WriteInjectEvents(events);
            }

            await Task.Delay(8, ct); // 125 Hz
        }
    }

    private static int ApplyDeadzone(int val, int deadzone)
        => Math.Abs(val) < deadzone ? 0 : val;

    private static bool ShouldEmitAxis(int cur, int prev)
        => cur != prev && (cur == 0 || Math.Abs(cur - prev) >= 256);

    private bool OpenVirtualPad()
    {
        lock (_pipeLock)
        {
            CloseVirtualPadLocked();
            var adbExe = _engine.AdbExecutablePath;
            if (string.IsNullOrWhiteSpace(adbExe) || !File.Exists(adbExe)) return false;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = adbExe,
                    Arguments = $"-s {_engine.ActiveSerial} shell uinput -",
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardInputEncoding = new UTF8Encoding(false)
                };
                var proc = Process.Start(psi);
                if (proc == null) return false;

                _uinputProcess = proc;
                _uinputWriter = proc.StandardInput;
                _uinputWriter.AutoFlush = true;
                _uinputWriter.WriteLine(RegisterVirtualXboxJson);

                IsVirtualPadActive = true;
                Log?.Invoke($"[GAMEPAD] Virtual Xbox One controller registered in Android ({_engine.ActiveSerial}).");
                NotifyStatus();
                return true;
            }
            catch (Exception ex)
            {
                Log?.Invoke($"[GAMEPAD] Failed to start uinput virtual pad: {ex.Message}");
                CloseVirtualPadLocked();
                return false;
            }
        }
    }

    private void SendNeutralReset()
    {
        var ev = new List<int>(64);
        foreach (var (_, evKey) in ButtonMap) { ev.Add(1); ev.Add(evKey); ev.Add(0); }
        foreach (var axis in new[] { 0, 1, 2, 3, 4, 5, 16, 17 }) { ev.Add(3); ev.Add(axis); ev.Add(0); }
        ev.Add(0); ev.Add(0); ev.Add(0);
        WriteInjectEvents(ev);
    }

    private void WriteInjectEvents(List<int> events)
    {
        lock (_pipeLock)
        {
            if (_uinputWriter == null || _uinputProcess == null || _uinputProcess.HasExited)
            {
                CloseVirtualPadLocked();
                NotifyStatus();
                return;
            }
            try
            {
                var sb = new StringBuilder(128);
                sb.Append("{\"id\":1,\"command\":\"inject\",\"events\":[");
                for (int i = 0; i < events.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(events[i]);
                }
                sb.Append("]}");
                _uinputWriter.WriteLine(sb.ToString());
            }
            catch
            {
                CloseVirtualPadLocked();
                NotifyStatus();
            }
        }
    }

    private void CloseVirtualPad()
    {
        lock (_pipeLock) { CloseVirtualPadLocked(); }
        NotifyStatus();
    }

    private void CloseVirtualPadLocked()
    {
        IsVirtualPadActive = false;
        try { _uinputWriter?.Dispose(); } catch { }
        _uinputWriter = null;
        if (_uinputProcess != null)
        {
            try { if (!_uinputProcess.HasExited) _uinputProcess.Kill(true); } catch { }
            try { _uinputProcess.Dispose(); } catch { }
            _uinputProcess = null;
        }
    }

    private void NotifyStatus()
        => StatusChanged?.Invoke(IsControllerConnected, ConnectedSlot, IsVirtualPadActive);

    private static int FindFirstConnectedSlot()
    {
        for (uint i = 0; i < 4; i++)
        {
            if (TryGetState(i, out _)) return (int)i;
        }
        return -1;
    }

    private static bool TryGetState(uint slot, out XInputState state)
    {
        state = default;
        try
        {
            if (!_useFallbackXInput)
            {
                if (!_useStandardXInput14)
                {
                    try { return XInput14GetStateEx(slot, out state) == 0; }
                    catch (EntryPointNotFoundException) { _useStandardXInput14 = true; }
                }
                return XInput14GetState(slot, out state) == 0;
            }
            return XInput91GetState(slot, out state) == 0;
        }
        catch (DllNotFoundException)
        {
            _useFallbackXInput = true;
            try { return XInput91GetState(slot, out state) == 0; } catch { return false; }
        }
        catch
        {
            return false;
        }
    }

    private static void TrySetVibration(uint slot, ushort left, ushort right)
    {
        var vib = new XInputVibration { wLeftMotorSpeed = left, wRightMotorSpeed = right };
        try
        {
            if (!_useFallbackXInput) _ = XInput14SetState(slot, ref vib);
            else _ = XInput91SetState(slot, ref vib);
        }
        catch { }
    }

    public void Dispose() => Stop();
}
