using DsrAi.Core;
using Xunit;

namespace DsrAi.Tests;

public static class TestAssets
{
    public static string RepoRoot
    {
        get
        {
            foreach (var start in new[] { Path.GetDirectoryName(typeof(TestAssets).Assembly.Location), AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                if (string.IsNullOrEmpty(start)) continue;
                var dir = new DirectoryInfo(start);
                while (dir is not null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "DsrAiPlayer.sln")))
                        return dir.FullName;
                    dir = dir.Parent;
                }
            }
            throw new DirectoryNotFoundException("Could not locate DsrAiPlayer.sln");
        }
    }

    public static NavMesh LoadNavMesh() => NavMesh.LoadFromFile(Path.Combine(RepoRoot, "data", "asylum_navmesh.json"));
    public static AttackDatabase LoadAttackDb() => AttackDatabase.LoadFromFile(Path.Combine(RepoRoot, "data", "attack_timings.json"));
}

public sealed class NavMeshPathfinderTests
{
    private static AsylumFlags MakeFlags(
        bool cellDoor = false,
        bool leftGate = false,
        bool boulderWall = false,
        bool f2East = false,
        bool bossDead = false,
        bool exitDoors = false) =>
        new(
            IntroCutscenePlayed: true,
            CellDoorUnlocked: cellDoor,
            CourtyardBonfireLit: false,
            DoubleDoorsOpened: false,
            DemonFirstDropTriggered: false,
            DemonFirstEncounterActive: false,
            LeftIronGateEscaped: leftGate,
            SecondBonfireLit: false,
            HallwayFogTraversed: false,
            BoulderWallSmashed: boulderWall,
            OscarGaveItems: false,
            F2EastDoorUnlocked: f2East,
            F2WestDoorUnlocked: false,
            ShortcutDoorUnlocked: false,
            BossFightActive: false,
            AsylumDemonDefeated: bossDead,
            ExitDoorsUnlocked: exitDoors,
            ArrivedAtFirelinkShrine: false,
            OnCourtyardLadder: false);

    [Fact]
    public void ExtractedNavMesh_LoadsAll2706Triangles()
    {
        var nav = TestAssets.LoadNavMesh();
        Assert.Equal(2049, nav.Vertices.Length);
        Assert.Equal(2706, nav.Triangles.Length);
    }

    [Fact]
    public void LockedDoors_BlockPathUntilUnlocked()
    {
        var nav = TestAssets.LoadNavMesh();
        var pf = new NavPathfinder(nav);

        // Before Cell Door unlocked, cannot path from cell to ladder
        var blockedCell = pf.FindPath(AsylumConstants.CellStart, AsylumConstants.LadderApproach, MakeFlags(cellDoor: false));
        Assert.False(blockedCell.IsValid);

        // After Cell Door unlocked, path succeeds and funnel smoothing compresses waypoints
        var openCell = pf.FindPath(AsylumConstants.CellStart, AsylumConstants.LadderApproach, MakeFlags(cellDoor: true));
        Assert.True(openCell.IsValid);
        Assert.True(openCell.Waypoints.Count < openCell.TriangleIds.Count, "Funnel smoothing should simplify corridor");

        // Before F2 East Door unlocked, cannot path from Oscar to Boss Fog Gate
        var blockedF2 = pf.FindPath(AsylumConstants.OscarApproach, AsylumConstants.BossFogApproach, MakeFlags(boulderWall: true, f2East: false));
        Assert.False(blockedF2.IsValid);

        // After F2 East Door unlocked, path from Bonfire 2 all the way to Boss Fog Gate succeeds!
        var corpseRun = pf.FindPath(AsylumConstants.SecondBonfireApproach, AsylumConstants.BossFogApproach, MakeFlags(leftGate: true, boulderWall: true, f2East: true));
        Assert.True(corpseRun.IsValid);
        Assert.InRange(corpseRun.TotalLength, 110f, 220f);
    }

    [Fact]
    public void PostBoss_ExitDoorsToCrowCliff_IsReachable()
    {
        var nav = TestAssets.LoadNavMesh();
        var pf = new NavPathfinder(nav);

        var blocked = pf.FindPath(AsylumConstants.BossArenaCenter, AsylumConstants.CrowCliffNavEnd, MakeFlags(bossDead: true, exitDoors: false));
        Assert.False(blocked.IsValid);

        var open = pf.FindPath(AsylumConstants.BossArenaCenter, AsylumConstants.CrowCliffNavEnd, MakeFlags(bossDead: true, exitDoors: true));
        Assert.True(open.IsValid);
        Assert.InRange(open.TotalLength, 70f, 120f);
    }
}
