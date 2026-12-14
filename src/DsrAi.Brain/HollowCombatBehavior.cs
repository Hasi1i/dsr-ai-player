using DsrAi.Core;
using DsrAi.Input;

namespace DsrAi.Brain;

/// <summary>
/// Tactical combat controller for Undead Asylum Hollows (c2500).
/// Uses extracted c2500.tae timings to roll or block incoming swings, backs off from
/// the Hollow 6-hit flailing frenzy (Anim 3008), and punishes cleanly with R1 attacks.
/// </summary>
public sealed class HollowCombatBehavior
{
    private readonly AttackDatabase _attacks;
    private readonly CameraSteerer _steerer;

    private double _lastAttackTime = -99;
    private double _lastRollTime = -99;
    private double _lastEstusTime = -99;
    private int _rolledAnimId = -1;
    private ulong _rolledEnemyAddr;

    public HollowCombatBehavior(AttackDatabase attacks, CameraSteerer steerer)
    {
        _attacks = attacks;
        _steerer = steerer;
    }

    public bool ShouldEngage(GameSnapshot snap, EnemyState enemy, float engageRadius = 4.2f)
    {
        if (!enemy.IsAlive || enemy.IsAsylumDemon) return false;
        if (enemy.EntityId == AsylumConstants.OscarEntityId) return false;
        // Ignore passive early-hallway hollows below the ladder
        if (snap.Player.Position.Y < 191.5f) return false;
        if (MathF.Abs(enemy.Position.Y - snap.Player.Position.Y) > 2.2f) return false;
        return snap.Player.Position.PlanarDistanceTo(enemy.Position) <= engageRadius;
    }

    public ControlCommand Tick(GameSnapshot snap, EnemyState enemy, float dtSeconds, out string subState)
    {
        var now = snap.TimestampSeconds;
        var pos = snap.Player.Position;
        var dist = pos.PlanarDistanceTo(enemy.Position);

        // Heal if hurt and we have breathing room
        if (snap.Player.HpRatio < 0.50f && snap.Inventory.EstusCharges > 0 && now - _lastEstusTime > 3.0)
        {
            if (dist > 4.0f)
            {
                _lastEstusTime = now;
                subState = "HollowCombat:DrinkEstus";
                return new ControlCommand { TapUseItem = true };
            }
            subState = "HollowCombat:RetreatToHeal";
            var away = pos + (pos - enemy.Position).PlanarNormalized() * 4.5f;
            return _steerer.SteerToward(snap, away, dtSeconds, sprint: true, lookTarget: enemy.Position, enableAntiStuck: false);
        }

        var hasEquippedShield = snap.Player.LeftWeaponId != 0 && snap.Player.LeftWeaponId != 900000;
        var shouldGuard = hasEquippedShield && snap.Player.Stamina > 35;

        // Check extracted Hollow TAE attack timings (c2500.tae)
        if (_attacks.TryGetHollowAttack(enemy.AnimId, out var timing))
        {
            // Anim 3008 is the 6-hit flailing frenzy: back out cleanly instead of trading!
            if (timing.IsMultiHit && dist < 3.6f)
            {
                subState = $"HollowCombat:EvadeFrenzy({enemy.AnimId})";
                var away = pos + (pos - enemy.Position).PlanarNormalized() * 4.5f;
                return _steerer.SteerToward(snap, away, dtSeconds, sprint: true, block: shouldGuard, lookTarget: enemy.Position, enableAntiStuck: false);
            }

            var timeToHit = timing.FirstHitStart - enemy.AnimElapsedSeconds;
            if (dist < 3.2f && timeToHit is <= 0.18f and >= -0.05f && now - _lastRollTime > 0.65)
            {
                if (_rolledEnemyAddr != enemy.Address || _rolledAnimId != enemy.AnimId)
                {
                    _rolledEnemyAddr = enemy.Address;
                    _rolledAnimId = enemy.AnimId;
                    _lastRollTime = now;
                    subState = $"HollowCombat:Dodge({enemy.AnimId})";
                    return new ControlCommand { MoveForward = 0.6f, MoveRight = 0.8f, TapRoll = true };
                }
            }

            if (dist < 3.4f && enemy.AnimElapsedSeconds < timing.LastHitEnd)
            {
                subState = $"HollowCombat:Guard({enemy.AnimId})";
                return _steerer.FacePoint(snap, enemy.Position, dtSeconds, block: shouldGuard);
            }
        }
        else if (_rolledEnemyAddr == enemy.Address)
        {
            _rolledAnimId = -1;
        }

        // Strike when in melee reach with stamina
        if (dist <= 2.45f && snap.Player.Stamina >= 22 && now - _lastAttackTime >= 0.60)
        {
            var yawErr = MathF.Abs(Math3D.AngleDelta(_steerer.EffectiveCameraYaw, Math3D.YawBetween(pos, enemy.Position)));
            if (yawErr < 0.55f)
            {
                _lastAttackTime = now;
                subState = $"HollowCombat:Attack(HP={enemy.Hp})";
                return new ControlCommand { TapLightAttack = true };
            }
            subState = "HollowCombat:AlignAttack";
            return _steerer.FacePoint(snap, enemy.Position, dtSeconds, block: shouldGuard);
        }

        // Approach with shield raised only if stamina is healthy
        subState = $"HollowCombat:Approach(d={dist:F1}m)";
        return _steerer.SteerToward(
            snap,
            enemy.Position,
            dtSeconds,
            sprint: dist > 3.6f,
            block: shouldGuard && dist < 3.0f,
            lookTarget: enemy.Position,
            enableAntiStuck: false);
    }
}
