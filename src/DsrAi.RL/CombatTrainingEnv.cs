using DsrAi.Core;

namespace DsrAi.RL;

public enum CombatScenario
{
    AsylumDemonBoss,
    CorridorHollowSingle,
    CorridorHollowPair,
}

public sealed record CombatStepOutcome(
    float Reward,
    bool Done,
    bool Victory,
    bool PlayerDied,
    bool PerfectDodge,
    bool CleanBlock,
    bool SafeEstusStarted = false,
    float EstusStartDist = 0f,
    bool DoubleChugUsed = false,
    bool HitlessVictory = false,
    int HitsTakenInEpisode = 0);

/// <summary>
/// High-fidelity Dark Souls Remastered combat environment stepping at 10 Hz tactical decisions
/// (6x 60 Hz physics sub-ticks per action) using the REAL extracted c2232.tae (Asylum Demon)
/// and c2500.tae (Hollows) hitbox windows, realistic DS1 stamina/i-frames/Estus lockouts,
/// and domain randomization for strong sim-to-real transfer.
/// </summary>
public sealed class CombatTrainingEnv
{
    private readonly AttackDatabase _attacks;
    private readonly Random _rng;

    private static readonly int[] DemonAttacks = [3000, 3001, 3002, 3003, 3004, 3005, 3006, 3007, 3008, 3010, 3011, 3012, 3013, 3014];
    private static readonly int[] HollowAttacks = [3000, 3001, 3002, 3003, 3004, 3005, 3006, 3007, 3008];

    private CombatScenario _scenario;
    private float _minX, _maxX, _minZ, _maxZ;
    private double _time;
    private int _stepCount;
    private const int MaxSteps = 600; // 60 seconds simulated max per fight

    // Player physics
    private Vec3 _pPos;
    private float _pYaw;
    private int _pHp, _pMaxHp;
    private float _pStam;
    private int _pMaxStam;
    private int _estus;
    private bool _hasShield;
    private bool _isTwoHanding;
    private int _weaponDmg;
    private float _rollIFrames;
    private float _actionLock;      // attack/roll/estus/hitstun recovery lock
    private float _swingHitTimer;   // realistic DS1 R1 startup windup (~0.24s)
    private bool _swingHitPending;
    private float _estusDrinkTimer; // heals partway through drink animation
    private bool _estusHealPending;
    private int _estusPendingChugs; // 1 for single chug, 2 for animation-cancelled back-to-back double-chug
    private bool _estusStartedSafe;
    private bool _isBlocking;
    private float _attackCooldown;
    private int _bossDodgesRewarded;
    private int _hitsTaken;

    private sealed class SimEnemy
    {
        public int EntityId;
        public bool IsBoss;
        public Vec3 Pos;
        public float Yaw;
        public int Hp;
        public int MaxHp;
        public int AnimId;
        public float AnimTime;
        public float SpeedScale = 1f; // domain randomization +-10%
        public bool HitResolved;
        public bool DodgeRewarded;
        public float MultiHitNextCheck;
        public float IdleCooldown;
        public float TurnRate;
        public float MoveSpeed;
        public float CounterVulnerableTimer;
        public int BlocksRewarded;
    }

    private readonly List<SimEnemy> _enemies = [];

    public CombatScenario CurrentScenario => _scenario;

    public CombatTrainingEnv(AttackDatabase attacks, int seed = 42)
    {
        _attacks = attacks;
        _rng = new Random(seed);
    }

    public void Reset(CombatScenario scenario, Span<float> obsOut)
    {
        _scenario = scenario;
        _time = 0;
        _stepCount = 0;
        _rollIFrames = 0;
        _actionLock = 0;
        _swingHitTimer = 0;
        _swingHitPending = false;
        _estusDrinkTimer = 0;
        _estusHealPending = false;
        _estusPendingChugs = 0;
        _estusStartedSafe = false;
        _isBlocking = false;
        _attackCooldown = 0;
        _bossDodgesRewarded = 0;
        _hitsTaken = 0;

        // Domain-randomized player stats matching ALL Undead Asylum starting classes (Club/Hand Axe ~48 dmg -> Longsword/Battle Axe ~82 dmg).
        // 55% of episodes start hurt (20%..52% HP) so the neural network masters spacing-to-heal & double-chug Estus!
        _pMaxHp = _rng.Next(520, 620);
        var startHurt = _rng.NextDouble() < 0.55;
        _pHp = startHurt
            ? _rng.Next((int)(_pMaxHp * 0.20f), (int)(_pMaxHp * 0.52f))
            : _rng.Next((int)(_pMaxHp * 0.65f), _pMaxHp + 1);
        _pMaxStam = _rng.Next(90, 106);
        _pStam = _pMaxStam;
        _estus = _rng.Next(2, 6);
        _hasShield = true;
        _isTwoHanding = scenario == CombatScenario.AsylumDemonBoss && _rng.NextDouble() < 0.35;
        _weaponDmg = _isTwoHanding ? _rng.Next(56, 86) : _rng.Next(46, 74);

        _enemies.Clear();

        if (scenario == CombatScenario.AsylumDemonBoss)
        {
            _minX = -7.0f; _maxX = 13.0f; _minZ = -31.0f; _maxZ = -6.5f;
            var dX = Lerp(-2f, 8f);
            var dZ = Lerp(-26f, -14f);
            var demonPos = new Vec3(dX, 198.0f, dZ);
            var angle = Lerp(-Math3D.Pi, Math3D.Pi);
            var dist = Lerp(2.5f, 10.5f);
            _pPos = ClampPos(demonPos + Math3D.ForwardFromYaw(angle) * dist, 198.0f);
            _pYaw = Math3D.YawBetween(_pPos, demonPos);

            // Randomize Demon HP from 1-hit finisher range (45..105), post-plunge (~460..600), and full HP (813)
            var rollHp = _rng.NextDouble();
            var demonHp = rollHp < 0.15 ? _rng.Next(45, 105) : (rollHp < 0.50 ? _rng.Next(460, 600) : 813);
            _enemies.Add(new SimEnemy
            {
                EntityId = AsylumConstants.AsylumDemonEntityId,
                IsBoss = true,
                Pos = demonPos,
                Yaw = Math3D.WrapAngle(angle + Lerp(-1.2f, 1.2f)),
                Hp = demonHp,
                MaxHp = 813,
                SpeedScale = Lerp(0.92f, 1.08f),
                IdleCooldown = Lerp(0.25f, 0.70f),
                TurnRate = 1.95f,
                MoveSpeed = 3.05f,
            });
        }
        else
        {
            // Narrow Undead Asylum F2 corridor
            _minX = -10.0f; _maxX = 4.0f; _minZ = -37.2f; _maxZ = -34.0f;
            _pPos = new Vec3(Lerp(-8.0f, -5.0f), 208.43f, Lerp(-36.4f, -34.8f));
            var startSwinging = _rng.NextDouble() < 0.75;
            var h1Pos = new Vec3(_pPos.X + (startSwinging ? Lerp(1.4f, 2.2f) : Lerp(2.0f, 3.4f)), 208.43f, Lerp(-36.4f, -34.8f));
            _pYaw = Math3D.YawBetween(_pPos, h1Pos);

            _enemies.Add(new SimEnemy
            {
                EntityId = AsylumConstants.HollowF2Corridor1EntityId,
                IsBoss = false,
                Pos = h1Pos,
                Yaw = Math3D.YawBetween(h1Pos, _pPos),
                Hp = _rng.Next(105, 150),
                MaxHp = 150,
                SpeedScale = Lerp(0.93f, 1.07f),
                AnimId = startSwinging ? HollowAttacks[_rng.Next(HollowAttacks.Length)] : 0,
                AnimTime = startSwinging ? Lerp(0.48f, 0.80f) : 0f,
                IdleCooldown = Lerp(0.05f, 0.25f),
                TurnRate = 3.8f,
                MoveSpeed = 3.2f,
            });

            if (scenario == CombatScenario.CorridorHollowPair)
            {
                var h2Pos = new Vec3(Math.Min(_maxX - 0.5f, h1Pos.X + Lerp(1.2f, 2.3f)), 208.43f, Lerp(-36.4f, -34.8f));
                _enemies.Add(new SimEnemy
                {
                    EntityId = AsylumConstants.HollowF2Corridor2EntityId,
                    IsBoss = false,
                    Pos = h2Pos,
                    Yaw = Math3D.YawBetween(h2Pos, _pPos),
                    Hp = _rng.Next(95, 135),
                    MaxHp = 135,
                    SpeedScale = Lerp(0.93f, 1.07f),
                    AnimId = _rng.NextDouble() < 0.5 ? HollowAttacks[_rng.Next(HollowAttacks.Length)] : 0,
                    AnimTime = Lerp(0.10f, 0.40f),
                    IdleCooldown = Lerp(0.15f, 0.50f),
                    TurnRate = 3.8f,
                    MoveSpeed = 3.1f,
                });
            }
        }

        FillObs(obsOut);
    }

    public CombatStepOutcome Step(CombatAction action, Span<float> nextObsOut)
    {
        _stepCount++;
        const int subSteps = 6;
        const float subDt = 1f / 60f; // 6 * 1/60s = 0.10s tactical decision step

        var primary = GetPrimaryTarget();
        if (primary is null)
        {
            FillObs(nextObsOut);
            return new CombatStepOutcome(0f, true, true, false, false, false);
        }

        var prevEnemyHpSum = _enemies.Sum(e => e.Hp);
        var prevPlayerHp = _pHp;
        var prevDistToPrimary = _pPos.PlanarDistanceTo(primary.Pos);
        var bossOneHitLeft = primary.IsBoss && primary.Hp > 0 && primary.Hp <= Math.Max(105, (int)(_weaponDmg * 1.35f));
        var reward = (primary.IsBoss && _pHp >= _pMaxHp * 0.52f) ? -0.006f : -0.004f; // slight time pressure to fight decisively
        if (bossOneHitLeft && action == CombatAction.RetreatAway)
            reward -= 0.25f; // Boss is 1 hit from death — go finish it instead of running away!
        var perfectDodge = false;
        var cleanBlock = false;
        var safeEstusStarted = false;
        var estusStartDist = 0f;
        var doubleChugUsed = false;
        var actionTriggeredThisStep = false;

        // Penalize invalid / wasteful actions cleanly so network learns stamina, spacing & Estus discipline
        if (action == CombatAction.DrinkEstus)
        {
            if (bossOneHitLeft)
                reward -= 1.25f; // Never waste time healing when the boss is 1 hit from death!
            if (_estus <= 0 || _pHp > _pMaxHp * 0.72f)
                reward -= 0.30f;
            else if (_actionLock <= 0f)
            {
                var distNow = _pPos.PlanarDistanceTo(primary.Pos);
                var bossInRecovery = false;
                if (primary.IsBoss && primary.AnimId != 0 && _attacks.TryGetAsylumDemonAttack(primary.AnimId, out var bossAtk))
                    bossInRecovery = primary.AnimTime > bossAtk.LastHitEnd + 0.05f && primary.AnimTime < bossAtk.Duration - 0.25f;

                var doubleChug = AsylumConstants.ShouldDoubleChugEstus(_pHp, _pMaxHp, _estus);
                var chugCount = doubleChug ? 2 : 1;
                _estus -= chugCount;
                _estusPendingChugs = chugCount;
                _estusDrinkTimer = 0.65f;
                _estusHealPending = true;
                // Back-to-back double-chug skips the flask pull-out & stow frames: 2.05s instead of 2 x 1.35s = 2.70s!
                _actionLock = doubleChug ? 2.05f : 1.35f;
                _isBlocking = false;
                actionTriggeredThisStep = true;
                estusStartDist = distNow;
                doubleChugUsed = doubleChug;

                // Against Asylum Demon: drinking close without creating distance triggers an aggressive boss punish!
                if (primary.IsBoss)
                {
                    var safeDist = distNow >= 6.4f || (bossInRecovery && distNow >= 4.4f);
                    _estusStartedSafe = safeDist;
                    safeEstusStarted = safeDist;
                    if (!safeDist)
                    {
                        reward -= 0.85f;
                        // Simulate DS1 boss punishing close-range Estus immediately!
                        if (primary.AnimId == 0)
                            primary.IdleCooldown = Math.Min(primary.IdleCooldown, 0.06f);
                    }
                    else
                    {
                        reward += 0.35f; // Rewarded for creating safe spacing before popping Estus!
                    }
                }
                else
                {
                    _estusStartedSafe = distNow >= 3.0f || primary.AnimId == 0;
                    safeEstusStarted = _estusStartedSafe;
                }
            }
        }
        else if (action == CombatAction.LightAttack)
        {
            var reach = primary.IsBoss ? 3.85f : 2.60f;
            var distNow = _pPos.PlanarDistanceTo(primary.Pos);
            if (_actionLock <= 0f && _attackCooldown <= 0f && _pStam >= 20f)
            {
                _pStam -= 22f;
                _actionLock = 0.54f;
                _attackCooldown = 0.62f;
                _swingHitTimer = 0.22f; // realistic DS1 Longsword R1 startup windup (can be staggered out of!)
                _swingHitPending = true;
                _isBlocking = false;
                _pYaw = Math3D.YawBetween(_pPos, primary.Pos); // Lock-on / body turn on swing!
                actionTriggeredThisStep = true;
                if (distNow > reach + 0.35f)
                    reward -= 0.06f; // swung out of reach
                // Hitless discipline: discourage greedy LightAttack directly into an imminent boss swing
                // (unless the boss is literally 1 hit from death and our faster R1 can finish the fight!).
                if (primary.IsBoss && !bossOneHitLeft && primary.AnimId != 0 && distNow < 6.8f
                    && _attacks.TryGetAsylumDemonAttack(primary.AnimId, out var bossSwing)
                    && (bossSwing.FirstHitStart - primary.AnimTime) is >= -0.05f and <= 0.65f)
                {
                    reward -= 0.45f;
                }
                else if (bossOneHitLeft && distNow <= reach)
                {
                    reward += 0.45f; // Reward decisively finishing a 1-hit boss!
                }
            }
        }
        else if (action is CombatAction.RollForwardRight or CombatAction.RollForwardLeft or CombatAction.RollAway)
        {
            if (_actionLock <= 0f && _pStam >= 16f)
            {
                _pStam -= 22f;
                _rollIFrames = 0.433f; // Exact DS1 <25% Fast Roll: 13 i-frames @ 30fps
                _actionLock = 0.50f;
                _isBlocking = false;
                actionTriggeredThisStep = true;
                // Against normal non-boss Hollows in narrow hallways, prefer 100%-physical shield block over wasting stamina rolling!
                if (!primary.IsBoss && _hasShield && !_isTwoHanding)
                    reward -= 0.14f;

                // Pick roll direction vector
                var toE = (primary.Pos - _pPos).PlanarNormalized();
                var right = new Vec3(toE.Z, 0f, -toE.X); // perpendicular in DS1 LH plane: Right(yaw) = (cos, -sin)
                var rollDir = action switch
                {
                    CombatAction.RollForwardRight => (toE * 0.72f + right * 0.70f).PlanarNormalized(),
                    CombatAction.RollForwardLeft => (toE * 0.72f - right * 0.70f).PlanarNormalized(),
                    _ => new Vec3(-toE.X, 0f, -toE.Z),
                };
                _pYaw = Math3D.YawFromDirection(rollDir.X, rollDir.Z);
            }
        }

        // Run 6 sub-ticks of 60 Hz physics
        for (var s = 0; s < subSteps; s++)
        {
            _time += subDt;
            _rollIFrames = Math.Max(0f, _rollIFrames - subDt);
            _actionLock = Math.Max(0f, _actionLock - subDt);
            _attackCooldown = Math.Max(0f, _attackCooldown - subDt);

            // Pending R1 sword hitbox connects after realistic DS1 startup windup (unless player was staggered!)
            if (_swingHitPending)
            {
                _swingHitTimer -= subDt;
                if (_swingHitTimer <= 0f)
                {
                    _swingHitPending = false;
                    var hitAny = false;
                    foreach (var e in _enemies)
                    {
                        if (e.Hp <= 0) continue;
                        var eReach = e.IsBoss ? 3.85f : 2.65f;
                        if (_pPos.PlanarDistanceTo(e.Pos) <= eReach)
                        {
                            // Counter-hit bonus against a Hollow that just bounced off our shield!
                            var isCounter = !e.IsBoss && e.CounterVulnerableTimer > 0f;
                            var dmg = isCounter ? (int)(_weaponDmg * 1.45f) : _weaponDmg;
                            var dealt = Math.Min(e.Hp, dmg);
                            e.Hp -= dealt;
                            if (isCounter)
                            {
                                e.CounterVulnerableTimer = 0f;
                                reward += 0.90f; // Reward immediately punishing a shield-bounced Hollow!
                            }
                            hitAny = true;
                            if (e.IsBoss) break;
                        }
                    }
                    if (!hitAny) reward -= 0.05f;
                }
            }

            // Pending Estus heal resolves partway through animation (supports chained back-to-back double-chug!)
            if (_estusHealPending)
            {
                _estusDrinkTimer -= subDt;
                if (_estusDrinkTimer <= 0f)
                {
                    var hpBefore = _pHp;
                    _pHp = Math.Min(_pMaxHp, _pHp + AsylumConstants.EstusHealAmount);
                    _estusPendingChugs--;

                    if (_estusPendingChugs > 0)
                    {
                        // Chained 2nd sip fires 0.70s later without flask pull-out frames!
                        _estusDrinkTimer = 0.70f;
                        if (_estusStartedSafe && hpBefore < _pMaxHp * 0.55f)
                            reward += 1.25f;
                    }
                    else
                    {
                        _estusHealPending = false;
                        if (_estusStartedSafe)
                        {
                            if (hpBefore < _pMaxHp * 0.55f)
                                reward += 1.85f;
                            else if (hpBefore < _pMaxHp * 0.85f)
                                reward += 0.95f;
                        }
                        else if (hpBefore < _pMaxHp * 0.52f)
                        {
                            reward += 0.40f;
                        }
                    }
                }
            }

            // Movement & Blocking when not locked in attack/estus
            if (_rollIFrames > 0f)
            {
                var dir = Math3D.ForwardFromYaw(_pYaw);
                _pPos = ClampPos(_pPos + dir * (6.6f * subDt), _pPos.Y);
            }
            else if (_actionLock <= 0f)
            {
                _isBlocking = action == CombatAction.GuardStrafe && _hasShield && !_isTwoHanding && _pStam > 12f;
                var toE = (primary.Pos - _pPos).PlanarNormalized();
                var yawToE = Math3D.YawBetween(_pPos, primary.Pos);
                var right = Math3D.RightFromYaw(yawToE);
                var dist = _pPos.PlanarDistanceTo(primary.Pos);

                Vec3 moveDir = Vec3.Zero;
                var sprint = false;
                switch (action)
                {
                    case CombatAction.ApproachTarget:
                        if (dist > 1.7f) moveDir = toE;
                        sprint = dist > 4.2f && _pStam > 30f;
                        break;
                    case CombatAction.CircleRight:
                        moveDir = (right * 0.85f + (dist > 3.2f ? toE * 0.55f : (dist < 2.1f ? toE * -0.4f : Vec3.Zero))).PlanarNormalized();
                        sprint = dist > 4.5f && _pStam > 35f;
                        break;
                    case CombatAction.CircleLeft:
                        moveDir = (right * -0.85f + (dist > 3.2f ? toE * 0.55f : (dist < 2.1f ? toE * -0.4f : Vec3.Zero))).PlanarNormalized();
                        sprint = dist > 4.5f && _pStam > 35f;
                        break;
                    case CombatAction.RetreatAway:
                        moveDir = new Vec3(-toE.X, 0f, -toE.Z);
                        // If near a wall, run toward the farthest open arena corner (or center in narrow corridor)
                        var testNext = _pPos + moveDir * 1.4f;
                        if (testNext.X <= _minX + 0.5f || testNext.X >= _maxX - 0.5f || testNext.Z <= _minZ + 0.5f || testNext.Z >= _maxZ - 0.5f)
                        {
                            var escapeGoal = primary.IsBoss
                                ? PickFarthestCorner(primary.Pos, _pPos.Y)
                                : new Vec3((_minX + _maxX) * 0.5f, _pPos.Y, (_minZ + _maxZ) * 0.5f);
                            moveDir = (escapeGoal - _pPos).PlanarNormalized();
                        }
                        sprint = _pStam > 18f;
                        break;
                    case CombatAction.GuardStrafe:
                        // Against non-boss Hollows, stand square facing the enemy with shield raised to bounce their attack!
                        moveDir = primary.IsBoss
                            ? (right * 0.65f + (dist > 2.8f ? toE * 0.4f : Vec3.Zero)).PlanarNormalized()
                            : (dist > 2.4f ? toE : (dist < 1.3f ? new Vec3(-toE.X, 0f, -toE.Z) * 0.4f : Vec3.Zero));
                        break;
                }

                if (moveDir.PlanarLength > 0.1f)
                {
                    var speed = _isBlocking ? 2.4f : (sprint ? 5.6f : 3.8f);
                    _pPos = ClampPos(_pPos + moveDir * (speed * subDt), _pPos.Y);
                    _pYaw = _isBlocking ? yawToE : Math3D.YawFromDirection(moveDir.X, moveDir.Z);
                    if (sprint) _pStam = Math.Max(0f, _pStam - 18f * subDt);
                }
                else
                {
                    _pYaw = yawToE;
                }
            }
            else if (!actionTriggeredThisStep)
            {
                _isBlocking = false;
            }

            // Stamina regen
            var regenRate = _isBlocking ? 10f : 39f;
            if (_actionLock <= 0f)
                _pStam = Math.Min(_pMaxStam, _pStam + regenRate * subDt);

            // Step enemies
            foreach (var e in _enemies)
            {
                if (e.Hp <= 0) continue;
                StepEnemy(e, subDt, ref perfectDodge, ref cleanBlock, ref reward);
            }

            if (_pHp <= 0) break;
        }

        // Dense damage/survival reward shaping
        var curEnemyHpSum = _enemies.Sum(e => e.Hp);
        var enemyMaxHpSum = Math.Max(1, _enemies.Sum(e => e.MaxHp));
        var dmgDealtRatio = (float)(prevEnemyHpSum - curEnemyHpSum) / enemyMaxHpSum;
        var dmgTakenRatio = (float)Math.Max(0, prevPlayerHp - _pHp) / _pMaxHp;

        reward += dmgDealtRatio * (primary.IsBoss ? 4.2f : 2.5f);
        reward -= dmgTakenRatio * 7.5f;

        // Against non-boss Hollows: lightly nudge shield-raising on the 1st incoming swing before deflecting & counter-killing!
        if (!primary.IsBoss && action == CombatAction.GuardStrafe && _hasShield && !_isTwoHanding && _pStam >= 14f)
        {
            var incomingHollowSwing = _enemies.Any(e =>
                e.Hp > 0 && !e.IsBoss && e.AnimId != 0 && e.BlocksRewarded == 0
                && _pPos.PlanarDistanceTo(e.Pos) <= 3.3f
                && _attacks.TryGetHollowAttack(e.AnimId, out var ha)
                && (ha.FirstHitStart - e.AnimTime) is >= -0.05f and <= 0.60f);
            if (incomingHollowSwing)
                reward += 0.28f;
        }

        // Low-HP boss spacing shaping: reward creating safe distance (>= 6.5m) before drinking Estus
        // (skipped when boss is 1 hit from death — greedily finish the kill instead!)
        if (_scenario == CombatScenario.AsylumDemonBoss && primary.Hp > 0 && _pHp > 0)
        {
            var newDist = _pPos.PlanarDistanceTo(primary.Pos);
            if (!bossOneHitLeft && _pHp < _pMaxHp * 0.52f && _estus > 0 && !_estusHealPending)
            {
                if (prevDistToPrimary < 7.5f && newDist > prevDistToPrimary)
                    reward += Math.Min(0.18f, (newDist - prevDistToPrimary) * 0.22f);
                reward -= 0.025f;
            }
            else
            {
                // When healthy, encourage circling behind Asylum Demon (teaches the DS1 rear-arc habit)
                var eFwd = Math3D.ForwardFromYaw(primary.Yaw);
                var toP = (_pPos - primary.Pos).PlanarNormalized();
                var dot = eFwd.X * toP.X + eFwd.Z * toP.Z;
                if (dot < -0.35f && newDist is >= 1.8f and <= 4.2f && primary.Pos.Y < 199.0f)
                    reward += 0.008f;
            }
        }
        else if (_pHp > 0 && _pHp < _pMaxHp * 0.42f && _estus > 0 && !_estusHealPending)
        {
            reward -= 0.025f;
        }

        // When boss winds up a lingering AoE/butt-slam (3005/3006/3008), reward spacing radially OUT (> 6.8m)!
        if (_scenario == CombatScenario.AsylumDemonBoss && primary.Hp > 0 && _pHp > 0 && primary.AnimId != 0
            && _attacks.TryGetAsylumDemonAttack(primary.AnimId, out var curBossAtk)
            && (curBossAtk.IsAoeOrJump || (curBossAtk.LastHitEnd - curBossAtk.FirstHitStart) >= 0.34f || primary.AnimId is 3005 or 3006 or 3008)
            && primary.AnimTime < curBossAtk.LastHitEnd)
        {
            var curD = _pPos.PlanarDistanceTo(primary.Pos);
            if (prevDistToPrimary < 7.2f && curD > prevDistToPrimary)
                reward += Math.Min(0.18f, (curD - prevDistToPrimary) * 0.20f);
        }

        var allDead = curEnemyHpSum <= 0;
        var playerDead = _pHp <= 0;
        var timeout = _stepCount >= MaxSteps;
        var done = allDead || playerDead || timeout;

        var hitlessWin = allDead && _hitsTaken == 0;
        if (allDead)
            reward += 4.0f + (1f - (float)_stepCount / MaxSteps) * 1.2f + (hitlessWin ? 7.5f : 0f);
        else if (playerDead)
            reward -= 4.5f;
        else if (timeout)
            reward -= 1.5f;

        FillObs(nextObsOut);
        return new CombatStepOutcome(reward, done, allDead, playerDead, perfectDodge, cleanBlock, safeEstusStarted, estusStartDist, doubleChugUsed, hitlessWin, _hitsTaken);
    }

    private void StepEnemy(SimEnemy e, float dt, ref bool perfectDodge, ref bool cleanBlock, ref float reward)
    {
        if (e.CounterVulnerableTimer > 0f)
            e.CounterVulnerableTimer = Math.Max(0f, e.CounterVulnerableTimer - dt);

        if (e.AnimId != 0)
        {
            var hasAtk = e.IsBoss
                ? _attacks.TryGetAsylumDemonAttack(e.AnimId, out var atk)
                : _attacks.TryGetHollowAttack(e.AnimId, out atk);

            if (hasAtk)
            {
                e.AnimTime += dt * e.SpeedScale;

                // Butt-slam jump height for Asylum Demon (matches live DSR Y>199.2 telemetry!)
                if (e.IsBoss && atk.IsAoeOrJump && e.AnimTime > 0.7f && e.AnimTime < atk.FirstHitStart)
                    e.Pos = new Vec3(e.Pos.X, 200.6f, e.Pos.Z);
                else if (e.IsBoss)
                    e.Pos = new Vec3(e.Pos.X, 198.0f, e.Pos.Z);

                // Track slightly during early windup
                if (e.AnimTime < atk.FirstHitStart * 0.55f)
                {
                    var dYaw = Math3D.AngleDelta(e.Yaw, Math3D.YawBetween(e.Pos, _pPos));
                    e.Yaw = Math3D.WrapAngle(e.Yaw + Math.Clamp(dYaw, -e.TurnRate * 0.45f * dt, e.TurnRate * 0.45f * dt));
                }

                // Authentic DS1 lingering hitbox physics:
                //   - For lingering boss slams (3005=0.40s, 3006=0.367s, 3008=0.40s), the hitbox stays ACTIVE
                //     across the entire [FirstHitStart..LastHitEnd] window — rolling early into it STILL hits
                //     when i-frames expire! Only set HitResolved once damage connects (or non-lingering resolves).
                var isLingering = e.IsBoss && (atk.IsAoeOrJump || (atk.LastHitEnd - atk.FirstHitStart) >= 0.34f || e.AnimId is 3005 or 3006 or 3008);
                var shouldCheckHit = atk.IsMultiHit
                    ? (e.AnimTime >= atk.FirstHitStart && e.AnimTime <= atk.LastHitEnd && e.AnimTime >= e.MultiHitNextCheck)
                    : (!e.HitResolved && e.AnimTime >= atk.FirstHitStart && e.AnimTime <= atk.LastHitEnd);

                if (shouldCheckHit)
                {
                    if (!isLingering) e.HitResolved = true;
                    if (atk.IsMultiHit) e.MultiHitNextCheck = e.AnimTime + 0.30f;

                    var dist = _pPos.PlanarDistanceTo(e.Pos);
                    var toP = (_pPos - e.Pos).PlanarNormalized();
                    var eFwd = Math3D.ForwardFromYaw(e.Yaw);
                    var dotFront = eFwd.X * toP.X + eFwd.Z * toP.Z;

                    var inHitbox = e.IsBoss
                        ? (isLingering ? dist < (atk.IsAoeOrJump ? 7.0f : 6.4f) : (dist < 4.3f || (dotFront > -0.35f && dist < 6.8f)))
                        : (dist < 2.75f && dotFront > -0.25f);

                    if (inHitbox)
                    {
                        if (_rollIFrames > 0f && (!atk.IsAoeOrJump || dist > 3.5f))
                        {
                            if (!e.DodgeRewarded)
                            {
                                e.DodgeRewarded = true;
                                perfectDodge = true;
                                // Against Boss: i-frame rolling is king (capped at 14 rewarded dodges/fight to prevent farming)
                                if (e.IsBoss)
                                {
                                    if (_bossDodgesRewarded < 14)
                                    {
                                        _bossDodgesRewarded++;
                                        reward += 1.15f;
                                    }
                                }
                                else
                                {
                                    reward += atk.IsMultiHit ? 0.60f : 0.0f;
                                }
                            }
                        }
                        else if (_isBlocking && !isLingering && _pStam >= (e.IsBoss ? 48f : (atk.IsMultiHit ? 30f : 14f)))
                        {
                            e.HitResolved = true;
                            if (!e.IsBoss)
                            {
                                if (atk.IsMultiHit)
                                {
                                    // Hollow 3008 6-hit flurry drains heavy stamina without bouncing — prefer rolling/spacing!
                                    _pStam = Math.Max(0f, _pStam - 32f);
                                    cleanBlock = true;
                                }
                                else
                                {
                                    // Authentic DS1 Hollow Shield-Deflect Bounce!
                                    // Diminishing returns prevent stalling/farming blocks instead of killing the Hollow.
                                    _pStam = Math.Max(0f, _pStam - 16f);
                                    cleanBlock = true;
                                    e.BlocksRewarded++;
                                    reward += e.BlocksRewarded == 1 ? 2.10f : 0.15f;
                                    e.AnimId = 0;
                                    e.AnimTime = 0f;
                                    e.IdleCooldown = 1.15f;
                                    e.CounterVulnerableTimer = 1.15f;
                                }
                            }
                            else
                            {
                                // Boss great-hammer hits crush/guard-break shields — i-frame roll instead!
                                _pStam = Math.Max(0f, _pStam - 80f);
                                _actionLock = Math.Max(_actionLock, 0.45f);
                                reward -= 0.50f;
                            }
                        }
                        else
                        {
                            e.HitResolved = true;
                            var baseDmg = e.IsBoss
                                ? (isLingering ? 310 : 235)
                                : (atk.IsMultiHit ? 75 : 125);
                            _pHp = Math.Max(0, _pHp - baseDmg);
                            _hitsTaken++;
                            // Heavy hitless penalty: taking even 1 hit is strongly discouraged!
                            reward -= e.IsBoss ? 3.5f : 2.5f;
                            // Authentic DS1 hitstun / stagger: cancels greedy swings & unsafe Estus!
                            _swingHitPending = false;
                            _estusHealPending = false;
                            _estusPendingChugs = 0;
                            _actionLock = Math.Max(_actionLock, e.IsBoss ? 0.85f : 0.55f);
                        }
                    }
                    else if (e.IsBoss && isLingering && !e.DodgeRewarded && dist >= 6.8f)
                    {
                        // Successfully spaced out of lingering Butt Slam / AoE!
                        e.DodgeRewarded = true;
                        reward += 0.65f;
                    }
                }

                if (e.AnimTime >= atk.Duration)
                {
                    e.AnimId = 0;
                    e.AnimTime = 0f;
                    e.HitResolved = false;
                    e.DodgeRewarded = false;
                    e.IdleCooldown = e.IsBoss ? Lerp(0.28f, 0.72f) : Lerp(0.25f, 0.65f);
                }
                return;
            }
        }

        // Idle / Chase / Start attack
        var targetYaw = Math3D.YawBetween(e.Pos, _pPos);
        var delta = Math3D.AngleDelta(e.Yaw, targetYaw);
        e.Yaw = Math3D.WrapAngle(e.Yaw + Math.Clamp(delta, -e.TurnRate * dt, e.TurnRate * dt));

        var distToP = _pPos.PlanarDistanceTo(e.Pos);
        var attackRange = e.IsBoss ? 6.2f : 2.35f;
        var stopDist = e.IsBoss ? 3.0f : 1.55f;

        if (distToP > stopDist)
        {
            var dir = (_pPos - e.Pos).PlanarNormalized();
            e.Pos = ClampPos(e.Pos + dir * (e.MoveSpeed * dt), e.Pos.Y);
        }

        e.IdleCooldown -= dt;
        if (e.IdleCooldown <= 0f && distToP <= attackRange)
        {
            var pool = e.IsBoss ? DemonAttacks : HollowAttacks;
            e.AnimId = pool[_rng.Next(pool.Length)];
            e.AnimTime = 0f;
            e.HitResolved = false;
            e.DodgeRewarded = false;
            e.MultiHitNextCheck = 0f;
        }
    }

    private SimEnemy? GetPrimaryTarget()
    {
        SimEnemy? best = null;
        var bestD = float.MaxValue;
        foreach (var e in _enemies)
        {
            if (e.Hp <= 0) continue;
            var d = _pPos.PlanarDistanceTo(e.Pos);
            if (d < bestD)
            {
                bestD = d;
                best = e;
            }
        }
        return best;
    }

    private void FillObs(Span<float> obs)
    {
        var target = GetPrimaryTarget();
        if (target is null)
        {
            obs.Clear();
            return;
        }

        var enemyStates = new List<EnemyState>(_enemies.Count);
        EnemyState primaryState = default!;
        ulong addr = 0x500000;
        var extraNearby = 0;

        foreach (var e in _enemies)
        {
            addr += 0x100;
            if (e.Hp <= 0) continue;
            var es = new EnemyState(addr, e.EntityId, e.IsBoss ? 2232 : 2500, e.Pos, e.Yaw, e.Hp, e.MaxHp, e.AnimId, e.AnimTime);
            enemyStates.Add(es);
            if (ReferenceEquals(e, target)) primaryState = es;
            else if (_pPos.PlanarDistanceTo(e.Pos) < 5.0f) extraNearby++;
        }

        var snap = new GameSnapshot(
            _time,
            ConnectionStatus.InGame,
            "RL-Env",
            new PlayerState(_pPos, _pYaw, _pHp, _pMaxHp, (int)_pStam, _pMaxStam, 0, 201000, _hasShield ? 1450000 : 900000, _isTwoHanding, _pHp <= 0),
            new CameraState(_pPos, Math3D.ForwardFromYaw(_pYaw), _pYaw, true),
            enemyStates,
            new AsylumFlags(true, true, true, false, false, false, true, true, true, true, true, true, false, false, target.IsBoss, false, false, false, false),
            new InventorySummary(true, true, _estus, true, false, true, _hasShield, 201000),
            false);

        // Exact wall clearances inside training box
        var toE = (target.Pos - _pPos).PlanarNormalized();
        if (toE.PlanarLength < 0.05f) toE = new Vec3(0f, 0f, 1f);
        var away = new Vec3(-toE.X, 0f, -toE.Z);
        float BoxClear(Vec3 dir)
        {
            var d = 10f;
            if (dir.X > 0.05f) d = Math.Min(d, (_maxX - _pPos.X) / dir.X);
            else if (dir.X < -0.05f) d = Math.Min(d, (_pPos.X - _minX) / -dir.X);
            if (dir.Z > 0.05f) d = Math.Min(d, (_maxZ - _pPos.Z) / dir.Z);
            else if (dir.Z < -0.05f) d = Math.Min(d, (_pPos.Z - _minZ) / -dir.Z);
            return Math.Clamp(d / 6f, 0f, 1f);
        }

        CombatFeatureExtractor.Extract(
            snap,
            primaryState,
            _attacks,
            Math.Clamp(_actionLock / 1.25f, 0f, 1f),
            BoxClear(away),
            BoxClear(toE),
            extraNearby,
            obs);
    }

    private Vec3 ClampPos(Vec3 p, float y) =>
        new(Math.Clamp(p.X, _minX, _maxX), y, Math.Clamp(p.Z, _minZ, _maxZ));

    private Vec3 PickFarthestCorner(Vec3 bossPos, float y)
    {
        ReadOnlySpan<Vec3> corners =
        [
            new(_minX + 1.5f, y, _minZ + 2.0f),
            new(_maxX - 1.5f, y, _minZ + 2.0f),
            new(_minX + 1.5f, y, _maxZ - 2.0f),
            new(_maxX - 1.5f, y, _maxZ - 2.0f),
        ];
        var best = corners[0];
        var bestD = -1f;
        foreach (var c in corners)
        {
            var d = c.PlanarDistanceTo(bossPos);
            if (d > bestD)
            {
                bestD = d;
                best = c;
            }
        }
        return best;
    }

    private float Lerp(float min, float max) => min + (float)_rng.NextDouble() * (max - min);
}
