using DsrAi.Brain;
using DsrAi.Core;
using DsrAi.Input;
using DsrAi.RL;
using Xunit;

namespace DsrAi.Tests;

public sealed class RlCombatPolicyTests
{
    [Fact]
    public void ActorCriticNetwork_SaveLoadRoundTrip_PreservesExactPredictions()
    {
        var net = new ActorCriticNetwork(CombatFeatureExtractor.ObsDim, hiddenDim: 64, actionDim: CombatActionInfo.Count, seed: 123);
        var obs = new float[CombatFeatureExtractor.ObsDim];
        for (var i = 0; i < obs.Length; i++)
            obs[i] = (i % 5) * 0.2f - 0.3f;

        var probsBefore = new float[net.ActionDim];
        net.Evaluate(obs, probsBefore, out var valBefore);

        Assert.InRange(probsBefore.Sum(), 0.999f, 1.001f);
        Assert.False(float.IsNaN(valBefore));

        var tmpPath = Path.Combine(Path.GetTempPath(), $"dsr_ac_test_{Guid.NewGuid():N}.json");
        try
        {
            net.Save(tmpPath);
            var loaded = ActorCriticNetwork.Load(tmpPath);

            var probsAfter = new float[loaded.ActionDim];
            loaded.Evaluate(obs, probsAfter, out var valAfter);

            Assert.Equal(valBefore, valAfter, precision: 5);
            for (var i = 0; i < probsBefore.Length; i++)
                Assert.Equal(probsBefore[i], probsAfter[i], precision: 5);
        }
        finally
        {
            if (File.Exists(tmpPath)) File.Delete(tmpPath);
        }
    }

    [Fact]
    public void PpoTrainer_ShortTrainingRun_ImprovesOverUntrainedBaseline()
    {
        var db = TestAssets.LoadAttackDb();
        var net = new ActorCriticNetwork(CombatFeatureExtractor.ObsDim, hiddenDim: 48, actionDim: CombatActionInfo.Count, seed: 321);
        var trainer = new PpoTrainer(db, seed: 456);

        var before = trainer.EvaluatePolicy(net, episodesPerScenario: 10);
        var history = trainer.Train(net, new PpoConfig(TotalIterations: 24, RolloutStepsPerIter: 1024, EvalEveryIters: 12));
        var after = trainer.EvaluatePolicy(net, episodesPerScenario: 10);

        Assert.Equal(24, history.Count);
        Assert.True(net.TotalUpdates > 0);
        Assert.True(
            after.AvgBossReward > before.AvgBossReward + 3.0f || after.BossWinRate > before.BossWinRate,
            $"Expected PPO to improve policy over baseline. Before: WR={before.BossWinRate:P0}, Rew={before.AvgBossReward:F2}; After: WR={after.BossWinRate:P0}, Rew={after.AvgBossReward:F2}");
    }

    [Fact]
    public void PpoTrainer_OnlineLiveFineTune_UpdatesWeightsStably()
    {
        var db = TestAssets.LoadAttackDb();
        var net = new ActorCriticNetwork(CombatFeatureExtractor.ObsDim, hiddenDim: 48, actionDim: CombatActionInfo.Count, seed: 77);
        var trainer = new PpoTrainer(db, seed: 88);
        var rng = new Random(99);

        var transitions = new List<LiveTransition>();
        for (var i = 0; i < 16; i++)
        {
            var obs = new float[CombatFeatureExtractor.ObsDim];
            obs[0] = 0.7f;
            obs[1] = 0.8f;
            obs[6] = 1.0f;
            obs[7] = 0.25f;
            obs[9] = 1.0f;
            var (act, lp, v, _) = net.SelectAction(obs, rng, deterministic: false);
            transitions.Add(new LiveTransition(obs, act, lp, v, i == 15 ? 4.0f : 0.1f, i == 15));
        }

        var updatesBefore = net.TotalUpdates;
        trainer.FineTuneOnLiveEpisode(net, transitions, learningRate: 1.5e-4f, epochs: 3);

        Assert.True(net.TotalUpdates > updatesBefore);
        Assert.Equal(1, net.TotalEpisodesTrained);

        var probs = new float[net.ActionDim];
        net.Evaluate(transitions[0].Obs, probs, out var val);
        Assert.False(float.IsNaN(val));
        Assert.InRange(probs.Sum(), 0.999f, 1.001f);
    }

    [Fact]
    public void TrainedPolicyModel_HighWinRateAcrossBossAndCorridorHollows()
    {
        var modelPath = Path.Combine(TestAssets.RepoRoot, "models", "combat_policy.json");
        Assert.True(File.Exists(modelPath), $"Missing trained policy at {modelPath}");

        var db = TestAssets.LoadAttackDb();
        var net = ActorCriticNetwork.Load(modelPath);
        var trainer = new PpoTrainer(db, seed: 9001);

        var eval = trainer.EvaluatePolicy(net, episodesPerScenario: 30);

        Assert.True(eval.BossWinRate >= 0.90f, $"Expected trained Boss WR >= 90%, got {eval.BossWinRate:P1}");
        Assert.True(eval.HollowSingleWinRate >= 0.95f, $"Expected trained Hollow 1v1 WR >= 95%, got {eval.HollowSingleWinRate:P1}");
        Assert.True(eval.HollowPairWinRate >= 0.90f, $"Expected trained Hollow 2v1 WR >= 90%, got {eval.HollowPairWinRate:P1}");

        // Verify learned non-boss shield blocking, safe boss spacing-to-heal, and double-chug Estus
        var holTotal = Math.Max(1, eval.HollowActionCounts.Sum());
        var holGuardRatio = (float)eval.HollowActionCounts[(int)CombatAction.GuardStrafe] / holTotal;
        Assert.True(holGuardRatio >= 0.10f, $"Expected Hollow GuardStrafe shield usage >= 10%, got {holGuardRatio:P1}");
        Assert.True(eval.SafeBossHealRatio >= 0.70f, $"Expected >= 70% safe-distance boss heals, got {eval.SafeBossHealRatio:P1}");
        Assert.True(eval.AvgBossHealDist >= 5.5f, $"Expected avg boss heal distance >= 5.5m, got {eval.AvgBossHealDist:F1}m");
        Assert.True(eval.BossDoubleChugs >= 1, $"Expected at least 1 back-to-back double-chug Estus during boss eval, got {eval.BossDoubleChugs}");
    }

    [Fact]
    public void ArrowDodgeDetector_TriggersRollInsideIFrameWindow_ForIncomingHollowArrow()
    {
        var db = TestAssets.LoadAttackDb();
        Assert.True(db.TryGetHollowAttack(23000, out var bowTiming));
        Assert.True(bowTiming.IsProjectile);
        Assert.InRange(bowTiming.FirstHitStart, 1.70f, 1.85f);

        var detector = new ArrowDodgeDetector();
        var archerPos = new Vec3(39.0f, 194.43f, 7.14f);
        var playerPos = new Vec3(39.0f, 193.43f, -2.86f); // 10m directly south of archer
        var archerYaw = Math3D.YawBetween(archerPos, playerPos);

        // Simulate archer playing anim 23000 from t=1.50s through arrow release (1.767s) and 10m flight (~0.92s)
        var rollsTriggered = 0;
        var rollTimestamp = -1.0;
        const float dt = 1f / 60f;
        for (var tick = 0; tick < 120; tick++)
        {
            var simTime = tick * dt;
            var animElapsed = 1.50f + (float)simTime;
            var archer = new EnemyState(0x9001, AsylumConstants.HollowArcherEntityId, 2500, archerPos, archerYaw, 69, 69, 23000, animElapsed);
            var snap = new GameSnapshot(
                simTime,
                ConnectionStatus.InGame,
                "Test",
                new PlayerState(playerPos, 0f, 594, 594, 93, 93, 0, 201000, 1450000, false, false),
                new CameraState(playerPos, new Vec3(0, 0, 1), 0f, true),
                [archer],
                new AsylumFlags(true, true, true, true, true, false, true, true, false, false, false, false, false, false, false, false, false, false, false),
                new InventorySummary(true, true, 5, false, false, true, true, 201000),
                false);

            if (detector.ShouldRollIncomingArrow(snap, db, out _))
            {
                rollsTriggered++;
                rollTimestamp = simTime;
            }
        }

        // Exact Bullet 25000 flight time for 10m (v0=10 m/s, a=2 m/s^2) is ~0.92s after release at simTime=0.267s -> impact ~1.18s.
        // Roll triggers at tta <= 0.30s (~0.88s) so DS1's Space-release roll i-frames center cleanly on impact!
        Assert.Equal(1, rollsTriggered);
        Assert.InRange(rollTimestamp, 0.80, 1.12);
    }

    [Fact]
    public void EstusDoubleChug_ThresholdAndChaining_Match90PercentRule()
    {
        // MaxHP=594 -> 90% = 534.6; +0 Estus heals 300 HP
        Assert.True(AsylumConstants.ShouldDoubleChugEstus(hp: 200, maxHp: 594, estusCharges: 2));   // 500 <= 534.6 -> double-chug!
        Assert.True(AsylumConstants.ShouldDoubleChugEstus(hp: 234, maxHp: 594, estusCharges: 5));   // 534 <= 534.6 -> double-chug!
        Assert.False(AsylumConstants.ShouldDoubleChugEstus(hp: 250, maxHp: 594, estusCharges: 5));  // 550 > 534.6  -> single chug!
        Assert.False(AsylumConstants.ShouldDoubleChugEstus(hp: 120, maxHp: 594, estusCharges: 1));  // only 1 flask -> single chug!
        Assert.False(AsylumConstants.ShouldDoubleChugEstus(hp: 120, maxHp: 594, estusCharges: 0));  // 0 flasks     -> no double-chug!

        // Verify NeuralCombatController chains a 2nd TapUseItem back-to-back ~0.58s after DrinkEstus
        var db = TestAssets.LoadAttackDb();
        var net = new ActorCriticNetwork(CombatFeatureExtractor.ObsDim, hiddenDim: 32, actionDim: CombatActionInfo.Count, seed: 1);
        // Bias ActorOut strongly toward DrinkEstus so deterministic selection picks DrinkEstus on tick 0
        net.ActorOut.Biases[(int)CombatAction.DrinkEstus] = 20f;
        var ctrl = new NeuralCombatController(net, db, new CameraSteerer());
        var boss = new EnemyState(0x5001, AsylumConstants.AsylumDemonEntityId, 2232, new Vec3(3f, 198f, -15f), 0f, 500, 813, 0, 0f);
        var pPos = new Vec3(3f, 198f, -24f); // 9m away (safe distance)

        var useItemTaps = new List<double>();
        for (var i = 0; i < 60; i++)
        {
            var t = i / 60.0;
            var animId = i is >= 5 and <= 45 ? 7586 : 0; // drinking Estus
            var estus = i >= 15 ? 3 : 4;
            var snap = new GameSnapshot(
                t,
                ConnectionStatus.InGame,
                "Test",
                new PlayerState(pPos, 0f, 180, 594, 93, 93, animId, 201000, 1450000, false, false),
                new CameraState(pPos, new Vec3(0, 0, 1), 0f, true),
                [boss],
                new AsylumFlags(true, true, true, true, true, false, true, true, true, true, true, true, false, false, true, false, false, false, false),
                new InventorySummary(true, true, estus, true, false, true, true, 201000),
                false);

            var cmd = ctrl.Tick(snap, boss, 1f / 60f, out _);
            if (cmd.TapUseItem) useItemTaps.Add(t);
        }

        Assert.Equal(2, useItemTaps.Count);
        Assert.Equal(1, ctrl.DoubleChugsExecuted);
        Assert.InRange(useItemTaps[1] - useItemTaps[0], 0.05, 0.70);
    }

    [Fact]
    public void NeuralCombat_LocksOnImmediately_NeverDoubleToggles_AndSuppressesMouseFlick()
    {
        var db = TestAssets.LoadAttackDb();
        var modelPath = Path.Combine(TestAssets.RepoRoot, "models", "combat_policy.json");
        var net = ActorCriticNetwork.Load(modelPath);
        var steerer = new CameraSteerer();
        var ctrl = new NeuralCombatController(net, db, steerer);

        var pPos = new Vec3(3f, 198f, -24f);
        var boss = new EnemyState(0x5001, AsylumConstants.AsylumDemonEntityId, 2232, new Vec3(3f, 198f, -18f), 0f, 500, 813, 0, 0f);
        var yawToBoss = Math3D.YawBetween(pPos, boss.Position);

        // Tick 0: unlocked & looking toward boss -> should immediately request Lock-On!
        var snapUnlocked = new GameSnapshot(
            0.0,
            ConnectionStatus.InGame,
            "Test",
            new PlayerState(pPos, yawToBoss, 594, 594, 93, 93, 0, 201000, 1450000, false, false),
            new CameraState(pPos, Math3D.ForwardFromYaw(yawToBoss), yawToBoss, true, IsLockedOn: false),
            [boss],
            new AsylumFlags(true, true, true, true, true, false, true, true, true, true, true, true, false, false, true, false, false, false, false),
            new InventorySummary(true, true, 5, true, false, true, true, 201000),
            false);

        steerer.UpdateObservation(snapUnlocked, 1f / 60f);
        var cmd0 = ctrl.Tick(snapUnlocked, boss, 1f / 60f, out _);
        Assert.True(cmd0.TapLockOn, "Expected immediate Lock-On tap when entering combat unlocked.");
        Assert.Equal(1, ctrl.LockOnRequests);

        // Subsequent ticks while IsLockedOn == true: must NEVER toggle Lock-On off and must emit zero MouseDx!
        for (var i = 1; i <= 60; i++)
        {
            var snapLocked = snapUnlocked with
            {
                TimestampSeconds = i / 30.0,
                Camera = new CameraState(pPos, Math3D.ForwardFromYaw(yawToBoss + 0.3f), yawToBoss + 0.3f, true, IsLockedOn: true),
            };
            steerer.UpdateObservation(snapLocked, 1f / 60f);
            var cmd = ctrl.Tick(snapLocked, boss, 1f / 60f, out var sub);
            Assert.False(cmd.TapLockOn, "Must never toggle Lock-On OFF while already locked on in combat.");
            Assert.Equal(0f, cmd.CameraDeltaX);
            Assert.Contains("LOCK", sub);
        }
    }

    [Fact]
    public void FullTutorialRun_WithTrainedNeuralCombat_ReachesFirelinkShrine()
    {
        var modelPath = Path.Combine(TestAssets.RepoRoot, "models", "combat_policy.json");
        Assert.True(File.Exists(modelPath), $"Missing trained policy at {modelPath}");

        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        var net = ActorCriticNetwork.Load(modelPath);
        var steerer = new CameraSteerer();
        var neuralCombat = new NeuralCombatController(net, db, steerer);
        var agent = new AsylumAgent(new NavPathfinder(nav), db, steerer, neuralCombat);
        var sim = new AsylumSimulator(nav, db, seed: 42);

        var result = sim.Run(agent, maxSimulatedSeconds: 420.0);

        Assert.True(agent.UsingNeuralCombat);
        Assert.True(result.ReachedFirelinkShrine, $"Neural AI did not reach Firelink Shrine. Final phase: {result.FinalPhase}. Log:\n{string.Join('\n', result.PhaseLog)}");
        Assert.Equal(AsylumPhase.ArrivedAtFirelinkShrine, result.FinalPhase);
        Assert.Contains(result.PhaseLog, l => l.Contains("RL["));
    }

    [Theory]
    [InlineData(701000, 1462000, new[] { 900000, AsylumConstants.WeaponStraightSwordHilt, 701000, 1462000 })] // Bandit: [Empty, Hilt, Battle Axe, Spider Shield]
    [InlineData(201000, 1450000, new[] { 900000, 201000, AsylumConstants.WeaponStraightSwordHilt, 1450000 })] // Knight: [Empty, Longsword, Hilt, Heater Shield]
    public void EquipRealWeapon_Live4RowDsrPicker_EquipsWeaponRHAndShieldLHOnFirstTry(int expectedWeapon, int expectedShield, int[] pickerItems)
    {
        // Models exact live-verified DSR 1.3.1.0 4-row Equipment picker behavior:
        //   Row 0 = [Empty 900000], followed by weapons sorted by category/ID, then Shields at the bottom (Row 3).
        //   Confirming an item already equipped in the opposite hand steals it from that hand!
        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        var agent = new AsylumAgent(new NavPathfinder(nav), db, new CameraSteerer());

        var rh = AsylumConstants.WeaponStraightSwordHilt;
        var lh = 900000;
        var menuState = 0; // 0=gameplay, 1=startMenu(tab=0), 2=equipOverview(slot=0:RH1, 1:LH1), 3=pickerOpen
        var startTab = 0;
        var equipSlot = 0;
        var pickerRow = 0;
        var handSteals = 0;
        var menuOpenCount = 0;

        var flags = new AsylumFlags(true, true, true, true, true, false, true, true, false, false, false, false, false, false, false, false, false, false, false);
        var inv = new InventorySummary(true, false, 0, false, false, true, true, expectedWeapon);

        AsylumPhase finalPhase = AsylumPhase.EquipRealWeapon;
        for (var tick = 0; tick < 600; tick++)
        {
            var t = tick * 0.05; // 20 Hz step -> 30s simulated
            var snap = new GameSnapshot(
                t,
                ConnectionStatus.InGame,
                "EquipTest",
                new PlayerState(AsylumConstants.WeaponPickup, 0f, 616, 616, 95, 95, 0, rh, lh, false, false),
                new CameraState(AsylumConstants.WeaponPickup, new Vec3(0, 0, 1), 0f, true),
                [],
                flags,
                inv,
                false);

            var decision = agent.Tick(snap, 0.05f);
            finalPhase = decision.Phase;
            var cmd = decision.Command;

            if (cmd.TapMenuOpen)
            {
                if (menuState == 0)
                {
                    menuState = 1;
                    startTab = 0;
                    menuOpenCount++;
                }
                else
                {
                    menuState = 0;
                }
            }
            else if (menuState == 1)
            {
                if (cmd.TapMenuRight) startTab++;
                else if (cmd.TapInteract && startTab == 1)
                {
                    menuState = 2;
                    equipSlot = 0;
                }
            }
            else if (menuState == 2)
            {
                if (cmd.TapMenuDown) equipSlot = Math.Min(1, equipSlot + 1);
                else if (cmd.TapMenuUp) equipSlot = Math.Max(0, equipSlot - 1);
                else if (cmd.TapInteract)
                {
                    menuState = 3;
                    var cur = equipSlot == 0 ? rh : lh;
                    var idx = Array.IndexOf(pickerItems, cur);
                    pickerRow = idx >= 0 ? idx : 0;
                }
            }
            else if (menuState == 3)
            {
                if (cmd.TapMenuDown) pickerRow = (pickerRow + 1) % pickerItems.Length;
                else if (cmd.TapMenuUp) pickerRow = (pickerRow + pickerItems.Length - 1) % pickerItems.Length;
                else if (cmd.TapInteract)
                {
                    var chosen = pickerItems[pickerRow];
                    if (equipSlot == 0)
                    {
                        if (chosen != 900000 && lh == chosen) { lh = 900000; handSteals++; }
                        rh = chosen;
                    }
                    else
                    {
                        if (chosen != 900000 && rh == chosen) { rh = 900000; handSteals++; }
                        lh = chosen;
                    }
                    menuState = 2;
                }
            }

            if (finalPhase == AsylumPhase.TraverseHallwayFog)
                break;
        }

        Assert.Equal(expectedWeapon, rh);
        Assert.Equal(expectedShield, lh);
        Assert.Equal(0, menuState);
        Assert.Equal(0, handSteals);
        Assert.Equal(1, menuOpenCount);
        Assert.Equal(AsylumPhase.TraverseHallwayFog, finalPhase);
    }

    [Fact]
    public void UnequipArmorForFastRoll_InStartingCell_StripsAll4ArmorSlotsViaFKey()
    {
        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        var agent = new AsylumAgent(new NavPathfinder(nav), db, new CameraSteerer());

        var head = 50000;
        var chest = 51000;
        var hands = 52000;
        var legs = 53000;
        var menuState = 0; // 0=gameplay, 1=startMenu, 2=equipOverview
        var startTab = 0;
        var row = 0; // 0=RH1, 1=LH1, 2=Armor
        var col = 0; // 0=Head, 1=Chest, 2=Hands, 3=Legs
        var menuOpenCount = 0;

        var flags = new AsylumFlags(true, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false);
        var inv = new InventorySummary(false, false, 0, false, false, false, false, 0);

        var finalPhase = AsylumPhase.UnequipArmorForFastRoll;
        for (var tick = 0; tick < 500; tick++)
        {
            var t = tick * 0.05;
            var snap = new GameSnapshot(
                t,
                ConnectionStatus.InGame,
                "ArmorTest",
                new PlayerState(AsylumConstants.CellStart, 0f, 616, 616, 95, 95, 0, AsylumConstants.WeaponStraightSwordHilt, 900000, false, false, head, chest, hands, legs),
                new CameraState(AsylumConstants.CellStart, new Vec3(0, 0, 1), 0f, true),
                [],
                flags,
                inv,
                false);

            var decision = agent.Tick(snap, 0.05f);
            finalPhase = decision.Phase;
            var cmd = decision.Command;

            if (cmd.TapMenuOpen)
            {
                if (menuState == 0) { menuState = 1; startTab = 0; menuOpenCount++; }
                else { menuState = 0; }
            }
            else if (menuState == 1)
            {
                if (cmd.TapMenuRight) startTab++;
                else if (cmd.TapInteract && startTab == 1) { menuState = 2; row = 0; col = 0; }
            }
            else if (menuState == 2)
            {
                if (cmd.TapMenuDown) row = Math.Min(2, row + 1);
                else if (cmd.TapMenuUp) row = Math.Max(0, row - 1);
                else if (cmd.TapMenuRight) col = Math.Min(3, col + 1);
                else if (cmd.TapMenuLeft) col = Math.Max(0, col - 1);
                else if (cmd.TapMenuUnequip && row == 2)
                {
                    if (col == 0) head = AsylumConstants.ArmorBareHead;
                    else if (col == 1) chest = AsylumConstants.ArmorBareChest;
                    else if (col == 2) hands = AsylumConstants.ArmorBareHands;
                    else if (col == 3) legs = AsylumConstants.ArmorBareLegs;
                }
            }

            if (finalPhase == AsylumPhase.LootCellKey)
                break;
        }

        Assert.Equal(AsylumConstants.ArmorBareHead, head);
        Assert.Equal(AsylumConstants.ArmorBareChest, chest);
        Assert.Equal(AsylumConstants.ArmorBareHands, hands);
        Assert.Equal(AsylumConstants.ArmorBareLegs, legs);
        Assert.Equal(0, menuState);
        Assert.Equal(1, menuOpenCount);
        Assert.Equal(AsylumPhase.LootCellKey, finalPhase);
    }

    [Fact]
    public void TraverseHallwayFog_EngagesCorridorBowEnemy_WhenFogWallStillUp()
    {
        var modelPath = Path.Combine(TestAssets.RepoRoot, "models", "combat_policy.json");
        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        var net = ActorCriticNetwork.Load(modelPath);
        var steerer = new CameraSteerer();
        var neuralCombat = new NeuralCombatController(net, db, steerer);
        var agent = new AsylumAgent(new NavPathfinder(nav), db, steerer, neuralCombat);

        var playerPos = new Vec3(14.5f, 201.78f, 19.60f);
        var archerPos = new Vec3(12.2f, 201.78f, 19.60f); // Bow Hollow blocking upper corridor before fog gate at X=5.87!
        var archer = new EnemyState(0x9010, AsylumConstants.HollowArcherEntityId, 2500, archerPos, Math3D.YawBetween(archerPos, playerPos), 69, 69, 23000, 0.4f);
        var flags = new AsylumFlags(true, true, true, true, true, false, true, true, HallwayFogTraversed: false, false, false, false, false, false, false, false, false, false, false);
        var inv = new InventorySummary(true, false, 0, false, false, true, true, 701000);

        var sawCombatEngagement = false;
        var sawAttack = false;
        for (var i = 0; i < 30; i++)
        {
            var snap = new GameSnapshot(
                i * 0.05,
                ConnectionStatus.InGame,
                "CorridorArcherTest",
                new PlayerState(playerPos, Math3D.YawBetween(playerPos, archerPos), 616, 616, 95, 95, 0, 701000, 1462000, false, false),
                new CameraState(playerPos, (archerPos - playerPos).PlanarNormalized(), Math3D.YawBetween(playerPos, archerPos), true, IsLockedOn: i > 2),
                [archer],
                flags,
                inv,
                false);

            var decision = agent.Tick(snap, 0.05f);
            Assert.Equal(AsylumPhase.TraverseHallwayFog, decision.Phase);
            if (decision.SubState.StartsWith("RL[", StringComparison.Ordinal))
                sawCombatEngagement = true;
            if (decision.Command.TapLightAttack || decision.Command.TapHeavyAttack)
                sawAttack = true;
        }

        Assert.True(sawCombatEngagement, "Expected TraverseHallwayFog to engage the corridor bow Hollow with RL combat before crossing the fog wall.");
        Assert.True(sawAttack, "Expected the AI to attack the corridor bow Hollow while it draws its bow in melee range.");
    }
}
