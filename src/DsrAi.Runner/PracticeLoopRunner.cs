using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using DsrAi.Brain;
using DsrAi.Core;
using DsrAi.Input;
using DsrAi.Memory;
using DsrAi.RL;

namespace DsrAi.Runner;

public enum PracticeGoal
{
    Firelink,
    Boss,
}

public sealed record PracticeLoopOptions(
    string SaveName,
    bool CaptureFirst,
    int Episodes,
    PracticeGoal Goal,
    bool ResetOnDeath,
    double EpisodeTimeoutSeconds,
    int LoadSlot,
    bool TrainLive,
    bool AutoFocus,
    bool RestoreOnExit,
    bool SkipInitialSwapIfAlreadyLoaded = false,
    bool ResetOnHit = false,
    VisionRecordConfig? RecordConfig = null,
    bool StopOnHitless = false,
    bool StopOnVictory = false);

public sealed record PracticeEpisodeReport(
    DateTimeOffset TimestampUtc,
    int Episode,
    string SaveName,
    string Goal,
    string Outcome,
    bool Victory,
    double DurationSeconds,
    int Deaths,
    int ArrowsDodged,
    int DoubleChugs,
    string FinalPhase,
    int? BossHpRemaining,
    int FineTunedEpisodesTotal,
    int HitsTaken = 0,
    int TotalDamageTaken = 0,
    bool IsHitless = false);

/// <summary>
/// Automated multi-episode Dark Souls Remastered practice harness using SpeedSouls-style
/// title-screen DRAKS0005.sl2 save swapping + live online PPO fine-tuning.
/// </summary>
public sealed class PracticeLoopRunner
{
    private readonly NavMesh _navMesh;
    private readonly AttackDatabase _attackDb;
    private readonly KeyBindingPreset _keys;
    private readonly SaveSwapManager _saveManager;
    private readonly string? _modelPath;
    private readonly string _liveExpPath;
    private readonly string _practiceLogPath;

    public PracticeLoopRunner(
        NavMesh navMesh,
        AttackDatabase attackDb,
        KeyBindingPreset keys,
        SaveSwapManager saveManager,
        string? modelPath,
        string liveExpPath,
        string practiceLogPath)
    {
        _navMesh = navMesh;
        _attackDb = attackDb;
        _keys = keys;
        _saveManager = saveManager;
        _modelPath = modelPath;
        _liveExpPath = liveExpPath;
        _practiceLogPath = practiceLogPath;
    }

    public int Run(PracticeLoopOptions opts)
    {
        if (string.IsNullOrWhiteSpace(_saveManager.ActiveSavePath))
        {
            Console.Error.WriteLine("[SAVE] Could not locate DRAKS0005.sl2 under Documents\\NBGI\\DARK SOULS REMASTERED. Pass --save-target <path>.");
            return 1;
        }

        if (!opts.CaptureFirst && !_saveManager.SaveExists(opts.SaveName))
        {
            Console.Error.WriteLine($"[SAVE] Practice save '{opts.SaveName}' does not exist in {_saveManager.SavesDirectory}.");
            Console.Error.WriteLine("       Capture one first with --save-capture <name> or pass --capture-first <name> while standing at your desired checkpoint.");
            return 1;
        }

        // Always create immutable original backup + timestamped session backup before touching DRAKS0005.sl2
        var sessionBackup = _saveManager.CreateSessionBackup();
        if (!sessionBackup.Success)
        {
            Console.Error.WriteLine($"[SAVE] Safety backup failed: {sessionBackup.Message}");
            return 1;
        }

        var pathfinder = new NavPathfinder(_navMesh);
        var steerer = new CameraSteerer(_keys.MousePixelsPerRadian);
        NeuralCombatController? neuralCombat = null;
        string combatLabel;
        if (!string.IsNullOrEmpty(_modelPath) && File.Exists(_modelPath))
        {
            var net = ActorCriticNetwork.Load(_modelPath);
            combatLabel = opts.TrainLive
                ? $"PPO Neural Network ({net.ParameterCount:N0} params, BossWR={net.LastBossWinRate * 100:F0}%) + LIVE ONLINE FINE-TUNING"
                : $"PPO Neural Network ({net.ParameterCount:N0} params, BossWR={net.LastBossWinRate * 100:F0}%) [fixed weights]";
            neuralCombat = new NeuralCombatController(
                net,
                _attackDb,
                steerer,
                enableOnlineLearning: opts.TrainLive,
                modelSavePath: opts.TrainLive ? _modelPath : null,
                experienceLogPath: _liveExpPath);
        }
        else
        {
            combatLabel = "Heuristic fallback";
        }

        var agent = new AsylumAgent(pathfinder, _attackDb, steerer, neuralCombat);
        var automator = new TitleScreenAutomator();

        Console.WriteLine("=========================================================================");
        Console.WriteLine("  Dark Souls Remastered — Automated Save-Swap Practice Loop              ");
        Console.WriteLine("=========================================================================");
        Console.WriteLine($"  Active Save  : {_saveManager.ActiveSavePath}");
        Console.WriteLine($"  Original Bkp : {_saveManager.OriginalBackupPath}");
        Console.WriteLine($"  Practice Save: {opts.SaveName}{(opts.CaptureFirst ? " (will quit-out & capture first)" : "")}");
        Console.WriteLine($"  Goal / Limit : {opts.Goal} | Episodes={(opts.Episodes == 0 ? "INFINITE" : opts.Episodes)} | Timeout={opts.EpisodeTimeoutSeconds:F0}s | ResetOnDeath={opts.ResetOnDeath} | ResetOnHit={opts.ResetOnHit}");
        Console.WriteLine($"  Combat AI    : {combatLabel}");
        if (opts.RecordConfig is not null)
            Console.WriteLine($"  Vision Rec   : ON ({opts.RecordConfig.Width}x{opts.RecordConfig.Height} @ {opts.RecordConfig.TargetFps}fps q={opts.RecordConfig.JpegQuality}{(opts.RecordConfig.KeepVictoriesOnly ? ", victories-only" : "")} -> {opts.RecordConfig.DatasetRootDir})");
        Console.WriteLine($"  Controls     : [{_keys.PauseHotkey}] Pause/Resume   [{_keys.StopHotkey}] Emergency Stop   Ctrl+C Quit");
        Console.WriteLine("  Safety       : Offline only, read-only RAM, swaps ONLY on Title Screen.");
        Console.WriteLine("-------------------------------------------------------------------------");

        using var reader = new DsrMemoryReader();
        using var input = new SendInputController(_keys);
        using var recorder = opts.RecordConfig is not null ? new VisionDatasetRecorder(opts.RecordConfig) : null;

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var clock = Stopwatch.StartNew();
        var reports = new List<PracticeEpisodeReport>();
        var paused = false;
        var stopRequested = false;
        var focusedOnce = false;

        try
        {
            // Optional Step 0: Quit out from current checkpoint & capture practice save cleanly at Title Screen
            if (opts.CaptureFirst)
            {
                Console.WriteLine($"\n[CAPTURE] Preparing clean Title-Screen capture for '{opts.SaveName}'...");
                var preSnap = reader.Poll();
                var prePhase = preSnap.Status == ConnectionStatus.InGame
                    ? AsylumGoalResolver.Resolve(preSnap, false, false, false, false).ToString()
                    : "AtMenu";

                if (!RunTitleCycle(
                    reader,
                    input,
                    automator,
                    clock,
                    cts.Token,
                    opts.AutoFocus,
                    ref focusedOnce,
                    ref paused,
                    ref stopRequested,
                    quitOnly: true,
                    loadSlot: opts.LoadSlot,
                    onTitleSettled: () =>
                    {
                        _saveManager.WaitForActiveSaveQuiet(quietSeconds: 1.0, maxWaitSeconds: 5.0);
                        var cap = _saveManager.CaptureSave(opts.SaveName, preSnap, prePhase, "Captured cleanly at Title Screen via --capture-first");
                        Console.WriteLine($"[CAPTURE] {cap.Message}");
                        return cap;
                    }))
                {
                    return stopRequested ? 0 : 1;
                }
            }

            var episode = 0;
            while (!cts.IsCancellationRequested && !stopRequested && (opts.Episodes == 0 || episode < opts.Episodes))
            {
                episode++;
                Console.WriteLine($"\n==================== EPISODE {episode}{(opts.Episodes > 0 ? $"/{opts.Episodes}" : "")} (Save: {opts.SaveName}) ====================");

                var needSwap = !(episode == 1 && opts.SkipInitialSwapIfAlreadyLoaded && reader.Poll().Status == ConnectionStatus.InGame);
                if (needSwap)
                {
                    var loadedValid = false;
                    for (var swapTry = 1; swapTry <= 2 && !loadedValid && !cts.IsCancellationRequested && !stopRequested; swapTry++)
                    {
                        automator.TitleSettleSeconds = swapTry == 1 ? 2.6 : 4.0;
                        var ok = RunTitleCycle(
                            reader,
                            input,
                            automator,
                            clock,
                            cts.Token,
                            opts.AutoFocus,
                            ref focusedOnce,
                            ref paused,
                            ref stopRequested,
                            quitOnly: false,
                            loadSlot: opts.LoadSlot,
                            onTitleSettled: () =>
                            {
                                _saveManager.WaitForActiveSaveQuiet(quietSeconds: 1.0, maxWaitSeconds: 5.0);
                                var sw = _saveManager.SwapInSave(opts.SaveName);
                                Console.WriteLine($"[SWAP] {sw.Message}");
                                return sw;
                            });

                        if (!ok)
                            break;

                        reader.ResetTransientCaches();
                        var checkSnap = reader.Poll();
                        if (IsStaleCompletedSave(checkSnap, opts.Goal))
                        {
                            Console.WriteLine($"[SWAP] Warning: Loaded state already shows goal complete (Firelink={checkSnap.Flags.ArrivedAtFirelinkShrine}, BossDead={checkSnap.Flags.AsylumDemonDefeated}). Retrying title swap ({swapTry}/2)...");
                            continue;
                        }
                        loadedValid = true;
                    }

                    if (stopRequested || cts.IsCancellationRequested)
                        break;

                    if (!loadedValid)
                    {
                        Console.Error.WriteLine($"[EP {episode}] Could not load a fresh practice save '{opts.SaveName}'. Stopping practice loop.");
                        return 1;
                    }
                }

                // Run the live episode!
                var epReport = RunSingleEpisode(
                    episode,
                    opts,
                    reader,
                    input,
                    agent,
                    steerer,
                    recorder,
                    clock,
                    cts.Token,
                    ref focusedOnce,
                    ref paused,
                    ref stopRequested);

                if (epReport is not null)
                {
                    reports.Add(epReport);
                    AppendPracticeLog(epReport);
                    PrintScoreboard(reports, epReport);

                    if (opts.StopOnHitless && epReport.IsHitless)
                    {
                        Console.WriteLine($"\n=== HITLESS GOAL COMPLETE on Episode {episode} ({epReport.DurationSeconds:F1}s, 0 hits, 0 deaths)! ===");
                        break;
                    }
                    if (opts.StopOnVictory && epReport.Victory)
                    {
                        Console.WriteLine($"\n=== VICTORY GOAL COMPLETE on Episode {episode} ({epReport.DurationSeconds:F1}s, {epReport.HitsTaken} hits)! ===");
                        break;
                    }
                }
            }
        }
        finally
        {
            input.ReleaseAll();
            if (opts.RestoreOnExit)
            {
                var snap = reader.Poll();
                if (snap.Status != ConnectionStatus.InGame)
                {
                    var res = _saveManager.RestoreOriginalSave();
                    Console.WriteLine($"\n[RESTORE] {res.Message}");
                }
                else
                {
                    Console.WriteLine("\n[RESTORE] DSR is still InGame — quit to Title Screen and run --save-restore to restore your original save safely.");
                }
            }

            if (reports.Count > 0)
            {
                Console.WriteLine($"\n[PRACTICE] Session finished: {reports.Count(r => r.Victory)}/{reports.Count} victories | Logged -> {_practiceLogPath}");
                if (agent.LiveCombatEpisodesFineTuned > 0)
                    Console.WriteLine($"[RL] Total live combat episodes fine-tuned: {agent.LiveCombatEpisodesFineTuned} -> {_modelPath}");
            }
        }

        return 0;
    }

    /// <summary>
    /// Safely resets Dark Souls Remastered to a captured practice save:
    /// quits to Title Screen if currently InGame, waits for DRAKS0005.sl2 write quiet,
    /// swaps in <paramref name="saveName"/>, and loads back into the game.
    /// </summary>
    public int ResetSave(string saveName, bool autoFocus, int loadSlot = -1)
    {
        if (string.IsNullOrWhiteSpace(_saveManager.ActiveSavePath))
        {
            Console.Error.WriteLine("[SAVE] Could not locate DRAKS0005.sl2 under Documents\\NBGI\\DARK SOULS REMASTERED. Pass --save-target <path>.");
            return 1;
        }

        if (!_saveManager.SaveExists(saveName))
        {
            Console.Error.WriteLine($"[SAVE] Practice save '{saveName}' does not exist in {_saveManager.SavesDirectory}.");
            return 1;
        }

        var sessionBackup = _saveManager.CreateSessionBackup();
        if (!sessionBackup.Success)
        {
            Console.Error.WriteLine($"[SAVE] Safety backup failed: {sessionBackup.Message}");
            return 1;
        }

        using var reader = new DsrMemoryReader();
        using var input = new SendInputController(_keys);
        var automator = new TitleScreenAutomator();
        var clock = Stopwatch.StartNew();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var paused = false;
        var stopRequested = false;
        var focusedOnce = false;

        try
        {
            var initSnap = reader.Poll();
            if (initSnap.Status == ConnectionStatus.NotRunning)
            {
                _saveManager.WaitForActiveSaveQuiet(quietSeconds: 0.8, maxWaitSeconds: 4.0);
                var sw = _saveManager.SwapInSave(saveName);
                Console.WriteLine($"[RESET] DSR is not running — swapped directly: {sw.Message}");
                return sw.Success ? 0 : 1;
            }

            Console.WriteLine($"[RESET] Resetting live DSR session to practice save '{saveName}' via Title Screen...");
            for (var swapTry = 1; swapTry <= 2 && !cts.IsCancellationRequested && !stopRequested; swapTry++)
            {
                automator.TitleSettleSeconds = swapTry == 1 ? 2.6 : 4.0;
                var ok = RunTitleCycle(
                    reader,
                    input,
                    automator,
                    clock,
                    cts.Token,
                    autoFocus,
                    ref focusedOnce,
                    ref paused,
                    ref stopRequested,
                    quitOnly: false,
                    loadSlot: loadSlot,
                    onTitleSettled: () =>
                    {
                        _saveManager.WaitForActiveSaveQuiet(quietSeconds: 1.0, maxWaitSeconds: 5.0);
                        var sw = _saveManager.SwapInSave(saveName);
                        Console.WriteLine($"[SWAP] {sw.Message}");
                        return sw;
                    });

                if (!ok)
                    return stopRequested ? 0 : 1;

                reader.ResetTransientCaches();
                var checkSnap = reader.Poll();
                if (IsStaleCompletedSave(checkSnap, PracticeGoal.Firelink))
                {
                    Console.WriteLine($"[SWAP] Warning: Loaded state still shows Firelink={checkSnap.Flags.ArrivedAtFirelinkShrine}. Retrying ({swapTry}/2)...");
                    continue;
                }

                Console.WriteLine($"[RESET] Done! Loaded '{saveName}' | Pos={checkSnap.Player.Position} HP={checkSnap.Player.Hp}/{checkSnap.Player.MaxHp} Estus={checkSnap.Inventory.EstusCharges} BossDead={checkSnap.Flags.AsylumDemonDefeated} Firelink={checkSnap.Flags.ArrivedAtFirelinkShrine}");
                return 0;
            }

            Console.Error.WriteLine($"[RESET] Failed to verify fresh '{saveName}' state after retry.");
            return 1;
        }
        finally
        {
            input.ReleaseAll();
        }
    }

    private PracticeEpisodeReport? RunSingleEpisode(
        int episode,
        PracticeLoopOptions opts,
        DsrMemoryReader reader,
        SendInputController input,
        AsylumAgent agent,
        CameraSteerer steerer,
        VisionDatasetRecorder? recorder,
        Stopwatch clock,
        CancellationToken ct,
        ref bool focusedOnce,
        ref bool paused,
        ref bool stopRequested)
    {
        var initSnap = reader.Poll();
        agent.ResetForNewRun(initSnap.Status == ConnectionStatus.InGame ? initSnap.Player.Position : null, initSnap.TimestampSeconds);
        recorder?.StartEpisode(episode, opts.SaveName, opts.Goal.ToString());

        var epStart = clock.Elapsed.TotalSeconds;
        var lastTick = epStart;
        var lastLog = -10.0;
        var lastLoggedPhase = AsylumPhase.WaitingForGame;
        var crowBoxStuckSince = -1.0;
        var crowBoxPos = Vec3.Zero;
        var lastKnownDemonHp = (int?)null;
        var prevHp = initSnap.Status == ConnectionStatus.InGame ? initSnap.Player.Hp : -1;
        var hitsTaken = 0;
        var totalDamageTaken = 0;
        var lastHitLoggedTime = -10.0;

        const double targetDt = 1.0 / 60.0;
        var outcome = "STOPPED";
        var victory = false;

        while (!ct.IsCancellationRequested)
        {
            var now = clock.Elapsed.TotalSeconds;
            var epElapsed = now - epStart;
            var dt = (float)Math.Clamp(now - lastTick, 0.001, 0.1);
            lastTick = now;

            if (input.IsStopHotkeyPressed())
            {
                Console.WriteLine("\n[STOP] Emergency stop hotkey pressed. Releasing all inputs.");
                stopRequested = true;
                break;
            }

            if (input.IsPauseHotkeyPressed())
            {
                paused = !paused;
                if (paused) input.ReleaseAll();
                Console.WriteLine($"\n[{(paused ? "PAUSED" : "RESUMED")}]");
            }

            var snap = reader.Poll();
            TryFocusOnce(reader, opts.AutoFocus, ref focusedOnce);

            var focused = input.IsTargetWindowFocused(reader.GameWindowHandle);
            if (paused || !focused || snap.Status != ConnectionStatus.InGame)
            {
                input.ReleaseAll();
                if (now - lastLog >= 2.0)
                {
                    lastLog = now;
                    Console.WriteLine($"[EP {episode} {epElapsed,5:F1}s] {(paused ? "PAU" : (!focused ? "UNF" : snap.Status.ToString()))} | {snap.Detail}");
                }
                Thread.Sleep(16);
                continue;
            }

            var demon = snap.FindAsylumDemon();
            if (demon is not null)
                lastKnownDemonHp = demon.Hp;

            var decision = agent.Tick(snap, dt);

            // Hitless forensics: detect every single HP drop in real time!
            if (prevHp > 0 && snap.Player.Hp < prevHp && snap.Player.Hp >= 0)
            {
                var dmg = prevHp - snap.Player.Hp;
                totalDamageTaken += dmg;
                if (now - lastHitLoggedTime >= 0.35)
                {
                    hitsTaken++;
                    lastHitLoggedTime = now;
                    Console.WriteLine($"[EP {episode} {epElapsed,5:F1}s] HIT   -{dmg} HP ({prevHp}->{snap.Player.Hp}) | {decision.Phase} | {decision.SubState} | Pos={snap.Player.Position} RH={snap.Player.RightWeaponId} LH={snap.Player.LeftWeaponId} Anim={snap.Player.AnimId}");
                }
            }
            if (snap.Player.Hp >= 0)
                prevHp = snap.Player.Hp;

            if (decision.Phase != lastLoggedPhase)
            {
                lastLoggedPhase = decision.Phase;
                Console.WriteLine($"[EP {episode} {epElapsed,5:F1}s] PHASE -> {decision.Phase} | {decision.SubState} | Pos={snap.Player.Position} HP={snap.Player.Hp}/{snap.Player.MaxHp}");
            }
            else if (decision.SubState.Contains("RollArrow") || decision.SubState.Contains("DoubleChug"))
            {
                Console.WriteLine($"[EP {episode} {epElapsed,5:F1}s] EVT   {decision.SubState} | Pos={snap.Player.Position} HP={snap.Player.Hp}/{snap.Player.MaxHp} Est={snap.Inventory.EstusCharges}");
            }
            else if (now - lastLog >= 3.0)
            {
                lastLog = now;
                var bossTxt = demon is not null ? $" | DemonHP={demon.Hp}/{demon.MaxHp}" : "";
                Console.WriteLine($"[EP {episode} {epElapsed,5:F1}s] ACT   {decision.Phase} | {decision.SubState} | Pos={snap.Player.Position} HP={snap.Player.Hp}/{snap.Player.MaxHp} Est={snap.Inventory.EstusCharges}{bossTxt}");
            }

            // Capture visual frame I_k BEFORE applying action a_k for exact causal alignment!
            recorder?.RecordTick(reader.GameWindowHandle, snap, decision, dt);
            input.Apply(decision.Command, dt, reader.GameWindowHandle);

            // Check goal completion!
            if (opts.Goal == PracticeGoal.Boss && snap.Flags.AsylumDemonDefeated)
            {
                victory = true;
                outcome = "VICTORY_BOSS";
                lastKnownDemonHp = 0;
                break;
            }

            if (opts.Goal == PracticeGoal.Firelink)
            {
                if (decision.Phase == AsylumPhase.ArrivedAtFirelinkShrine || snap.Flags.ArrivedAtFirelinkShrine)
                {
                    victory = true;
                    outcome = "VICTORY_FIRELINK";
                    lastKnownDemonHp = 0;
                    break;
                }

                // Detect Giant Crow cutscene trigger in region 1812000 (player freezes at Z <= -90.8, Y >= 210.5 after BossDead)
                if (snap.Flags.AsylumDemonDefeated && snap.Flags.ExitDoorsUnlocked
                    && snap.Player.Position.Z <= -90.8f && snap.Player.Position.Y >= 210.5f)
                {
                    if (crowBoxStuckSince < 0 || snap.Player.Position.DistanceTo(crowBoxPos) > 0.15f)
                    {
                        crowBoxStuckSince = now;
                        crowBoxPos = snap.Player.Position;
                    }
                    else if (now - crowBoxStuckSince >= 3.5)
                    {
                        victory = true;
                        outcome = "VICTORY_CROW_CUTSCENE";
                        lastKnownDemonHp = 0;
                        // Tap Esc once to skip the Giant Crow cutscene straight to Firelink Shrine load before quitting out!
                        input.ReleaseAll();
                        input.Apply(new ControlCommand { TapMenuOpen = true }, 0.05f, reader.GameWindowHandle);
                        Thread.Sleep(120);
                        input.ReleaseAll();
                        // Give DSR time to finish the Firelink Shrine warp load screen so Quit-Out succeeds on attempt 1
                        var settleEnd = clock.Elapsed.TotalSeconds + 10.0;
                        var sawLoad = false;
                        while (clock.Elapsed.TotalSeconds < settleEnd && !ct.IsCancellationRequested)
                        {
                            var postSnap = reader.Poll();
                            if (postSnap.Status == ConnectionStatus.AtMenu) sawLoad = true;
                            if (sawLoad && postSnap.Status == ConnectionStatus.InGame && !postSnap.Player.IsDead)
                            {
                                Thread.Sleep(800);
                                break;
                            }
                            Thread.Sleep(150);
                        }
                        break;
                    }
                }
                else
                {
                    crowBoxStuckSince = -1.0;
                }
            }

            if (opts.ResetOnHit && hitsTaken > 0)
            {
                victory = false;
                outcome = $"HIT_RESET({decision.Phase})";
                break;
            }

            if (opts.ResetOnDeath && agent.DeathsObserved > 0)
            {
                victory = false;
                outcome = "DEATH";
                break;
            }

            if (epElapsed >= opts.EpisodeTimeoutSeconds)
            {
                victory = false;
                outcome = "TIMEOUT";
                break;
            }

            var stepElapsed = clock.Elapsed.TotalSeconds - now;
            var sleepMs = (int)((targetDt - stepElapsed) * 1000.0);
            if (sleepMs > 0)
                Thread.Sleep(sleepMs);
        }

        input.ReleaseAll();
        if (stopRequested || ct.IsCancellationRequested)
        {
            recorder?.AbortEpisode();
            return null;
        }

        var totalDur = clock.Elapsed.TotalSeconds - epStart;
        var isHitless = victory && hitsTaken == 0;
        if (isHitless)
            outcome = $"HITLESS_{outcome}";

        var recSummary = recorder?.FinishEpisode(outcome, victory, totalDur, agent.DeathsObserved, hitsTaken, totalDamageTaken);
        if (recSummary is not null)
        {
            if (recSummary.Discarded)
                Console.WriteLine($"[REC] Discarded non-victory episode {recSummary.EpisodeId} ({recSummary.FrameCount} frames)");
            else
                Console.WriteLine($"[REC] Saved {recSummary.EpisodeId} | {recSummary.FrameCount} frames ({recSummary.CombatFrames} combat, {recSummary.BossFrames} boss, {recSummary.MenuFrames} menu | rolls={recSummary.RollEvents} attacks={recSummary.AttackEvents} drop={recSummary.DroppedFrames}) -> {recSummary.EpisodeDir}");
        }
        return new PracticeEpisodeReport(
            TimestampUtc: DateTimeOffset.UtcNow,
            Episode: episode,
            SaveName: opts.SaveName,
            Goal: opts.Goal.ToString(),
            Outcome: outcome,
            Victory: victory,
            DurationSeconds: Math.Round(totalDur, 2),
            Deaths: agent.DeathsObserved,
            ArrowsDodged: agent.ArrowsDodged,
            DoubleChugs: agent.DoubleChugsExecuted,
            FinalPhase: agent.CurrentPhase.ToString(),
            BossHpRemaining: lastKnownDemonHp,
            FineTunedEpisodesTotal: agent.LiveCombatEpisodesFineTuned,
            HitsTaken: hitsTaken,
            TotalDamageTaken: totalDamageTaken,
            IsHitless: isHitless);
    }

    private bool RunTitleCycle(
        DsrMemoryReader reader,
        SendInputController input,
        TitleScreenAutomator automator,
        Stopwatch clock,
        CancellationToken ct,
        bool autoFocus,
        ref bool focusedOnce,
        ref bool paused,
        ref bool stopRequested,
        bool quitOnly,
        int loadSlot,
        Func<SaveSwapResult> onTitleSettled)
    {
        var initSnap = reader.Poll();
        if (quitOnly)
            automator.StartQuitToTitleOnly(initSnap.TimestampSeconds);
        else
            automator.StartCycle(initSnap.TimestampSeconds, loadSlot: loadSlot);

        var lastLog = -10.0;
        var lastStage = TitleAutomationStage.Idle;
        var lastTick = clock.Elapsed.TotalSeconds;

        while (!ct.IsCancellationRequested)
        {
            var now = clock.Elapsed.TotalSeconds;
            var dt = (float)Math.Clamp(now - lastTick, 0.001, 0.1);
            lastTick = now;

            if (input.IsStopHotkeyPressed())
            {
                Console.WriteLine("\n[STOP] Emergency stop hotkey pressed during title/swap transition.");
                stopRequested = true;
                input.ReleaseAll();
                return false;
            }

            if (input.IsPauseHotkeyPressed())
            {
                paused = !paused;
                if (paused) input.ReleaseAll();
                Console.WriteLine($"\n[{(paused ? "PAUSED" : "RESUMED")}]");
            }

            var snap = reader.Poll();
            if (snap.Status == ConnectionStatus.NotRunning)
            {
                input.ReleaseAll();
                if (now - lastLog >= 2.0)
                {
                    lastLog = now;
                    Console.WriteLine("[TITLE] Waiting for DarkSoulsRemastered.exe...");
                }
                Thread.Sleep(250);
                continue;
            }

            TryFocusOnce(reader, autoFocus, ref focusedOnce);

            var focused = input.IsTargetWindowFocused(reader.GameWindowHandle);
            if (paused || !focused)
            {
                input.ReleaseAll();
                if (now - lastLog >= 2.0)
                {
                    lastLog = now;
                    Console.WriteLine($"[TITLE] {(paused ? "PAUSED" : "UNFOCUSED")} — click into DSR window to continue ({automator.Stage})");
                }
                Thread.Sleep(30);
                continue;
            }

            var step = automator.Tick(snap);
            if (step.Stage != lastStage || now - lastLog >= 2.5)
            {
                lastStage = step.Stage;
                lastLog = now;
                Console.WriteLine($"[TITLE] {step.Stage}: {step.Detail}");
            }

            if (step.RequestSaveSwap)
            {
                input.ReleaseAll();
                var swapRes = onTitleSettled();
                automator.NotifySaveSwapped(reader.Poll().TimestampSeconds, swapRes.Success, swapRes.Message);
                continue;
            }

            input.Apply(step.Command, dt, reader.GameWindowHandle);

            if (step.Stage == TitleAutomationStage.Completed)
            {
                input.ReleaseAll();
                return true;
            }

            if (step.Stage == TitleAutomationStage.Failed)
            {
                input.ReleaseAll();
                Console.Error.WriteLine($"[TITLE] Transition failed: {automator.LastFailureReason}");
                return false;
            }

            Thread.Sleep(16);
        }

        input.ReleaseAll();
        return false;
    }

    private static bool IsStaleCompletedSave(GameSnapshot snap, PracticeGoal goal)
    {
        if (snap.Status != ConnectionStatus.InGame) return false;
        if (snap.Flags.ArrivedAtFirelinkShrine) return true;
        if (goal == PracticeGoal.Boss && snap.Flags.AsylumDemonDefeated) return true;
        return false;
    }

    private void AppendPracticeLog(PracticeEpisodeReport report)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_practiceLogPath)!);
            var line = JsonSerializer.Serialize(report);
            File.AppendAllText(_practiceLogPath, line + Environment.NewLine);
        }
        catch
        {
            // Non-fatal logging error
        }
    }

    private static void PrintScoreboard(List<PracticeEpisodeReport> all, PracticeEpisodeReport latest)
    {
        var wins = all.Count(r => r.Victory);
        var hitlessWins = all.Count(r => r.IsHitless);
        var winPct = wins * 100.0 / Math.Max(1, all.Count);
        var bestWin = all.Where(r => r.Victory).Select(r => r.DurationSeconds).DefaultIfEmpty(0).Min();
        var minHitsWin = all.Where(r => r.Victory).Select(r => r.HitsTaken).DefaultIfEmpty(-1).Min();
        var totalArrows = all.Sum(r => r.ArrowsDodged);
        var totalDoubleChugs = all.Sum(r => r.DoubleChugs);

        Console.WriteLine("-------------------------------------------------------------------------");
        Console.WriteLine($"  EP {latest.Episode} RESULT : {latest.Outcome} in {latest.DurationSeconds:F1}s | Hits={latest.HitsTaken} (-{latest.TotalDamageTaken} HP) | Deaths={latest.Deaths} | Arrows={latest.ArrowsDodged} | DoubleChugs={latest.DoubleChugs} | BossHP={latest.BossHpRemaining?.ToString() ?? "-"}");
        Console.WriteLine($"  SCOREBOARD   : {wins}/{all.Count} wins ({winPct:F0}%) | HITLESS={hitlessWins}/{all.Count} | MinHits={(minHitsWin >= 0 ? minHitsWin.ToString() : "-")} | Best={(bestWin > 0 ? $"{bestWin:F1}s" : "-")} | Arrows={totalArrows} | OnlineRL={latest.FineTunedEpisodesTotal}");
        Console.WriteLine("-------------------------------------------------------------------------");
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    private static void TryFocusOnce(DsrMemoryReader reader, bool autoFocus, ref bool focusedOnce)
    {
        if (autoFocus && !focusedOnce && reader.GameWindowHandle != nint.Zero)
        {
            ShowWindow(reader.GameWindowHandle, 9);
            SetForegroundWindow(reader.GameWindowHandle);
            focusedOnce = true;
        }
    }
}
