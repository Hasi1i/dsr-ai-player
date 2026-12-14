using System.Text.Json;
using DsrAi.Core;
using DsrAi.Input;

namespace DsrAi.RL;

/// <summary>
/// Live neural combat controller running the trained PPO Actor-Critic network at 10 Hz tactical
/// cadence (with instant interrupt on enemy TAE dodge windows) and translating chosen neural
/// actions into smooth 60 Hz DSR inputs via CameraSteerer.
/// Also records real live DSR combat transitions and optionally performs online PPO fine-tuning
/// after every fight/death!
/// </summary>
public sealed class NeuralCombatController
{
    private readonly ActorCriticNetwork _net;
    private readonly AttackDatabase _attacks;
    private readonly CameraSteerer _steerer;
    private readonly PpoTrainer? _onlineTrainer;
    private readonly string? _modelSavePath;
    private readonly string? _experienceLogPath;
    private readonly bool _onlineLearningEnabled;
    private readonly Random _rng = new();

    private readonly float[] _obsBuf = new float[CombatFeatureExtractor.ObsDim];
    private readonly List<LiveTransition> _liveEpisode = [];

    private CombatAction _currentAction = CombatAction.ApproachTarget;
    private float _currentConfidence;
    private float _currentValue;
    private double _lastDecisionTime = -99;
    private double _lastOneShotFiredTime = -99;
    private bool _oneShotPending;
    private bool _prevDodgeWindow;
    private double _lastAttackTime = -99;
    private double _lastEstusTime = -99;
    private double _lastLockOnAttempt = -99;

    // Back-to-back double-chug Estus animation-cancel chain state
    private bool _doubleChugArmed;
    private double _doubleChugFireAt;
    private double _doubleChugDeadline;
    private int _doubleChugInitialEstus;

    public int DoubleChugsExecuted { get; private set; }
    public int LockOnRequests { get; private set; }

    // Live reward tracking across consecutive decision steps
    private ulong _trackedEnemyAddr;
    private int _prevEnemyHp;
    private int _prevEnemyMaxHp;
    private int _prevPlayerHp;
    private int _prevEstus;
    private bool _hasPrevStep;
    private float[]? _pendingObs;
    private int _pendingAction;
    private float _pendingLogProb;
    private float _pendingValue;

    public int LiveEpisodesFineTuned { get; private set; }
    public ActorCriticNetwork Network => _net;

    public NeuralCombatController(
        ActorCriticNetwork net,
        AttackDatabase attacks,
        CameraSteerer steerer,
        bool enableOnlineLearning = false,
        string? modelSavePath = null,
        string? experienceLogPath = null)
    {
        _net = net;
        _attacks = attacks;
        _steerer = steerer;
        _onlineLearningEnabled = enableOnlineLearning;
        _modelSavePath = modelSavePath;
        _experienceLogPath = experienceLogPath;
        if (enableOnlineLearning)
            _onlineTrainer = new PpoTrainer(attacks);
    }

    public void OnEpisodeEnded(bool victory, bool playerDied)
    {
        if (_hasPrevStep && _pendingObs is not null)
        {
            var terminalRew = victory ? 4.0f : (playerDied ? -4.5f : 0f);
            _liveEpisode.Add(new LiveTransition(_pendingObs, _pendingAction, _pendingLogProb, _pendingValue, terminalRew, Done: true));
        }

        if (_liveEpisode.Count >= 4)
        {
            PersistLiveEpisode(_liveEpisode);
            if (_onlineLearningEnabled && _onlineTrainer is not null)
            {
                _onlineTrainer.FineTuneOnLiveEpisode(_net, _liveEpisode);
                LiveEpisodesFineTuned++;
                if (!string.IsNullOrEmpty(_modelSavePath))
                    _net.Save(_modelSavePath);
            }
        }

        _liveEpisode.Clear();
        _hasPrevStep = false;
        _pendingObs = null;
        _trackedEnemyAddr = 0;
        _prevDodgeWindow = false;
        _doubleChugArmed = false;
    }

    /// <summary>
    /// Resets per-run combat state & counters between save-swapped practice episodes while
    /// preserving the trained PPO neural network weights and cumulative online fine-tune count.
    /// </summary>
    public void ResetForNewRun()
    {
        _liveEpisode.Clear();
        _hasPrevStep = false;
        _pendingObs = null;
        _trackedEnemyAddr = 0;
        _prevDodgeWindow = false;
        _doubleChugArmed = false;
        _oneShotPending = false;
        _currentAction = CombatAction.ApproachTarget;
        _lastDecisionTime = -99;
        _lastOneShotFiredTime = -99;
        _lastAttackTime = -99;
        _lastEstusTime = -99;
        _lastLockOnAttempt = -99;
        DoubleChugsExecuted = 0;
        LockOnRequests = 0;
    }

    public ControlCommand Tick(GameSnapshot snap, EnemyState target, float dtSeconds, out string subState)
    {
        var now = snap.TimestampSeconds;
        var pos = snap.Player.Position;
        var isBoss = target.IsAsylumDemon;
        var inHitstun = snap.Player.AnimId is >= 2000 and <= 2999;
        var inRoll = snap.Player.AnimId is >= 700 and <= 799;
        // Boss one-hit finisher threshold (~1 swing left for Asylum weapons: Longsword/Battle Axe/etc.)
        var bossOneHitLeft = isBoss && target.IsAlive && target.Hp <= 105;

        // Cancel any pending 2nd Estus sip if the boss is 1 hit from death — go finish it!
        if (bossOneHitLeft)
            _doubleChugArmed = false;

        // Back-to-back Double-Chug Estus: if the first flask started and a single +300 HP chug
        // won't restore HP above 90%, chain the 2nd UseItem tap mid-drink to skip flask-draw frames!
        if (_doubleChugArmed)
        {
            if (inHitstun || inRoll || snap.Player.IsDead || snap.Inventory.EstusCharges <= 0 || now > _doubleChugDeadline)
            {
                _doubleChugArmed = false;
            }
            else if (now >= _doubleChugFireAt || snap.Player.AnimId == 7586)
            {
                // Ensure the first chug actually began (anim 7585..7587 or estus decremented, or fallback timer elapsed)
                var firstStarted = snap.Player.AnimId is >= 7585 and <= 7587
                    || snap.Inventory.EstusCharges < _doubleChugInitialEstus
                    || now >= _doubleChugFireAt + 0.20;
                if (firstStarted)
                {
                    _doubleChugArmed = false;
                    _lastEstusTime = now;
                    DoubleChugsExecuted++;
                    subState = $"RL[DoubleChugEstus](HP={snap.Player.Hp}/{snap.Player.MaxHp} Est={snap.Inventory.EstusCharges})";
                    return new ControlCommand { TapUseItem = true };
                }
            }
            else
            {
                // Hold steady while waiting ~0.58s for the chained 2nd sip window so we don't cancel the drink
                subState = $"RL[DrinkEstus->Chain2](HP={snap.Player.Hp}/{snap.Player.MaxHp} Est={snap.Inventory.EstusCharges})";
                return _steerer.FacePoint(snap, target.Position, dtSeconds);
            }
        }

        // If target switched or died previously, flush previous tracking cleanly
        if (_trackedEnemyAddr != 0 && _trackedEnemyAddr != target.Address)
        {
            var prevKilled = _prevEnemyHp <= 0;
            OnEpisodeEnded(victory: prevKilled, playerDied: snap.Player.IsDead);
        }

        var extraNearby = 0;
        EnemyState? threateningHollow = null;
        var threateningHollowDist = float.MaxValue;
        foreach (var e in snap.Enemies)
        {
            if (!e.IsAlive || e.AnimId < 0) continue;
            if (e.EntityId is AsylumConstants.OscarEntityId or 6024 or 1810960 or 1810961 or 6450 or AsylumConstants.StrayDemonEntityId) continue;
            if (e.EntityId is >= 1810200 and <= 1810213) continue;
            if (MathF.Abs(e.Position.Y - pos.Y) >= 2.2f) continue;

            var d = pos.PlanarDistanceTo(e.Position);
            if (e.Address != target.Address && d < 5.0f)
                extraNearby++;

            if (!isBoss && !e.IsAsylumDemon && d <= 4.2f && IsHollowMeleeThreat(e, _attacks))
            {
                if (d < threateningHollowDist)
                {
                    threateningHollowDist = d;
                    threateningHollow = e;
                }
            }
        }

        // If a nearby non-boss Hollow is actively swinging (e.g. 2nd Hollow in F2 corridor),
        // face THAT attacker squarely with our 100%-physical shield instead of getting hit in the side!
        var activeTarget = threateningHollow ?? target;
        var hasShieldNow = snap.Player.LeftWeaponId != 0 && snap.Player.LeftWeaponId != 900000 && !snap.Player.IsTwoHanding;
        var anyHollowThreatening = !isBoss && threateningHollow is not null;

        var (backClear, frontClear) = CombatFeatureExtractor.EstimateWallClearance(pos, activeTarget.Position, isBoss);
        var recentCooldown = Math.Clamp((float)(0.65 - (now - Math.Max(_lastAttackTime, _lastEstusTime))) / 0.65f, 0f, 1f);

        CombatFeatureExtractor.Extract(
            snap,
            activeTarget,
            _attacks,
            recentCooldown,
            backClear,
            frontClear,
            extraNearby,
            _obsBuf);

        var dodgeWindowNow = _obsBuf[18] > 0.5f;
        var needNewDecision = (now - _lastDecisionTime) >= 0.10 || (dodgeWindowNow && !_prevDodgeWindow);
        _prevDodgeWindow = dodgeWindowNow;

        if (needNewDecision)
        {
            // Close out previous transition with actual live reward observed from DSR memory!
            if (_hasPrevStep && _pendingObs is not null)
            {
                var stepRew = ComputeLiveStepReward(snap, target);
                _liveEpisode.Add(new LiveTransition(_pendingObs, _pendingAction, _pendingLogProb, _pendingValue, stepRew, Done: false));
            }

            _lastDecisionTime = now;
            // Always act deterministically during critical dodge/hitbox/AoE windows so online exploration
            // never gambles a 3% bad action right as a boss hammer or Hollow swing connects!
            var criticalDefenseWindow = dodgeWindowNow || _obsBuf[19] > 0.5f || _obsBuf[15] > 0.5f;
            var (actIdx, logProb, val, conf) = _net.SelectAction(
                _obsBuf,
                _rng,
                deterministic: !_onlineLearningEnabled || criticalDefenseWindow,
                temperature: _onlineLearningEnabled ? 0.35f : 1.0f);

            _currentAction = (CombatAction)actIdx;
            _currentConfidence = conf;
            _currentValue = val;

            // Greedy Boss Finisher: if the Asylum Demon is roughly 1 hit from death (<= 105 HP),
            // never waste time retreating, drinking Estus, or passively circling — close in and finish the kill!
            // (Exception: if a lingering boss slam 3005/3006/3008 is about to hit within 0.35s, dodge first!)
            var bossSlamImminent = isBoss && _attacks.TryGetAsylumDemonAttack(activeTarget.AnimId, out var slamCheck)
                && (slamCheck.IsAoeOrJump || (slamCheck.LastHitEnd - slamCheck.FirstHitStart) >= 0.34f || activeTarget.AnimId is 3005 or 3006 or 3008)
                && (slamCheck.FirstHitStart - activeTarget.AnimElapsedSeconds) is >= -0.10f and <= 0.38f
                && activeTarget.AnimElapsedSeconds <= slamCheck.LastHitEnd + 0.05f;
            if (bossOneHitLeft && !bossSlamImminent && (_currentAction is CombatAction.DrinkEstus or CombatAction.RetreatAway
                || (!criticalDefenseWindow && _currentAction is CombatAction.CircleLeft or CombatAction.CircleRight or CombatAction.GuardStrafe)))
            {
                var dBoss = pos.PlanarDistanceTo(activeTarget.Position);
                _currentAction = dBoss <= 4.1f && snap.Player.Stamina >= 15
                    ? CombatAction.LightAttack
                    : CombatAction.ApproachTarget;
            }

            // Hitless Non-Boss Shield Discipline:
            // Whenever ANY Hollow within 4.2m is mid-swing (including the 2nd Hollow in the F2 2v1 corridor!),
            // keep our 100%-physical shield raised squarely facing the threat — NEVER trade LightAttack!
            if (anyHollowThreatening && hasShieldNow && snap.Player.Stamina >= 12)
            {
                _currentAction = CombatAction.GuardStrafe;
            }
            // No-roll-after-block in 1v1 Hollow fights: after a Hollow bounces off our 100%-physical shield (or
            // is idle 1v1), never waste stamina rolling away — punish immediately with a 1-shot R2!
            else if (!isBoss && hasShieldNow && extraNearby == 0
                && _currentAction is CombatAction.RollAway or CombatAction.RollForwardLeft or CombatAction.RollForwardRight)
            {
                var dHol = pos.PlanarDistanceTo(activeTarget.Position);
                _currentAction = dHol <= 2.35f && snap.Player.Stamina >= 24
                    ? CombatAction.LightAttack
                    : CombatAction.ApproachTarget;
            }
            // Anti-staring-contest & stamina-safe Hollow pacing:
            // When NO Hollow is swinging, never hold GuardStrafe forever; if stamina is low (< 48), let GuardStrafe
            // briefly drop shield to regen at 39/s, otherwise strike or step in cleanly!
            else if (!isBoss && !anyHollowThreatening && _currentAction == CombatAction.GuardStrafe && pos.PlanarDistanceTo(activeTarget.Position) <= 2.7f)
            {
                if (snap.Player.Stamina >= 48)
                {
                    _currentAction = pos.PlanarDistanceTo(activeTarget.Position) <= 2.15f
                        ? CombatAction.LightAttack
                        : CombatAction.ApproachTarget;
                }
            }

            // Hitless Asylum Demon Lingering-Hitbox Discipline (3005=0.40s, 3006=0.367s, 3008=0.40s AoE):
            // Those 3 slams outlast Fast Roll's 0.433s i-frames if rolled into! Space radially OUT (>7.2m),
            // or roll strictly AWAY right before impact so our trajectory clears the active hitbox!
            if (isBoss && (!bossOneHitLeft || bossSlamImminent) && _attacks.TryGetAsylumDemonAttack(activeTarget.AnimId, out var bossAtk))
            {
                var isLingering = bossAtk.IsAoeOrJump
                    || (bossAtk.LastHitEnd - bossAtk.FirstHitStart) >= 0.34f
                    || activeTarget.AnimId is 3005 or 3006 or 3008
                    || activeTarget.Position.Y > 199.15f;
                if (isLingering && activeTarget.AnimElapsedSeconds <= bossAtk.LastHitEnd + 0.05f)
                {
                    var dBoss = pos.PlanarDistanceTo(activeTarget.Position);
                    var tta = bossAtk.FirstHitStart - activeTarget.AnimElapsedSeconds;
                    if (dBoss < 7.2f)
                    {
                        if (tta > 0.18f)
                            _currentAction = CombatAction.RetreatAway;
                        else if (dBoss < 6.6f && tta >= -0.10f)
                            _currentAction = CombatAction.RollAway;
                    }
                }
            }

            _oneShotPending = _currentAction is CombatAction.LightAttack
                or CombatAction.RollForwardRight
                or CombatAction.RollForwardLeft
                or CombatAction.RollAway
                or CombatAction.DrinkEstus;

            // Snapshot for next transition
            _pendingObs = _obsBuf.ToArray();
            _pendingAction = actIdx;
            _pendingLogProb = logProb;
            _pendingValue = val;
            _trackedEnemyAddr = target.Address;
            _prevEnemyHp = target.Hp;
            _prevEnemyMaxHp = Math.Max(1, target.MaxHp);
            _prevPlayerHp = snap.Player.Hp;
            _prevEstus = snap.Inventory.EstusCharges;
            _hasPrevStep = true;
        }

        // Real-time 60 Hz override even between 10 Hz tactical ticks so a sudden Hollow swing never slips through!
        if (anyHollowThreatening && hasShieldNow && snap.Player.Stamina >= 12)
        {
            _currentAction = CombatAction.GuardStrafe;
            _oneShotPending = false;
        }

        var lockTag = snap.Camera.IsLockedOn ? " LOCK" : "";
        subState = $"RL[{_currentAction}{lockTag} p={_currentConfidence:F2} V={_currentValue:F1}](HP={activeTarget.Hp} a={activeTarget.AnimId})";
        var cmd = TranslateActionToControls(snap, activeTarget, dtSeconds, isBoss, backClear, anyHollowThreatening);

        // Proactively lock the camera onto the target throughout combat!
        // Uses live read-only LockTgtManImp (+0x1430) IsLockedOn so we never accidentally toggle Lock-On OFF.
        var dist = pos.PlanarDistanceTo(target.Position);
        var yawToEnemy = Math3D.YawBetween(pos, target.Position);
        var camErr = MathF.Abs(Math3D.AngleDelta(_steerer.EffectiveCameraYaw, yawToEnemy));
        if (!snap.Camera.IsLockedOn
            && !inHitstun
            && !snap.Player.IsDead
            && target.IsAlive
            && dist <= 13.5f
            && (camErr <= 0.80f || dist <= 4.5f)
            && now - _lastLockOnAttempt >= 0.70)
        {
            _lastLockOnAttempt = now;
            LockOnRequests++;
            cmd = cmd with { TapLockOn = true };
        }

        return cmd;
    }

    private float ComputeLiveStepReward(GameSnapshot snap, EnemyState target)
    {
        var dmgDealt = Math.Max(0, _prevEnemyHp - target.Hp);
        var dmgTaken = Math.Max(0, _prevPlayerHp - snap.Player.Hp);
        var rew = -0.004f;
        rew += ((float)dmgDealt / _prevEnemyMaxHp) * 2.4f;
        rew -= ((float)dmgTaken / Math.Max(1, snap.Player.MaxHp)) * 2.6f;

        if (snap.Inventory.EstusCharges < _prevEstus)
            rew += _prevPlayerHp < snap.Player.MaxHp * 0.60f ? 0.20f : -0.15f;

        return rew;
    }

    private ControlCommand TranslateActionToControls(GameSnapshot snap, EnemyState target, float dtSeconds, bool isBoss, float backClear, bool anyHollowThreatening = false)
    {
        var now = snap.TimestampSeconds;
        var pos = snap.Player.Position;
        var toEnemy = target.Position - pos;
        var dist = toEnemy.PlanarLength;
        var yawToEnemy = Math3D.YawBetween(pos, target.Position);
        var rightVec = Math3D.RightFromYaw(yawToEnemy);
        var hasShield = snap.Player.LeftWeaponId != 0 && snap.Player.LeftWeaponId != 900000 && !snap.Player.IsTwoHanding;
        var inHitstun = snap.Player.AnimId is >= 2000 and <= 2999;
        var inRoll = snap.Player.AnimId is >= 700 and <= 799;
        var onOpenStairsLedge = !isBoss && pos.Y > 205.0f && pos.Z > -7.5f;

        // Never roll off the open stairs railing (with or without shield!) — hold shield or face the Hollow squarely!
        var effectiveAction = onOpenStairsLedge && _currentAction is CombatAction.RollAway or CombatAction.RollForwardLeft or CombatAction.RollForwardRight
            ? (hasShield ? CombatAction.GuardStrafe : CombatAction.ApproachTarget)
            : _currentAction;

        switch (effectiveAction)
        {
            case CombatAction.ApproachTarget:
            {
                // Against non-boss Hollows, raise our 100%-physical shield while closing in!
                // Against the corridor archer (1810112), keep shield up from 12.0m all the way in so BOTH arrows
                // and its close-range 3000 melee swipe bounce off for 0 HP damage!
                // Drop shield momentarily only if no Hollow is swinging AND stamina dipped low (< 30) so stamina regens at 39/s!
                var shieldRange = target.EntityId == AsylumConstants.HollowArcherEntityId ? 12.0f : 4.5f;
                var needStamRegen = !anyHollowThreatening && snap.Player.Stamina < 30 && target.EntityId != AsylumConstants.HollowArcherEntityId;
                var shieldApproach = !isBoss && hasShield && dist <= shieldRange && snap.Player.Stamina > 12 && !needStamRegen;
                return _steerer.SteerToward(
                    snap,
                    target.Position,
                    dtSeconds,
                    sprint: !shieldApproach && dist > 4.2f && snap.Player.Stamina > 35,
                    block: shieldApproach,
                    lookTarget: target.Position,
                    enableAntiStuck: false);
            }

            case CombatAction.CircleRight:
            {
                var goal = target.Position + rightVec * 2.5f + (dist > 3.2f ? Vec3.Zero : (pos - target.Position).PlanarNormalized() * 1.4f);
                if (isBoss) goal = ClampArena(goal);
                return _steerer.SteerToward(snap, goal, dtSeconds, sprint: dist > 4.5f && snap.Player.Stamina > 35, lookTarget: target.Position, enableAntiStuck: false);
            }

            case CombatAction.CircleLeft:
            {
                var goal = target.Position - rightVec * 2.5f + (dist > 3.2f ? Vec3.Zero : (pos - target.Position).PlanarNormalized() * 1.4f);
                if (isBoss) goal = ClampArena(goal);
                return _steerer.SteerToward(snap, goal, dtSeconds, sprint: dist > 4.5f && snap.Player.Stamina > 35, lookTarget: target.Position, enableAntiStuck: false);
            }

            case CombatAction.RetreatAway:
            {
                var away = pos + (pos - target.Position).PlanarNormalized() * 7.0f;
                if (isBoss)
                {
                    away = backClear < 0.30f ? PickFarthestArenaCorner(target.Position, pos.Y) : ClampArena(away);
                }
                else if (backClear < 0.22f)
                {
                    // Avoid backing flat into a corridor corner wall; sidestep around target instead
                    away = pos + rightVec * 3.5f;
                }
                var retreatCmd = _steerer.SteerToward(snap, away, dtSeconds, sprint: !snap.Camera.IsLockedOn && snap.Player.Stamina > 18, lookTarget: target.Position, enableAntiStuck: false);
                // While locked on and close to the boss, roll backward to clear 6.8m+ rapidly (both for safe healing AND lingering AoE slams!)
                if (isBoss && dist < 6.8f && !inHitstun && !inRoll && snap.Player.Stamina >= 22 && now - _lastOneShotFiredTime >= 0.58)
                {
                    _lastOneShotFiredTime = now;
                    return retreatCmd with { Sprint = false, TapRoll = true };
                }
                return retreatCmd;
            }

            case CombatAction.GuardStrafe:
            {
                var canBlock = hasShield && snap.Player.Stamina > 10;
                if (!isBoss && canBlock)
                {
                    // Stamina-safe shield regen: ONLY drop the shield when ALL nearby Hollows are genuinely IDLE (AnimId == 0)
                    // and stamina is below 48 — NEVER drop shield while a Hollow is still in a late-swing animation like 3004!
                    if (!anyHollowThreatening && target.AnimId == 0 && snap.Player.Stamina < 48)
                    {
                        var backStep = backClear > 0.15f ? -0.55f : 0f;
                        return _steerer.FacePoint(snap, target.Position, dtSeconds) with { MoveForward = backStep, Block = false };
                    }

                    // Against non-boss Hollows: keep body & shield squarely aimed at the attacker so melee
                    // swings bounce cleanly off our 100%-physical shield! When fighting 2v1, gently backpedal
                    // so the second Hollow stays in front of the shield instead of flanking behind us!
                    var bodyYawErr = MathF.Abs(Math3D.AngleDelta(snap.Player.FacingYaw, yawToEnemy));
                    if (dist <= 2.0f)
                    {
                        var moveFwd = _obsBuf[24] > 0.25f && backClear > 0.15f
                            ? -0.55f
                            : (bodyYawErr > 0.40f ? 0.35f : 0f);
                        return _steerer.FacePoint(snap, target.Position, dtSeconds) with { MoveForward = moveFwd, Block = true };
                    }
                    // Between 2.0m and 5.0m: walk slowly forward WITH shield raised so idle Hollows actually aggro/swing into our shield!
                    return _steerer.SteerToward(snap, target.Position, dtSeconds, sprint: false, block: true, lookTarget: target.Position, enableAntiStuck: false);
                }

                var goal = target.Position + rightVec * 2.2f;
                if (isBoss) goal = ClampArena(goal);
                return _steerer.SteerToward(snap, goal, dtSeconds, sprint: false, block: canBlock, lookTarget: target.Position, enableAntiStuck: false);
            }

            case CombatAction.LightAttack:
            {
                // In DS1, body facing (Player.FacingYaw) governs attack swing direction!
                // Wait out hitstun & roll frames so recovery never swallows our attack cooldown.
                if (inHitstun || inRoll)
                    return _steerer.FacePoint(snap, target.Position, dtSeconds);

                var bodyYawErr = MathF.Abs(Math3D.AngleDelta(snap.Player.FacingYaw, yawToEnemy));
                if (!snap.Camera.IsLockedOn && bodyYawErr > 0.45f && dist > 1.0f)
                {
                    return _steerer.SteerToward(snap, target.Position, dtSeconds, sprint: false, lookTarget: target.Position, enableAntiStuck: false);
                }

                if (_oneShotPending && now - _lastAttackTime >= 0.45 && snap.Player.Stamina >= 15)
                {
                    _oneShotPending = false;
                    _lastAttackTime = now;
                    _lastOneShotFiredTime = now;
                    // Against non-boss Asylum Hollows (69 HP): Battle Axe 1H R1 leaves them alive at 5-12 HP (risking
                    // hyper-armor trades!), whereas R2 Heavy Attack is a clean 1-shot vertical overhead chop that ALSO
                    // guard-breaks shielding Hollows (3500) and never bounces off narrow hallway walls!
                    // Use R2 whenever stamina >= 28 & target isn't already mid-swing (and on any shielding Hollow 3500).
                    var useHeavyOneShot = !isBoss
                        && snap.Player.Stamina >= 28
                        && (target.AnimId == 3500 || (!anyHollowThreatening && dist <= 2.45f && target.Hp > 35));
                    return _steerer.FacePoint(snap, target.Position, dtSeconds) with
                    {
                        TapLightAttack = !useHeavyOneShot,
                        TapHeavyAttack = useHeavyOneShot,
                    };
                }
                return _steerer.FacePoint(snap, target.Position, dtSeconds);
            }

            case CombatAction.RollForwardRight:
            case CombatAction.RollForwardLeft:
            case CombatAction.RollAway:
            {
                var dirTarget = _currentAction switch
                {
                    CombatAction.RollForwardRight => target.Position + rightVec * 2.5f,
                    CombatAction.RollForwardLeft => target.Position - rightVec * 2.5f,
                    _ => pos + (pos - target.Position).PlanarNormalized() * 5.0f,
                };
                if (isBoss)
                    dirTarget = ClampArena(dirTarget);
                else if (pos.Y > 205.0f && pos.Z > -7.5f && dirTarget.X < -8.4f)
                    dirTarget = new Vec3(-8.2f, dirTarget.Y, dirTarget.Z); // Don't roll off open stair railing!

                var (rf, rr) = Math3D.WorldDirToCameraLocal(Math3D.YawBetween(pos, dirTarget), _steerer.EffectiveCameraYaw);

                if (!inHitstun && _oneShotPending && now - _lastOneShotFiredTime >= 0.42 && snap.Player.Stamina >= 15)
                {
                    _oneShotPending = false;
                    _lastOneShotFiredTime = now;
                    return new ControlCommand { MoveForward = rf, MoveRight = rr, TapRoll = true };
                }
                return new ControlCommand { MoveForward = rf, MoveRight = rr };
            }

            case CombatAction.DrinkEstus:
            {
                if (!inHitstun && !inRoll && _oneShotPending && snap.Inventory.EstusCharges > 0 && now - _lastEstusTime >= 1.5)
                {
                    _oneShotPending = false;
                    _lastEstusTime = now;
                    if (AsylumConstants.ShouldDoubleChugEstus(snap.Player.Hp, snap.Player.MaxHp, snap.Inventory.EstusCharges))
                    {
                        _doubleChugArmed = true;
                        _doubleChugFireAt = now + 0.58;
                        _doubleChugDeadline = now + 1.45;
                        _doubleChugInitialEstus = snap.Inventory.EstusCharges;
                    }
                    return new ControlCommand { TapUseItem = true };
                }
                return _steerer.FacePoint(snap, target.Position, dtSeconds);
            }

            default:
                return ControlCommand.Idle;
        }
    }

    private void PersistLiveEpisode(List<LiveTransition> episode)
    {
        if (string.IsNullOrEmpty(_experienceLogPath)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_experienceLogPath)!);
            var line = JsonSerializer.Serialize(new
            {
                timestamp = DateTimeOffset.UtcNow,
                steps = episode.Count,
                totalReward = episode.Sum(t => t.Reward),
                transitions = episode,
            });
            File.AppendAllText(_experienceLogPath, line + Environment.NewLine);
        }
        catch
        {
            // Non-fatal telemetry logging failure
        }
    }

    private static bool IsHollowMeleeThreat(EnemyState e, AttackDatabase attacks)
    {
        if (e.AnimId <= 0) return false;
        // DSR reports weapon-offset-stripped anim 3000/3001 on Hollow Archers (1810112 / 1810104) while firing
        // bow shots whose true arrow release is 1.767s (NOT sword 3000's 0.967s)!
        // Hold shield up through the entire release window [1.10s..2.15s] so point-blank arrows bounce off for 0 HP!
        var isKnownArcher = e.EntityId is AsylumConstants.HollowArcherEntityId or AsylumConstants.HollowF2BalconyGuardEntityId;
        if (isKnownArcher && (e.AnimId is 3000 or 3001 or (>= 23000 and <= 23010)))
        {
            return e.AnimElapsedSeconds is >= 1.10f and <= 2.15f;
        }
        if (attacks.TryGetHollowAttack(e.AnimId, out var ha))
        {
            if (ha.IsProjectile && (ha.FirstHitStart - e.AnimElapsedSeconds) > 0.35f)
                return false;
            // Cover the ENTIRE melee windup & late active frames (Hollow 3004 overhead/lunge hits past base 0.967s!)
            // so we NEVER drop our 100%-physical shield mid-swing!
            return e.AnimElapsedSeconds <= MathF.Max(ha.LastHitEnd + 0.45f, 1.55f);
        }
        // Fallback for unmapped melee Hollow animations in 3000..3010
        return e.AnimId is >= 3000 and <= 3010 && e.AnimElapsedSeconds < 1.85f;
    }

    private static Vec3 ClampArena(Vec3 p) =>
        new(Math.Clamp(p.X, -7.0f, 13.0f), p.Y, Math.Clamp(p.Z, -31.0f, -6.5f));

    private static Vec3 PickFarthestArenaCorner(Vec3 bossPos, float y)
    {
        ReadOnlySpan<Vec3> corners =
        [
            new(-5.5f, y, -8.5f),
            new(11.5f, y, -8.5f),
            new(-5.5f, y, -29.0f),
            new(11.5f, y, -29.0f),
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
}
