using System.Text.Json;
using System.Threading.Channels;
using DsrAi.Core;
using DsrAi.Input;

namespace DsrAi.Brain;

public sealed record VisionRecordConfig(
    string DatasetRootDir,
    int TargetFps = 15,
    int Width = 320,
    int Height = 180,
    int JpegQuality = 90,
    bool KeepVictoriesOnly = false);

public sealed record RecordedAction(
    float MoveForward,
    float MoveRight,
    float CameraDeltaX,
    float CameraDeltaY,
    bool Sprint,
    bool Block,
    bool WalkSlow,
    bool Roll,
    bool LightAttack,
    bool HeavyAttack,
    bool Interact,
    bool UseItem,
    bool LockOn,
    bool TwoHand,
    bool SwitchRightWeapon,
    bool MenuOpen,
    bool MenuLeft,
    bool MenuRight,
    bool MenuUp,
    bool MenuDown,
    bool MenuConfirm,
    bool MenuCancel,
    bool MenuUnequip,
    int TicksMerged);

public sealed record RecordedAuxState(
    string Phase,
    string SubState,
    bool IsCombat,
    bool IsBossFight,
    bool IsMenu,
    float[] Pos,
    float FacingYaw,
    float CameraYaw,
    bool IsLockedOn,
    int Hp,
    int MaxHp,
    int Stamina,
    int MaxStamina,
    int Estus,
    int AnimId,
    int RightWeaponId,
    int LeftWeaponId,
    bool IsTwoHanding,
    bool HasArmor,
    int BossHp,
    int BossMaxHp,
    float BossDist,
    int BossAnimId,
    float NearestEnemyDist,
    int NearestEnemyHp,
    int NearestEnemyAnimId,
    int NearestEnemyEntityId);

public sealed record RecordedStepEvents(
    int DamageTaken,
    int DamageDealtBoss,
    bool ArrowRoll,
    bool DoubleChug,
    bool PlayerDied);

public sealed record RecordedStep(
    int FrameIdx,
    double TimestampSeconds,
    double DtSeconds,
    string FrameFile,
    RecordedAction Action,
    RecordedAuxState State,
    RecordedStepEvents Events);

public sealed record RecordedEpisodeSummary(
    string EpisodeId,
    string EpisodeDir,
    string SaveName,
    string Goal,
    string Outcome,
    bool Victory,
    bool IsHitless,
    double DurationSeconds,
    int FrameCount,
    int DroppedFrames,
    int Deaths,
    int HitsTaken,
    int TotalDamageTaken,
    int CombatFrames,
    int BossFrames,
    int MenuFrames,
    int RollEvents,
    int AttackEvents,
    int Width,
    int Height,
    int TargetFps,
    bool Discarded);

/// <summary>
/// Accumulates 60 Hz teacher <see cref="ControlCommand"/> ticks over one vision-sampling window
/// [T_k .. T_{k+1}) so ZERO edge-triggered taps (rolls, attacks, Estus, lock-on, interacts)
/// are ever lost when downsampling from 60 Hz gameplay to 15 Hz vision frames.
/// </summary>
public sealed class ActionAccumulator
{
    private double _dtSum;
    private double _moveFwdWeighted;
    private double _moveRightWeighted;
    private float _camDxSum;
    private float _camDySum;
    private int _ticks;

    private bool _sprint;
    private bool _block;
    private bool _walkSlow;
    private bool _roll;
    private bool _lightAttack;
    private bool _heavyAttack;
    private bool _interact;
    private bool _useItem;
    private bool _lockOn;
    private bool _twoHand;
    private bool _switchRight;
    private bool _menuOpen;
    private bool _menuLeft;
    private bool _menuRight;
    private bool _menuUp;
    private bool _menuDown;
    private bool _menuConfirm;
    private bool _menuCancel;
    private bool _menuUnequip;

    private int _damageTaken;
    private int _damageDealtBoss;
    private bool _arrowRoll;
    private bool _doubleChug;
    private bool _playerDied;

    public int TickCount => _ticks;
    public double WindowDuration => _dtSum;

    public void AddTick(ControlCommand cmd, float dtSeconds, string subState, int damageTaken, int damageDealtBoss, bool playerDied)
    {
        var w = Math.Max(0.001, dtSeconds);
        _dtSum += w;
        _moveFwdWeighted += cmd.MoveForward * w;
        _moveRightWeighted += cmd.MoveRight * w;
        _camDxSum += cmd.CameraDeltaX;
        _camDySum += cmd.CameraDeltaY;
        _ticks++;

        _sprint |= cmd.Sprint;
        _block |= cmd.Block;
        _walkSlow |= cmd.WalkSlow;
        _roll |= cmd.TapRoll;
        _lightAttack |= cmd.TapLightAttack;
        _heavyAttack |= cmd.TapHeavyAttack;
        _interact |= cmd.TapInteract;
        _useItem |= cmd.TapUseItem;
        _lockOn |= cmd.TapLockOn;
        _twoHand |= cmd.TapTwoHand;
        _switchRight |= cmd.TapSwitchRightWeapon;
        _menuOpen |= cmd.TapMenuOpen;
        _menuLeft |= cmd.TapMenuLeft;
        _menuRight |= cmd.TapMenuRight;
        _menuUp |= cmd.TapMenuUp;
        _menuDown |= cmd.TapMenuDown;
        _menuConfirm |= cmd.TapMenuConfirm;
        _menuCancel |= cmd.TapMenuCancel;
        _menuUnequip |= cmd.TapMenuUnequip;

        _damageTaken += Math.Max(0, damageTaken);
        _damageDealtBoss += Math.Max(0, damageDealtBoss);
        if (subState.Contains("RollArrow", StringComparison.Ordinal)) _arrowRoll = true;
        if (subState.Contains("DoubleChug", StringComparison.Ordinal)) _doubleChug = true;
        _playerDied |= playerDied;
    }

    public (RecordedAction Action, RecordedStepEvents Events) FlushAndReset()
    {
        var denom = _dtSum > 0.0001 ? _dtSum : 1.0;
        var action = new RecordedAction(
            MoveForward: (float)Math.Round(_moveFwdWeighted / denom, 4),
            MoveRight: (float)Math.Round(_moveRightWeighted / denom, 4),
            CameraDeltaX: MathF.Round(_camDxSum, 3),
            CameraDeltaY: MathF.Round(_camDySum, 3),
            Sprint: _sprint,
            Block: _block,
            WalkSlow: _walkSlow,
            Roll: _roll,
            LightAttack: _lightAttack,
            HeavyAttack: _heavyAttack,
            Interact: _interact,
            UseItem: _useItem,
            LockOn: _lockOn,
            TwoHand: _twoHand,
            SwitchRightWeapon: _switchRight,
            MenuOpen: _menuOpen,
            MenuLeft: _menuLeft,
            MenuRight: _menuRight,
            MenuUp: _menuUp,
            MenuDown: _menuDown,
            MenuConfirm: _menuConfirm,
            MenuCancel: _menuCancel,
            MenuUnequip: _menuUnequip,
            TicksMerged: _ticks);

        var events = new RecordedStepEvents(
            DamageTaken: _damageTaken,
            DamageDealtBoss: _damageDealtBoss,
            ArrowRoll: _arrowRoll,
            DoubleChug: _doubleChug,
            PlayerDied: _playerDied);

        Reset();
        return (action, events);
    }

    public void Reset()
    {
        _dtSum = 0;
        _moveFwdWeighted = 0;
        _moveRightWeighted = 0;
        _camDxSum = 0;
        _camDySum = 0;
        _ticks = 0;
        _sprint = _block = _walkSlow = _roll = _lightAttack = _heavyAttack = false;
        _interact = _useItem = _lockOn = _twoHand = _switchRight = false;
        _menuOpen = _menuLeft = _menuRight = _menuUp = _menuDown = _menuConfirm = _menuCancel = _menuUnequip = false;
        _damageTaken = 0;
        _damageDealtBoss = 0;
        _arrowRoll = false;
        _doubleChug = false;
        _playerDied = false;
    }
}

/// <summary>
/// Asynchronous, causally-aligned Vision-Only Behavioral Cloning dataset recorder.
///
/// Causal alignment guarantee:
///   At sample instant T_k, captures visual observation I_k BEFORE applying the teacher's action,
///   then accumulates every 60 Hz ControlCommand executed over [T_k .. T_{k+1}), and enqueues
///   (I_k, action_[T_k..T_{k+1}), aux_state_k, events_[T_k..T_{k+1})) to a dedicated background
///   writer thread that encodes JPEGs + appends steps.jsonl without ever blocking the 60 Hz loop!
/// </summary>
public sealed class VisionDatasetRecorder : IDisposable
{
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false,
    };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    };

    private sealed record WriteItem(CapturedFrame Frame, RecordedStep Step, string FullImagePath);

    private readonly VisionRecordConfig _config;
    private readonly IScreenCapturer _capturer;
    private readonly Func<CapturedFrame, string, int, bool> _frameWriter;
    private readonly bool _ownsCapturer;
    private readonly GdiPlusJpegEncoder? _jpegEncoder;
    private readonly double _sampleInterval;

    private string? _episodeId;
    private string? _episodeDir;
    private string? _framesDir;
    private string? _stepsPath;
    private string _saveName = "";
    private string _goal = "";
    private double _episodeStartTime = -1;
    private double _lastCaptureTime = -999;

    // Pending observation I_k waiting for forward action accumulation over [T_k .. T_{k+1})
    private CapturedFrame? _pendingFrame;
    private RecordedAuxState? _pendingState;
    private double _pendingTimestamp;
    private readonly ActionAccumulator _accum = new();

    private int _prevPlayerHp = -1;
    private int _prevBossHp = -1;
    private int _frameCount;
    private int _droppedFrames;
    private int _combatFrames;
    private int _bossFrames;
    private int _menuFrames;
    private int _rollEvents;
    private int _attackEvents;

    private Channel<WriteItem>? _channel;
    private Task? _writerTask;
    private bool _disposed;

    public bool IsEpisodeActive => _episodeDir is not null;
    public int FramesEnqueued => _frameCount;

    public VisionDatasetRecorder(
        VisionRecordConfig config,
        IScreenCapturer? capturer = null,
        Func<CapturedFrame, string, int, bool>? customFrameWriter = null)
    {
        _config = config with
        {
            TargetFps = Math.Clamp(config.TargetFps, 1, 30),
            Width = Math.Clamp(config.Width, 64, 1280),
            Height = Math.Clamp(config.Height, 64, 720),
            JpegQuality = Math.Clamp(config.JpegQuality, 40, 100),
        };
        _sampleInterval = 1.0 / _config.TargetFps;
        _ownsCapturer = capturer is null;
        _capturer = capturer ?? new GdiScreenCapturer();

        if (customFrameWriter is not null)
        {
            _frameWriter = customFrameWriter;
        }
        else
        {
            _jpegEncoder = new GdiPlusJpegEncoder();
            _frameWriter = _jpegEncoder.SaveBgr24AsJpeg;
        }

        Directory.CreateDirectory(_config.DatasetRootDir);
        EnsureSchemaFile();
    }

    public void StartEpisode(int episodeIndex, string saveName, string goal)
    {
        if (IsEpisodeActive)
            AbortEpisode();

        var safeSave = string.IsNullOrWhiteSpace(saveName)
            ? "live"
            : new string(saveName.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());

        _episodeId = $"ep_{DateTime.Now:yyyyMMdd_HHmmss}_{episodeIndex:D4}_{safeSave}";
        _episodeDir = Path.Combine(_config.DatasetRootDir, _episodeId);
        _framesDir = Path.Combine(_episodeDir, "frames");
        _stepsPath = Path.Combine(_episodeDir, "steps.jsonl");
        _saveName = safeSave;
        _goal = goal;

        Directory.CreateDirectory(_framesDir);

        _episodeStartTime = -1;
        _lastCaptureTime = -999;
        _pendingFrame = null;
        _pendingState = null;
        _accum.Reset();
        _prevPlayerHp = -1;
        _prevBossHp = -1;
        _frameCount = 0;
        _droppedFrames = 0;
        _combatFrames = 0;
        _bossFrames = 0;
        _menuFrames = 0;
        _rollEvents = 0;
        _attackEvents = 0;

        _channel = Channel.CreateBounded<WriteItem>(new BoundedChannelOptions(240)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = true,
        });

        var stepsPath = _stepsPath;
        var quality = _config.JpegQuality;
        var reader = _channel.Reader;
        _writerTask = Task.Run(async () =>
        {
            using var writer = new StreamWriter(stepsPath, append: false);
            await foreach (var item in reader.ReadAllAsync())
            {
                if (_frameWriter(item.Frame, item.FullImagePath, quality))
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(item.Step, CompactJson));
                }
            }
            await writer.FlushAsync();
        });
    }

    /// <summary>
    /// Call once per 60 Hz InGame tick right after <see cref="AsylumAgent.Tick"/> and BEFORE
    /// applying the command to SendInput so observation I_k strictly precedes action a_k.
    /// </summary>
    public void RecordTick(nint gameWindowHandle, GameSnapshot snap, AgentDecision decision, float dtSeconds)
    {
        if (!IsEpisodeActive || snap.Status != ConnectionStatus.InGame)
            return;

        if (_episodeStartTime < 0)
            _episodeStartTime = snap.TimestampSeconds;

        var epTime = snap.TimestampSeconds - _episodeStartTime;

        // Track live HP deltas for event tags
        var dmgTaken = 0;
        if (_prevPlayerHp > 0 && snap.Player.Hp < _prevPlayerHp && snap.Player.Hp >= 0)
            dmgTaken = _prevPlayerHp - snap.Player.Hp;
        if (snap.Player.Hp >= 0)
            _prevPlayerHp = snap.Player.Hp;

        var demon = snap.FindAsylumDemon();
        var dmgBoss = 0;
        if (demon is not null)
        {
            if (_prevBossHp > 0 && demon.Hp < _prevBossHp && demon.Hp >= 0)
                dmgBoss = _prevBossHp - demon.Hp;
            _prevBossHp = demon.Hp;
        }
        else if (_prevBossHp > 0 && snap.Flags.AsylumDemonDefeated)
        {
            dmgBoss = _prevBossHp;
            _prevBossHp = 0;
        }

        // Check if it's time to capture a new vision frame I_k
        var dueForCapture = _pendingFrame is null || (epTime - _lastCaptureTime) >= (_sampleInterval - 0.002);
        if (dueForCapture && _capturer.TryCaptureClientArea(gameWindowHandle, _config.Width, _config.Height, out var newFrame))
        {
            // Flush the PREVIOUS observation I_{k-1} paired with all actions executed during [T_{k-1} .. T_k)!
            if (_pendingFrame is not null && _pendingState is not null && _accum.TickCount > 0)
            {
                EnqueuePendingStep(epTime);
            }

            _pendingFrame = newFrame;
            _pendingState = ExtractAuxState(snap, decision, demon);
            _pendingTimestamp = epTime;
            _lastCaptureTime = epTime;
        }

        // Accumulate THIS tick's teacher action onto the currently active observation window [T_k .. T_{k+1})
        if (_pendingFrame is not null)
        {
            _accum.AddTick(decision.Command, dtSeconds, decision.SubState, dmgTaken, dmgBoss, snap.Player.IsDead);
        }
    }

    public RecordedEpisodeSummary? FinishEpisode(
        string outcome,
        bool victory,
        double durationSeconds,
        int deaths,
        int hitsTaken,
        int totalDamageTaken)
    {
        if (!IsEpisodeActive || _episodeId is null || _episodeDir is null)
            return null;

        // Flush final pending frame with any remaining accumulated ticks
        if (_pendingFrame is not null && _pendingState is not null && _accum.TickCount > 0)
        {
            EnqueuePendingStep(_pendingTimestamp + _accum.WindowDuration);
        }

        _channel?.Writer.TryComplete();
        try
        {
            _writerTask?.GetAwaiter().GetResult();
        }
        catch
        {
            // Swallow background I/O shutdown exceptions gracefully
        }

        var discarded = _config.KeepVictoriesOnly && !victory;
        var summary = new RecordedEpisodeSummary(
            EpisodeId: _episodeId,
            EpisodeDir: _episodeDir,
            SaveName: _saveName,
            Goal: _goal,
            Outcome: outcome,
            Victory: victory,
            IsHitless: victory && hitsTaken == 0 && deaths == 0,
            DurationSeconds: Math.Round(durationSeconds, 2),
            FrameCount: _frameCount,
            DroppedFrames: _droppedFrames,
            Deaths: deaths,
            HitsTaken: hitsTaken,
            TotalDamageTaken: totalDamageTaken,
            CombatFrames: _combatFrames,
            BossFrames: _bossFrames,
            MenuFrames: _menuFrames,
            RollEvents: _rollEvents,
            AttackEvents: _attackEvents,
            Width: _config.Width,
            Height: _config.Height,
            TargetFps: _config.TargetFps,
            Discarded: discarded);

        if (discarded)
        {
            try { Directory.Delete(_episodeDir, recursive: true); } catch { }
        }
        else if (_frameCount > 0)
        {
            var metaPath = Path.Combine(_episodeDir, "episode_meta.json");
            File.WriteAllText(metaPath, JsonSerializer.Serialize(summary, PrettyJson));

            var manifestPath = Path.Combine(_config.DatasetRootDir, "manifest.jsonl");
            File.AppendAllText(manifestPath, JsonSerializer.Serialize(summary, CompactJson) + Environment.NewLine);
        }

        ClearEpisodeState();
        return summary;
    }

    public void AbortEpisode()
    {
        if (!IsEpisodeActive) return;
        _channel?.Writer.TryComplete();
        try { _writerTask?.GetAwaiter().GetResult(); } catch { }
        if (_episodeDir is not null && Directory.Exists(_episodeDir))
        {
            try { Directory.Delete(_episodeDir, recursive: true); } catch { }
        }
        ClearEpisodeState();
    }

    private void EnqueuePendingStep(double nextTimestamp)
    {
        if (_pendingFrame is null || _pendingState is null || _framesDir is null || _channel is null)
            return;

        var (action, events) = _accum.FlushAndReset();
        var frameIdx = _frameCount;
        var relFile = $"frames/{frameIdx:D6}.jpg";
        var fullFile = Path.Combine(_framesDir, $"{frameIdx:D6}.jpg");

        var step = new RecordedStep(
            FrameIdx: frameIdx,
            TimestampSeconds: Math.Round(_pendingTimestamp, 4),
            DtSeconds: Math.Round(Math.Max(0.001, nextTimestamp - _pendingTimestamp), 4),
            FrameFile: relFile,
            Action: action,
            State: _pendingState,
            Events: events);

        if (_channel.Writer.TryWrite(new WriteItem(_pendingFrame, step, fullFile)))
        {
            _frameCount++;
            if (_pendingState.IsCombat) _combatFrames++;
            if (_pendingState.IsBossFight) _bossFrames++;
            if (_pendingState.IsMenu) _menuFrames++;
            if (action.Roll) _rollEvents++;
            if (action.LightAttack || action.HeavyAttack) _attackEvents++;
        }
        else
        {
            _droppedFrames++;
        }

        _pendingFrame = null;
        _pendingState = null;
    }

    private static RecordedAuxState ExtractAuxState(GameSnapshot snap, AgentDecision decision, EnemyState? demon)
    {
        var p = snap.Player;
        var nearest = snap.NearestHostileEnemy(18.0f, maxVerticalDiff: 4.5f);
        var isBossFight = decision.Phase is AsylumPhase.FightAsylumDemon or AsylumPhase.ExecutePlungingAttack;
        var isMenu = decision.Phase is AsylumPhase.EquipRealWeapon or AsylumPhase.UnequipArmorForFastRoll || snap.IsDialogOrMenuOpen;
        var isCombat = isBossFight
            || decision.SubState.StartsWith("RL[", StringComparison.Ordinal)
            || decision.SubState.StartsWith("HollowCombat:", StringComparison.Ordinal)
            || decision.SubState.Contains("RollArrow", StringComparison.Ordinal);

        return new RecordedAuxState(
            Phase: decision.Phase.ToString(),
            SubState: decision.SubState,
            IsCombat: isCombat,
            IsBossFight: isBossFight,
            IsMenu: isMenu,
            Pos: [MathF.Round(p.Position.X, 3), MathF.Round(p.Position.Y, 3), MathF.Round(p.Position.Z, 3)],
            FacingYaw: MathF.Round(p.FacingYaw, 4),
            CameraYaw: MathF.Round(snap.Camera.Yaw, 4),
            IsLockedOn: snap.Camera.IsLockedOn,
            Hp: p.Hp,
            MaxHp: p.MaxHp,
            Stamina: p.Stamina,
            MaxStamina: p.MaxStamina,
            Estus: snap.Inventory.EstusCharges,
            AnimId: p.AnimId,
            RightWeaponId: p.RightWeaponId,
            LeftWeaponId: p.LeftWeaponId,
            IsTwoHanding: p.IsTwoHanding,
            HasArmor: p.HasArmorEquipped,
            BossHp: demon?.Hp ?? 0,
            BossMaxHp: demon?.MaxHp ?? 813,
            BossDist: demon is not null ? MathF.Round(p.Position.PlanarDistanceTo(demon.Position), 3) : -1f,
            BossAnimId: demon?.AnimId ?? -1,
            NearestEnemyDist: nearest is not null ? MathF.Round(p.Position.PlanarDistanceTo(nearest.Position), 3) : -1f,
            NearestEnemyHp: nearest?.Hp ?? 0,
            NearestEnemyAnimId: nearest?.AnimId ?? -1,
            NearestEnemyEntityId: nearest?.EntityId ?? 0);
    }

    private void ClearEpisodeState()
    {
        _episodeId = null;
        _episodeDir = null;
        _framesDir = null;
        _stepsPath = null;
        _pendingFrame = null;
        _pendingState = null;
        _accum.Reset();
        _channel = null;
        _writerTask = null;
    }

    private void EnsureSchemaFile()
    {
        var schemaPath = Path.Combine(_config.DatasetRootDir, "dataset_schema.json");
        var schema = new
        {
            format_version = "1.0",
            description = "Dark Souls Remastered Vision-Only Imitation Learning / Behavioral Cloning Dataset (Teacher: PPO Neural Combat + A* NavMesh AsylumAgent)",
            causal_alignment = "Frame I_k (JPEG RGB client area) is captured BEFORE applying the teacher action window [T_k .. T_{k+1}). Edge-triggered taps are OR-merged, mouse camera deltas are summed, and movement sticks are time-averaged across all 60 Hz ticks in the window.",
            image = new
            {
                width = _config.Width,
                height = _config.Height,
                channels = 3,
                format = "JPEG",
                quality = _config.JpegQuality,
                target_fps = _config.TargetFps,
            },
            action_continuous = new[] { "move_forward [-1,1]", "move_right [-1,1]", "camera_dx (pixels/frame)", "camera_dy (pixels/frame)" },
            action_binary = new[]
            {
                "sprint", "block", "walk_slow",
                "roll", "light_attack", "heavy_attack", "interact", "use_item", "lock_on", "two_hand", "switch_right_weapon",
                "menu_open", "menu_left", "menu_right", "menu_up", "menu_down", "menu_confirm", "menu_cancel", "menu_unequip"
            },
            auxiliary_privileged_targets = new[]
            {
                "phase", "is_combat", "is_boss_fight", "is_menu", "is_locked_on",
                "hp", "max_hp", "stamina", "max_stamina", "estus", "boss_hp", "boss_dist", "nearest_enemy_dist"
            },
        };
        File.WriteAllText(schemaPath, JsonSerializer.Serialize(schema, PrettyJson));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AbortEpisode();
        _jpegEncoder?.Dispose();
        if (_ownsCapturer)
            _capturer.Dispose();
    }
}
