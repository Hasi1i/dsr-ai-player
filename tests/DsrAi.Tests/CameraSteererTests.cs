using DsrAi.Core;
using DsrAi.Input;
using Xunit;

namespace DsrAi.Tests;

public sealed class CameraSteererTests
{
    [Fact]
    public void CoordinateBasis_MatchesDarkSoulsUndeadAsylumHandedness()
    {
        // Facing +Z (yaw = 0): Right is +X (turning right from cell hallway into ladder room)
        var fwdPlusZ = Math3D.ForwardFromYaw(0f);
        var rightPlusZ = Math3D.RightFromYaw(0f);
        Assert.InRange(fwdPlusZ.Z, 0.99f, 1.01f);
        Assert.InRange(rightPlusZ.X, 0.99f, 1.01f);

        // Facing -Z (yaw = pi): Left is +X (Asylum Demon left iron gate at X=+15.37)
        var fwdMinusZ = Math3D.ForwardFromYaw(Math3D.Pi);
        var rightMinusZ = Math3D.RightFromYaw(Math3D.Pi);
        Assert.InRange(fwdMinusZ.Z, -1.01f, -0.99f);
        Assert.InRange(rightMinusZ.X, -1.01f, -0.99f);
    }

    [Fact]
    public void Steerer_AutoDetectsInvertedCameraX_AndConverges()
    {
        var steerer = new CameraSteerer(420f);
        var camYaw = 0f;
        var pos = new Vec3(0f, 198f, 0f);
        var target = new Vec3(10f, 198f, 0f); // yaw = +pi/2

        const float dt = 1f / 60f;
        for (var i = 0; i < 180; i++)
        {
            var snap = MakeSnap(i * dt, pos, camYaw, camValid: true);
            steerer.UpdateObservation(snap, dt);
            var cmd = steerer.SteerToward(snap, target, dt, enableAntiStuck: false);
            // Simulate inverted mouse X!
            camYaw = Math3D.WrapAngle(camYaw - cmd.CameraDeltaX / 420f);
        }

        var finalErr = MathF.Abs(Math3D.AngleDelta(camYaw, Math3D.YawBetween(pos, target)));
        Assert.True(finalErr < 0.20f, $"Expected inverted camera to self-calibrate and align, err={finalErr:F3}rad");
    }

    [Fact]
    public void Steerer_TriggersUnstuckWhenBlockedAgainstWall()
    {
        var steerer = new CameraSteerer(420f);
        var pos = new Vec3(0f, 198f, 0f);
        var target = new Vec3(0f, 198f, 10f);
        const float dt = 1f / 60f;

        for (var i = 0; i < 120; i++) // 2.0 seconds with zero movement
        {
            var snap = MakeSnap(i * dt, pos, 0f, camValid: true);
            steerer.UpdateObservation(snap, dt);
            steerer.SteerToward(snap, target, dt, enableAntiStuck: true);
        }

        Assert.True(steerer.UnstuckCount >= 1);
    }

    [Fact]
    public void Steerer_SprintHysteresis_PreventsSpaceChatterAndAccidentalJumps()
    {
        var steerer = new CameraSteerer(420f);
        var pos = new Vec3(0f, 198f, 0f);
        var target = new Vec3(0f, 198f, 30f);
        const float dt = 1f / 60f;
        var stamina = 98f;
        var sprintTransitions = 0;
        var prevSprint = false;
        var lastSprintDropTime = -10.0;

        for (var i = 0; i < 360; i++) // 6 seconds of sprinting & recovering
        {
            var t = i * dt;
            var snap = MakeSnap(t, pos, 0f, camValid: true) with
            {
                Player = new PlayerState(pos, 0f, 616, 616, (int)stamina, 98, 0, 701000, 1462000, false, false),
            };
            steerer.UpdateObservation(snap, dt);
            var cmd = steerer.SteerToward(snap, target, dt, sprint: true, enableAntiStuck: false);

            if (prevSprint && !cmd.Sprint)
            {
                lastSprintDropTime = t;
                sprintTransitions++;
            }
            if (!prevSprint && cmd.Sprint && lastSprintDropTime >= 0)
            {
                // Must NEVER re-engage Sprint inside DS1's ~0.35s accidental Jump window!
                Assert.True(t - lastSprintDropTime >= 0.50, $"Sprint re-engaged after only {(t - lastSprintDropTime):F3}s — would cause DS1 jump!");
                Assert.True(stamina >= 60f, $"Sprint re-engaged too early at stamina={stamina:F1}");
            }

            // Realistic DS1 stamina drain while sprinting (~24/s) & regen while jogging (~40/s)
            stamina = cmd.Sprint
                ? Math.Max(0f, stamina - 24f * dt)
                : Math.Min(98f, stamina + 40f * dt);
            prevSprint = cmd.Sprint;
        }

        Assert.InRange(sprintTransitions, 1, 2);
    }

    private static GameSnapshot MakeSnap(double t, Vec3 pos, float camYaw, bool camValid) =>
        new(
            t,
            ConnectionStatus.InGame,
            "Test",
            new PlayerState(pos, camYaw, 500, 500, 100, 100, 0, 201000, 1450000, false, false),
            new CameraState(pos, Math3D.ForwardFromYaw(camYaw), camYaw, camValid),
            [],
            new AsylumFlags(true, true, true, false, false, false, true, true, true, true, true, true, false, false, false, false, false, false, false),
            new InventorySummary(true, true, 5, true, false, true, true, 201000),
            false);
}
