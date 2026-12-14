using System.Runtime.InteropServices;

namespace DsrAi.Input;

/// <summary>
/// Win32 SendInput keyboard + mouse controller using hardware scan codes and relative mouse motion.
/// Includes automatic window-focus guard so inputs are ONLY emitted while Dark Souls Remastered
/// is the active foreground window, and releases all keys immediately on focus loss or dispose.
/// </summary>
public sealed class SendInputController : IInputController
{
    private readonly KeyBindingPreset _keys;
    private readonly Dictionary<string, bool> _heldState = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, float> _pulseTimers = new(StringComparer.OrdinalIgnoreCase);
    private float _rollReleaseGapTimer;
    private float _postRollSprintSuppressTimer;
    private float _sprintHeldDuration;
    private float _sprintReengageCooldown;
    private bool _deferredRollPending;

    private bool _pauseKeyWasDown;
    private bool _stopKeyWasDown;
    private float _mouseAccumX;
    private float _mouseAccumY;

    public SendInputController(KeyBindingPreset keys)
    {
        _keys = keys;
        FlushStuckOsKeys();
    }

    /// <summary>
    /// Unconditionally sends key-up for all bound movement/combat keys on startup so any key left
    /// held down in the Windows input queue by a previously terminated process is cleared immediately.
    /// </summary>
    public void FlushStuckOsKeys()
    {
        string[] bindings =
        [
            _keys.MoveForward, _keys.MoveBackward, _keys.MoveLeft, _keys.MoveRight,
            _keys.WalkSlow, _keys.RollSprint, _keys.Block, _keys.LightAttack,
            _keys.HeavyAttackModifier, _keys.Interact, _keys.UseItem, _keys.TwoHand, _keys.LockOn,
        ];
        foreach (var b in bindings)
        {
            if (string.IsNullOrWhiteSpace(b) || string.Equals(b, "None", StringComparison.OrdinalIgnoreCase))
                continue;
            SendBinding(b, false);
            _heldState[b] = false;
        }
    }

    public bool IsTargetWindowFocused(nint targetWindow)
    {
        if (targetWindow == nint.Zero) return false;
        return GetForegroundWindow() == targetWindow;
    }

    public bool IsPauseHotkeyPressed() => PollHotkeyEdge(_keys.PauseHotkey, ref _pauseKeyWasDown);
    public bool IsStopHotkeyPressed() => PollHotkeyEdge(_keys.StopHotkey, ref _stopKeyWasDown);

    public void Apply(ControlCommand cmd, float dtSeconds, nint targetWindow)
    {
        if (!IsTargetWindowFocused(targetWindow))
        {
            ReleaseAll();
            return;
        }

        // Advance active tap pulses
        foreach (var key in _pulseTimers.Keys.ToList())
        {
            _pulseTimers[key] -= dtSeconds;
            if (_pulseTimers[key] <= 0f)
                _pulseTimers.Remove(key);
        }

        if (_postRollSprintSuppressTimer > 0f)
            _postRollSprintSuppressTimer = MathF.Max(0f, _postRollSprintSuppressTimer - dtSeconds);
        if (_sprintReengageCooldown > 0f)
            _sprintReengageCooldown = MathF.Max(0f, _sprintReengageCooldown - dtSeconds);

        // If a deferred roll was waiting for Space (Sprint) to release cleanly, fire it once the release gap finishes!
        if (_rollReleaseGapTimer > 0f)
        {
            _rollReleaseGapTimer -= dtSeconds;
            if (_rollReleaseGapTimer <= 0f && _deferredRollPending)
            {
                _deferredRollPending = false;
                QueuePulse(_keys.RollSprint, 0.040f);
                _postRollSprintSuppressTimer = 0.18f;
            }
        }

        // Queue new tap pulses (75 ms hold guarantees DSR's 60 Hz polling catches every press;
        // Space rolls on key RELEASE in DS1, so 40 ms minimizes roll startup latency!)
        const float tapDuration = 0.075f;
        if (cmd.TapRoll)
        {
            // CRITICAL DS1 FIX: If Space (RollSprint) is currently held from Sprinting, keeping Space held
            // swallows the roll completely! Force a clean 45ms release gap before pulsing Space so DS1 registers the roll!
            var rollKeyHeld = _heldState.TryGetValue(_keys.RollSprint, out var held) && held;
            if (rollKeyHeld)
            {
                _pulseTimers.Remove(_keys.RollSprint);
                _rollReleaseGapTimer = 0.045f;
                _deferredRollPending = true;
            }
            else
            {
                QueuePulse(_keys.RollSprint, 0.040f);
                _postRollSprintSuppressTimer = 0.18f;
            }
        }
        if (cmd.TapLightAttack) QueuePulse(_keys.LightAttack, tapDuration);
        if (cmd.TapHeavyAttack)
        {
            if (!string.Equals(_keys.HeavyAttackModifier, "None", StringComparison.OrdinalIgnoreCase))
                QueuePulse(_keys.HeavyAttackModifier, 0.095f);
            QueuePulse(_keys.LightAttack, tapDuration);
        }
        if (cmd.TapInteract) QueuePulse(_keys.Interact, 0.085f);
        if (cmd.TapUseItem) QueuePulse(_keys.UseItem, 0.085f);
        if (cmd.TapLockOn) QueuePulse(_keys.LockOn, 0.075f);
        if (cmd.TapTwoHand) QueuePulse(_keys.TwoHand, 0.085f);
        if (cmd.TapSwitchRightWeapon) QueuePulse(_keys.SwitchRightWeapon, 0.085f);
        if (cmd.TapMenuOpen) QueuePulse(_keys.MenuOpen, 0.085f);
        if (cmd.TapMenuLeft) QueuePulse("LeftArrow", 0.085f);
        if (cmd.TapMenuRight) QueuePulse("RightArrow", 0.085f);
        if (cmd.TapMenuUp) QueuePulse("UpArrow", 0.085f);
        if (cmd.TapMenuDown) QueuePulse("DownArrow", 0.085f);
        if (cmd.TapMenuConfirm) QueuePulse(_keys.MenuConfirm, 0.085f);
        if (cmd.TapMenuCancel) QueuePulse(_keys.MenuCancel, 0.085f);
        if (cmd.TapMenuUnequip) QueuePulse(_keys.MenuUnequip, 0.085f);

        // Track sustained Space holds (sprinting): when Space releases after a sprint (> 0.15s held),
        // enforce a 0.45s re-engage cooldown so a brief Sprint drop can NEVER trigger an accidental DS1 Jump!
        var spaceCurrentlyHeld = _heldState.TryGetValue(_keys.RollSprint, out var spHeld) && spHeld;
        var allowSprint = cmd.Sprint
            && _rollReleaseGapTimer <= 0f
            && !_deferredRollPending
            && _postRollSprintSuppressTimer <= 0f
            && _sprintReengageCooldown <= 0f;

        if (spaceCurrentlyHeld && allowSprint)
        {
            _sprintHeldDuration += dtSeconds;
        }
        else
        {
            if (_sprintHeldDuration >= 0.15f)
                _sprintReengageCooldown = 0.45f;
            _sprintHeldDuration = 0f;
            allowSprint = allowSprint && _sprintReengageCooldown <= 0f;
        }

        // Compute desired held state per bound input
        var desired = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
        {
            [_keys.MoveForward] = cmd.MoveForward > 0.25f,
            [_keys.MoveBackward] = cmd.MoveForward < -0.25f,
            [_keys.MoveRight] = cmd.MoveRight > 0.25f,
            [_keys.MoveLeft] = cmd.MoveRight < -0.25f,
            [_keys.WalkSlow] = cmd.WalkSlow,
            [_keys.Block] = cmd.Block,
            [_keys.RollSprint] = allowSprint,
        };

        foreach (var (binding, remaining) in _pulseTimers)
        {
            if (remaining > 0f)
                desired[binding] = true;
        }

        // Emit transitions (release before press for clean combos)
        foreach (var binding in _heldState.Keys.ToList())
        {
            var wantDown = desired.TryGetValue(binding, out var w) && w;
            if (_heldState[binding] && !wantDown)
            {
                SendBinding(binding, false);
                _heldState[binding] = false;
            }
        }

        foreach (var (binding, wantDown) in desired)
        {
            if (!wantDown) continue;
            var isDown = _heldState.TryGetValue(binding, out var cur) && cur;
            if (!isDown)
            {
                SendBinding(binding, true);
                _heldState[binding] = true;
            }
        }

        // Relative mouse movement for smooth camera steering
        var dxFloat = _keys.InvertMouseX ? -cmd.CameraDeltaX : cmd.CameraDeltaX;
        _mouseAccumX += dxFloat;
        _mouseAccumY += cmd.CameraDeltaY;
        var dx = (int)MathF.Truncate(_mouseAccumX);
        var dy = (int)MathF.Truncate(_mouseAccumY);
        if (dx != 0 || dy != 0)
        {
            _mouseAccumX -= dx;
            _mouseAccumY -= dy;
            SendMouseMove(dx, dy);
        }
    }

    public void ReleaseAll()
    {
        _pulseTimers.Clear();
        _rollReleaseGapTimer = 0f;
        _postRollSprintSuppressTimer = 0f;
        _sprintHeldDuration = 0f;
        _sprintReengageCooldown = 0f;
        _deferredRollPending = false;
        _mouseAccumX = 0f;
        _mouseAccumY = 0f;
        foreach (var (binding, isDown) in _heldState.ToList())
        {
            if (isDown)
                SendBinding(binding, false);
            _heldState[binding] = false;
        }
    }

    private void QueuePulse(string binding, float duration)
    {
        if (string.IsNullOrWhiteSpace(binding) || string.Equals(binding, "None", StringComparison.OrdinalIgnoreCase))
            return;
        if (!_pulseTimers.TryGetValue(binding, out var existing) || existing < duration)
            _pulseTimers[binding] = duration;
    }

    private bool PollHotkeyEdge(string binding, ref bool wasDown)
    {
        if (!TryResolveVirtualKey(binding, out var vk)) return false;
        var down = (GetAsyncKeyState(vk) & 0x8000) != 0;
        var pressed = down && !wasDown;
        wasDown = down;
        return pressed;
    }

    private static void SendBinding(string binding, bool keyDown)
    {
        if (string.Equals(binding, "MouseLeft", StringComparison.OrdinalIgnoreCase))
        {
            SendMouseFlags(keyDown ? MouseEventFLeftDown : MouseEventFLeftUp);
            return;
        }
        if (string.Equals(binding, "MouseRight", StringComparison.OrdinalIgnoreCase))
        {
            SendMouseFlags(keyDown ? MouseEventFRightDown : MouseEventFRightUp);
            return;
        }
        if (string.Equals(binding, "MouseMiddle", StringComparison.OrdinalIgnoreCase))
        {
            SendMouseFlags(keyDown ? MouseEventFMiddleDown : MouseEventFMiddleUp);
            return;
        }

        if (!TryResolveVirtualKey(binding, out var vk))
            return;

        var scanCode = (ushort)MapVirtualKey((uint)vk, 0);
        uint flags = KeyEventFScancode | (keyDown ? 0u : KeyEventFKeyUp);
        if (IsExtendedKey(vk))
            flags |= KeyEventFExtendedKey;

        var input = new INPUT
        {
            type = InputKeyboard,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = 0,
                    wScan = scanCode,
                    dwFlags = flags,
                },
            },
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendMouseMove(int dx, int dy)
    {
        var input = new INPUT
        {
            type = InputMouse,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    dwFlags = MouseEventFMove,
                },
            },
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void SendMouseFlags(uint mouseFlags)
    {
        var input = new INPUT
        {
            type = InputMouse,
            U = new InputUnion
            {
                mi = new MOUSEINPUT { dwFlags = mouseFlags },
            },
        };
        SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static bool IsExtendedKey(int vk) => vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E;

    public static bool TryResolveVirtualKey(string name, out int vk)
    {
        vk = name.ToUpperInvariant() switch
        {
            "W" => 0x57, "A" => 0x41, "S" => 0x53, "D" => 0x44,
            "E" => 0x45, "R" => 0x52, "F" => 0x46, "Q" => 0x51,
            "G" => 0x47, "H" => 0x48, "I" => 0x49, "J" => 0x4A,
            "K" => 0x4B, "L" => 0x4C, "O" => 0x4F, "U" => 0x55,
            "V" => 0x56, "C" => 0x43,
            "SPACE" => 0x20,
            "ENTER" or "RETURN" => 0x0D,
            "ESCAPE" or "ESC" => 0x1B,
            "BACKSPACE" => 0x08,
            "TAB" => 0x09,
            "LEFTSHIFT" or "SHIFT" => 0xA0,
            "LEFTCTRL" or "CTRL" => 0xA2,
            "LEFTALT" or "ALT" => 0xA4,
            "END" => 0x23,
            "LEFTARROW" or "LEFT" => 0x25,
            "UPARROW" or "UP" => 0x26,
            "RIGHTARROW" or "RIGHT" => 0x27,
            "DOWNARROW" or "DOWN" => 0x28,
            "F8" => 0x77, "F9" => 0x78, "F10" => 0x79, "F11" => 0x7A, "F12" => 0x7B,
            _ => 0,
        };
        return vk != 0;
    }

    public void Dispose() => ReleaseAll();

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseEventFMove = 0x0001;
    private const uint MouseEventFLeftDown = 0x0002;
    private const uint MouseEventFLeftUp = 0x0004;
    private const uint MouseEventFRightDown = 0x0008;
    private const uint MouseEventFRightUp = 0x0010;
    private const uint MouseEventFMiddleDown = 0x0020;
    private const uint MouseEventFMiddleUp = 0x0040;
    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint KeyEventFScancode = 0x0008;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
