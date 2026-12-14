using DsrAi.Core;
using DsrAi.Input;

namespace DsrAi.Brain;

/// <summary>
/// Specialized boss-fight AI for the Asylum Demon (c2232 / entity 1810800):
///   1. Balcony Plunging Attack (~45% boss HP off the top!)
///   2. Frame-accurate i-frame dodging driven by exact c2232.tae hitbox windows
///   3. Geometry-based butt-slam jump detection (Y > 199.2m) & rear-arc ("hug the butt") positioning
///   4. Safe Estus Flask healing & stamina-disciplined R1 punish windows
/// </summary>
public sealed class AsylumDemonBossAI
{
    private readonly AttackDatabase _attacks;
    private readonly CameraSteerer _steerer;

    // Arena safe floor rectangle (stays clear of pillars and walls)
    private const float ArenaMinX = -7.0f;
    private const float ArenaMaxX = 13.0f;
    private const float ArenaMinZ = -31.0f;
    private const float ArenaMaxZ = -6.5f;

    private double _enteredArenaTime = -99;
    private bool _plungeAttackPressed;
    private bool _jumpPlungeNeutralStarted;
    private double _jumpPlungeNeutralStartTime = -99;
    private bool _jumpPlungeLaunched;
    private double _jumpPlungeLaunchedTime = -99;
    private double _twoHandWaitStart = -99;
    private double _twoHandVerifiedTime = -99;
    private double _lastAttackTime = -99;
    private double _lastRollTime = -99;
    private double _lastEstusTime = -99;
    private double _lastTwoHandTime = -99;
    private int _lastDodgedAnimId = -1;
    private double _lastDodgedAttackStart = -99;
    private int _comboCount;

    public AsylumDemonBossAI(AttackDatabase attacks, CameraSteerer steerer)
    {
        _attacks = attacks;
        _steerer = steerer;
    }

    public void Reset()
    {
        _enteredArenaTime = -99;
        _plungeAttackPressed = false;
        _jumpPlungeNeutralStarted = false;
        _jumpPlungeNeutralStartTime = -99;
        _jumpPlungeLaunched = false;
        _jumpPlungeLaunchedTime = -99;
        _twoHandWaitStart = -99;
        _twoHandVerifiedTime = -99;
        _lastAttackTime = -99;
        _lastRollTime = -99;
        _lastEstusTime = -99;
        _lastTwoHandTime = -99;
        _lastDodgedAnimId = -1;
        _comboCount = 0;
    }

    /// <summary>
    /// Executes the Undead Asylum balcony 2H Jump-Plunge double-proc tech:
    ///   1. Wait for fog-gate traversal settle on balcony floor (Z >= -32.85, AnimId == 0)
    ///   2. Two-hand weapon (F) and verify IsTwoHanding == true for 1.5x STR scaling
    ///   3. Align toward Asylum Demon at the balcony lip (Z ≈ -32.25, Y >= 209.85)
    ///   4. Release W cleanly for 0.12s, then fire simultaneous Forward + HeavyAttack (W + Shift + LMB)
    ///      to trigger BOTH the jumping attack AND plunging attack damage procs!
    ///   5. Fallback mid-air R1 plunge if falling without a jump-attack animation.
    /// </summary>
    public ControlCommand TickPlungingAttack(GameSnapshot snap, float dtSeconds, out string subState)
    {
        var pos = snap.Player.Position;
        var now = snap.TimestampSeconds;

        // If already falling off the balcony (Y < 208.15), let an active Jump-Plunge connect —
        // OR if AnimId is 0 or 1550 (DS1's free-fall animation, meaning Jump Attack didn't trigger),
        // fire fallback 2H R1 plunge immediately so we NEVER take fall damage!
        if (pos.Y < 208.15f)
        {
            if (!_plungeAttackPressed)
            {
                _enteredArenaTime = now;
                var isFreeFalling = snap.Player.AnimId is 0 or 1550 or 1551 or 1552;
                if (_jumpPlungeLaunched && !isFreeFalling)
                {
                    _plungeAttackPressed = true;
                    subState = $"Plunge:JumpPlungeFalling(a={snap.Player.AnimId})";
                    return new ControlCommand { MoveForward = 0.6f };
                }
                _plungeAttackPressed = true;
                subState = "Plunge:StrikeMidAir";
                return new ControlCommand { MoveForward = 1f, TapLightAttack = true };
            }
            subState = _jumpPlungeLaunched ? "Plunge:JumpPlungeFalling" : "Plunge:Falling";
            return new ControlCommand { MoveForward = 0.5f };
        }

        _plungeAttackPressed = false;

        // 1. Wait until fog-gate traversal animation finishes cleanly on the balcony floor before sending 2H/Estus!
        if (pos.Z < -32.85f)
        {
            subState = "Plunge:StepOntoBalcony";
            return _steerer.SteerToward(snap, new Vec3(3.0f, pos.Y, -32.50f), dtSeconds, sprint: false, enableAntiStuck: false);
        }

        // 2. If we entered the boss balcony critically hurt (< 65% HP), top up with Estus safely BEFORE plunging
        if (snap.Player.HpRatio < 0.65f && snap.Inventory.EstusCharges > 0 && pos.Z < -29.0f && snap.Player.AnimId == 0 && now - _lastEstusTime > 2.6)
        {
            _lastEstusTime = now;
            subState = "Plunge:BalconyEstusTopUp";
            return new ControlCommand { TapUseItem = true };
        }
        if (snap.Player.AnimId is >= 7585 and <= 7587 && pos.Z < -28.0f)
        {
            subState = "Plunge:BalconyHealing";
            return ControlCommand.Idle;
        }

        // 3. Two-hand weapon on balcony and WAIT for live IsTwoHanding == true verification + 0.35s grip settle!
        if (!snap.Player.IsTwoHanding && snap.Inventory.HasRealWeapon && pos.Z < -27.5f)
        {
            if (_twoHandWaitStart < 0) _twoHandWaitStart = now;
            if (now - _twoHandWaitStart < 2.6)
            {
                if (now - _lastTwoHandTime > 0.55)
                {
                    _lastTwoHandTime = now;
                    subState = "Plunge:TwoHandWeapon";
                    return new ControlCommand { TapTwoHand = true };
                }
                subState = "Plunge:WaitTwoHand";
                return ControlCommand.Idle;
            }
        }
        else if (snap.Player.IsTwoHanding && _twoHandVerifiedTime < 0 && pos.Z < -27.5f)
        {
            _twoHandVerifiedTime = now;
        }

        // Wait 0.35s after IsTwoHanding flips true so DS1 finishes the 2H grip animation before firing JumpAttack2H!
        if (_twoHandVerifiedTime > 0 && now - _twoHandVerifiedTime < 0.35 && pos.Y >= 209.85f && pos.Z < -32.0f)
        {
            subState = "Plunge:TwoHandSettle";
            return ControlCommand.Idle;
        }

        // 4. Aim directly over the Demon's spawn point below balcony
        var demon = snap.FindAsylumDemon();
        var aimPos = demon is not null
            ? new Vec3(Math.Clamp(demon.Position.X, 1.5f, 4.8f), pos.Y, -24.5f)
            : AsylumConstants.BossBalconyDropEdge;

        var desiredYaw = Math3D.YawBetween(pos, aimPos);
        var yawErr = MathF.Abs(Math3D.AngleDelta(_steerer.EffectiveCameraYaw, desiredYaw));
        if (yawErr > 0.25f && pos.Z < -31.95f)
        {
            subState = "Plunge:AlignOnBalcony";
            return _steerer.FacePoint(snap, aimPos, dtSeconds);
        }

        // 5. DS1 Double-Proc 2H Jump-Plunge from solid balcony floor (Y >= 210.05, Z in [-32.52..-32.05]):
        //    Must prime & fire BEFORE stepping off the lip at Z=-31.85 so W+Shift+LMB starts the Jump Attack on solid ground!
        //    Pause W for 0.10s so MoveForward transitions cleanly from UP -> DOWN on the exact HeavyAttack frame!
        var atLiveBalconyLip = pos.Y >= 210.05f && pos.Z >= -32.52f && pos.Z <= -32.05f;
        if (atLiveBalconyLip && !_jumpPlungeLaunched)
        {
            if (!_jumpPlungeNeutralStarted)
            {
                _jumpPlungeNeutralStarted = true;
                _jumpPlungeNeutralStartTime = now;
                subState = "Plunge:JumpPrime";
                return _steerer.FacePoint(snap, aimPos, dtSeconds);
            }

            if (now - _jumpPlungeNeutralStartTime < 0.10)
            {
                subState = "Plunge:JumpPrime";
                return _steerer.FacePoint(snap, aimPos, dtSeconds);
            }

            _jumpPlungeLaunched = true;
            _jumpPlungeLaunchedTime = now;
            subState = "Plunge:JumpAttack2H";
            return new ControlCommand { MoveForward = 1f, TapHeavyAttack = true };
        }

        // Hold forward briefly right after firing Jump Attack so momentum carries cleanly over the lip
        if (_jumpPlungeLaunched && now - _jumpPlungeLaunchedTime < 0.75)
        {
            subState = "Plunge:JumpAttackCarry";
            return new ControlCommand { MoveForward = 1f };
        }

        // Fallback (also handles offline AsylumSimulator where balcony floor is Y=208.9): run cleanly off ledge!
        _jumpPlungeLaunched = false;
        subState = "Plunge:RunOffLedge";
        return _steerer.SteerToward(snap, aimPos, dtSeconds, sprint: false, enableAntiStuck: false);
    }

    public ControlCommand TickBossFight(GameSnapshot snap, float dtSeconds, out string subState)
    {
        var now = snap.TimestampSeconds;
        if (_enteredArenaTime < 0) _enteredArenaTime = now;

        var pos = snap.Player.Position;
        var demon = snap.FindAsylumDemon();
        if (demon is null)
        {
            // Boss dead or momentarily unreadable — hold safe arena center and look around
            subState = "Boss:LocatingDemon";
            return _steerer.SteerToward(snap, AsylumConstants.BossArenaCenter, dtSeconds, sprint: false, enableAntiStuck: false);
        }

        // Brief post-plunge landing recovery so we don't waste stamina during landing animation
        if (_plungeAttackPressed && now - _enteredArenaTime < 1.15)
        {
            subState = "Boss:PlungeLandingRecovery";
            return _steerer.FacePoint(snap, demon.Position, dtSeconds);
        }
        _plungeAttackPressed = false;

        var toPlayer = pos - demon.Position;
        var dist = toPlayer.PlanarLength;
        var demonFwd = Math3D.ForwardFromYaw(demon.FacingYaw);
        var behindDir = new Vec3(-demonFwd.X, 0f, -demonFwd.Z);

        // Angle between demon's forward facing and direction to player (0 = dead in front, pi = directly behind butt)
        var dirToPlayer = toPlayer.PlanarNormalized();
        var dotFront = demonFwd.X * dirToPlayer.X + demonFwd.Z * dirToPlayer.Z;
        var isBehindDemon = dotFront < -0.35f; // Within ~70 deg of Demon's rear

        // Track attack timing from extracted c2232.tae database
        var hasAttack = _attacks.TryGetAsylumDemonAttack(demon.AnimId, out var attack);
        var isJumpingButtSlam = demon.Position.Y > 199.15f || (hasAttack && attack.IsAoeOrJump);

        // 1. BUTT SLAM / AERIAL JUMP AoE EVASION (highest priority — cannot just hug butt during AoE!)
        if (isJumpingButtSlam)
        {
            var safeRetreat = ClampToArena(pos + (dist > 0.2f ? dirToPlayer : new Vec3(0f, 0f, 1f)) * 8.0f);
            if (hasAttack)
            {
                var timeToHit = attack.FirstHitStart - demon.AnimElapsedSeconds;
                if (dist < 6.8f && timeToHit is <= 0.20f and >= -0.05f && CanDodgeThisAttack(demon, now))
                {
                    MarkDodged(demon, now);
                    subState = $"Boss:RollButtSlam({demon.AnimId})";
                    var (rf, rr) = Math3D.WorldDirToCameraLocal(Math3D.YawBetween(pos, safeRetreat), _steerer.EffectiveCameraYaw);
                    return new ControlCommand { MoveForward = rf, MoveRight = rr, TapRoll = true };
                }
            }
            if (dist < 8.2f)
            {
                subState = $"Boss:SprintAwayButtSlam(d={dist:F1}m,Y={demon.Position.Y:F1})";
                return _steerer.SteerToward(snap, safeRetreat, dtSeconds, sprint: true, lookTarget: demon.Position, enableAntiStuck: false);
            }
        }

        // 2. FRAME-ACCURATE TAE MELEE DODGE
        if (hasAttack && !attack.IsAoeOrJump)
        {
            var timeToHit = attack.FirstHitStart - demon.AnimElapsedSeconds;
            var inDanger = dist < 4.8f || (!isBehindDemon && dist < 7.0f);

            if (inDanger && timeToHit is <= 0.19f and >= -0.06f && snap.Player.Stamina >= 15 && CanDodgeThisAttack(demon, now))
            {
                MarkDodged(demon, now);
                _comboCount = 0;
                // Roll diagonally forward-right around the demon's hip toward its back!
                var rollTarget = ClampToArena(demon.Position + behindDir * 2.8f + Math3D.RightFromYaw(Math3D.YawBetween(pos, demon.Position)) * 2.2f);
                var (rf, rr) = Math3D.WorldDirToCameraLocal(Math3D.YawBetween(pos, rollTarget), _steerer.EffectiveCameraYaw);
                subState = $"Boss:IFrameRoll(anim={demon.AnimId},t={demon.AnimElapsedSeconds:F2}s)";
                return new ControlCommand { MoveForward = rf, MoveRight = rr, TapRoll = true };
            }
        }
        else if (!hasAttack)
        {
            _lastDodgedAnimId = -1;
        }

        // 3. SAFE ESTUS FLASK HEALING
        if (snap.Player.HpRatio < 0.52f && snap.Inventory.EstusCharges > 0 && now - _lastEstusTime > 2.8)
        {
            var inRecovery = hasAttack && demon.AnimElapsedSeconds > attack.LastHitEnd + 0.15f && demon.AnimElapsedSeconds < attack.Duration - 0.6f;
            var safeToDrink = (dist > 7.5f && !isJumpingButtSlam) || (inRecovery && dist > 4.2f);

            if (safeToDrink)
            {
                _lastEstusTime = now;
                _comboCount = 0;
                subState = $"Boss:DrinkEstus(HP={snap.Player.Hp}/{snap.Player.MaxHp})";
                return new ControlCommand { TapUseItem = true };
            }

            // Retreat to safe distance before sipping Estus
            var retreatPos = ChooseSafeRetreatPoint(pos, demon.Position);
            subState = $"Boss:RetreatToHeal(d={dist:F1}m)";
            return _steerer.SteerToward(snap, retreatPos, dtSeconds, sprint: true, lookTarget: demon.Position, enableAntiStuck: false);
        }

        // 4. PUNISH WINDOW (R1 attacks while keeping stamina reserve for rolling!)
        var inWindupOrActive = hasAttack && demon.AnimElapsedSeconds < attack.LastHitEnd + 0.08f;
        var inPostRecovery = hasAttack && demon.AnimElapsedSeconds >= attack.LastHitEnd + 0.08f && demon.AnimElapsedSeconds < attack.Duration - 0.35f;
        var canPunish = !inWindupOrActive && (inPostRecovery || isBehindDemon);

        var staminaReserve = _comboCount >= 2 ? 48 : 30;
        if (canPunish && dist <= 3.7f && snap.Player.Stamina >= staminaReserve && now - _lastAttackTime >= 0.62)
        {
            var yawErr = MathF.Abs(Math3D.AngleDelta(_steerer.EffectiveCameraYaw, Math3D.YawBetween(pos, demon.Position)));
            if (yawErr < 0.50f)
            {
                _lastAttackTime = now;
                _comboCount++;
                subState = $"Boss:PunishR1(bossHP={demon.Hp}/{demon.MaxHp},combo={_comboCount})";
                return new ControlCommand { TapLightAttack = true };
            }
            subState = "Boss:TurnToStrike";
            return _steerer.FacePoint(snap, demon.Position, dtSeconds);
        }

        if (now - _lastAttackTime > 1.4)
            _comboCount = 0;

        // 5. TACTICAL POSITIONING: Hug behind Asylum Demon's butt!
        var buttTarget = ClampToArena(demon.Position + behindDir * 2.65f);
        // If directly in front of demon, orbit around its side first so we don't walk into its hammer
        if (!isBehindDemon && dist < 4.5f)
        {
            var side = Math3D.RightFromYaw(Math3D.YawBetween(pos, demon.Position));
            buttTarget = ClampToArena(demon.Position + side * 3.0f + behindDir * 1.5f);
        }

        subState = $"Boss:CircleToBack(d={dist:F1}m,behind={isBehindDemon},anim={demon.AnimId})";
        return _steerer.SteerToward(
            snap,
            buttTarget,
            dtSeconds,
            sprint: dist > 4.2f && snap.Player.Stamina > 35,
            lookTarget: demon.Position,
            enableAntiStuck: false);
    }

    private bool CanDodgeThisAttack(EnemyState demon, double now)
    {
        if (now - _lastRollTime < 0.60) return false;
        var attackStart = now - demon.AnimElapsedSeconds;
        if (demon.AnimId == _lastDodgedAnimId && Math.Abs(attackStart - _lastDodgedAttackStart) < 0.8)
            return false;
        return true;
    }

    private void MarkDodged(EnemyState demon, double now)
    {
        _lastRollTime = now;
        _lastDodgedAnimId = demon.AnimId;
        _lastDodgedAttackStart = now - demon.AnimElapsedSeconds;
    }

    private static Vec3 ChooseSafeRetreatPoint(Vec3 playerPos, Vec3 demonPos)
    {
        var away = (playerPos - demonPos).PlanarNormalized();
        if (away.PlanarLength < 0.1f) away = new Vec3(0f, 0f, 1f);
        var candidate = ClampToArena(playerPos + away * 8.5f);
        // If backing into a corner, move toward opposite side of arena center
        if (candidate.PlanarDistanceTo(demonPos) < 6.5f)
        {
            var toCenter = (AsylumConstants.BossArenaCenter - demonPos).PlanarNormalized();
            if (toCenter.PlanarLength < 0.1f) toCenter = new Vec3(0f, 0f, -1f);
            candidate = ClampToArena(AsylumConstants.BossArenaCenter + toCenter * 7.5f);
        }
        return candidate;
    }

    private static Vec3 ClampToArena(Vec3 p) =>
        new(Math.Clamp(p.X, ArenaMinX, ArenaMaxX), p.Y, Math.Clamp(p.Z, ArenaMinZ, ArenaMaxZ));
}
