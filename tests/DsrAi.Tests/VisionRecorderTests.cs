using System.Text.Json;
using DsrAi.Brain;
using DsrAi.Core;
using DsrAi.Input;
using Xunit;

namespace DsrAi.Tests;

public sealed class VisionRecorderTests
{
    private sealed class SyntheticCapturer : IScreenCapturer
    {
        public int CaptureCalls { get; private set; }

        public bool TryCaptureClientArea(nint windowHandle, int targetWidth, int targetHeight, out CapturedFrame frame)
        {
            var stride = (targetWidth * 3 + 3) & ~3;
            var buf = new byte[stride * targetHeight];
            // Encode CaptureCalls into pixel values so we can verify exact causal alignment
            var val = (byte)((CaptureCalls * 37) & 0xFF);
            for (var y = 0; y < targetHeight; y++)
            {
                for (var x = 0; x < targetWidth; x++)
                {
                    var idx = y * stride + x * 3;
                    buf[idx] = val;
                    buf[idx + 1] = (byte)((x * 2) & 0xFF);
                    buf[idx + 2] = (byte)((y * 2) & 0xFF);
                }
            }
            CaptureCalls++;
            frame = new CapturedFrame(buf, targetWidth, targetHeight, stride, 1280, 720);
            return true;
        }

        public void Dispose() { }
    }

    [Fact]
    public void ActionAccumulator_Merges60HzTapsCameraDeltasAndStickAveragesLosslessly()
    {
        var acc = new ActionAccumulator();
        // 4 ticks at 60 Hz (1/15 s window): single TapRoll on tick 2, camera dx across ticks, varying MoveForward
        acc.AddTick(new ControlCommand { MoveForward = 1f, Sprint = true, CameraDeltaX = 10f }, 1f / 60f, "Nav", 0, 0, false);
        acc.AddTick(new ControlCommand { MoveForward = 1f, Sprint = false, TapRoll = true, CameraDeltaX = 5f }, 1f / 60f, "Nav|RollArrow(tta=0.28s)", 0, 0, false);
        acc.AddTick(new ControlCommand { MoveForward = 0f, Block = true, CameraDeltaX = -2f }, 1f / 60f, "Nav", 0, 0, false);
        acc.AddTick(new ControlCommand { MoveForward = 0f, TapLightAttack = true, CameraDeltaX = 3f }, 1f / 60f, "RL[LightAttack]", 0, 101, false);

        var (act, ev) = acc.FlushAndReset();

        Assert.Equal(4, act.TicksMerged);
        Assert.True(act.Roll);
        Assert.True(act.LightAttack);
        Assert.True(act.Sprint);
        Assert.True(act.Block);
        Assert.False(act.UseItem);
        Assert.InRange(act.MoveForward, 0.49f, 0.51f);
        Assert.InRange(act.CameraDeltaX, 15.9f, 16.1f);
        Assert.True(ev.ArrowRoll);
        Assert.Equal(101, ev.DamageDealtBoss);
        Assert.Equal(0, acc.TickCount);
    }

    [Fact]
    public void VisionDatasetRecorder_WritesValidJpegsStepsManifestAndCausallyAlignedActions()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dsr_vision_test_{Guid.NewGuid():N}");
        try
        {
            var cfg = new VisionRecordConfig(tempDir, TargetFps: 15, Width: 160, Height: 90, JpegQuality: 90, KeepVictoriesOnly: false);
            using var capturer = new SyntheticCapturer();
            using var recorder = new VisionDatasetRecorder(cfg, capturer);

            recorder.StartEpisode(1, "asylum_cell", "Firelink");

            var flags = new AsylumFlags(true, true, true, true, true, false, true, true, true, true, true, true, false, false, true, false, false, false, false);
            var inv = new InventorySummary(true, true, 5, true, false, true, true, 701000);

            // Simulate 16 ticks @ 60 Hz (~0.267s -> 4 vision frames @ 15 Hz)
            // Put TapRoll ONLY on tick 2 (inside frame 0's forward window [0 .. 0.067s))
            // Put TapLightAttack ONLY on tick 6 (inside frame 1's forward window [0.067 .. 0.133s))
            for (var tick = 0; tick < 16; tick++)
            {
                var t = tick / 60.0;
                var bossHp = tick >= 7 ? 712 : 813;
                var demon = new EnemyState(0x5001, AsylumConstants.AsylumDemonEntityId, 2232, new Vec3(3f, 198f, -15f), 0f, bossHp, 813, 3005, 0.5f);
                var snap = new GameSnapshot(
                    t,
                    ConnectionStatus.InGame,
                    "Test",
                    new PlayerState(new Vec3(3f, 198f, -18f), 0f, 616, 616, 95, 95, 0, 701000, 1462000, true, false),
                    new CameraState(new Vec3(3f, 199f, -21f), new Vec3(0, 0, 1), 0f, true, IsLockedOn: true),
                    [demon],
                    flags,
                    inv,
                    false);

                var cmd = new ControlCommand
                {
                    MoveForward = 1f,
                    CameraDeltaX = 2.5f,
                    TapRoll = tick == 2,
                    TapLightAttack = tick == 6,
                };
                var decision = new AgentDecision(AsylumPhase.FightAsylumDemon, tick == 2 ? "RL[RollForwardRight]" : "RL[LightAttack]", null, cmd);
                recorder.RecordTick(new nint(1234), snap, decision, 1f / 60f);
            }

            var summary = recorder.FinishEpisode("VICTORY_CROW_CUTSCENE", victory: true, durationSeconds: 0.27, deaths: 0, hitsTaken: 0, totalDamageTaken: 0);

            Assert.NotNull(summary);
            Assert.False(summary!.Discarded);
            Assert.Equal(4, summary.FrameCount);
            Assert.Equal(4, summary.BossFrames);
            Assert.Equal(1, summary.RollEvents);
            Assert.Equal(1, summary.AttackEvents);
            Assert.True(File.Exists(Path.Combine(tempDir, "dataset_schema.json")));
            Assert.True(File.Exists(Path.Combine(tempDir, "manifest.jsonl")));
            Assert.True(File.Exists(Path.Combine(summary.EpisodeDir, "episode_meta.json")));

            var stepLines = File.ReadAllLines(Path.Combine(summary.EpisodeDir, "steps.jsonl"));
            Assert.Equal(4, stepLines.Length);

            // Verify every JPEG file exists and starts with valid JPEG SOI magic bytes (FF D8 FF)
            for (var i = 0; i < stepLines.Length; i++)
            {
                using var doc = JsonDocument.Parse(stepLines[i]);
                var root = doc.RootElement;
                Assert.Equal(i, root.GetProperty("frame_idx").GetInt32());
                var frameRel = root.GetProperty("frame_file").GetString()!;
                var fullJpg = Path.Combine(summary.EpisodeDir, frameRel);
                Assert.True(File.Exists(fullJpg), $"Missing JPEG {fullJpg}");
                var bytes = File.ReadAllBytes(fullJpg);
                Assert.True(bytes.Length > 500, "JPEG too small to be valid.");
                Assert.Equal(0xFF, bytes[0]);
                Assert.Equal(0xD8, bytes[1]);
                Assert.Equal(0xFF, bytes[2]);

                // Causal alignment check: tick 2 roll belongs to frame 0; tick 6 attack belongs to frame 1!
                var act = root.GetProperty("action");
                if (i == 0)
                {
                    Assert.True(act.GetProperty("roll").GetBoolean());
                    Assert.False(act.GetProperty("light_attack").GetBoolean());
                    Assert.Equal(10f, act.GetProperty("camera_delta_x").GetSingle(), precision: 2);
                }
                else if (i == 1)
                {
                    Assert.False(act.GetProperty("roll").GetBoolean());
                    Assert.True(act.GetProperty("light_attack").GetBoolean());
                    Assert.Equal(101, root.GetProperty("events").GetProperty("damage_dealt_boss").GetInt32());
                }
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void VisionDatasetRecorder_KeepVictoriesOnly_DiscardsFailedEpisodeCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dsr_vision_discard_{Guid.NewGuid():N}");
        try
        {
            var cfg = new VisionRecordConfig(tempDir, TargetFps: 15, Width: 160, Height: 90, KeepVictoriesOnly: true);
            using var capturer = new SyntheticCapturer();
            using var recorder = new VisionDatasetRecorder(cfg, capturer);

            recorder.StartEpisode(1, "asylum_cell", "Firelink");
            var flags = new AsylumFlags(true, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false);
            var inv = new InventorySummary(false, false, 0, false, false, false, false, 0);
            var snap = new GameSnapshot(0.0, ConnectionStatus.InGame, "Test",
                new PlayerState(AsylumConstants.CellStart, 0f, 616, 616, 95, 95, 0, 212000, 900000, false, false),
                new CameraState(AsylumConstants.CellStart, new Vec3(0, 0, 1), 0f, true),
                [], flags, inv, false);
            recorder.RecordTick(new nint(1234), snap, new AgentDecision(AsylumPhase.LootCellKey, "Nav", null, new ControlCommand { MoveForward = 1f }), 1f / 60f);

            var summary = recorder.FinishEpisode("TIMEOUT", victory: false, durationSeconds: 300.0, deaths: 1, hitsTaken: 5, totalDamageTaken: 400);

            Assert.NotNull(summary);
            Assert.True(summary!.Discarded);
            Assert.False(Directory.Exists(summary.EpisodeDir));
            Assert.False(File.Exists(Path.Combine(tempDir, "manifest.jsonl")));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
