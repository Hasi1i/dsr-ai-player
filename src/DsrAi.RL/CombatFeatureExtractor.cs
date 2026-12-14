using DsrAi.Core;

namespace DsrAi.RL;

/// <summary>
/// Extracts the fixed 26-dimensional normalized observation vector shared identically between
/// the high-speed PPO training environment and live 60 Hz Dark Souls Remastered gameplay.
/// </summary>
public static class CombatFeatureExtractor
{
    public const int ObsDim = 26;

    public static void Extract(
        GameSnapshot snap,
        EnemyState target,
        AttackDatabase attacks,
        float recentActionCooldownNorm,
        float wallClearBack,
        float wallClearFront,
        int extraNearbyEnemies,
        Span<float> obs)
    {
        obs.Clear();

        var p = snap.Player;
        var isBoss = target.IsAsylumDemon;
        var toEnemy = target.Position - p.Position;
        var dist = toEnemy.PlanarLength;
        var dirToEnemy = toEnemy.PlanarNormalized();

        // Relative angle from player's current facing to enemy
        var yawToEnemy = dist > 0.05f ? Math3D.YawFromDirection(dirToEnemy.X, dirToEnemy.Z) : p.FacingYaw;
        var relPlayerAngle = Math3D.AngleDelta(p.FacingYaw, yawToEnemy);

        // Relative angle from enemy's facing to player (-1 = directly behind enemy's back, +1 = directly in front)
        var enemyFwd = Math3D.ForwardFromYaw(target.FacingYaw);
        var dirToPlayer = new Vec3(-dirToEnemy.X, 0f, -dirToEnemy.Z);
        var behindDot = enemyFwd.X * dirToPlayer.X + enemyFwd.Z * dirToPlayer.Z;
        var yawEnemyToPlayer = dist > 0.05f ? Math3D.YawFromDirection(dirToPlayer.X, dirToPlayer.Z) : target.FacingYaw;
        var relEnemyAngle = Math3D.AngleDelta(target.FacingYaw, yawEnemyToPlayer);

        // Look up exact TAE hitbox timings (c2232 for Asylum Demon, c2500 for Hollows)
        AttackTiming? timing = null;
        if (isBoss && attacks.TryGetAsylumDemonAttack(target.AnimId, out var bossAtk))
            timing = bossAtk;
        else if (!isBoss && attacks.TryGetHollowAttack(target.AnimId, out var holAtk))
            timing = holAtk;

        var isAttacking = timing is not null;
        // Treat Asylum Demon's lingering wide-hitbox slams (3005=0.40s, 3006=0.367s, 3008=0.40s) as AoE/spacing
        // moves because their active hitbox nearly equals DS1 Fast Roll's 0.433s i-frames!
        var isLingeringBoss = isBoss && timing is not null && (timing.IsAoeOrJump || (timing.LastHitEnd - timing.FirstHitStart) >= 0.34f || target.AnimId is 3005 or 3006 or 3008);
        var isAoeOrJump = isLingeringBoss || (isBoss && target.Position.Y > 199.15f);
        var isMultiHit = timing?.IsMultiHit ?? false;
        var timeToHit = isAttacking ? timing!.FirstHitStart - target.AnimElapsedSeconds : 2.5f;
        // While a Hollow Archer is slowly drawing its bow (1.77s windup), don't treat it as an immediate melee
        // threat so the neural AI rushes in and kills it cleanly (ArrowDodgeDetector handles arrow evasion at 60 Hz!)
        if (!isBoss && timing is { IsProjectile: true } && timeToHit > 0.35f)
            isAttacking = false;
        var dodgeWindow = isAttacking && timeToHit is >= -0.06f and <= 0.26f;
        var hitboxActive = isAttacking && target.AnimElapsedSeconds >= timing!.FirstHitStart && target.AnimElapsedSeconds <= timing.LastHitEnd;
        var inRecovery = isAttacking && target.AnimElapsedSeconds > timing!.LastHitEnd + 0.05f && target.AnimElapsedSeconds < timing.Duration - 0.20f;
        var animProgress = isAttacking && timing!.Duration > 0.05f
            ? Math.Clamp(target.AnimElapsedSeconds / timing.Duration, 0f, 1f)
            : 0f;

        var hasShieldEquipped = p.LeftWeaponId != 0 && p.LeftWeaponId != 900000;
        var meleeReach = isBoss ? 3.85f : 2.55f;

        obs[0] = Math.Clamp(p.HpRatio, 0f, 1f);
        obs[1] = Math.Clamp(p.StaminaRatio, 0f, 1f);
        obs[2] = Math.Clamp(snap.Inventory.EstusCharges / 5f, 0f, 1f);
        obs[3] = hasShieldEquipped ? 1f : 0f;
        obs[4] = p.IsTwoHanding ? 1f : 0f;
        obs[5] = Math.Clamp(target.HpRatio, 0f, 1f);
        obs[6] = isBoss ? 1f : 0f;
        obs[7] = Math.Clamp(dist / 12f, 0f, 1f);
        obs[8] = dist < 3.6f ? 1f : 0f;
        obs[9] = dist <= meleeReach ? 1f : 0f;
        obs[10] = MathF.Cos(relPlayerAngle);
        obs[11] = MathF.Sin(relPlayerAngle);
        obs[12] = Math.Clamp(behindDot, -1f, 1f);
        obs[13] = MathF.Sin(relEnemyAngle);
        obs[14] = isAttacking ? 1f : 0f;
        obs[15] = isAoeOrJump ? 1f : 0f;
        obs[16] = isMultiHit ? 1f : 0f;
        obs[17] = Math.Clamp(timeToHit / 2.5f, -1f, 1f);
        obs[18] = dodgeWindow ? 1f : 0f;
        obs[19] = hitboxActive ? 1f : 0f;
        obs[20] = inRecovery ? 1f : 0f;
        obs[21] = animProgress;
        obs[22] = Math.Clamp(wallClearBack, 0f, 1f);
        obs[23] = Math.Clamp(wallClearFront, 0f, 1f);
        obs[24] = Math.Clamp(extraNearbyEnemies / 3f, 0f, 1f);
        obs[25] = Math.Clamp(recentActionCooldownNorm, 0f, 1f);
    }

    /// <summary>
    /// Computes normalized clearance behind/ahead of the player inside Undead Asylum boss arena
    /// or F2 corridors so the neural network learns spatial wall awareness.
    /// </summary>
    public static (float BackClear, float FrontClear) EstimateWallClearance(Vec3 playerPos, Vec3 enemyPos, bool isBossArena)
    {
        var toEnemy = (enemyPos - playerPos).PlanarNormalized();
        if (toEnemy.PlanarLength < 0.05f) toEnemy = new Vec3(0f, 0f, 1f);
        var away = new Vec3(-toEnemy.X, 0f, -toEnemy.Z);

        if (isBossArena)
        {
            return (BoxClear(playerPos, away, -7.0f, 13.0f, -31.0f, -6.5f),
                    BoxClear(playerPos, toEnemy, -7.0f, 13.0f, -31.0f, -6.5f));
        }

        // Upper Undead Asylum F2 corridor (Z in [-37.2, -34.0], X in [-10.0, 4.0])
        if (playerPos.Y > 205.0f && playerPos.Z < -28.0f)
        {
            return (BoxClear(playerPos, away, -10.0f, 4.0f, -37.2f, -34.0f),
                    BoxClear(playerPos, toEnemy, -10.0f, 4.0f, -37.2f, -34.0f));
        }

        // General hallway / stairs fallback
        return (0.45f, 0.65f);
    }

    private static float BoxClear(Vec3 pos, Vec3 dir, float minX, float maxX, float minZ, float maxZ)
    {
        var d = 10f;
        if (dir.X > 0.05f) d = Math.Min(d, (maxX - pos.X) / dir.X);
        else if (dir.X < -0.05f) d = Math.Min(d, (pos.X - minX) / -dir.X);
        if (dir.Z > 0.05f) d = Math.Min(d, (maxZ - pos.Z) / dir.Z);
        else if (dir.Z < -0.05f) d = Math.Min(d, (pos.Z - minZ) / -dir.Z);
        return Math.Clamp(d / 6f, 0f, 1f);
    }
}
