using DsrAi.Core;
using DsrAi.Input;

namespace DsrAi.Brain;

public enum TitleAutomationStage
{
    Idle,
    QuittingWaitControllable,
    QuittingMenuSequence,
    QuittingWaitForTitle,
    WaitingForTitleSettle,
    ReadyToSwapSave,
    LoadingFromTitle,
    Completed,
    Failed,
}

public sealed record TitleAutomationStep(
    TitleAutomationStage Stage,
    string Detail,
    ControlCommand Command,
    bool RequestSaveSwap = false);

/// <summary>
/// Deterministic, memory-verified menu state machine that drives Dark Souls Remastered through:
///   1. Safe in-game Quit Out (Esc -> Left -> E -> Up -> E -> Left -> E) -> verified AtMenu
///   2. Title screen settle wait so DSR finishes flushing DRAKS0005.sl2
///   3. Signals caller at exact "PRESS ANY BUTTON" window to swap DRAKS0005.sl2 on disk
///   4. Presses through Title Screen / Offline Notice / Continue (or Load Game slot) -> verified InGame
/// </summary>
public sealed class TitleScreenAutomator
{
    public double StepIntervalSeconds { get; set; } = 0.42;
    public double TitleSettleSeconds { get; set; } = 2.60;
    public double PostSwapDelaySeconds { get; set; } = 0.45;
    public double LoadPulseIntervalSeconds { get; set; } = 1.15;
    public double InGameConfirmSeconds { get; set; } = 0.40;
    public double QuitWaitTimeoutSeconds { get; set; } = 7.50;
    public double LoadTimeoutSeconds { get; set; } = 35.0;
    public int MaxQuitRetries { get; set; } = 4;

    public TitleAutomationStage Stage { get; private set; } = TitleAutomationStage.Idle;
    public string LastFailureReason { get; private set; } = "";

    private int _loadSlot = -1;
    private bool _skipQuitIfAtMenu = true;
    private bool _swapCompleted;
    private int _seqStep;
    private int _quitRetries;
    private int _cleanupStepsRemaining;
    private double _stageEnteredTime;
    private double _lastStepTime;
    private double _inGameStableSince = -1;
    private int _loadPulsesSent;

    /// <summary>
    /// Starts a full Quit-Out -> Swap -> Reload cycle.
    /// Set <paramref name="loadSlot"/> = -1 to use Continue (default), or 0..9 to choose via Load Game.
    /// </summary>
    public void StartCycle(double nowSeconds, int loadSlot = -1, bool skipQuitIfAtMenu = true)
    {
        _quitOnlyMode = false;
        _loadSlot = loadSlot;
        _skipQuitIfAtMenu = skipQuitIfAtMenu;
        _swapCompleted = false;
        _seqStep = 0;
        _quitRetries = 0;
        _cleanupStepsRemaining = 0;
        _inGameStableSince = -1;
        _loadPulsesSent = 0;
        LastFailureReason = "";
        EnterStage(TitleAutomationStage.QuittingWaitControllable, nowSeconds);
    }

    /// <summary>
    /// Starts a Quit-Out ONLY cycle (stops once settled at the Title Screen — useful for cleanly capturing a save!).
    /// </summary>
    public void StartQuitToTitleOnly(double nowSeconds)
    {
        StartCycle(nowSeconds, loadSlot: -1, skipQuitIfAtMenu: true);
        _quitOnlyMode = true;
    }

    private bool _quitOnlyMode;

    /// <summary>Notifies the automator that the disk save swap finished cleanly.</summary>
    public void NotifySaveSwapped(double nowSeconds, bool success, string? error = null)
    {
        if (!success)
        {
            LastFailureReason = error ?? "Save swap failed.";
            EnterStage(TitleAutomationStage.Failed, nowSeconds);
            return;
        }

        _swapCompleted = true;
        if (_quitOnlyMode)
        {
            EnterStage(TitleAutomationStage.Completed, nowSeconds);
            return;
        }

        _seqStep = 0;
        _loadPulsesSent = 0;
        _inGameStableSince = -1;
        EnterStage(TitleAutomationStage.LoadingFromTitle, nowSeconds);
    }

    public TitleAutomationStep Tick(GameSnapshot snap)
    {
        var now = snap.TimestampSeconds;

        switch (Stage)
        {
            case TitleAutomationStage.Idle:
            case TitleAutomationStage.Completed:
            case TitleAutomationStage.Failed:
                return new TitleAutomationStep(Stage, Stage == TitleAutomationStage.Failed ? LastFailureReason : Stage.ToString(), ControlCommand.Idle);

            case TitleAutomationStage.QuittingWaitControllable:
            {
                if (snap.Status == ConnectionStatus.AtMenu && _skipQuitIfAtMenu)
                {
                    EnterStage(TitleAutomationStage.WaitingForTitleSettle, now);
                    return new TitleAutomationStep(Stage, "Already at Title Screen — waiting for save flush...", ControlCommand.Idle);
                }

                if (snap.Status != ConnectionStatus.InGame)
                {
                    return new TitleAutomationStep(Stage, $"Waiting for DSR ({snap.Status})...", ControlCommand.Idle);
                }

                // Wait out death animation (DSR disables Start Menu while YOU DIED is playing)
                if (snap.Player.IsDead)
                {
                    return new TitleAutomationStep(Stage, "Waiting for respawn before Quit Out...", ControlCommand.Idle);
                }

                // Wait briefly (0.35s) with Idle inputs before opening Pause Menu
                if (now - _stageEnteredTime < Math.Min(0.35, StepIntervalSeconds))
                {
                    return new TitleAutomationStep(Stage, "Stabilizing before Quit Out...", ControlCommand.Idle);
                }

                _seqStep = 0;
                _lastStepTime = now - StepIntervalSeconds;
                EnterStage(TitleAutomationStage.QuittingMenuSequence, now);
                return new TitleAutomationStep(Stage, "Starting DSR Quit-Out menu sequence...", ControlCommand.Idle);
            }

            case TitleAutomationStage.QuittingMenuSequence:
            {
                if (snap.Status == ConnectionStatus.AtMenu)
                {
                    EnterStage(TitleAutomationStage.WaitingForTitleSettle, now);
                    return new TitleAutomationStep(Stage, "Reached Title Screen — settling save file...", ControlCommand.Idle);
                }

                if (snap.Status != ConnectionStatus.InGame || snap.Player.IsDead)
                {
                    EnterStage(TitleAutomationStage.QuittingWaitControllable, now);
                    return new TitleAutomationStep(Stage, "Player unavailable mid-quit, waiting...", ControlCommand.Idle);
                }

                if (now - _lastStepTime < StepIntervalSeconds)
                    return new TitleAutomationStep(Stage, $"QuitOut:Wait(step={_seqStep})", ControlCommand.Idle);

                _lastStepTime = now;

                // Cleanup pulses if retrying after an interrupted quit-out
                if (_cleanupStepsRemaining > 0)
                {
                    _cleanupStepsRemaining--;
                    return new TitleAutomationStep(Stage, "QuitOut:ClearMenu", new ControlCommand { TapMenuCancel = true });
                }

                // Verified DSR 1.3.1.0 Quit-Out sequence:
                //   0: Esc (Open Start Menu — starts on Inventory)
                //   1: LeftArrow (Wrap to far-right System tab)
                //   2: E / Interact (Enter System menu)
                //   3: UpArrow (Wrap to bottom "Quit Game")
                //   4: E / Interact (Select "Quit Game" -> Yes/No dialog defaults to "No")
                //   5: LeftArrow (Move selection from "No" to "Yes")
                //   6: E / Interact (Confirm Quit to Title Screen!)
                var step = _seqStep++;
                return step switch
                {
                    0 => new TitleAutomationStep(Stage, "QuitOut:OpenStartMenu(Esc)", new ControlCommand { TapMenuOpen = true }),
                    1 => new TitleAutomationStep(Stage, "QuitOut:SelectSystemTab(Left)", new ControlCommand { TapMenuLeft = true }),
                    2 => new TitleAutomationStep(Stage, "QuitOut:EnterSystem(E)", new ControlCommand { TapInteract = true }),
                    3 => new TitleAutomationStep(Stage, "QuitOut:SelectQuitGame(Up)", new ControlCommand { TapMenuUp = true }),
                    4 => new TitleAutomationStep(Stage, "QuitOut:ChooseQuitGame(E)", new ControlCommand { TapInteract = true }),
                    5 => new TitleAutomationStep(Stage, "QuitOut:HighlightYes(Left)", new ControlCommand { TapMenuLeft = true }),
                    6 => FinishQuitSequence(now),
                    _ => new TitleAutomationStep(Stage, "QuitOut:Done", ControlCommand.Idle),
                };
            }

            case TitleAutomationStage.QuittingWaitForTitle:
            {
                if (snap.Status == ConnectionStatus.AtMenu)
                {
                    EnterStage(TitleAutomationStage.WaitingForTitleSettle, now);
                    return new TitleAutomationStep(Stage, "Quit confirmed — waiting for title screen settle...", ControlCommand.Idle);
                }

                if (now - _stageEnteredTime >= QuitWaitTimeoutSeconds)
                {
                    _quitRetries++;
                    if (_quitRetries > MaxQuitRetries)
                    {
                        LastFailureReason = $"Failed to reach Title Screen after {MaxQuitRetries} quit-out attempts.";
                        EnterStage(TitleAutomationStage.Failed, now);
                        return new TitleAutomationStep(Stage, LastFailureReason, ControlCommand.Idle);
                    }

                    // Close any stale menu/dialog and retry Quit-Out cleanly
                    _seqStep = 0;
                    _cleanupStepsRemaining = 3;
                    _lastStepTime = now;
                    EnterStage(TitleAutomationStage.QuittingMenuSequence, now);
                    return new TitleAutomationStep(Stage, $"QuitOut:Retry({_quitRetries}/{MaxQuitRetries})", new ControlCommand { TapMenuCancel = true });
                }

                return new TitleAutomationStep(Stage, $"Waiting for Title Screen ({now - _stageEnteredTime:F1}s)...", ControlCommand.Idle);
            }

            case TitleAutomationStage.WaitingForTitleSettle:
            {
                // If somehow still InGame, go back to quitting
                if (snap.Status == ConnectionStatus.InGame)
                {
                    EnterStage(TitleAutomationStage.QuittingWaitControllable, now);
                    return new TitleAutomationStep(Stage, "Returned to InGame unexpectedly — retrying quit...", ControlCommand.Idle);
                }

                var elapsed = now - _stageEnteredTime;
                if (elapsed < TitleSettleSeconds)
                {
                    return new TitleAutomationStep(Stage, $"Title settle ({elapsed:F1}/{TitleSettleSeconds:F1}s)...", ControlCommand.Idle);
                }

                EnterStage(TitleAutomationStage.ReadyToSwapSave, now);
                return new TitleAutomationStep(Stage, "Title settled — requesting safe DRAKS0005.sl2 swap!", ControlCommand.Idle, RequestSaveSwap: true);
            }

            case TitleAutomationStage.ReadyToSwapSave:
            {
                if (_swapCompleted)
                {
                    EnterStage(TitleAutomationStage.LoadingFromTitle, now);
                    return new TitleAutomationStep(Stage, "Save swapped — loading character...", ControlCommand.Idle);
                }
                return new TitleAutomationStep(Stage, "Waiting for save swap callback...", ControlCommand.Idle, RequestSaveSwap: false);
            }

            case TitleAutomationStage.LoadingFromTitle:
            {
                if (snap.Status == ConnectionStatus.InGame && !snap.Player.IsDead && snap.Player.Hp > 0)
                {
                    if (_inGameStableSince < 0) _inGameStableSince = now;
                    if (now - _inGameStableSince >= InGameConfirmSeconds)
                    {
                        EnterStage(TitleAutomationStage.Completed, now);
                        return new TitleAutomationStep(Stage, "Practice save loaded and verified InGame!", ControlCommand.Idle);
                    }
                    return new TitleAutomationStep(Stage, "InGame detected — stabilizing load...", ControlCommand.Idle);
                }

                _inGameStableSince = -1;

                if (now - _stageEnteredTime >= LoadTimeoutSeconds)
                {
                    LastFailureReason = $"Timed out ({LoadTimeoutSeconds:F0}s) waiting to load practice save from Title Screen.";
                    EnterStage(TitleAutomationStage.Failed, now);
                    return new TitleAutomationStep(Stage, LastFailureReason, ControlCommand.Idle);
                }

                if (now - _stageEnteredTime < PostSwapDelaySeconds)
                    return new TitleAutomationStep(Stage, "Post-swap settle before pressing title button...", ControlCommand.Idle);

                if (_loadSlot < 0)
                {
                    // Default CONTINUE path: periodically press Enter + E to advance:
                    //   "PRESS ANY BUTTON" -> "Checking save data..." -> Offline Notice (if any) -> CONTINUE!
                    if (_loadPulsesSent == 0 || now - _lastStepTime >= LoadPulseIntervalSeconds)
                    {
                        _lastStepTime = now;
                        _loadPulsesSent++;
                        return new TitleAutomationStep(
                            Stage,
                            $"TitleLoad:ContinuePulse({_loadPulsesSent})",
                            new ControlCommand { TapMenuConfirm = true, TapInteract = true });
                    }
                    return new TitleAutomationStep(Stage, $"TitleLoad:WaitLoad({_loadPulsesSent})", ControlCommand.Idle);
                }
                else
                {
                    // Explicit Load Game slot path (slot 0..9)
                    return TickLoadSpecificSlot(now);
                }
            }

            default:
                return new TitleAutomationStep(Stage, "Idle", ControlCommand.Idle);
        }
    }

    private TitleAutomationStep FinishQuitSequence(double now)
    {
        EnterStage(TitleAutomationStage.QuittingWaitForTitle, now);
        return new TitleAutomationStep(Stage, "QuitOut:ConfirmYes(E)", new ControlCommand { TapInteract = true });
    }

    private TitleAutomationStep TickLoadSpecificSlot(double now)
    {
        // Step 0: Pass "PRESS ANY BUTTON"
        // Wait 2.6s for "Checking save data..." + offline banner check
        // Step 1: Dismiss offline notice (or open menu)
        // Wait 1.0s
        // Step 2: DownArrow -> highlight "LOAD GAME"
        // Step 3: E -> enter Load Game character list
        // Steps 4..(4 + _loadSlot - 1): DownArrow -> highlight target slot
        // Final step: E -> load character!
        var waitRequired = _seqStep switch
        {
            0 => 0.0,
            1 => 2.6,
            2 => 0.8,
            var s when s > 4 + _loadSlot => 2.0,
            _ => StepIntervalSeconds,
        };

        if (_seqStep > 0 && now - _lastStepTime < waitRequired)
            return new TitleAutomationStep(Stage, $"TitleLoadSlot({_loadSlot}):Wait(step={_seqStep})", ControlCommand.Idle);

        _lastStepTime = now;
        var step = _seqStep++;

        if (step == 0)
            return new TitleAutomationStep(Stage, "TitleLoadSlot:PressAnyButton", new ControlCommand { TapMenuConfirm = true });
        if (step == 1)
            return new TitleAutomationStep(Stage, "TitleLoadSlot:DismissOfflineBanner", new ControlCommand { TapMenuConfirm = true });
        if (step == 2)
            return new TitleAutomationStep(Stage, "TitleLoadSlot:HighlightLoadGame(Down)", new ControlCommand { TapMenuDown = true });
        if (step == 3)
            return new TitleAutomationStep(Stage, "TitleLoadSlot:OpenLoadGame(E)", new ControlCommand { TapInteract = true });

        var slotStepsDone = step - 4;
        if (slotStepsDone < _loadSlot)
            return new TitleAutomationStep(Stage, $"TitleLoadSlot:DownToSlot({slotStepsDone + 1}/{_loadSlot})", new ControlCommand { TapMenuDown = true });
        if (slotStepsDone == _loadSlot)
            return new TitleAutomationStep(Stage, $"TitleLoadSlot:SelectSlot({_loadSlot})", new ControlCommand { TapInteract = true });

        return new TitleAutomationStep(Stage, $"TitleLoadSlot:ConfirmRetry({_loadSlot})", new ControlCommand { TapInteract = true });
    }

    private void EnterStage(TitleAutomationStage next, double now)
    {
        Stage = next;
        _stageEnteredTime = now;
    }
}
