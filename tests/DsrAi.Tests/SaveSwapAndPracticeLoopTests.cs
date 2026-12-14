using System.Text;
using DsrAi.Brain;
using DsrAi.Core;
using DsrAi.Input;
using DsrAi.RL;
using Xunit;

namespace DsrAi.Tests;

public sealed class SaveSwapAndPracticeLoopTests
{
    private static byte[] MakeSyntheticBnd4Save(string marker)
    {
        var data = new byte[4096];
        Encoding.ASCII.GetBytes("BND4").CopyTo(data, 0);
        Encoding.UTF8.GetBytes(marker).CopyTo(data, 64);
        return data;
    }

    [Fact]
    public void SaveSwapManager_CreatesImmutableOriginalBackup_CapturesSwapsAndRestores()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), $"dsr_save_test_{Guid.NewGuid():N}");
        var activeDir = Path.Combine(tmpRoot, "386030265");
        var savesDir = Path.Combine(tmpRoot, "saves");
        var activePath = Path.Combine(activeDir, SaveSwapManager.ActiveSaveFileName);
        Directory.CreateDirectory(activeDir);

        try
        {
            var originalBytes = MakeSyntheticBnd4Save("ORIGINAL_USER_SAVE_V1");
            File.WriteAllBytes(activePath, originalBytes);
            var originalHash = SaveSwapManager.ComputeSha256(activePath);

            var mgr = new SaveSwapManager(savesDir, activePath);

            // 1. Capture practice checkpoint #1 -> automatically creates immutable original backup
            var cap1 = mgr.CaptureSave("asylum_cell", notes: "Fresh Undead Asylum cell");
            Assert.True(cap1.Success, cap1.Message);
            Assert.True(File.Exists(mgr.OriginalBackupPath));
            Assert.Equal(originalHash, SaveSwapManager.ComputeSha256(mgr.OriginalBackupPath));

            // 2. Simulate playing forward (mutates active DRAKS0005.sl2) and capturing a 2nd checkpoint
            var progressedBytes = MakeSyntheticBnd4Save("BONFIRE2_CHECKPOINT_V2");
            File.WriteAllBytes(activePath, progressedBytes);
            var progressedHash = SaveSwapManager.ComputeSha256(activePath);

            var cap2 = mgr.CaptureSave("asylum_bonfire2", notes: "At second bonfire");
            Assert.True(cap2.Success, cap2.Message);
            // Original backup MUST remain untouched!
            Assert.Equal(originalHash, SaveSwapManager.ComputeSha256(mgr.OriginalBackupPath));

            // 3. Simulate reaching Firelink Shrine, then swap back to asylum_bonfire2
            File.WriteAllBytes(activePath, MakeSyntheticBnd4Save("FIRELINK_SHRINE_END"));
            var swap = mgr.SwapInSave("asylum_bonfire2");
            Assert.True(swap.Success, swap.Message);
            Assert.Equal(progressedHash, SaveSwapManager.ComputeSha256(activePath));

            // 4. List saves shows both checkpoints with metadata
            var listed = mgr.ListSaves();
            Assert.Equal(2, listed.Count);
            Assert.Contains(listed, s => s.Name == "asylum_cell" && s.Sha256 == originalHash);
            Assert.Contains(listed, s => s.Name == "asylum_bonfire2" && s.Sha256 == progressedHash);

            // 5. Restore original save brings back exact original bytes
            var restore = mgr.RestoreOriginalSave();
            Assert.True(restore.Success, restore.Message);
            Assert.Equal(originalHash, SaveSwapManager.ComputeSha256(activePath));
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true);
        }
    }

    [Fact]
    public void SaveSwapManager_RejectsInvalidNonBnd4File()
    {
        var tmpRoot = Path.Combine(Path.GetTempPath(), $"dsr_badsave_test_{Guid.NewGuid():N}");
        var activePath = Path.Combine(tmpRoot, SaveSwapManager.ActiveSaveFileName);
        var savesDir = Path.Combine(tmpRoot, "saves");
        Directory.CreateDirectory(savesDir);

        try
        {
            var validOriginal = MakeSyntheticBnd4Save("GOOD_ORIGINAL");
            File.WriteAllBytes(activePath, validOriginal);
            var validHash = SaveSwapManager.ComputeSha256(activePath);

            // Drop a corrupt non-BND4 file into saves/
            File.WriteAllBytes(Path.Combine(savesDir, "corrupt.sl2"), Encoding.ASCII.GetBytes("NOT_A_VALID_SL2_FILE_AT_ALL_00000000000000000000000000000000000000000"));

            var mgr = new SaveSwapManager(savesDir, activePath);
            var res = mgr.SwapInSave("corrupt");
            Assert.False(res.Success);
            Assert.Contains("BND4", res.Message);
            // Active save must remain completely untouched
            Assert.Equal(validHash, SaveSwapManager.ComputeSha256(activePath));
        }
        finally
        {
            if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true);
        }
    }

    [Fact]
    public void TitleScreenAutomator_FullQuitSwapAndContinueCycle_EmitsExactDsrMenuSequence()
    {
        var auto = new TitleScreenAutomator
        {
            StepIntervalSeconds = 0.10,
            TitleSettleSeconds = 0.25,
            PostSwapDelaySeconds = 0.10,
            LoadPulseIntervalSeconds = 0.20,
            InGameConfirmSeconds = 0.15,
        };

        auto.StartCycle(nowSeconds: 0.0, loadSlot: -1);

        var status = ConnectionStatus.InGame;
        var quitKeys = new List<string>();
        var swapRequestedAtMenu = false;
        var loadContinuePulsed = false;

        for (var i = 0; i < 120; i++)
        {
            var t = i * 0.05;
            var snap = MakeDummySnapshot(t, status, hp: status == ConnectionStatus.InGame ? 594 : 0);
            var step = auto.Tick(snap);

            if (step.Stage == TitleAutomationStage.QuittingMenuSequence || step.Stage == TitleAutomationStage.QuittingWaitForTitle)
            {
                if (step.Command.TapMenuOpen) quitKeys.Add("Esc");
                if (step.Command.TapMenuLeft) quitKeys.Add("Left");
                if (step.Command.TapMenuUp) quitKeys.Add("Up");
                if (step.Command.TapInteract) quitKeys.Add("E");
            }

            // Simulate DSR exiting to Title Screen right after the final Quit confirm
            if (step.Stage == TitleAutomationStage.QuittingWaitForTitle && status == ConnectionStatus.InGame)
                status = ConnectionStatus.AtMenu;

            if (step.RequestSaveSwap)
            {
                Assert.Equal(ConnectionStatus.AtMenu, status);
                swapRequestedAtMenu = true;
                auto.NotifySaveSwapped(t, success: true);
            }

            if (step.Stage == TitleAutomationStage.LoadingFromTitle && step.Command.TapMenuConfirm)
            {
                loadContinuePulsed = true;
                // Simulate DSR finishing Continue load into the fresh practice save
                status = ConnectionStatus.InGame;
            }

            if (step.Stage == TitleAutomationStage.Completed)
                break;
        }

        Assert.Equal(TitleAutomationStage.Completed, auto.Stage);
        Assert.Equal(["Esc", "Left", "E", "Up", "E", "Left", "E"], quitKeys);
        Assert.True(swapRequestedAtMenu, "Expected save swap request STRICTLY while at Title Screen.");
        Assert.True(loadContinuePulsed, "Expected Continue confirm pulse from Title Screen.");
    }

    [Fact]
    public void TitleScreenAutomator_WaitsOutDeathAnimation_AndRetriesInterruptedQuit()
    {
        var auto = new TitleScreenAutomator
        {
            StepIntervalSeconds = 0.10,
            QuitWaitTimeoutSeconds = 0.40,
            TitleSettleSeconds = 0.15,
            PostSwapDelaySeconds = 0.05,
            LoadPulseIntervalSeconds = 0.15,
            InGameConfirmSeconds = 0.10,
            MaxQuitRetries = 2,
        };

        auto.StartCycle(nowSeconds: 0.0);

        var status = ConnectionStatus.InGame;
        var cancelPulses = 0;
        var quitAttemptsCompleted = 0;

        for (var i = 0; i < 160; i++)
        {
            var t = i * 0.05;
            // Player is dead for the first 0.5s — automator MUST wait until respawn before opening menu
            var isDead = t < 0.50;
            var snap = MakeDummySnapshot(t, status, hp: isDead ? 0 : 594);
            var step = auto.Tick(snap);

            if (isDead)
                Assert.False(step.Command.TapMenuOpen, "Must not try to open Start Menu while player is dead.");

            if (step.Command.TapMenuCancel)
                cancelPulses++;

            if (step.Stage == TitleAutomationStage.QuittingWaitForTitle && step.Command.TapInteract)
            {
                quitAttemptsCompleted++;
                // First attempt is simulated as interrupted/ignored by game; 2nd attempt succeeds!
                if (quitAttemptsCompleted >= 2)
                    status = ConnectionStatus.AtMenu;
            }

            if (step.RequestSaveSwap)
                auto.NotifySaveSwapped(t, success: true);

            if (step.Stage == TitleAutomationStage.LoadingFromTitle && step.Command.TapMenuConfirm)
                status = ConnectionStatus.InGame;

            if (step.Stage == TitleAutomationStage.Completed)
                break;
        }

        Assert.Equal(TitleAutomationStage.Completed, auto.Stage);
        Assert.Equal(2, quitAttemptsCompleted);
        Assert.True(cancelPulses >= 1, "Expected cleanup TapMenuCancel before retrying Quit-Out.");
    }

    [Fact]
    public void AsylumAgent_ResetForNewRun_ClearsEpisodeCountersWhilePreservingNeuralWeights()
    {
        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        var modelPath = Path.Combine(TestAssets.RepoRoot, "models", "combat_policy.json");
        var net = ActorCriticNetwork.Load(modelPath);
        var steerer = new CameraSteerer();
        var neural = new NeuralCombatController(net, db, steerer);
        var agent = new AsylumAgent(new NavPathfinder(nav), db, steerer, neural);

        // Simulate a death during run 1
        agent.Tick(MakeDummySnapshot(0.0, ConnectionStatus.InGame, hp: 0), 1f / 60f);
        Assert.Equal(1, agent.DeathsObserved);

        // Reset for run 2 (after swapping practice save)
        agent.ResetForNewRun(AsylumConstants.CellStart, nowSeconds: 10.0);
        Assert.Equal(0, agent.DeathsObserved);
        Assert.Equal(0, agent.ArrowsDodged);
        Assert.Equal(0, agent.DoubleChugsExecuted);
        Assert.True(agent.UsingNeuralCombat);
        Assert.Same(net, neural.Network);
    }

    [Fact]
    public void CameraSteerer_DoesNotTriggerAntiStuckRollbackDuringBonfireAnimation()
    {
        var steerer = new CameraSteerer();
        var pos = AsylumConstants.CourtyardBonfireApproach;
        steerer.Reset(pos, 0.0);

        // Simulate 2.5 seconds standing motionless during bonfire-lighting animation (AnimId = 7550)
        for (var i = 0; i < 150; i++)
        {
            var t = i / 60.0;
            var snap = MakeDummySnapshot(t, ConnectionStatus.InGame, hp: 616) with
            {
                Player = new PlayerState(pos, 0f, 616, 616, 98, 98, 7550, 701000, 1462000, false, false),
            };
            steerer.UpdateObservation(snap, 1f / 60f);
            var cmd = steerer.SteerToward(snap, AsylumConstants.DoubleDoors, 1f / 60f, sprint: true);
            Assert.False(cmd.TapRoll, "Bonfire lighting animation must never trigger an anti-stuck rollback!");
        }
        Assert.Equal(0, steerer.UnstuckCount);

        // Also verify SuppressAntiStuckUntil prevents rollback even if DSR reports AnimId == 0
        steerer.SuppressAntiStuckUntil(6.0);
        for (var i = 150; i < 330; i++)
        {
            var t = i / 60.0;
            var snap = MakeDummySnapshot(t, ConnectionStatus.InGame, hp: 616) with
            {
                Player = new PlayerState(pos, 0f, 616, 616, 98, 98, 0, 701000, 1462000, false, false),
            };
            steerer.UpdateObservation(snap, 1f / 60f);
            var cmd = steerer.SteerToward(snap, AsylumConstants.DoubleDoors, 1f / 60f, sprint: true);
            Assert.False(cmd.TapRoll);
        }
        Assert.Equal(0, steerer.UnstuckCount);
    }

    [Fact]
    public void ArrowDodgeDetector_PreGuardsAndDropsSprintBeforeTriggeringIFrameRoll()
    {
        var db = TestAssets.LoadAttackDb();
        var detector = new ArrowDodgeDetector();
        var archerPos = new Vec3(39.0f, 194.43f, 7.14f);
        var playerPos = new Vec3(39.0f, 193.43f, -2.86f);
        var archerYaw = Math3D.YawBetween(archerPos, playerPos);

        var firstPreGuardTime = -1.0;
        var rollTime = -1.0;
        for (var tick = 0; tick < 120; tick++)
        {
            var simTime = tick / 60.0;
            var archer = new EnemyState(0x9001, AsylumConstants.HollowArcherEntityId, 2500, archerPos, archerYaw, 69, 69, 23000, 1.50f + (float)simTime);
            var snap = MakeDummySnapshot(simTime, ConnectionStatus.InGame, hp: 616) with
            {
                Player = new PlayerState(playerPos, 0f, 616, 616, 98, 98, 0, 701000, 1462000, false, false),
                Enemies = [archer],
            };

            detector.EvaluateIncomingArrow(snap, db, out var preGuard, out var shouldRoll, out _);
            if (preGuard && firstPreGuardTime < 0) firstPreGuardTime = simTime;
            if (shouldRoll && rollTime < 0) rollTime = simTime;
        }

        Assert.True(firstPreGuardTime >= 0, "Expected Stage 1 sprint-drop/shield-guard before arrow arrival.");
        Assert.True(rollTime > firstPreGuardTime + 0.25, $"Expected >= 0.25s sprint-exit buffer before roll (preGuard={firstPreGuardTime:F2}s, roll={rollTime:F2}s).");
    }

    [Fact]
    public void NeuralCombat_FinishesOneHitBossGreedily_InsteadOfDrinkingEstus()
    {
        var db = TestAssets.LoadAttackDb();
        var net = new ActorCriticNetwork(CombatFeatureExtractor.ObsDim, hiddenDim: 32, actionDim: CombatActionInfo.Count, seed: 5);
        // Strongly bias the network toward DrinkEstus to verify greedy 1-hit finisher overrides healing!
        net.ActorOut.Biases[(int)CombatAction.DrinkEstus] = 25f;
        var ctrl = new NeuralCombatController(net, db, new CameraSteerer());

        var pPos = new Vec3(3f, 198f, -20f);
        var bossClose = new EnemyState(0x5001, AsylumConstants.AsylumDemonEntityId, 2232, new Vec3(3f, 198f, -17.5f), 0f, Hp: 47, MaxHp: 813, 0, 0f);
        var snapClose = MakeDummySnapshot(0.5, ConnectionStatus.InGame, hp: 77) with
        {
            Player = new PlayerState(pPos, 0f, 77, 616, 95, 95, 0, 701000, 1462000, true, false),
            Camera = new CameraState(pPos, new Vec3(0, 0, 1), 0f, true, IsLockedOn: true),
            Enemies = [bossClose],
            Inventory = new InventorySummary(true, true, 4, true, false, true, true, 701000),
        };

        var cmdClose = ctrl.Tick(snapClose, bossClose, 1f / 60f, out var subClose);
        Assert.False(cmdClose.TapUseItem, "Must NOT drink Estus when boss has <= 105 HP left!");
        Assert.True(cmdClose.TapLightAttack, $"Expected greedy LightAttack finisher when close to 47-HP boss, got {subClose}");

        // Also when further away (6m), must close in (ApproachTarget) instead of drinking Estus!
        var bossFar = bossClose with { Position = new Vec3(3f, 198f, -14f) };
        var snapFar = snapClose with { TimestampSeconds = 1.0, Enemies = [bossFar] };
        var cmdFar = ctrl.Tick(snapFar, bossFar, 1f / 60f, out var subFar);
        Assert.False(cmdFar.TapUseItem, "Must NOT drink Estus when boss is 1 hit from death!");
        Assert.Contains("ApproachTarget", subFar);
    }

    [Fact]
    public void AsylumAgent_EquipWeapon_WaitsForPickupSettleAndUndoesAccidentalRH2Toggle()
    {
        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        var agent = new AsylumAgent(new NavPathfinder(nav), db, new CameraSteerer());

        var flags = new AsylumFlags(true, true, true, true, true, false, true, true, false, false, false, false, false, false, false, false, false, false, false);
        var inv = new InventorySummary(true, false, 0, false, false, HasRealWeapon: true, HasShield: true, BestWeaponId: 701000);
        var pos = new Vec3(38.82f, 195.43f, 15.97f);

        // Tick 0..40 (0.0s..0.67s): MUST wait idle during pickup settle so LootWeapon 'E' never swallows DismissBanner!
        for (var i = 0; i < 40; i++)
        {
            var t = i / 60.0;
            var snap = MakeDummySnapshot(t, ConnectionStatus.InGame, hp: 616) with
            {
                Player = new PlayerState(pos, 0f, 616, 616, 98, 98, 0, AsylumConstants.WeaponStraightSwordHilt, 900000, false, false),
                Flags = flags,
                Inventory = inv,
            };
            var dec = agent.Tick(snap, 1f / 60f);
            Assert.Equal(AsylumPhase.EquipRealWeapon, dec.Phase);
            Assert.False(dec.Command.TapInteract, $"Must not tap Interact during initial 0.80s pickup settle (t={t:F2}s)");
            Assert.False(dec.Command.TapMenuOpen, $"Must not tap Esc during initial 0.80s pickup settle (t={t:F2}s)");
        }

        // Advance through DismissBanner (0.85s), OpenStartMenu (1.45s), SelectEquipmentTab (2.05s -> simulate RH1->RH2 toggle!)
        var undoDetected = false;
        var rh = AsylumConstants.WeaponStraightSwordHilt;
        for (var step = 0; step < 6; step++)
        {
            var t = 0.85 + step * 0.60;
            var snap = MakeDummySnapshot(t, ConnectionStatus.InGame, hp: 616) with
            {
                Player = new PlayerState(pos, 0f, 616, 616, 98, 98, 0, rh, 900000, false, false),
                Flags = flags,
                Inventory = inv,
            };
            var dec = agent.Tick(snap, 1f / 60f);
            if (dec.SubState == "EquipWeapon:SelectEquipmentTab")
                rh = 900000; // Simulate RightArrow toggling RH1->RH2 because Start Menu hadn't opened!
            if (dec.SubState == "EquipWeapon:UndoRH2Toggle")
            {
                undoDetected = true;
                Assert.True(dec.Command.TapMenuRight);
                break;
            }
        }
        Assert.True(undoDetected, "Expected HandleEquipWeapon to detect accidental RH1->RH2 toggle and immediately undo it.");
    }

    private static GameSnapshot MakeDummySnapshot(double t, ConnectionStatus status, int hp) =>
        new(
            t,
            status,
            status.ToString(),
            new PlayerState(AsylumConstants.CellStart, 0f, hp, 594, 95, 95, 0, 201000, 1450000, false, hp <= 0),
            new CameraState(AsylumConstants.CellStart, new Vec3(0, 0, 1), 0f, true),
            [],
            new AsylumFlags(true, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false),
            new InventorySummary(false, false, 0, false, false, false, false, 0),
            false);
}
