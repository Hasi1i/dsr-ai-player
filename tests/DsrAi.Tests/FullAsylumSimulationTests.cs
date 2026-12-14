using DsrAi.Brain;
using DsrAi.Core;
using DsrAi.Input;
using Xunit;

namespace DsrAi.Tests;

public sealed class FullAsylumSimulationTests
{
    [Fact]
    public void FullTutorialRun_FromCellToFirelinkShrine_Succeeds()
    {
        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        var sim = new AsylumSimulator(nav, db, seed: 42);
        var agent = new AsylumAgent(new NavPathfinder(nav), db, new CameraSteerer());

        var result = sim.Run(agent, maxSimulatedSeconds: 420.0);

        Assert.True(result.ReachedFirelinkShrine, $"Did not reach Firelink Shrine. Final phase: {result.FinalPhase}. Log:\n{string.Join('\n', result.PhaseLog)}");
        Assert.Equal(AsylumPhase.ArrivedAtFirelinkShrine, result.FinalPhase);
        Assert.Equal(0, result.Deaths);
        Assert.Contains(result.PhaseLog, l => l.Contains(nameof(AsylumPhase.ClimbCourtyardLadder)));
        Assert.Contains(result.PhaseLog, l => l.Contains(nameof(AsylumPhase.EscapeAsylumDemonFirstTime)));
        Assert.Contains(result.PhaseLog, l => l.Contains(nameof(AsylumPhase.TriggerBoulderTrap)));
        Assert.Contains(result.PhaseLog, l => l.Contains(nameof(AsylumPhase.TalkToOscar)));
        Assert.Contains(result.PhaseLog, l => l.Contains(nameof(AsylumPhase.ExecutePlungingAttack)));
        Assert.Contains(result.PhaseLog, l => l.Contains(nameof(AsylumPhase.FightAsylumDemon)));
        Assert.Contains(result.PhaseLog, l => l.Contains(nameof(AsylumPhase.WalkToCrowCliff)));
    }

    [Fact]
    public void DeathRecovery_CorpseRunFromBonfire2_StillReachesFirelinkShrine()
    {
        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        var sim = new AsylumSimulator(nav, db, seed: 7);
        sim.ConfigureBossArenaStart(startOnBalcony: false, alreadyEquipped: true);
        sim.ForceKillPlayerOnce(); // Die in boss room -> respawn at Bonfire 2 -> full corpse run back!

        var agent = new AsylumAgent(new NavPathfinder(nav), db, new CameraSteerer());
        var result = sim.Run(agent, maxSimulatedSeconds: 300.0);

        Assert.True(result.ReachedFirelinkShrine, $"Corpse-run recovery failed at {result.FinalPhase}. Log:\n{string.Join('\n', result.PhaseLog)}");
        Assert.Equal(1, result.Deaths);
        Assert.Contains(result.PhaseLog, l => l.Contains(nameof(AsylumPhase.TraverseBossFogGate)));
        Assert.Contains(result.PhaseLog, l => l.Contains(nameof(AsylumPhase.ExecutePlungingAttack)));
    }

    [Fact]
    public void FallbackVelocityCameraEstimator_StillCompletesEntireUndeadAsylum()
    {
        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        // Disable direct ChrFollowCam memory so CameraSteerer must rely 100% on velocity-calibrated yaw!
        var sim = new AsylumSimulator(nav, db, seed: 13, cameraMemoryValid: false);
        var agent = new AsylumAgent(new NavPathfinder(nav), db, new CameraSteerer());

        var result = sim.Run(agent, maxSimulatedSeconds: 480.0);

        Assert.True(result.ReachedFirelinkShrine, $"Fallback camera run failed at {result.FinalPhase}. Log:\n{string.Join('\n', result.PhaseLog)}");
    }
}
