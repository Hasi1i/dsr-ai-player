namespace DsrAi.Input;

/// <summary>
/// High-level per-tick control intent produced by the AI brain at 60 Hz.
/// Translates cleanly to Win32 Keyboard+Mouse SendInput, a virtual gamepad, or a physics simulator.
/// </summary>
public sealed record ControlCommand
{
    public static readonly ControlCommand Idle = new();

    /// <summary>Local forward/backward movement in [-1, 1] (+1 = W, -1 = S).</summary>
    public float MoveForward { get; init; }

    /// <summary>Local right/left movement in [-1, 1] (+1 = D, -1 = A).</summary>
    public float MoveRight { get; init; }

    /// <summary>Horizontal camera rotation in pixels for this tick (+ = look right, - = look left).</summary>
    public float CameraDeltaX { get; init; }

    /// <summary>Vertical camera rotation in pixels for this tick (+ = look down, - = look up).</summary>
    public float CameraDeltaY { get; init; }

    // Continuous holds
    public bool Sprint { get; init; }
    public bool Block { get; init; }
    public bool WalkSlow { get; init; }

    // Edge-triggered one-shot actions (controller holds each for ~65-90 ms automatically)
    public bool TapRoll { get; init; }
    public bool TapLightAttack { get; init; }
    public bool TapHeavyAttack { get; init; }
    public bool TapInteract { get; init; }
    public bool TapUseItem { get; init; }
    public bool TapLockOn { get; init; }
    public bool TapTwoHand { get; init; }
    public bool TapSwitchRightWeapon { get; init; }
    public bool TapMenuOpen { get; init; }
    public bool TapMenuLeft { get; init; }
    public bool TapMenuRight { get; init; }
    public bool TapMenuUp { get; init; }
    public bool TapMenuDown { get; init; }
    public bool TapMenuConfirm { get; init; }
    public bool TapMenuCancel { get; init; }
    public bool TapMenuUnequip { get; init; }
}

public interface IInputController : IDisposable
{
    bool IsTargetWindowFocused(nint targetWindow);
    bool IsPauseHotkeyPressed();
    bool IsStopHotkeyPressed();
    void Apply(ControlCommand command, float dtSeconds, nint targetWindow);
    void ReleaseAll();
}
