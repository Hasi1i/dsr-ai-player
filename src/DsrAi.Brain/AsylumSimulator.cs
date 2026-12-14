using DsrAi.Core;
using DsrAi.Input;

namespace DsrAi.Brain;

public sealed record SimulationResult(
    bool ReachedFirelinkShrine,
    double SimulatedSeconds,
    int Ticks,
    int BossHitsLanded,
    int BossAttacksDodged,
    int PlayerHitsTaken,
    int EstusUsed,
    int Deaths,
    AsylumPhase FinalPhase,
    string FinalSubState,
    Vec3 FinalPlayerPos,
    IReadOnlyList<string> PhaseLog);

/// <summary>
/// Deterministic 60 Hz Undead Asylum physics, event-flag, and Asylum Demon TAE combat simulator.
/// Uses the real extracted navmesh and real c2232.tae attack hitbox windows to test the entire
/// autonomous AI end-to-end (including plunging attack, boss dodging/healing, and death recovery).
/// </summary>
public sealed class AsylumSimulator
{
    private readonly NavMesh _navMesh;
    private readonly AttackDatabase _attacks;
    private readonly Random _rng;

    // Player state
    private Vec3 _playerPos;
    private float _playerYaw;
    private float _cameraYaw;
    private int _playerHp = 570;
    private int _playerMaxHp = 570;
    private float _playerStamina = 100f;
    private int _playerMaxStamina = 100;
    private int _rightWeaponId = AsylumConstants.WeaponStraightSwordHilt;
    private int _leftWeaponId;
    private bool _isTwoHanding;
    private float _rollIFrames;
    private float _rollCooldown;
    private float _attackCooldown;
    private float _estusCooldown;
    private bool _plungeArmed;
    private bool _plungeDone;
    private bool _isLockedOn;
    private int _lockedEnemyId;

    // Inventory & Flags
    private bool _hasCellKey;
    private bool _hasEstus;
    private int _estusCharges;
    private bool _hasF2EastKey;
    private bool _hasBigPilgrimKey;
    private bool _hasRealWeapon;
    private bool _hasShield;

    private bool _cellDoorUnlocked;
    private bool _onLadder;
    private bool _courtyardBonfireLit;
    private bool _doubleDoorsOpened;
    private bool _demonFirstDrop;
    private bool _demonFirstActive;
    private bool _leftGateEscaped;
    private bool _secondBonfireLit;
    private bool _hallwayFogTraversed;
    private bool _boulderTriggered;
    private float _boulderTimer;
    private bool _boulderWallSmashed;
    private bool _oscarGaveItems;
    private int _oscarTalkSteps;
    private bool _f2EastDoorUnlocked;
    private bool _bossFightActive;
    private bool _asylumDemonDefeated;
    private bool _exitDoorsUnlocked;
    private bool _arrivedAtFirelink;
    private float _respawnTimer;

    // Enemies
    private Vec3 _demonPos = AsylumConstants.DemonInitialBelowBalcony;
    private float _demonYaw = Math3D.Pi;
    private int _demonHp = 813;
    private int _demonMaxHp = 813;
    private int _demonAnimId;
    private float _demonAnimTime;
    private bool _demonHitApplied;
    private float _demonIdleCooldown = 0.9f;

    private sealed class SimHollow
    {
        public int EntityId;
        public Vec3 Pos;
        public float Yaw;
        public int Hp = 110;
        public int MaxHp = 110;
        public int AnimId;
        public float AnimTime;
        public bool HitApplied;
        public float Cooldown = 0.8f;
    }

    private readonly List<SimHollow> _hollows = [];

    // Telemetry
    private double _time;
    private int _bossHitsLanded;
    private int _bossAttacksDodged;
    private int _playerHitsTaken;
    private int _estusUsed;
    private int _deaths;
    private readonly List<string> _phaseLog = [];
    private AsylumPhase _loggedPhase = AsylumPhase.WaitingForGame;
    private bool _simulateCameraMemoryValid = true;
    private bool _invertMouseX;

    private static readonly int[] BossAttackPool = [3000, 3001, 3002, 3003, 3004, 3005, 3006, 3008, 3011];

    public AsylumSimulator(NavMesh navMesh, AttackDatabase attacks, int seed = 42, bool cameraMemoryValid = true, bool invertMouseX = false)
    {
        _navMesh = navMesh;
        _attacks = attacks;
        _rng = new Random(seed);
        _simulateCameraMemoryValid = cameraMemoryValid;
        _invertMouseX = invertMouseX;
        ResetToCellStart();
    }

    public void ResetToCellStart()
    {
        _playerPos = AsylumConstants.CellStart;
        _playerYaw = 0f;
        _cameraYaw = 0f;
        _playerHp = _playerMaxHp;
        _playerStamina = _playerMaxStamina;
        SpawnHollows();
    }

    public void ConfigureBossArenaStart(bool startOnBalcony = true, bool alreadyEquipped = true)
    {
        _cellDoorUnlocked = true;
        _courtyardBonfireLit = true;
        _leftGateEscaped = true;
        _secondBonfireLit = true;
        _hallwayFogTraversed = true;
        _boulderWallSmashed = true;
        _oscarGaveItems = true;
        _f2EastDoorUnlocked = true;
        _hasCellKey = true;
        _hasEstus = true;
        _estusCharges = 5;
        _hasF2EastKey = true;
        _hasShield = true;
        _hasRealWeapon = true;
        _rightWeaponId = alreadyEquipped ? 201000 : AsylumConstants.WeaponStraightSwordHilt; // Longsword
        _leftWeaponId = 1450000;
        _playerHp = _playerMaxHp;
        _playerStamina = _playerMaxStamina;
        _bossFightActive = true;
        _demonHp = _demonMaxHp;
        _demonPos = AsylumConstants.DemonInitialBelowBalcony;
        _demonYaw = 0f;
        _demonAnimId = 0;
        _demonAnimTime = 0f;

        if (startOnBalcony)
        {
            _playerPos = AsylumConstants.BossBalconyCenter;
            _cameraYaw = 0f;
            _playerYaw = 0f;
        }
        else
        {
            _playerPos = AsylumConstants.BossArenaCenter;
            _cameraYaw = Math3D.Pi;
            _playerYaw = Math3D.Pi;
        }
    }

    public void ForceKillPlayerOnce()
    {
        _playerHp = 0;
        _respawnTimer = 1.5f;
        _deaths++;
    }

    public SimulationResult Run(AsylumAgent agent, double maxSimulatedSeconds = 420.0, float dt = 1f / 60f, bool stopWhenBossDefeated = false)
    {
        var maxTicks = (int)(maxSimulatedSeconds / dt);
        var ticks = 0;
        var lastSubState = "";

        for (; ticks < maxTicks; ticks++)
        {
            var snap = BuildSnapshot();
            var decision = agent.Tick(snap, dt);
            lastSubState = decision.SubState;

            if (decision.Phase != _loggedPhase)
            {
                _loggedPhase = decision.Phase;
                _phaseLog.Add($"[{_time:F1}s] {decision.Phase} ({decision.SubState})");
            }

            if (decision.Phase == AsylumPhase.ArrivedAtFirelinkShrine)
                break;

            if (stopWhenBossDefeated && _asylumDemonDefeated)
                break;

            StepPhysics(decision.Command, dt);
            _time += dt;
        }

        return new SimulationResult(
            _arrivedAtFirelink,
            _time,
            ticks,
            _bossHitsLanded,
            _bossAttacksDodged,
            _playerHitsTaken,
            _estusUsed,
            _deaths,
            _loggedPhase,
            lastSubState,
            _playerPos,
            _phaseLog);
    }

    private void SpawnHollows()
    {
        _hollows.Clear();
        _hollows.Add(new SimHollow { EntityId = AsylumConstants.HollowStairsGuardEntityId, Pos = new Vec3(-7.76f, 208.43f, -5.00f), Yaw = 0f });
        _hollows.Add(new SimHollow { EntityId = AsylumConstants.HollowF2Corridor1EntityId, Pos = new Vec3(-3.65f, 208.43f, -35.54f), Yaw = 1.6f });
        _hollows.Add(new SimHollow { EntityId = AsylumConstants.HollowF2Corridor2EntityId, Pos = new Vec3(0.55f, 208.93f, -36.46f), Yaw = 1.6f });
    }

    private GameSnapshot BuildSnapshot()
    {
        var enemies = new List<EnemyState>();
        if (!_asylumDemonDefeated && (_demonFirstActive || _bossFightActive || _leftGateEscaped))
        {
            enemies.Add(new EnemyState(
                0x100001,
                AsylumConstants.AsylumDemonEntityId,
                2232,
                _demonPos,
                _demonYaw,
                _demonHp,
                _demonMaxHp,
                _demonAnimId,
                _demonAnimTime));
        }

        ulong addr = 0x200000;
        foreach (var h in _hollows)
        {
            addr += 0x100;
            if (h.Hp <= 0) continue;
            enemies.Add(new EnemyState(addr, h.EntityId, 2500, h.Pos, h.Yaw, h.Hp, h.MaxHp, h.AnimId, h.AnimTime));
        }

        var flags = new AsylumFlags(
            IntroCutscenePlayed: true,
            CellDoorUnlocked: _cellDoorUnlocked,
            CourtyardBonfireLit: _courtyardBonfireLit,
            DoubleDoorsOpened: _doubleDoorsOpened,
            DemonFirstDropTriggered: _demonFirstDrop,
            DemonFirstEncounterActive: _demonFirstActive,
            LeftIronGateEscaped: _leftGateEscaped,
            SecondBonfireLit: _secondBonfireLit,
            HallwayFogTraversed: _hallwayFogTraversed,
            BoulderWallSmashed: _boulderWallSmashed,
            OscarGaveItems: _oscarGaveItems,
            F2EastDoorUnlocked: _f2EastDoorUnlocked,
            F2WestDoorUnlocked: false,
            ShortcutDoorUnlocked: false,
            BossFightActive: _bossFightActive,
            AsylumDemonDefeated: _asylumDemonDefeated,
            ExitDoorsUnlocked: _exitDoorsUnlocked,
            ArrivedAtFirelinkShrine: _arrivedAtFirelink,
            OnCourtyardLadder: _onLadder);

        var inv = new InventorySummary(
            _hasCellKey,
            _hasEstus,
            _estusCharges,
            _hasF2EastKey,
            _hasBigPilgrimKey,
            _hasRealWeapon,
            _hasShield,
            _hasRealWeapon ? 201000 : 0);

        var camFwd = Math3D.ForwardFromYaw(_cameraYaw);
        var camPos = _playerPos - camFwd * 3.5f + new Vec3(0f, 1.8f, 0f);

        return new GameSnapshot(
            _time,
            ConnectionStatus.InGame,
            "Simulated DSR",
            new PlayerState(_playerPos, _playerYaw, _playerHp, _playerMaxHp, (int)_playerStamina, _playerMaxStamina, 0, _rightWeaponId, _leftWeaponId, _isTwoHanding, _playerHp <= 0),
            new CameraState(camPos, camFwd, _cameraYaw, _simulateCameraMemoryValid, _isLockedOn),
            enemies,
            flags,
            inv,
            false);
    }

    private void StepPhysics(ControlCommand cmd, float dt)
    {
        // Handle death & bonfire respawn
        if (_playerHp <= 0)
        {
            _respawnTimer -= dt;
            if (_respawnTimer <= 0f)
            {
                _playerHp = _playerMaxHp;
                _playerStamina = _playerMaxStamina;
                _estusCharges = _hasEstus ? 5 : 0;
                _bossFightActive = false;
                _demonHp = _demonMaxHp;
                _demonPos = AsylumConstants.DemonInitialBelowBalcony;
                _demonAnimId = 0;
                _demonAnimTime = 0f;
                _plungeArmed = false;
                _plungeDone = false;
                _isLockedOn = false;
                _lockedEnemyId = 0;
                _boulderTriggered = false;
                _onLadder = false;
                SpawnHollows();

                if (_secondBonfireLit || _leftGateEscaped)
                    _playerPos = new Vec3(33.90f, 193.15f, -25.20f);
                else if (_courtyardBonfireLit)
                    _playerPos = new Vec3(3.10f, 195.96f, 5.75f);
                else
                    _playerPos = AsylumConstants.CellStart;
            }
            return;
        }

        // Timers & Stamina regen
        _rollIFrames = Math.Max(0f, _rollIFrames - dt);
        _rollCooldown = Math.Max(0f, _rollCooldown - dt);
        _attackCooldown = Math.Max(0f, _attackCooldown - dt);
        _estusCooldown = Math.Max(0f, _estusCooldown - dt);

        var regen = cmd.Block ? 12f : 38f;
        if (!cmd.Sprint && _rollCooldown <= 0f && _attackCooldown <= 0f)
            _playerStamina = Math.Min(_playerMaxStamina, _playerStamina + regen * dt);

        // Lock-On simulation matching DSR LockTgtManImp (+0x1430)
        if (cmd.TapLockOn)
        {
            if (_isLockedOn)
            {
                _isLockedOn = false;
                _lockedEnemyId = 0;
            }
            else
            {
                var bestId = 0;
                var bestD = 14.0f;
                if (!_asylumDemonDefeated && (_demonFirstActive || _bossFightActive || _leftGateEscaped))
                {
                    var d = _playerPos.PlanarDistanceTo(_demonPos);
                    if (d < bestD && MathF.Abs(_playerPos.Y - _demonPos.Y) < 4.5f)
                    {
                        bestD = d;
                        bestId = AsylumConstants.AsylumDemonEntityId;
                    }
                }
                foreach (var h in _hollows)
                {
                    if (h.Hp <= 0) continue;
                    var d = _playerPos.PlanarDistanceTo(h.Pos);
                    if (d < bestD && MathF.Abs(_playerPos.Y - h.Pos.Y) < 3.5f)
                    {
                        bestD = d;
                        bestId = h.EntityId;
                    }
                }
                if (bestId != 0)
                {
                    _isLockedOn = true;
                    _lockedEnemyId = bestId;
                }
            }
        }

        // Camera rotation (tracks locked-on enemy automatically when locked on!)
        if (_isLockedOn)
        {
            Vec3? lockedPos = null;
            if (_lockedEnemyId == AsylumConstants.AsylumDemonEntityId && !_asylumDemonDefeated && _demonHp > 0)
                lockedPos = _demonPos;
            else
            {
                var lh = _hollows.FirstOrDefault(h => h.EntityId == _lockedEnemyId && h.Hp > 0);
                if (lh is not null) lockedPos = lh.Pos;
            }

            if (lockedPos is null || _playerPos.PlanarDistanceTo(lockedPos.Value) > 16.5f)
            {
                _isLockedOn = false;
                _lockedEnemyId = 0;
            }
            else
            {
                _cameraYaw = Math3D.YawBetween(_playerPos, lockedPos.Value);
            }
        }
        else
        {
            var mouseSign = _invertMouseX ? -1f : 1f;
            _cameraYaw = Math3D.WrapAngle(_cameraYaw + (cmd.CameraDeltaX * mouseSign) / 420f);
        }

        // Weapon swap / Equipment menu equip / 2H / Estus
        if ((cmd.TapSwitchRightWeapon || cmd.TapMenuUp || cmd.TapMenuDown) && _hasRealWeapon && _rightWeaponId == AsylumConstants.WeaponStraightSwordHilt)
        {
            _rightWeaponId = 201000;
        }
        if (cmd.TapTwoHand)
            _isTwoHanding = !_isTwoHanding;

        if (cmd.TapUseItem && _hasEstus && _estusCharges > 0 && _estusCooldown <= 0f)
        {
            _estusCharges--;
            _estusUsed++;
            _playerHp = Math.Min(_playerMaxHp, _playerHp + 350);
            _estusCooldown = 1.6f;
        }

        // Ladder climbing state
        if (_onLadder)
        {
            if (cmd.MoveForward > 0.25f)
            {
                _playerPos = new Vec3(AsylumConstants.LadderBase.X, _playerPos.Y + 2.2f * dt, AsylumConstants.LadderBase.Z);
                if (_playerPos.Y >= 196.0f)
                {
                    _onLadder = false;
                    _playerPos = AsylumConstants.LadderTop;
                }
            }
            return;
        }

        // Falling off the boss balcony (Plunging Attack!)
        if (_leftGateEscaped && !_asylumDemonDefeated && _playerPos.Y > 201.5f && _playerPos.Z > -26.2f && _playerPos.Z < -15f && _playerPos.X is > -3f and < 9f)
        {
            _playerPos = new Vec3(_playerPos.X, _playerPos.Y - 11.5f * dt, _playerPos.Z + 2.0f * dt);
            if (cmd.TapLightAttack) _plungeArmed = true;
            if (_playerPos.Y <= 198.15f)
            {
                _playerPos = new Vec3(_playerPos.X, 198.15f, _playerPos.Z);
                _bossFightActive = true;
                if (_plungeArmed && !_plungeDone && _playerPos.PlanarDistanceTo(_demonPos) < 6.0f)
                {
                    _plungeDone = true;
                    var plungeDmg = _rightWeaponId == AsylumConstants.WeaponStraightSwordHilt ? 140 : (_isTwoHanding ? 390 : 320);
                    _demonHp = Math.Max(0, _demonHp - plungeDmg);
                    _bossHitsLanded++;
                    _demonIdleCooldown = 1.4f;
                }
            }
            return;
        }

        // Roll
        if (cmd.TapRoll && _rollCooldown <= 0f && _playerStamina >= 15f)
        {
            _playerStamina -= 22f;
            _rollIFrames = 0.40f; // 12 i-frames @ 30fps / 24 @ 60fps
            _rollCooldown = 0.55f;
        }

        // Movement (converted from camera-local to world space)
        var fwd = Math3D.ForwardFromYaw(_cameraYaw);
        var right = Math3D.RightFromYaw(_cameraYaw);
        var moveDir = new Vec3(
            fwd.X * cmd.MoveForward + right.X * cmd.MoveRight,
            0f,
            fwd.Z * cmd.MoveForward + right.Z * cmd.MoveRight);

        if (moveDir.PlanarLength > 0.1f && _estusCooldown < 0.8f)
        {
            var unit = moveDir.PlanarNormalized();
            _playerYaw = Math3D.YawFromDirection(unit.X, unit.Z);
            var speed = _rollIFrames > 0f ? 6.8f
                : (cmd.Sprint && _playerStamina > 5f ? 5.6f : (cmd.WalkSlow ? 1.8f : 3.7f));
            if (cmd.Sprint) _playerStamina = Math.Max(0f, _playerStamina - 18f * dt);

            var nextPos = new Vec3(_playerPos.X + unit.X * speed * dt, _playerPos.Y, _playerPos.Z + unit.Z * speed * dt);
            // Snap vertical Y smoothly to actual navmesh floor height under (x, z)
            if (!(_leftGateEscaped && AsylumConstants.IsInsideBossBalcony(_playerPos) && nextPos.Z > -26.5f)
                && !(_exitDoorsUnlocked && nextPos.Z < -93.0f))
            {
                if (TrySampleFloorHeight(nextPos, _playerPos.Y, out var floorY))
                    nextPos = new Vec3(nextPos.X, _playerPos.Y + (floorY - _playerPos.Y) * 0.55f, nextPos.Z);
            }
            _playerPos = nextPos;
        }

        // Player melee R1 / R2 attack
        if ((cmd.TapLightAttack || cmd.TapHeavyAttack) && _attackCooldown <= 0f && _playerStamina >= 18f)
        {
            var isHeavy = cmd.TapHeavyAttack && !cmd.TapLightAttack;
            _playerStamina -= isHeavy ? 28f : 20f;
            _attackCooldown = isHeavy ? 0.72f : 0.52f;
            var baseDmg = _rightWeaponId == AsylumConstants.WeaponStraightSwordHilt ? 22 : (_isTwoHanding ? 108 : 84);
            var dmg = isHeavy ? (int)(baseDmg * 1.45f) : baseDmg;

            if (_bossFightActive && !_asylumDemonDefeated && _playerPos.PlanarDistanceTo(_demonPos) <= 4.1f)
            {
                _demonHp = Math.Max(0, _demonHp - dmg);
                _bossHitsLanded++;
                if (_demonHp <= 0)
                {
                    _asylumDemonDefeated = true;
                    _bossFightActive = false;
                    _hasBigPilgrimKey = true;
                }
            }

            foreach (var h in _hollows)
            {
                if (h.Hp > 0 && _playerPos.PlanarDistanceTo(h.Pos) <= 2.8f && MathF.Abs(_playerPos.Y - h.Pos.Y) < 2.0f)
                {
                    h.Hp = Math.Max(0, h.Hp - dmg);
                }
            }
        }

        // Handle Interact actions against MSB landmarks
        if (cmd.TapInteract)
            ProcessInteractions();

        // Trigger regions & world events
        ProcessWorldTriggers(dt);

        // Update enemies (Asylum Demon & Hollows)
        UpdateAsylumDemon(dt);
        UpdateHollows(dt);
    }

    private bool TrySampleFloorHeight(Vec3 pos, float currentY, out float floorY)
    {
        var bestScore = float.MaxValue;
        floorY = currentY;
        var found = false;
        var tris = _navMesh.Triangles;
        for (var i = 0; i < tris.Length; i++)
        {
            var c = tris[i].Centroid;
            var dy = c.Y - currentY;
            // Allow stepping up <= 2.2m or descending stairs <= 4.8m without jumping to another story (~10m away)
            if (dy > 2.2f || dy < -4.8f) continue;
            var dx = c.X - pos.X;
            var dz = c.Z - pos.Z;
            var planarSq = dx * dx + dz * dz;
            if (planarSq > 16f) continue;
            var score = planarSq + MathF.Abs(dy) * 0.25f;
            if (score < bestScore)
            {
                bestScore = score;
                floorY = c.Y;
                found = true;
            }
        }
        return found;
    }

    private void ProcessInteractions()
    {
        bool Near(Vec3 target, float r = 2.5f) =>
            _playerPos.PlanarDistanceTo(target) <= r && MathF.Abs(_playerPos.Y - target.Y) < 2.5f;

        if (!_hasCellKey && Near(AsylumConstants.CellKeyCorpse))
            _hasCellKey = true;

        if (_hasCellKey && !_cellDoorUnlocked && Near(AsylumConstants.CellDoor, 2.6f))
            _cellDoorUnlocked = true;

        if (_cellDoorUnlocked && !_onLadder && _playerPos.Y < 194f && Near(AsylumConstants.LadderBase, 2.4f))
            _onLadder = true;

        if (!_courtyardBonfireLit && Near(AsylumConstants.CourtyardBonfire, 2.8f))
            _courtyardBonfireLit = true;

        if (_courtyardBonfireLit && !_doubleDoorsOpened && !_leftGateEscaped && Near(AsylumConstants.DoubleDoors, 2.8f))
        {
            _doubleDoorsOpened = true;
            _playerPos = new Vec3(3.19f, 198.10f, -6.5f);
        }

        if (_leftGateEscaped && !_secondBonfireLit && Near(AsylumConstants.SecondBonfire, 2.8f))
            _secondBonfireLit = true;

        if (_secondBonfireLit && !_hasShield && Near(AsylumConstants.ShieldPickup, 2.6f))
        {
            _hasShield = true;
            _leftWeaponId = 1450000;
        }

        if (_secondBonfireLit && !_hasRealWeapon && Near(AsylumConstants.WeaponPickup, 2.8f))
            _hasRealWeapon = true;

        if (_secondBonfireLit && !_hallwayFogTraversed && Near(AsylumConstants.HallwayFogGate, 2.6f))
        {
            _hallwayFogTraversed = true;
            _playerPos = new Vec3(5.0f, 201.78f, 19.63f);
        }

        if (_boulderWallSmashed && !_oscarGaveItems && Near(AsylumConstants.OscarPos, 3.0f))
        {
            _oscarTalkSteps++;
            if (_oscarTalkSteps >= 3)
            {
                _oscarGaveItems = true;
                _hasEstus = true;
                _estusCharges = 5;
                _hasF2EastKey = true;
            }
        }

        if (_hasF2EastKey && !_f2EastDoorUnlocked && Near(AsylumConstants.F2EastDoor, 2.8f))
            _f2EastDoorUnlocked = true;

        if (_f2EastDoorUnlocked && !_asylumDemonDefeated && Near(AsylumConstants.BossFogGate, 2.8f))
        {
            _playerPos = AsylumConstants.BossBalconyCenter;
            _cameraYaw = 0f;
            _demonPos = AsylumConstants.DemonInitialBelowBalcony;
            _demonYaw = 0f;
            _bossFightActive = true;
        }

        if (_asylumDemonDefeated && _hasBigPilgrimKey && !_exitDoorsUnlocked && Near(AsylumConstants.ExitDoors, 3.0f))
        {
            _exitDoorsUnlocked = true;
            _playerPos = new Vec3(3.19f, 198.08f, -36.0f);
        }
    }

    private void ProcessWorldTriggers(float dt)
    {
        // First encounter trigger inside boss hall
        if (!_leftGateEscaped && !_asylumDemonDefeated && AsylumConstants.IsInsideBossArenaFloor(_playerPos))
        {
            _demonFirstDrop = true;
            _demonFirstActive = true;
        }

        // Escape through Left Iron Gate (region 1812320)
        if (!_leftGateEscaped && _playerPos.X > 15.8f && MathF.Abs(_playerPos.Z - (-25.6f)) < 3.5f && _playerPos.Y is > 196f and < 201f)
        {
            _leftGateEscaped = true;
            _demonFirstActive = false;
            _doubleDoorsOpened = false;
        }

        // Boulder trap trigger region 1812120
        if (_hallwayFogTraversed && !_boulderWallSmashed && !_boulderTriggered)
        {
            if (_playerPos.PlanarDistanceTo(AsylumConstants.BoulderTrigger) < 3.0f && _playerPos.Y > 202.0f)
            {
                _boulderTriggered = true;
                _boulderTimer = 2.4f;
            }
        }
        if (_boulderTriggered && !_boulderWallSmashed)
        {
            _boulderTimer -= dt;
            if (_boulderTimer <= 0f)
            {
                // If player stayed in the boulder lane X in [-10.5, -6.0] during impact, take damage!
                if (_playerPos.X is > -10.5f and < -6.0f && _playerPos.Z is > 5f and < 17f)
                {
                    _playerHp = Math.Max(0, _playerHp - 220);
                    _playerHitsTaken++;
                }
                _boulderWallSmashed = true;
            }
        }

        // Giant Crow cliff cutscene trigger region 1812000
        if (_exitDoorsUnlocked && (AsylumConstants.IsInsideCrowTrigger(_playerPos) || _playerPos.PlanarDistanceTo(AsylumConstants.CrowCliffTrigger) < 3.2f))
        {
            _arrivedAtFirelink = true;
        }
    }

    private void UpdateAsylumDemon(float dt)
    {
        if (_asylumDemonDefeated || !(_bossFightActive && AsylumConstants.IsInsideBossArenaFloor(_playerPos)))
            return;

        if (_demonAnimId != 0 && _attacks.TryGetAsylumDemonAttack(_demonAnimId, out var atk))
        {
            _demonAnimTime += dt;

            // Jump height animation during butt slam (3008)
            if (atk.IsAoeOrJump && _demonAnimTime > 0.8f && _demonAnimTime < atk.FirstHitStart)
                _demonPos = new Vec3(_demonPos.X, 200.5f, _demonPos.Z);
            else
                _demonPos = new Vec3(_demonPos.X, 198.0f, _demonPos.Z);

            if (!_demonHitApplied && _demonAnimTime >= atk.FirstHitStart && _demonAnimTime <= atk.LastHitEnd)
            {
                _demonHitApplied = true;
                var dist = _playerPos.PlanarDistanceTo(_demonPos);
                var toP = (_playerPos - _demonPos).PlanarNormalized();
                var dFwd = Math3D.ForwardFromYaw(_demonYaw);
                var dotFront = dFwd.X * toP.X + dFwd.Z * toP.Z;
                var inHitbox = atk.IsAoeOrJump
                    ? dist < 6.2f
                    : (dist < 4.0f || (dotFront > -0.25f && dist < 6.4f));

                if (inHitbox)
                {
                    if (_rollIFrames > 0f)
                    {
                        _bossAttacksDodged++;
                    }
                    else
                    {
                        var hitDmg = atk.IsAoeOrJump ? 210 : 165;
                        _playerHp = Math.Max(0, _playerHp - hitDmg);
                        _playerHitsTaken++;
                        if (_playerHp <= 0)
                        {
                            _respawnTimer = 1.5f;
                            _deaths++;
                        }
                    }
                }
                else
                {
                    _bossAttacksDodged++;
                }
            }

            if (_demonAnimTime >= atk.Duration)
            {
                _demonAnimId = 0;
                _demonAnimTime = 0f;
                _demonIdleCooldown = 0.85f;
            }
            return;
        }

        // Chase & turn toward player
        var targetYaw = Math3D.YawBetween(_demonPos, _playerPos);
        var dYaw = Math3D.AngleDelta(_demonYaw, targetYaw);
        _demonYaw = Math3D.WrapAngle(_demonYaw + Math.Clamp(dYaw, -1.6f * dt, 1.6f * dt));

        var distToPlayer = _playerPos.PlanarDistanceTo(_demonPos);
        if (distToPlayer > 3.2f)
        {
            var dir = (_playerPos - _demonPos).PlanarNormalized();
            _demonPos = new Vec3(
                Math.Clamp(_demonPos.X + dir.X * 2.5f * dt, -6.5f, 12.5f),
                198.0f,
                Math.Clamp(_demonPos.Z + dir.Z * 2.5f * dt, -30.5f, -7.0f));
        }

        _demonIdleCooldown -= dt;
        if (_demonIdleCooldown <= 0f && distToPlayer < 6.5f)
        {
            _demonAnimId = BossAttackPool[_rng.Next(BossAttackPool.Length)];
            _demonAnimTime = 0f;
            _demonHitApplied = false;
        }
    }

    private void UpdateHollows(float dt)
    {
        foreach (var h in _hollows)
        {
            if (h.Hp <= 0) continue;
            if (MathF.Abs(h.Pos.Y - _playerPos.Y) > 2.0f) continue;
            var dist = _playerPos.PlanarDistanceTo(h.Pos);
            if (dist > 7.5f) continue;

            if (h.AnimId != 0 && _attacks.TryGetHollowAttack(h.AnimId, out var atk))
            {
                h.AnimTime += dt;
                if (!h.HitApplied && h.AnimTime >= atk.FirstHitStart && h.AnimTime <= atk.LastHitEnd)
                {
                    h.HitApplied = true;
                    if (dist < 2.6f && _rollIFrames <= 0f)
                    {
                        _playerHp = Math.Max(0, _playerHp - 55);
                        _playerHitsTaken++;
                        if (_playerHp <= 0)
                        {
                            _respawnTimer = 1.5f;
                            _deaths++;
                        }
                    }
                }
                if (h.AnimTime >= atk.Duration)
                {
                    h.AnimId = 0;
                    h.AnimTime = 0f;
                    h.Cooldown = 1.1f;
                }
                continue;
            }

            if (dist > 1.8f)
            {
                var dir = (_playerPos - h.Pos).PlanarNormalized();
                h.Pos = new Vec3(h.Pos.X + dir.X * 2.1f * dt, h.Pos.Y, h.Pos.Z + dir.Z * 2.1f * dt);
                h.Yaw = Math3D.YawFromDirection(dir.X, dir.Z);
            }
            else
            {
                h.Cooldown -= dt;
                if (h.Cooldown <= 0f)
                {
                    h.AnimId = 3000;
                    h.AnimTime = 0f;
                    h.HitApplied = false;
                }
            }
        }
    }
}
