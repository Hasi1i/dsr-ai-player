using DsrAi.Core;

namespace DsrAi.Brain;

/// <summary>
/// Tracks Hollow Archers (c2500 bow shots 23000/23001) and active in-flight arrows using the exact
/// extracted DSR TAE release frame (1.767s) and Bullet 25000 kinematics (v0 = 10 m/s, a = 2 m/s^2)
/// so the AI cleanly i-frame rolls through incoming arrows instead of eating arrow chip damage.
/// </summary>
public sealed class ArrowDodgeDetector
{
    public const float BowReleaseTimeSeconds = 1.767f;
    public const float ArrowInitialSpeed = 10.0f; // Exact DSR Bullet 25000 speed (v0 = 10 m/s, a = 2 m/s^2 — live-verified to 0.01s!)
    public const float ArrowAcceleration = 2.0f;

    private sealed class TrackedArrow
    {
        public ulong ArcherAddr;
        public Vec3 Origin;
        public Vec3 FlightDir;
        public double LaunchTime;
        public bool Dodged;
    }

    private readonly Dictionary<ulong, (int LastAnimId, float LastAnimElapsed, bool ShotRecorded)> _archerState = [];
    private readonly List<TrackedArrow> _inFlight = [];
    private Vec3 _prevPlayerPos;
    private double _prevTime = -1;
    private Vec3 _playerVel;
    private double _lastArrowRollTime = -99;

    public int ArrowsDodgedCount { get; private set; }
    /// <summary>Seconds until the nearest tracked/imminent arrow arrives, or float.MaxValue if none.</summary>
    public float LastImminentImpactSeconds { get; private set; } = float.MaxValue;
    /// <summary>Snapshot timestamp when an arrow was last dodged or flew safely past the player.</summary>
    public double LastArrowClearedTime { get; private set; } = -99;

    public void Reset()
    {
        _archerState.Clear();
        _inFlight.Clear();
        _prevTime = -1;
        _playerVel = Vec3.Zero;
        _lastArrowRollTime = -99;
        LastImminentImpactSeconds = float.MaxValue;
        LastArrowClearedTime = -99;
    }

    public void ResetForNewRun()
    {
        Reset();
        ArrowsDodgedCount = 0;
    }

    /// <summary>
    /// Computes exact Bullet 25000 travel time for distance <paramref name="distance"/> with
    /// optional player closing speed toward the archer (<paramref name="closingSpeed"/>).
    /// Solves v_eff * t + 0.5 * a * t^2 = d.
    /// </summary>
    public static float ComputeFlightTime(float distance, float closingSpeed = 0f)
    {
        if (distance <= 0.1f) return 0f;
        var vEff = Math.Clamp(ArrowInitialSpeed + closingSpeed, 4.0f, 35.0f);
        var disc = vEff * vEff + 2f * ArrowAcceleration * distance;
        return (-vEff + MathF.Sqrt(disc)) / ArrowAcceleration;
    }

    public static bool IsBowShotAnim(EnemyState enemy, float planarDist)
    {
        if (enemy.AnimId is >= 23000 and <= 23010)
            return true;

        // Fallback if DSR AnimCtrl reports weapon-offset-stripped 3000/3001 on known archers
        var isKnownArcher = enemy.EntityId is AsylumConstants.HollowArcherEntityId or AsylumConstants.HollowF2BalconyGuardEntityId;
        return isKnownArcher && planarDist > 0.3f && enemy.AnimId is 3000 or 3001;
    }

    /// <summary>
    /// Updates archer tracking at 60 Hz and returns true on the exact tick when an i-frame roll
    /// should be triggered to roll cleanly through an incoming arrow.
    /// </summary>
    public bool ShouldRollIncomingArrow(GameSnapshot snap, AttackDatabase attacks, out string reason)
    {
        EvaluateIncomingArrow(snap, attacks, out _, out var shouldRoll, out reason);
        return shouldRoll;
    }

    /// <summary>
    /// Two-stage arrow evasion at 60 Hz:
    ///   Stage 1 (tta <= 0.72s): sets <paramref name="shouldStopSprintAndGuard"/> = true so the AI exits
    ///     Sprint well before rolling (preventing DS1's Sprint-Jump & swallowed Space bug!) and raises a
    ///     100%-physical shield if equipped.
    ///   Stage 2 (tta in [-0.06s .. 0.26s]): sets <paramref name="shouldRoll"/> = true for a crisp 0.38s
    ///     i-frame roll straight through the arrow.
    /// </summary>
    public void EvaluateIncomingArrow(
        GameSnapshot snap,
        AttackDatabase attacks,
        out bool shouldStopSprintAndGuard,
        out bool shouldRoll,
        out string reason)
    {
        shouldStopSprintAndGuard = false;
        shouldRoll = false;
        reason = "";
        var now = snap.TimestampSeconds;
        var pPos = snap.Player.Position;

        if (_prevTime >= 0 && now > _prevTime && now - _prevTime < 0.5)
        {
            var dt = (float)(now - _prevTime);
            var rawVel = (pPos - _prevPlayerPos) * (1f / dt);
            _playerVel = new Vec3(
                _playerVel.X * 0.6f + rawVel.X * 0.4f,
                0f,
                _playerVel.Z * 0.6f + rawVel.Z * 0.4f);
        }
        _prevPlayerPos = pPos;
        _prevTime = now;

        // 1. Scan alive archers for new arrow releases & imminent releases
        var imminentImpact = float.MaxValue;
        TrackedArrow? arrowToMark = null;

        foreach (var e in snap.Enemies)
        {
            if (!e.IsAlive || e.AnimId < 0 || e.IsAsylumDemon) continue;
            if (e.EntityId is AsylumConstants.OscarEntityId or 6024 or 1810960 or 1810961 or 6450 or AsylumConstants.StrayDemonEntityId) continue;
            if (e.EntityId is >= 1810200 and <= 1810213) continue;

            var dY = MathF.Abs(e.Position.Y - pPos.Y);
            var dist = pPos.PlanarDistanceTo(e.Position);
            if (dY > 8.5f || dist < 0.3f || dist > 40.0f) continue;

            var isShooting = IsBowShotAnim(e, dist);
            if (!isShooting)
            {
                _archerState.Remove(e.Address);
                continue;
            }

            // Verify archer is aimed in the player's general direction (within ~45 deg)
            var toPlayer = (pPos - e.Position).PlanarNormalized();
            var archerFwd = Math3D.ForwardFromYaw(e.FacingYaw);
            var aimDot = archerFwd.X * toPlayer.X + archerFwd.Z * toPlayer.Z;
            if (aimDot < 0.68f) continue;

            var releaseTime = attacks.TryGetHollowAttack(e.AnimId, out var timing) && timing.IsProjectile
                ? timing.FirstHitStart
                : BowReleaseTimeSeconds;

            var hadState = _archerState.TryGetValue(e.Address, out var prev);
            var restarted = !hadState || prev.LastAnimId != e.AnimId || e.AnimElapsedSeconds < prev.LastAnimElapsed - 0.15f;
            var shotRecorded = !restarted && prev.ShotRecorded;

            // Player closing speed toward archer
            var toArcher = new Vec3(-toPlayer.X, 0f, -toPlayer.Z);
            var closingSpeed = _playerVel.X * toArcher.X + _playerVel.Z * toArcher.Z;

            // Record arrow launch as soon as animation crosses the exact TAE release timestamp
            if (!shotRecorded && e.AnimElapsedSeconds >= releaseTime - 0.04f && e.AnimElapsedSeconds <= releaseTime + 0.60f)
            {
                var launchTime = now - Math.Max(0f, e.AnimElapsedSeconds - releaseTime);
                _inFlight.Add(new TrackedArrow
                {
                    ArcherAddr = e.Address,
                    Origin = e.Position,
                    FlightDir = toPlayer,
                    LaunchTime = launchTime,
                    Dodged = false,
                });
                shotRecorded = true;
            }
            else if (!shotRecorded && e.AnimElapsedSeconds < releaseTime)
            {
                // Predict arrival for pre-sprint-release and close-range archers
                var tta = (releaseTime - e.AnimElapsedSeconds) + ComputeFlightTime(dist, closingSpeed);
                if (tta < imminentImpact)
                    imminentImpact = tta;
            }

            _archerState[e.Address] = (e.AnimId, e.AnimElapsedSeconds, shotRecorded);
        }

        // 2. Track all in-flight arrows geometrically against player position
        for (var i = _inFlight.Count - 1; i >= 0; i--)
        {
            var arrow = _inFlight[i];
            var elapsed = (float)(now - arrow.LaunchTime);
            if (elapsed > 4.5f)
            {
                _inFlight.RemoveAt(i);
                continue;
            }

            // Arrow current distance traveled: s(t) = v0*t + 0.5*a*t^2
            var arrowDist = ArrowInitialSpeed * elapsed + 0.5f * ArrowAcceleration * elapsed * elapsed;
            var arrowSpeed = Math.Min(50f, ArrowInitialSpeed + ArrowAcceleration * elapsed);

            // Project player onto arrow ray from Origin along FlightDir
            var rel = pPos - arrow.Origin;
            var along = rel.X * arrow.FlightDir.X + rel.Z * arrow.FlightDir.Z;
            var perpX = rel.X - arrow.FlightDir.X * along;
            var perpZ = rel.Z - arrow.FlightDir.Z * along;
            var lateralDist = MathF.Sqrt(perpX * perpX + perpZ * perpZ);

            // Remove arrow once it has flown safely past the player
            if (along < -1.0f || arrowDist > along + 2.5f)
            {
                LastArrowClearedTime = now;
                _inFlight.RemoveAt(i);
                continue;
            }

            // Only dodge arrows actually headed into our body corridor (< 1.85m lateral clearance)
            if (!arrow.Dodged && lateralDist <= 1.85f)
            {
                var remainingDist = along - arrowDist;
                var closingAlong = -(_playerVel.X * arrow.FlightDir.X + _playerVel.Z * arrow.FlightDir.Z);
                var denom = Math.Max(5.0f, arrowSpeed + closingAlong);
                var tta = remainingDist / denom;
                if (tta < imminentImpact)
                {
                    imminentImpact = tta;
                    arrowToMark = arrow;
                }
            }
        }

        // 3. Stage 1 (pre-roll sprint exit & shield guard) + Stage 2 (i-frame roll inside DS1's 0.38s window)
        LastImminentImpactSeconds = imminentImpact;
        var inBusyAnim = snap.Player.AnimId is (>= 700 and <= 799) or (>= 2000 and <= 2999) or (>= 7000 and <= 7099) or (>= 7585 and <= 7587);
        if (!snap.Player.IsDead && !snap.IsDialogOrMenuOpen && imminentImpact is >= -0.06f and <= 0.72f)
        {
            shouldStopSprintAndGuard = true;
        }

        if (!inBusyAnim
            && !snap.Player.IsDead
            && !snap.IsDialogOrMenuOpen
            && snap.Player.Stamina >= 16
            && now - _lastArrowRollTime >= 0.65
            && imminentImpact is >= -0.05f and <= 0.30f)
        {
            _lastArrowRollTime = now;
            LastArrowClearedTime = now;
            if (arrowToMark is not null)
                arrowToMark.Dodged = true;
            ArrowsDodgedCount++;
            shouldRoll = true;
            reason = $"RollArrow(tta={imminentImpact:F2}s)";
        }
    }
}
