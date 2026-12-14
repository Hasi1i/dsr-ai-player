using System.Diagnostics;
using System.Text.Json;
using DsrAi.Brain;
using DsrAi.Core;
using DsrAi.Input;
using DsrAi.Memory;
using DsrAi.RL;

namespace DsrAi.Runner;

internal static class Program
{
    private static int Main(string[] args)
    {
        var mode = "run";
        string? keysPreset = null;
        var dryRun = false;
        double? maxSeconds = null;
        var autoFocus = false;
        var trainLive = false;
        var useHeuristic = false;
        var resumeTrain = false;
        var trainIters = 160;
        var trainSeed = 2026;

        // Save swapping & practice loop flags
        string? saveName = null;
        string? saveNotes = null;
        string? saveTarget = null;
        var saveForce = false;
        var captureFirst = false;
        var practiceEpisodes = 10;
        var practiceGoal = PracticeGoal.Firelink;
        var resetOnDeath = false;
        var resetOnHit = false;
        var stopOnHitless = false;
        var stopOnVictory = false;
        double? episodeTimeout = null;
        var loadSlot = -1;
        var noTrainLive = false;
        var restoreOnExit = false;
        var skipInitialSwap = false;

        // Vision-only dataset recording flags
        var recordVision = false;
        string? recordDir = null;
        var recordFps = 15;
        var recordWidth = 320;
        var recordHeight = 180;
        var recordQuality = 90;
        var recordVictoriesOnly = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--probe":
                    mode = "probe";
                    break;
                case "--simulate":
                    mode = "simulate";
                    break;
                case "--train":
                    mode = "train";
                    break;
                case "--resume":
                    resumeTrain = true;
                    break;
                case "--eval":
                    mode = "eval";
                    break;
                case "--train-live":
                    trainLive = true;
                    break;
                case "--no-train-live":
                    noTrainLive = true;
                    break;
                case "--heuristic":
                    useHeuristic = true;
                    break;
                case "--iters" when i + 1 < args.Length && int.TryParse(args[i + 1], out var it):
                    trainIters = Math.Clamp(it, 10, 2000);
                    i++;
                    break;
                case "--seed" when i + 1 < args.Length && int.TryParse(args[i + 1], out var sd):
                    trainSeed = sd;
                    i++;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--focus":
                    autoFocus = true;
                    break;
                case "--duration" when i + 1 < args.Length && double.TryParse(args[i + 1], out var secs):
                    maxSeconds = secs;
                    i++;
                    break;
                case "--keys" when i + 1 < args.Length:
                    keysPreset = args[++i];
                    break;
                case "--save-list":
                    mode = "save-list";
                    break;
                case "--save-capture" when i + 1 < args.Length:
                    mode = "save-capture";
                    saveName = args[++i];
                    break;
                case "--save-load" when i + 1 < args.Length:
                    mode = "save-load";
                    saveName = args[++i];
                    break;
                case "--save-reset":
                    mode = "save-reset";
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                        saveName = args[++i];
                    break;
                case "--save-restore":
                    mode = "save-restore";
                    break;
                case "--save-target" when i + 1 < args.Length:
                    saveTarget = args[++i];
                    break;
                case "--notes" when i + 1 < args.Length:
                    saveNotes = args[++i];
                    break;
                case "--force":
                    saveForce = true;
                    break;
                case "--practice-loop":
                    mode = "practice-loop";
                    break;
                case "--save" when i + 1 < args.Length:
                    saveName = args[++i];
                    break;
                case "--capture-first" when i + 1 < args.Length:
                    saveName = args[++i];
                    captureFirst = true;
                    break;
                case "--episodes" when i + 1 < args.Length && int.TryParse(args[i + 1], out var eps):
                    practiceEpisodes = Math.Max(0, eps);
                    i++;
                    break;
                case "--stop-on" when i + 1 < args.Length:
                    var g = args[++i].ToLowerInvariant();
                    practiceGoal = g is "boss" or "demon" or "asylum_demon" ? PracticeGoal.Boss : PracticeGoal.Firelink;
                    break;
                case "--reset-on-death":
                    resetOnDeath = true;
                    break;
                case "--reset-on-hit" or "--hitless":
                    resetOnHit = true;
                    break;
                case "--stop-on-hitless":
                    stopOnHitless = true;
                    break;
                case "--stop-on-victory":
                    stopOnVictory = true;
                    break;
                case "--episode-timeout" when i + 1 < args.Length && double.TryParse(args[i + 1], out var et):
                    episodeTimeout = Math.Max(30, et);
                    i++;
                    break;
                case "--load-slot" when i + 1 < args.Length && int.TryParse(args[i + 1], out var slot):
                    loadSlot = Math.Clamp(slot, 0, 9);
                    i++;
                    break;
                case "--restore-on-exit":
                    restoreOnExit = true;
                    break;
                case "--skip-initial-swap":
                    skipInitialSwap = true;
                    break;
                case "--record":
                    recordVision = true;
                    break;
                case "--record-dir" when i + 1 < args.Length:
                    recordVision = true;
                    recordDir = args[++i];
                    break;
                case "--record-fps" when i + 1 < args.Length && int.TryParse(args[i + 1], out var rfps):
                    recordFps = Math.Clamp(rfps, 1, 30);
                    i++;
                    break;
                case "--record-size" when i + 1 < args.Length:
                    var parts = args[++i].Split('x', 'X');
                    if (parts.Length == 2 && int.TryParse(parts[0], out var rw) && int.TryParse(parts[1], out var rh))
                    {
                        recordWidth = Math.Clamp(rw, 64, 1280);
                        recordHeight = Math.Clamp(rh, 64, 720);
                    }
                    break;
                case "--record-quality" when i + 1 < args.Length && int.TryParse(args[i + 1], out var rq):
                    recordQuality = Math.Clamp(rq, 40, 100);
                    i++;
                    break;
                case "--record-victories-only":
                    recordVision = true;
                    recordVictoriesOnly = true;
                    break;
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
            }
        }

        var root = FindRepoRoot();
        var navPath = Path.Combine(root, "data", "asylum_navmesh.json");
        var atkPath = Path.Combine(root, "data", "attack_timings.json");
        var keyCfgPath = Path.Combine(root, "config", "keybindings.json");
        var modelPath = Path.Combine(root, "models", "combat_policy.json");
        var trainingLogPath = Path.Combine(root, "models", "training_log.json");
        var liveExpPath = Path.Combine(root, "data", "live_experiences.jsonl");
        var practiceLogPath = Path.Combine(root, "data", "practice_runs.jsonl");
        var savesDir = Path.Combine(root, "saves");
        var recordConfig = recordVision
            ? new VisionRecordConfig(
                DatasetRootDir: string.IsNullOrWhiteSpace(recordDir) ? Path.Combine(root, "data", "vision_dataset") : Path.GetFullPath(recordDir),
                TargetFps: recordFps,
                Width: recordWidth,
                Height: recordHeight,
                JpegQuality: recordQuality,
                KeepVictoriesOnly: recordVictoriesOnly)
            : null;

        var saveManager = new SaveSwapManager(savesDir, saveTarget);
        if (mode == "save-list")
            return RunSaveList(saveManager);
        if (mode == "save-capture")
            return RunSaveCapture(saveManager, saveName!, saveNotes);
        if (mode == "save-load")
            return RunSaveLoad(saveManager, saveName!, saveForce);
        if (mode == "save-restore")
            return RunSaveRestore(saveManager, saveForce);

        if (!File.Exists(navPath) || !File.Exists(atkPath))
        {
            Console.Error.WriteLine($"Missing extracted game data in {Path.Combine(root, "data")}. Run tools/extract_asylum_data.py first.");
            return 1;
        }

        var navMesh = NavMesh.LoadFromFile(navPath);
        var attackDb = AttackDatabase.LoadFromFile(atkPath);
        var keyPreset = KeyBindingConfig.LoadPreset(keyCfgPath, keysPreset);

        if (mode == "train")
            return RunTraining(attackDb, modelPath, trainingLogPath, trainIters, trainSeed, resumeTrain);

        if (mode == "eval")
            return RunEvaluation(navMesh, attackDb, keyPreset, modelPath);

        if (mode == "simulate")
            return RunSimulation(navMesh, attackDb, keyPreset, useHeuristic ? null : modelPath);

        if (mode == "probe")
            return RunProbe();

        if (mode == "save-reset")
        {
            if (string.IsNullOrWhiteSpace(saveName))
            {
                var existing = saveManager.ListSaves();
                if (existing.Count == 1)
                {
                    saveName = existing[0].Name;
                    Console.WriteLine($"[SAVE] Auto-selected sole practice save '{saveName}'.");
                }
                else
                {
                    Console.Error.WriteLine("Specify a practice save with --save-reset <name>. Run --save-list to view saves.");
                    return 1;
                }
            }

            var resetRunner = new PracticeLoopRunner(
                navMesh,
                attackDb,
                keyPreset,
                saveManager,
                modelPath: null,
                liveExpPath,
                practiceLogPath);
            return resetRunner.ResetSave(saveName, autoFocus, loadSlot);
        }

        if (mode == "practice-loop")
        {
            if (string.IsNullOrWhiteSpace(saveName))
            {
                var existing = saveManager.ListSaves();
                if (existing.Count == 1)
                {
                    saveName = existing[0].Name;
                    Console.WriteLine($"[SAVE] Auto-selected sole practice save '{saveName}'.");
                }
                else
                {
                    Console.Error.WriteLine("Specify a practice save with --save <name> (or --capture-first <name> while in-game). Run --save-list to view saves.");
                    return 1;
                }
            }

            var timeout = episodeTimeout ?? (practiceGoal == PracticeGoal.Boss ? 180.0 : 300.0);
            var loopRunner = new PracticeLoopRunner(
                navMesh,
                attackDb,
                keyPreset,
                saveManager,
                useHeuristic ? null : modelPath,
                liveExpPath,
                practiceLogPath);

            return loopRunner.Run(new PracticeLoopOptions(
                SaveName: saveName,
                CaptureFirst: captureFirst,
                Episodes: practiceEpisodes,
                Goal: practiceGoal,
                ResetOnDeath: resetOnDeath,
                EpisodeTimeoutSeconds: timeout,
                LoadSlot: loadSlot,
                TrainLive: !noTrainLive,
                AutoFocus: autoFocus,
                RestoreOnExit: restoreOnExit,
                SkipInitialSwapIfAlreadyLoaded: skipInitialSwap,
                ResetOnHit: resetOnHit,
                RecordConfig: recordConfig,
                StopOnHitless: stopOnHitless,
                StopOnVictory: stopOnVictory));
        }

        return RunLiveAgent(navMesh, attackDb, keyPreset, dryRun, maxSeconds, autoFocus, useHeuristic ? null : modelPath, trainLive, liveExpPath, recordConfig);
    }

    private static int RunProbe()
    {
        using var reader = new DsrMemoryReader();
        Console.WriteLine("=== Dark Souls Remastered Live Memory Probe (Read-Only) ===");
        Console.WriteLine(reader.FormatDiagnostics());
        return 0;
    }

    private static int RunSaveList(SaveSwapManager mgr)
    {
        Console.WriteLine("=== Dark Souls Remastered Practice Save Manager ===");
        Console.WriteLine($"  Active DSR Save : {mgr.ActiveSavePath ?? "(not detected)"}");
        Console.WriteLine($"  Saves Folder    : {mgr.SavesDirectory}");
        Console.WriteLine($"  Original Backup : {(File.Exists(mgr.OriginalBackupPath) ? mgr.OriginalBackupPath : "(will be created automatically on first capture/swap)")}");

        var saves = mgr.ListSaves();
        if (saves.Count == 0)
        {
            Console.WriteLine("\n  No practice saves captured yet.");
            Console.WriteLine("  Tip: Reach your checkpoint in DSR (e.g. Asylum cell or Bonfire 2), quit to Title Screen, and run:");
            Console.WriteLine("       dotnet run -c Release --project src/DsrAi.Runner -- --save-capture asylum_cell");
            Console.WriteLine("  Or capture & immediately start looping from In-Game:");
            Console.WriteLine("       dotnet run -c Release --project src/DsrAi.Runner -- --practice-loop --capture-first asylum_cell --episodes 10 --focus");
            return 0;
        }

        Console.WriteLine($"\n  Captured Practice Saves ({saves.Count}):");
        foreach (var s in saves)
        {
            var metaTxt = s.Phase is not null
                ? $" | Phase={s.Phase} Pos={s.Position} HP={s.Hp}/{s.MaxHp} Est={s.Estus} BossDead={s.BossDefeated}"
                : "";
            var noteTxt = !string.IsNullOrWhiteSpace(s.Notes) ? $" ({s.Notes})" : "";
            Console.WriteLine($"    - {s.Name,-22} {s.FileSizeBytes,10:N0} B | sha={s.Sha256[..Math.Min(12, s.Sha256.Length)]} | {s.CapturedUtc:u}{metaTxt}{noteTxt}");
        }
        return 0;
    }

    private static int RunSaveCapture(SaveSwapManager mgr, string name, string? notes)
    {
        GameSnapshot? snap = null;
        string? phase = null;
        try
        {
            using var reader = new DsrMemoryReader();
            snap = reader.Poll();
            if (snap.Status == ConnectionStatus.InGame)
            {
                phase = AsylumGoalResolver.Resolve(snap, false, false, false, false).ToString();
                Console.WriteLine("[SAVE] Note: DSR is currently InGame. For the freshest exact position, quit to Title Screen (or use --practice-loop --capture-first <name>) so DSR flushes DRAKS0005.sl2 first.");
            }
        }
        catch { }

        var res = mgr.CaptureSave(name, snap, phase, notes);
        Console.WriteLine($"[SAVE] {res.Message}");
        return res.Success ? 0 : 1;
    }

    private static int RunSaveLoad(SaveSwapManager mgr, string name, bool force)
    {
        if (!force && IsDsrCurrentlyInGame())
        {
            Console.Error.WriteLine("[SAVE] Refusing to overwrite DRAKS0005.sl2 while Dark Souls Remastered is InGame!");
            Console.Error.WriteLine("       Quit to the Title Screen first, or use --practice-loop (which quits out & swaps automatically), or pass --force.");
            return 1;
        }

        mgr.WaitForActiveSaveQuiet(quietSeconds: 0.8, maxWaitSeconds: 4.0);
        var res = mgr.SwapInSave(name);
        Console.WriteLine($"[SAVE] {res.Message}");
        return res.Success ? 0 : 1;
    }

    private static int RunSaveRestore(SaveSwapManager mgr, bool force)
    {
        if (!force && IsDsrCurrentlyInGame())
        {
            Console.Error.WriteLine("[SAVE] Refusing to restore DRAKS0005.sl2 while Dark Souls Remastered is InGame! Quit to Title Screen first or pass --force.");
            return 1;
        }

        mgr.WaitForActiveSaveQuiet(quietSeconds: 0.8, maxWaitSeconds: 4.0);
        var res = mgr.RestoreOriginalSave();
        Console.WriteLine($"[SAVE] {res.Message}");
        return res.Success ? 0 : 1;
    }

    private static bool IsDsrCurrentlyInGame()
    {
        try
        {
            using var reader = new DsrMemoryReader();
            return reader.Poll().Status == ConnectionStatus.InGame;
        }
        catch
        {
            return false;
        }
    }

    private static int RunTraining(AttackDatabase attackDb, string modelPath, string trainingLogPath, int iterations, int seed, bool resume)
    {
        Console.WriteLine("======================================================================");
        Console.WriteLine("  Dark Souls Remastered — PPO Actor-Critic Neural Combat Trainer      ");
        Console.WriteLine("======================================================================");

        var resuming = resume && File.Exists(modelPath);
        var net = resuming
            ? ActorCriticNetwork.Load(modelPath)
            : new ActorCriticNetwork(CombatFeatureExtractor.ObsDim, hiddenDim: 96, actionDim: CombatActionInfo.Count, seed: seed);
        var trainer = new PpoTrainer(attackDb, seed: seed + (resuming ? 99 : 17));
        var cfg = resuming
            ? new PpoConfig(TotalIterations: iterations, LearningRate: 2.2e-4f, InitialEntropyCoef: 0.012f, FinalEntropyCoef: 0.0015f)
            : new PpoConfig(TotalIterations: iterations, InitialEntropyCoef: 0.022f, FinalEntropyCoef: 0.002f);

        Console.WriteLine($"  Start     : {(resuming ? $"Resuming {modelPath} ({net.TotalEpisodesTrained:N0} prior episodes)" : "Fresh random weights")}");
        Console.WriteLine($"  Network   : Split Actor-Critic MLP ({net.ObsDim} -> {net.HiddenDim} -> {net.HiddenDim} -> {net.ActionDim}/1), {net.ParameterCount:N0} params");
        Console.WriteLine($"  Algorithm : PPO-Clip (eps={cfg.ClipEps}, GAE lambda={cfg.GaeLambda}, lr={cfg.LearningRate}, batch={cfg.MiniBatchSize})");
        Console.WriteLine($"  Rollout   : {cfg.TotalIterations} iters x {cfg.RolloutStepsPerIter} steps ({cfg.TotalIterations * cfg.RolloutStepsPerIter:N0} decisions @ 10 Hz / 60 Hz physics)");
        Console.WriteLine("----------------------------------------------------------------------");

        var baseline = trainer.EvaluatePolicy(net, episodesPerScenario: 20);
        Console.WriteLine($"  Untrained Baseline -> Boss WR: {baseline.BossWinRate * 100:F1}% | Hollow 1v1: {baseline.HollowSingleWinRate * 100:F1}% | Hollow 2v1: {baseline.HollowPairWinRate * 100:F1}% | Boss Rew: {baseline.AvgBossReward:F2}\n");

        var sw = Stopwatch.StartNew();
        var logStep = Math.Max(1, iterations / 20);
        var history = trainer.Train(net, cfg, stats =>
        {
            if (stats.Iteration == 1 || stats.Iteration % logStep == 0 || stats.Iteration == iterations)
            {
                Console.WriteLine(
                    $"  [Iter {stats.Iteration,3}/{iterations}] ep={stats.EpisodesCompleted,2} | Rew={stats.MeanEpisodeReward,6:F2} | BossWR={stats.BossWinRate * 100,5:F1}% | HolWR={stats.HollowWinRate * 100,5:F1}% | Ent={stats.MeanEntropy:F2} | VLoss={stats.ValueLoss:F3} ({sw.Elapsed.TotalSeconds:F1}s)");
            }
        });

        sw.Stop();
        var eval = trainer.EvaluatePolicy(net, episodesPerScenario: 30);
        net.Save(modelPath);

        Directory.CreateDirectory(Path.GetDirectoryName(trainingLogPath)!);
        File.WriteAllText(trainingLogPath, JsonSerializer.Serialize(new
        {
            trainedUtc = DateTimeOffset.UtcNow,
            elapsedSeconds = sw.Elapsed.TotalSeconds,
            parameters = net.ParameterCount,
            iterations,
            seed,
            baseline,
            finalEval = eval,
            history,
        }, new JsonSerializerOptions { WriteIndented = true }));

        Console.WriteLine("\n----------------------------------------------------------------------");
        Console.WriteLine($"  Training finished in {sw.Elapsed.TotalSeconds:F1}s ({net.TotalEpisodesTrained:N0} episodes, {net.TotalUpdates:N0} Adam updates)");
        Console.WriteLine($"  Trained Evaluation (30 eps each):");
        Console.WriteLine($"    Asylum Demon Boss : {eval.BossWinRate * 100:F1}% win rate ({eval.BossHitlessRate * 100:F0}% hitless) | avg {eval.AvgBossDodges:F1} i-frame dodges | heal dist {eval.AvgBossHealDist:F1}m ({eval.SafeBossHealRatio * 100:F0}% safe, {eval.BossDoubleChugs} double-chugs) | avg reward {eval.AvgBossReward:F2}");
        Console.WriteLine($"    Corridor Hollow 1v1: {eval.HollowSingleWinRate * 100:F1}% win rate ({eval.HollowHitlessRate * 100:F0}% avg hitless) | avg {eval.AvgHollowBlocks:F1} shield blocks/fight");
        Console.WriteLine($"    Corridor Hollow 2v1: {eval.HollowPairWinRate * 100:F1}% win rate");
        PrintActionHistogram("  Boss Action Policy  ", eval.BossActionCounts);
        PrintActionHistogram("  Hollow Action Policy", eval.HollowActionCounts);
        Console.WriteLine($"  Saved trained weights -> {modelPath}");
        Console.WriteLine($"  Saved training curve  -> {trainingLogPath}");
        return 0;
    }

    private static int RunEvaluation(NavMesh navMesh, AttackDatabase attackDb, KeyBindingPreset keys, string modelPath)
    {
        if (!File.Exists(modelPath))
        {
            Console.Error.WriteLine($"No trained policy found at {modelPath}. Run --train first.");
            return 1;
        }

        var net = ActorCriticNetwork.Load(modelPath);
        var trainer = new PpoTrainer(attackDb, seed: 9001);
        var eval = trainer.EvaluatePolicy(net, episodesPerScenario: 30);

        Console.WriteLine("=== Trained PPO Neural Combat Policy Evaluation ===");
        Console.WriteLine($"  Model    : {modelPath} ({net.ParameterCount:N0} params, {net.TotalEpisodesTrained:N0} episodes trained)");
        Console.WriteLine($"  Boss WR  : {eval.BossWinRate * 100:F1}% ({eval.BossHitlessRate * 100:F0}% hitless, avg {eval.AvgBossDodges:F1} dodges, heal dist {eval.AvgBossHealDist:F1}m / {eval.SafeBossHealRatio * 100:F0}% safe / {eval.BossDoubleChugs} double-chugs, avg reward {eval.AvgBossReward:F2})");
        Console.WriteLine($"  Hol 1v1  : {eval.HollowSingleWinRate * 100:F1}% ({eval.HollowHitlessRate * 100:F0}% avg hitless, avg {eval.AvgHollowBlocks:F1} shield blocks/fight)");
        Console.WriteLine($"  Hol 2v1  : {eval.HollowPairWinRate * 100:F1}%");
        PrintActionHistogram("  Boss Acts", eval.BossActionCounts);
        PrintActionHistogram("  Hol  Acts", eval.HollowActionCounts);
        Console.WriteLine();

        return RunSimulation(navMesh, attackDb, keys, modelPath);
    }

    private static void PrintActionHistogram(string label, int[] counts)
    {
        var total = Math.Max(1, counts.Sum());
        var top = Enumerable.Range(0, counts.Length)
            .OrderByDescending(i => counts[i])
            .Take(5)
            .Where(i => counts[i] > 0)
            .Select(i => $"{(CombatAction)i}:{counts[i] * 100.0 / total:F0}%");
        Console.WriteLine($"{label}: {string.Join(", ", top)}");
    }

    private static NeuralCombatController? TryCreateNeuralCombat(
        AttackDatabase attackDb,
        CameraSteerer steerer,
        string? modelPath,
        bool enableOnlineLearning,
        string? liveExpPath,
        out string combatModeLabel)
    {
        if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
        {
            combatModeLabel = string.IsNullOrEmpty(modelPath)
                ? "Heuristic State Machine (--heuristic)"
                : "Heuristic fallback (no models/combat_policy.json — run --train)";
            return null;
        }

        var net = ActorCriticNetwork.Load(modelPath);
        combatModeLabel = enableOnlineLearning
            ? $"PPO Neural Network ({net.ParameterCount:N0} params, BossWR={net.LastBossWinRate * 100:F0}%) + LIVE ONLINE FINE-TUNING"
            : $"PPO Neural Network ({net.ParameterCount:N0} params, BossWR={net.LastBossWinRate * 100:F0}%)";
        return new NeuralCombatController(
            net,
            attackDb,
            steerer,
            enableOnlineLearning: enableOnlineLearning,
            modelSavePath: enableOnlineLearning ? modelPath : null,
            experienceLogPath: liveExpPath);
    }

    private static int RunSimulation(NavMesh navMesh, AttackDatabase attackDb, KeyBindingPreset keys, string? modelPath)
    {
        Console.WriteLine("=== Undead Asylum End-to-End 60 Hz Simulation ===");
        Console.WriteLine($"Loaded navmesh: {navMesh.Triangles.Length} triangles, {navMesh.Vertices.Length} vertices.");
        Console.WriteLine($"Loaded TAE timings: {attackDb.AsylumDemonAttacks.Count} Asylum Demon attacks, {attackDb.HollowAttacks.Count} Hollow attacks.");

        var pathfinder = new NavPathfinder(navMesh);
        var steerer = new CameraSteerer(keys.MousePixelsPerRadian);
        var neuralCombat = TryCreateNeuralCombat(attackDb, steerer, modelPath, enableOnlineLearning: false, liveExpPath: null, out var combatLabel);
        Console.WriteLine($"Combat Brain : {combatLabel}\n");

        var agent = new AsylumAgent(pathfinder, attackDb, steerer, neuralCombat);
        var sim = new AsylumSimulator(navMesh, attackDb, seed: 42);

        var result = sim.Run(agent, maxSimulatedSeconds: 420.0);
        foreach (var entry in result.PhaseLog)
            Console.WriteLine("  " + entry);

        Console.WriteLine();
        Console.WriteLine($"Result         : {(result.ReachedFirelinkShrine ? "VICTORY (Arrived at Firelink Shrine!)" : $"STOPPED at {result.FinalPhase} ({result.FinalSubState} @ {result.FinalPlayerPos})")}");
        Console.WriteLine($"Simulated Time : {result.SimulatedSeconds:F1}s ({result.Ticks} ticks @ 60 Hz)");
        Console.WriteLine($"Boss Stats     : Hits landed={result.BossHitsLanded}, Attacks dodged={result.BossAttacksDodged}, Hits taken={result.PlayerHitsTaken}, Estus used={result.EstusUsed}, Deaths={result.Deaths}");
        return result.ReachedFirelinkShrine ? 0 : 1;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    private static int RunLiveAgent(
        NavMesh navMesh,
        AttackDatabase attackDb,
        KeyBindingPreset keys,
        bool dryRun,
        double? maxSeconds,
        bool autoFocus,
        string? modelPath,
        bool trainLive,
        string liveExpPath,
        VisionRecordConfig? recordConfig = null)
    {
        var pathfinder = new NavPathfinder(navMesh);
        var steerer = new CameraSteerer(keys.MousePixelsPerRadian);
        var neuralCombat = TryCreateNeuralCombat(attackDb, steerer, modelPath, enableOnlineLearning: trainLive && !dryRun, liveExpPath: liveExpPath, out var combatLabel);
        var agent = new AsylumAgent(pathfinder, attackDb, steerer, neuralCombat);

        Console.WriteLine("===================================================================");
        Console.WriteLine("  Dark Souls Remastered Autonomous AI — Undead Asylum -> Firelink  ");
        Console.WriteLine("===================================================================");
        Console.WriteLine($"  Mode      : {(dryRun ? "DRY-RUN (read-only telemetry, no inputs sent)" : "LIVE AUTONOMOUS PLAY")}");
        Console.WriteLine($"  Combat AI : {combatLabel}");
        if (recordConfig is not null)
            Console.WriteLine($"  Vision Rec: ON ({recordConfig.Width}x{recordConfig.Height} @ {recordConfig.TargetFps}fps q={recordConfig.JpegQuality} -> {recordConfig.DatasetRootDir})");
        Console.WriteLine($"  Keys      : {keys.Description}");
        Console.WriteLine($"  Controls  : [{keys.PauseHotkey}] Pause/Resume   [{keys.StopHotkey}] Emergency Stop   Ctrl+C Quit");
        if (maxSeconds.HasValue)
            Console.WriteLine($"  Duration  : {maxSeconds.Value:F0}s test run");
        Console.WriteLine("  Safety    : Offline only, read-only memory, auto-pauses when DSR loses focus.");
        Console.WriteLine("-------------------------------------------------------------------");

        using var reader = new DsrMemoryReader();
        using var input = new SendInputController(keys);
        using var recorder = recordConfig is not null && !dryRun ? new VisionDatasetRecorder(recordConfig) : null;
        recorder?.StartEpisode(1, "live", "Firelink");
        var reachedGoal = false;

        var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var paused = false;
        var loopClock = Stopwatch.StartNew();
        var lastTickTime = loopClock.Elapsed.TotalSeconds;
        var lastHudTime = -10.0;
        var lastLoggedPhase = AsylumPhase.WaitingForGame;
        var lastLoggedSub = "";
        var lastArcherAnims = new Dictionary<int, int>();
        var focusedOnce = false;
        const double targetDt = 1.0 / 60.0;

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var now = loopClock.Elapsed.TotalSeconds;
                if (maxSeconds.HasValue && now >= maxSeconds.Value)
                {
                    Console.WriteLine($"\n[TIME] Reached test duration ({maxSeconds.Value:F0}s). Releasing all inputs.");
                    break;
                }

                var dt = (float)Math.Clamp(now - lastTickTime, 0.001, 0.1);
                lastTickTime = now;

                if (input.IsStopHotkeyPressed())
                {
                    Console.WriteLine("\n[STOP] Emergency stop hotkey pressed. Releasing all inputs.");
                    break;
                }

                if (input.IsPauseHotkeyPressed())
                {
                    paused = !paused;
                    if (paused) input.ReleaseAll();
                    Console.WriteLine($"\n[{(paused ? "PAUSED" : "RESUMED")}]");
                }

                var snap = reader.Poll();
                if (autoFocus && !focusedOnce && reader.GameWindowHandle != nint.Zero)
                {
                    ShowWindow(reader.GameWindowHandle, 9); // SW_RESTORE
                    SetForegroundWindow(reader.GameWindowHandle);
                    focusedOnce = true;
                }

                var focused = input.IsTargetWindowFocused(reader.GameWindowHandle);
                if (paused || (!dryRun && !focused) || snap.Status != ConnectionStatus.InGame)
                {
                    input.ReleaseAll();
                    if (maxSeconds.HasValue && now - lastHudTime >= 1.5)
                    {
                        lastHudTime = now;
                        Console.WriteLine($"[{now,6:F1}s] {(paused ? "PAU" : "UNF")} {snap.Status} | {snap.Detail} | Pos={snap.Player.Position}");
                    }
                    Thread.Sleep(16);
                    continue;
                }

                var decision = agent.Tick(snap, dt);

                if (maxSeconds.HasValue)
                {
                    if (decision.SubState.Contains("RollArrow") || decision.SubState.Contains("DoubleChug"))
                    {
                        Console.WriteLine($"[{now,6:F1}s] EVT {decision.Phase} | {decision.SubState} | Pos={snap.Player.Position} HP={snap.Player.Hp}/{snap.Player.MaxHp} St={snap.Player.Stamina} Est={snap.Inventory.EstusCharges} Anim={snap.Player.AnimId}");
                    }
                    foreach (var e in snap.Enemies)
                    {
                        if (e.EntityId is AsylumConstants.HollowArcherEntityId or AsylumConstants.HollowF2BalconyGuardEntityId
                            && e.IsAlive
                            && snap.Player.Position.PlanarDistanceTo(e.Position) <= 26.0f)
                        {
                            lastArcherAnims.TryGetValue(e.EntityId, out var prevA);
                            if (e.AnimId != prevA && e.AnimId > 0)
                            {
                                lastArcherAnims[e.EntityId] = e.AnimId;
                                Console.WriteLine($"[{now,6:F1}s] ARC eid={e.EntityId} anim={e.AnimId} d={snap.Player.Position.PlanarDistanceTo(e.Position):F1}m yaw={e.FacingYaw:F2} pos={e.Position}");
                            }
                            else if (e.AnimId == 0)
                            {
                                lastArcherAnims[e.EntityId] = 0;
                            }
                        }
                    }
                }

                if (decision.Phase != lastLoggedPhase)
                {
                    lastLoggedPhase = decision.Phase;
                    lastLoggedSub = decision.SubState;
                    Console.WriteLine($"\n[{now,6:F1}s] PHASE -> {decision.Phase} | {decision.SubState} | Pos={snap.Player.Position} HP={snap.Player.Hp}/{snap.Player.MaxHp} RH={snap.Player.RightWeaponId} LH={snap.Player.LeftWeaponId} Anim={snap.Player.AnimId}");
                }
                else if (maxSeconds.HasValue && now - lastHudTime >= 1.5)
                {
                    lastHudTime = now;
                    var demon = snap.FindAsylumDemon();
                    var bossTxt = demon is not null ? $" | DemonHP={demon.Hp}/{demon.MaxHp} d={snap.Player.Position.PlanarDistanceTo(demon.Position):F1}m anim={demon.AnimId}" : "";
                    Console.WriteLine($"[{now,6:F1}s] ACT {decision.Phase} | {decision.SubState} | Pos={snap.Player.Position} HP={snap.Player.Hp}/{snap.Player.MaxHp} St={snap.Player.Stamina} RH={snap.Player.RightWeaponId} LH={snap.Player.LeftWeaponId} Est={snap.Inventory.EstusCharges} Anim={snap.Player.AnimId} Cam={steerer.EffectiveCameraYaw:F2}({(snap.Camera.IsMemoryValid ? "M" : "E")}){bossTxt}");
                }

                if (dryRun)
                {
                    input.ReleaseAll();
                }
                else
                {
                    recorder?.RecordTick(reader.GameWindowHandle, snap, decision, dt);
                    input.Apply(decision.Command, dt, reader.GameWindowHandle);
                }

                if (!maxSeconds.HasValue && now - lastHudTime >= 0.25)
                {
                    lastHudTime = now;
                    PrintHudLine(snap, decision, focused, paused, dryRun, steerer.EffectiveCameraYaw);
                }

                if (decision.Phase == AsylumPhase.ArrivedAtFirelinkShrine)
                {
                    reachedGoal = true;
                    input.ReleaseAll();
                    Console.WriteLine("\n\n=== GOAL COMPLETE: Carried by the Giant Crow to Firelink Shrine! ===");
                    break;
                }

                var elapsed = loopClock.Elapsed.TotalSeconds - now;
                var sleepMs = (int)((targetDt - elapsed) * 1000.0);
                if (sleepMs > 0)
                    Thread.Sleep(sleepMs);
            }
        }
        finally
        {
            input.ReleaseAll();
            if (recorder is not null)
            {
                var recSummary = recorder.FinishEpisode(reachedGoal ? "VICTORY_FIRELINK" : "STOPPED", reachedGoal, loopClock.Elapsed.TotalSeconds, agent.DeathsObserved, 0, 0);
                if (recSummary is not null && !recSummary.Discarded)
                    Console.WriteLine($"\n[REC] Saved {recSummary.EpisodeId} ({recSummary.FrameCount} frames) -> {recSummary.EpisodeDir}");
            }
            Console.WriteLine($"\n[SUMMARY] ArrowsDodged={agent.ArrowsDodged} DoubleChugs={agent.DoubleChugsExecuted} Deaths={agent.DeathsObserved} FineTunedEps={agent.LiveCombatEpisodesFineTuned}");
            if (agent.LiveCombatEpisodesFineTuned > 0)
                Console.WriteLine($"[RL] Online fine-tuned policy on {agent.LiveCombatEpisodesFineTuned} live DSR combat episode(s) -> {modelPath}");
        }

        return 0;
    }

    private static void PrintHudLine(
        GameSnapshot snap,
        AgentDecision decision,
        bool focused,
        bool paused,
        bool dryRun,
        float camYaw)
    {
        var tag = paused ? "PAUSED" : (dryRun ? "DRYRUN" : (focused ? "ACTIVE" : "UNFOCUSED"));
        if (snap.Status != ConnectionStatus.InGame)
        {
            Console.Write($"\r[{tag,-9}] {snap.Status}: {snap.Detail,-55}");
            return;
        }

        var p = snap.Player;
        var demon = snap.FindAsylumDemon();
        var bossTxt = demon is not null ? $" | DemonHP={demon.Hp}/{demon.MaxHp} anim={demon.AnimId}" : "";
        Console.Write(
            $"\r[{tag,-9}] {decision.Phase,-26} | {decision.SubState,-30} | Pos={p.Position} HP={p.Hp}/{p.MaxHp} St={p.Stamina} Estus={snap.Inventory.EstusCharges} Cam={camYaw:F2}({(snap.Camera.IsMemoryValid ? "M" : "E")}){bossTxt}   ");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DsrAiPlayer.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Usage: dotnet run --project src/DsrAi.Runner -- [options]");
        Console.WriteLine("  (default)          Run live autonomous Undead Asylum AI (uses trained PPO model if present)");
        Console.WriteLine("  --train            Train PPO Actor-Critic combat neural network & save models/combat_policy.json");
        Console.WriteLine("    --resume         Continue training from existing models/combat_policy.json checkpoint");
        Console.WriteLine("    --iters <N>      Number of PPO training iterations (default: 160)");
        Console.WriteLine("    --seed <N>       Random seed for training (default: 2026)");
        Console.WriteLine("  --eval             Evaluate saved PPO model across Boss/Hollow arenas + full Asylum simulation");
        Console.WriteLine("  --train-live       Enable live online PPO fine-tuning while playing Dark Souls Remastered");
        Console.WriteLine("  --heuristic        Use legacy hand-coded combat state machine instead of neural network");
        Console.WriteLine("  --dry-run          Attach & compute decisions live without sending keyboard/mouse inputs");
        Console.WriteLine("  --probe            Print one-shot memory diagnostics (AOBs, player, camera, enemies, flags)");
        Console.WriteLine("  --simulate         Run full offline 60 Hz Undead Asylum + Asylum Demon simulation");
        Console.WriteLine("  --focus            Bring Dark Souls Remastered to foreground automatically");
        Console.WriteLine("  --duration <sec>   Stop live run after N seconds");
        Console.WriteLine("  --keys <preset>    Select keybinding preset (dsr_remastered | ptde_classic)");
        Console.WriteLine();
        Console.WriteLine("Save Swapping & Live Practice Loop:");
        Console.WriteLine("  --save-list                  Show detected DRAKS0005.sl2, original backup, and practice saves");
        Console.WriteLine("  --save-capture <name>        Backup & snapshot current DRAKS0005.sl2 into saves/<name>.sl2");
        Console.WriteLine("  --save-load <name>           Swap saves/<name>.sl2 into DRAKS0005.sl2 (Title Screen / closed only)");
        Console.WriteLine("  --save-reset [name]          Safely quit to Title Screen, swap saves/<name>.sl2, and reload InGame");
        Console.WriteLine("  --save-restore               Restore original backed-up DRAKS0005.sl2");
        Console.WriteLine("  --practice-loop              Loop Quit-Out -> Swap Save -> Continue -> Practice Run + Online RL");
        Console.WriteLine("    --save <name>              Practice save in saves/<name>.sl2 to reload every episode");
        Console.WriteLine("    --capture-first <name>     Quit out from current in-game checkpoint, capture <name>, then loop");
        Console.WriteLine("    --episodes <N>             Number of runs (default: 10; 0 = infinite until F10/Ctrl+C)");
        Console.WriteLine("    --stop-on <firelink|boss>  Episode win condition (default: firelink)");
        Console.WriteLine("    --reset-on-death           Immediately reset & reload save on first death (deathless practice)");
        Console.WriteLine("    --reset-on-hit / --hitless Immediately reset & reload save on ANY HP damage (hitless grind!)");
        Console.WriteLine("    --stop-on-hitless          Exit practice loop immediately once a 0-hit victory is achieved");
        Console.WriteLine("    --stop-on-victory          Exit practice loop immediately once any victory is achieved");
        Console.WriteLine("    --episode-timeout <sec>    Max seconds per episode before reset (default: 300 firelink / 180 boss)");
        Console.WriteLine("    --load-slot <0..9>         Load specific character slot instead of pressing Continue");
        Console.WriteLine("    --no-train-live            Keep PPO neural weights fixed instead of online fine-tuning");
        Console.WriteLine("    --restore-on-exit          Restore original DRAKS0005.sl2 on exit when not in-game");
        Console.WriteLine("    --skip-initial-swap        Start Episode 1 immediately if already in-game at checkpoint");
        Console.WriteLine("    --save-target <path>       Override detected DRAKS0005.sl2 path");
        Console.WriteLine();
        Console.WriteLine("Vision-Only Imitation Learning Dataset Recording (works with single run & --practice-loop):");
        Console.WriteLine("  --record                     Record causally-aligned RGB frames + merged 60Hz actions + aux labels");
        Console.WriteLine("    --record-dir <path>        Output dataset root (default: data/vision_dataset)");
        Console.WriteLine("    --record-fps <1..30>       Capture frame rate in Hz (default: 15)");
        Console.WriteLine("    --record-size <WxH>        Resized game client resolution (default: 320x180)");
        Console.WriteLine("    --record-quality <40..100> JPEG compression quality (default: 90)");
        Console.WriteLine("    --record-victories-only    Discard failed/timed-out episodes automatically");
    }
}
