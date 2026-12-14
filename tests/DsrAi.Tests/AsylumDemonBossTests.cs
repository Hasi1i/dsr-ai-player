using DsrAi.Brain;
using DsrAi.Core;
using DsrAi.Input;
using Xunit;

namespace DsrAi.Tests;

public sealed class AsylumDemonBossTests
{
    [Fact]
    public void ExtractedTaeDatabase_ContainsAsylumDemonAndHollowAttacks()
    {
        var db = TestAssets.LoadAttackDb();
        Assert.True(db.AsylumDemonAttacks.Count >= 15);
        Assert.True(db.HollowAttacks.Count >= 9);

        // Verify Asylum Demon overhead slam (3000) & butt slam (3008) exact extracted windows
        Assert.True(db.TryGetAsylumDemonAttack(3000, out var overhead));
        Assert.InRange(overhead.FirstHitStart, 1.65f, 1.75f);

        Assert.True(db.TryGetAsylumDemonAttack(3008, out var buttSlam));
        Assert.True(buttSlam.IsAoeOrJump);
        Assert.InRange(buttSlam.FirstHitStart, 3.65f, 3.75f);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void BossAI_ConsistentlyDefeatsAsylumDemon_FromBalconyPlunge(int seed)
    {
        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        var sim = new AsylumSimulator(nav, db, seed: seed);
        sim.ConfigureBossArenaStart(startOnBalcony: true, alreadyEquipped: true);

        var agent = new AsylumAgent(new NavPathfinder(nav), db, new CameraSteerer());
        var result = sim.Run(agent, maxSimulatedSeconds: 120.0, stopWhenBossDefeated: true);

        Assert.Equal(0, result.Deaths);
        Assert.True(result.BossHitsLanded >= 4, $"Expected plunge + follow-up hits, got {result.BossHitsLanded}");
        Assert.True(result.SimulatedSeconds < 90.0, $"Boss fight took too long: {result.SimulatedSeconds:F1}s");
    }

    [Fact]
    public void BossAI_CanDefeatAsylumDemon_WithoutPlungeFromArenaFloor()
    {
        var nav = TestAssets.LoadNavMesh();
        var db = TestAssets.LoadAttackDb();
        var sim = new AsylumSimulator(nav, db, seed: 99);
        sim.ConfigureBossArenaStart(startOnBalcony: false, alreadyEquipped: true);

        var agent = new AsylumAgent(new NavPathfinder(nav), db, new CameraSteerer());
        var result = sim.Run(agent, maxSimulatedSeconds: 150.0, stopWhenBossDefeated: true);

        Assert.Equal(0, result.Deaths);
        Assert.True(result.BossHitsLanded >= 7);
        Assert.True(result.BossAttacksDodged >= 1);
    }
}
