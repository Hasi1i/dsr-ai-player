using DsrAi.Core;
using DsrAi.Input;
using DsrAi.RL;

namespace DsrAi.Brain;

/// <summary>
/// Top-level 60 Hz autonomous agent that plays Dark Souls Remastered from the Undead Asylum
/// starting cell all the way through defeating the Asylum Demon and getting carried by the
/// Giant Crow to Firelink Shrine.
/// </summary>
public sealed class AsylumAgent
{
    private readonly NavigationBehavior _nav;
    private readonly CameraSteerer _steerer;
    private readonly AttackDatabase _attackDb;
    private readonly HollowCombatBehavior _hollowCombat;
    private readonly AsylumDemonBossAI _bossAi;
    private readonly NeuralCombatController? _neuralCombat;
    private readonly ArrowDodgeDetector _arrowDodge = new();
    private bool _neuralInHollowFight;
    private bool _neuralInBossFight;
    private bool _oocDoubleChugArmed;
    private double _oocDoubleChugFireAt;
    private double _oocDoubleChugDeadline;
    private int _oocDoubleChugInitialEstus;
    private int _oocDoubleChugs;

    private AsylumPhase _lastPhase = AsylumPhase.WaitingForGame;
    private double _phaseEnteredTime;
    private double _lastInteractTime = -99;
    private double _lastPopupDismissTime = -99;
    private double _dismissPopupUntil = -99;
    private double _lastOutOfCombatHealTime = -99;
    private double _faceStuckSince = -1;
    private double _interactStuckSince = -1;
    private double _interactRecoverUntil = -99;
    private double _lastUnlockCameraTime = -99;
    private double _lastStanceToggleTime = -99;
    private double _lastEquipSwapTime = -99;
    private double _equipEnteredTime = -99;
    private int _equipMenuStep;
    private int _equipRetryCount;
    private int _equipSubPhase; // 0=OpenMenu, 1=EquipRH, 2=EquipLH, 3=ReEquipRH, 4=Close, 5=StripArmor
    private int _equipDownTries;
    private int _equipDownSent;
    private bool _equipSlotOpened;
    private int _equipArmorSlotIdx;
    private int _equipArmorSlotTries;
    private bool _equipArmorNeedExtraDown;
    private int _rhBeforeMenuRight = -1;
    private double _armorStripEnteredTime = -99;
    private double _lastArmorStripTime = -99;
    private int _armorStripSubPhase; // 0=OpenMenu, 1=MoveToHead, 2=StripSlots, 3=Close
    private int _armorStripMenuStep;
    private int _armorStripSlotIdx;
    private int _armorStripSlotTries;
    private int _armorStripRetryCount;
    private int _armorRhBeforeMenuRight = -1;
    private bool _armorStripGaveUp;
    private bool _boulderTriggered;
    private bool _weaponLootAttempted;
    private bool _shieldLootAttempted;
    private bool _weaponEquipGaveUp;
    private double _weaponInteractStarted = -1;
    private double _shieldInteractStarted = -1;
    private double _shieldArrowWaitStart = -1;
    private bool _f2LeashRetreating;
    private double _f2LeashRetreatUntil = -99;
    private double _f2LeashWaitUntil = -99;
    private int _f2LeashPulls;

    public AsylumPhase CurrentPhase => _lastPhase;
    public int DeathsObserved { get; private set; }
    private bool _wasDead;

    public bool UsingNeuralCombat => _neuralCombat is not null;
    public int LiveCombatEpisodesFineTuned => _neuralCombat?.LiveEpisodesFineTuned ?? 0;
    public int ArrowsDodged => _arrowDodge.ArrowsDodgedCount;
    public int DoubleChugsExecuted => (_neuralCombat?.DoubleChugsExecuted ?? 0) + _oocDoubleChugs;

    public AsylumAgent(
        NavPathfinder pathfinder,
        AttackDatabase attackDatabase,
        CameraSteerer steerer,
        NeuralCombatController? neuralCombat = null)
    {
        _steerer = steerer;
        _attackDb = attackDatabase;
        _nav = new NavigationBehavior(pathfinder, steerer);
        _hollowCombat = new HollowCombatBehavior(attackDatabase, steerer);
        _bossAi = new AsylumDemonBossAI(attackDatabase, steerer);
        _neuralCombat = neuralCombat;
    }

    /// <summary>
    /// Resets all per-episode navigation, phase, combat, and counter state when a fresh
    /// practice save is swapped in — preserving the PPO neural network weights across runs.
    /// </summary>
    public void ResetForNewRun(Vec3? startPos = null, double nowSeconds = 0.0)
    {
        _nav.ClearPath();
        _bossAi.Reset();
        _arrowDodge.ResetForNewRun();
        _neuralCombat?.ResetForNewRun();
        if (startPos.HasValue)
            _steerer.Reset(startPos.Value, nowSeconds);

        _lastPhase = AsylumPhase.WaitingForGame;
        _phaseEnteredTime = nowSeconds;
        _neuralInHollowFight = false;
        _neuralInBossFight = false;
        _oocDoubleChugArmed = false;
        _oocDoubleChugs = 0;
        _lastInteractTime = -99;
        _lastPopupDismissTime = -99;
        _dismissPopupUntil = -99;
        _lastOutOfCombatHealTime = -99;
        _faceStuckSince = -1;
        _interactStuckSince = -1;
        _interactRecoverUntil = -99;
        _lastUnlockCameraTime = -99;
        _lastStanceToggleTime = -99;
        _lastEquipSwapTime = -99;
        _equipEnteredTime = -99;
        _equipMenuStep = 0;
        _equipRetryCount = 0;
        _equipSubPhase = 0;
        _equipDownTries = 0;
        _equipDownSent = 0;
        _equipSlotOpened = false;
        _equipArmorSlotIdx = 0;
        _equipArmorSlotTries = 0;
        _equipArmorNeedExtraDown = false;
        _rhBeforeMenuRight = -1;
        _armorStripEnteredTime = -99;
        _lastArmorStripTime = -99;
        _armorStripSubPhase = 0;
        _armorStripMenuStep = 0;
        _armorStripSlotIdx = 0;
        _armorStripSlotTries = 0;
        _armorStripRetryCount = 0;
        _armorRhBeforeMenuRight = -1;
        _armorStripGaveUp = false;
        _boulderTriggered = false;
        _weaponLootAttempted = false;
        _shieldLootAttempted = false;
        _weaponEquipGaveUp = false;
        _weaponInteractStarted = -1;
        _shieldInteractStarted = -1;
        _shieldArrowWaitStart = -1;
        _f2LeashRetreating = false;
        _f2LeashRetreatUntil = -99;
        _f2LeashWaitUntil = -99;
        _f2LeashPulls = 0;
        DeathsObserved = 0;
        _wasDead = false;
    }

    public AgentDecision Tick(GameSnapshot snap, float dtSeconds)
    {
        if (snap.Status != ConnectionStatus.InGame)
        {
            return new AgentDecision(AsylumPhase.WaitingForGame, snap.Detail, null, ControlCommand.Idle);
        }

        _steerer.UpdateObservation(snap, dtSeconds);

        // Track deaths cleanly so boss AI & pathfinder reset on respawn
        if (snap.Player.IsDead && !_wasDead)
        {
            DeathsObserved++;
            _wasDead = true;
            _nav.ClearPath();
            _bossAi.Reset();
            _neuralCombat?.OnEpisodeEnded(victory: false, playerDied: true);
            _neuralInBossFight = false;
            _neuralInHollowFight = false;
            _oocDoubleChugArmed = false;
            _arrowDodge.Reset();
            _boulderTriggered = false;
        }
        else if (!snap.Player.IsDead && _wasDead)
        {
            _wasDead = false;
            _steerer.Reset(snap.Player.Position, snap.TimestampSeconds);
            _nav.ClearPath();
        }

        var equipInProgress = (_equipMenuStep > 0 || _equipSubPhase > 0) && !_weaponEquipGaveUp;
        var armorStripInProgress = (_armorStripMenuStep > 0 || _armorStripSubPhase > 0) && !_armorStripGaveUp;
        var phase = AsylumGoalResolver.Resolve(snap, _weaponLootAttempted, _shieldLootAttempted, _weaponEquipGaveUp, equipInProgress, _armorStripGaveUp, armorStripInProgress);
        if (phase != _lastPhase)
        {
            var prevPhase = _lastPhase;
            _lastPhase = phase;
            _phaseEnteredTime = snap.TimestampSeconds;
            _faceStuckSince = -1;
            _interactStuckSince = -1;
            _interactRecoverUntil = -99;
            _nav.ClearPath();
            if (phase == AsylumPhase.ExecutePlungingAttack || phase == AsylumPhase.FightAsylumDemon)
                _bossAi.Reset();
            if (phase == AsylumPhase.EquipRealWeapon)
            {
                _equipEnteredTime = snap.TimestampSeconds;
                _lastEquipSwapTime = snap.TimestampSeconds;
            }
            if (phase == AsylumPhase.UnequipArmorForFastRoll)
            {
                _armorStripEnteredTime = snap.TimestampSeconds;
                _lastArmorStripTime = snap.TimestampSeconds;
            }
            if (prevPhase == AsylumPhase.FightAsylumDemon && snap.Flags.AsylumDemonDefeated && _neuralInBossFight)
            {
                _neuralCombat?.OnEpisodeEnded(victory: true, playerDied: false);
                _neuralInBossFight = false;
            }
            else if (prevPhase != AsylumPhase.FightAsylumDemon && _neuralInHollowFight
                && phase != AsylumPhase.TraverseHallwayFog && phase != AsylumPhase.UnlockF2EastDoor && phase != AsylumPhase.TraverseBossFogGate)
            {
                _neuralCombat?.OnEpisodeEnded(victory: !snap.Player.IsDead, playerDied: snap.Player.IsDead);
                _neuralInHollowFight = false;
            }
            // Suppress anti-stuck rollback during bonfire-lighting, door-opening, and fog-gate animations!
            if (prevPhase is AsylumPhase.LightCourtyardBonfire or AsylumPhase.LightSecondBonfire
                or AsylumPhase.UnlockCellDoor or AsylumPhase.OpenDoubleDoors
                or AsylumPhase.TraverseHallwayFog or AsylumPhase.UnlockF2EastDoor or AsylumPhase.OpenExitDoors)
            {
                _steerer.SuppressAntiStuckUntil(snap.TimestampSeconds + 3.4);
            }
            // After unlocking a keyed door or picking up an item, dismiss DSR's "Used Key" / item OK popup
            if (prevPhase is AsylumPhase.LootCellKey or AsylumPhase.UnlockCellDoor or AsylumPhase.LootClassShield
                or AsylumPhase.LootClassWeapon or AsylumPhase.UnlockF2EastDoor or AsylumPhase.OpenExitDoors)
            {
                _dismissPopupUntil = snap.TimestampSeconds + 2.2;
            }
        }

        // If sitting at a bonfire (Anim 7700..7730) or stuck in bonfire rest menu, back out cleanly!
        if (snap.Player.AnimId is >= 7700 and <= 7730)
        {
            var cancel = TryPulsePopupDismiss(snap.TimestampSeconds, 0.8);
            return new AgentDecision(phase, "ExitBonfireMenu", null, new ControlCommand { TapMenuCancel = cancel });
        }

        // Briefly dismiss any lingering "Used Key" / item pickup popup while moving
        // (NEVER inject Enter during EquipRealWeapon — it can double-confirm inside the RH1 slot and unequip the weapon!)
        var autoConfirmPopup = snap.TimestampSeconds < _dismissPopupUntil
            && phase is not AsylumPhase.FightAsylumDemon
            and not AsylumPhase.ExecutePlungingAttack
            and not AsylumPhase.EquipRealWeapon
            and not AsylumPhase.UnequipArmorForFastRoll
            && TryPulsePopupDismiss(snap.TimestampSeconds, 0.75);

        // Advance blocking item-pickup banners / dialog prompts outside active boss combat & equipment menus
        if (snap.IsDialogOrMenuOpen && phase is not AsylumPhase.FightAsylumDemon and not AsylumPhase.TalkToOscar
            and not AsylumPhase.EquipRealWeapon and not AsylumPhase.UnequipArmorForFastRoll)
        {
            var confirm = TryPulseInteract(snap.TimestampSeconds, 0.55);
            return new AgentDecision(phase, "DismissDialog", null, new ControlCommand { TapInteract = confirm, TapMenuConfirm = confirm });
        }

        var (subState, cmd) = phase switch
        {
            AsylumPhase.ArrivedAtFirelinkShrine => ("VICTORY: Arrived at Firelink Shrine!", ControlCommand.Idle),
            AsylumPhase.DeadRecovering => ("Respawning at bonfire...", ControlCommand.Idle),
            AsylumPhase.UnequipArmorForFastRoll => HandleUnequipArmorForFastRoll(snap),
            AsylumPhase.LootCellKey => HandleApproachAndInteract(snap, dtSeconds, AsylumConstants.CellKeyCorpse, AsylumConstants.CellKeyCorpse, "LootCellKey", interactDist: 1.7f),
            AsylumPhase.UnlockCellDoor => HandleApproachAndInteract(snap, dtSeconds, AsylumConstants.CellDoorApproach, AsylumConstants.CellDoor, "UnlockCellDoor", interactDist: 1.6f),
            AsylumPhase.ClimbCourtyardLadder => HandleCourtyardLadder(snap, dtSeconds),
            AsylumPhase.LightCourtyardBonfire => HandleApproachAndInteract(snap, dtSeconds, AsylumConstants.CourtyardBonfireApproach, AsylumConstants.CourtyardBonfire, "LightCourtyardBonfire", interactDist: 1.8f),
            AsylumPhase.OpenDoubleDoors => HandleDoubleDoors(snap, dtSeconds),
            AsylumPhase.EscapeAsylumDemonFirstTime => HandleFirstEncounterEscape(snap, dtSeconds),
            AsylumPhase.LightSecondBonfire => HandleApproachAndInteract(snap, dtSeconds, AsylumConstants.SecondBonfireApproach, AsylumConstants.SecondBonfire, "LightSecondBonfire", interactDist: 1.8f),
            AsylumPhase.LootClassShield => HandleTimedLoot(snap, dtSeconds, AsylumConstants.ShieldPickup, "LootShield", ref _shieldInteractStarted, ref _shieldLootAttempted),
            AsylumPhase.LootClassWeapon => HandleTimedLoot(snap, dtSeconds, AsylumConstants.WeaponPickup, "LootWeapon", ref _weaponInteractStarted, ref _weaponLootAttempted),
            AsylumPhase.EquipRealWeapon => HandleEquipWeapon(snap),
            AsylumPhase.TraverseHallwayFog => HandleHallwayFogApproach(snap, dtSeconds),
            AsylumPhase.TriggerBoulderTrap => HandleBoulderTrap(snap, dtSeconds),
            AsylumPhase.TalkToOscar => HandleOscarDialogue(snap, dtSeconds),
            AsylumPhase.UnlockF2EastDoor => HandleCombatAwareInteract(snap, dtSeconds, AsylumConstants.F2EastDoorApproach, AsylumConstants.F2EastDoor, "UnlockF2EastDoor", interactDist: 1.7f),
            AsylumPhase.TraverseBossFogGate => HandleBossFogApproach(snap, dtSeconds),
            AsylumPhase.ExecutePlungingAttack => HandlePlungingAttack(snap, dtSeconds),
            AsylumPhase.FightAsylumDemon => HandleBossFight(snap, dtSeconds),
            AsylumPhase.OpenExitDoors => HandleApproachAndInteract(snap, dtSeconds, AsylumConstants.ExitDoorsApproach, AsylumConstants.ExitDoors, "OpenExitDoors", interactDist: 2.0f),
            AsylumPhase.WalkToCrowCliff => HandleWalkToCrowCliff(snap, dtSeconds),
            _ => ("Idle", ControlCommand.Idle),
        };

        if (autoConfirmPopup)
            cmd = cmd with { TapMenuConfirm = true };

        // Return from 2H to 1H + Shield outside the boss fight (e.g. after respawning from a boss plunge!)
        // so non-boss Hollow combat can always raise the equipped shield cleanly.
        var hasEquippedShield = snap.Player.LeftWeaponId != 0 && snap.Player.LeftWeaponId != 900000;
        if (snap.Player.IsTwoHanding
            && hasEquippedShield
            && phase is not AsylumPhase.ExecutePlungingAttack
            and not AsylumPhase.FightAsylumDemon
            and not AsylumPhase.EquipRealWeapon
            and not AsylumPhase.UnequipArmorForFastRoll
            and not AsylumPhase.DeadRecovering
            and not AsylumPhase.ArrivedAtFirelinkShrine
            && snap.Player.AnimId == 0
            && !snap.IsDialogOrMenuOpen
            && !cmd.TapTwoHand
            && snap.TimestampSeconds - _lastStanceToggleTime > 1.5)
        {
            _lastStanceToggleTime = snap.TimestampSeconds;
            cmd = cmd with { TapTwoHand = true };
        }

        // Cleanly release Lock-On whenever we are NOT actively fighting an enemy
        // (uses live LockTgtManImp IsLockedOn so navigation & door/fog interactions never fight a locked camera!)
        var inActiveCombat = _neuralInBossFight || _neuralInHollowFight || phase == AsylumPhase.FightAsylumDemon;
        if (!inActiveCombat
            && snap.Camera.IsLockedOn
            && !cmd.TapLockOn
            && snap.TimestampSeconds - _lastUnlockCameraTime > 0.65)
        {
            _lastUnlockCameraTime = snap.TimestampSeconds;
            cmd = cmd with { TapLockOn = true };
        }

        // Out-of-combat chained double-chug Estus completion
        if (_oocDoubleChugArmed)
        {
            var now = snap.TimestampSeconds;
            var hitstun = snap.Player.AnimId is >= 2000 and <= 2999;
            if (hitstun || snap.Player.IsDead || snap.Inventory.EstusCharges <= 0 || now > _oocDoubleChugDeadline)
            {
                _oocDoubleChugArmed = false;
            }
            else if (now >= _oocDoubleChugFireAt || snap.Player.AnimId == 7586)
            {
                if (snap.Player.AnimId is >= 7585 and <= 7587 || snap.Inventory.EstusCharges < _oocDoubleChugInitialEstus || now >= _oocDoubleChugFireAt + 0.20)
                {
                    _oocDoubleChugArmed = false;
                    _lastOutOfCombatHealTime = now;
                    _oocDoubleChugs++;
                    return new AgentDecision(phase, "Estus:DoubleChug2", _nav.CurrentWaypoint, new ControlCommand { TapUseItem = true });
                }
            }
            else
            {
                return new AgentDecision(phase, "Estus:ChainWait", _nav.CurrentWaypoint, ControlCommand.Idle);
            }
        }

        // Two-stage arrow evasion across hallways & corridors:
        //   Stage 1 (tta <= 0.72s): stop sprinting cleanly (prevents DS1 Sprint-Jump & swallowed Space!) + raise shield if equipped
        //   Stage 2 (tta <= 0.26s): crisp i-frame roll cleanly through the incoming arrow!
        if (phase is not AsylumPhase.EquipRealWeapon
            and not AsylumPhase.UnequipArmorForFastRoll
            and not AsylumPhase.TalkToOscar
            and not AsylumPhase.ClimbCourtyardLadder
            and not AsylumPhase.ExecutePlungingAttack
            and not AsylumPhase.FightAsylumDemon
            and not AsylumPhase.DeadRecovering
            and not AsylumPhase.ArrivedAtFirelinkShrine)
        {
            _arrowDodge.EvaluateIncomingArrow(snap, _attackDb, out var arrowGuard, out var arrowRoll, out var arrowReason);
            var canShieldBlockArrow = AsylumConstants.StartingClassShields.Contains(snap.Player.LeftWeaponId)
                && !snap.Player.IsTwoHanding
                && snap.Player.Stamina >= 16;
            // While actively fighting melee Hollows with our 100%-physical shield equipped, BLOCK incoming arrows
            // instead of rolling (rolling drops our shield in front of melee Hollow swings in the F2 corridor!).
            if (_neuralInHollowFight && canShieldBlockArrow && (arrowRoll || arrowGuard))
            {
                cmd = cmd with { Sprint = false, Block = true, TapRoll = false };
                if (arrowRoll)
                    subState = $"{subState}|ShieldArrow";
            }
            else if (arrowRoll)
            {
                var fwd = MathF.Abs(cmd.MoveForward) > 0.2f || MathF.Abs(cmd.MoveRight) > 0.2f ? cmd.MoveForward : 1f;
                cmd = cmd with { MoveForward = fwd, Sprint = false, Block = false, TapRoll = true };
                subState = $"{subState}|{arrowReason}";
            }
            else if (arrowGuard)
            {
                cmd = cmd with { Sprint = false, Block = cmd.Block || canShieldBlockArrow };
            }
        }

        return new AgentDecision(phase, subState, _nav.CurrentWaypoint, cmd);
    }

    private (string, ControlCommand) HandleApproachAndInteract(
        GameSnapshot snap,
        float dtSeconds,
        Vec3 approachPos,
        Vec3 lookTarget,
        string label,
        float interactDist = 1.6f,
        bool sprint = true)
    {
        var pos = snap.Player.Position;
        var distToApproach = pos.PlanarDistanceTo(approachPos);
        var distToObject = pos.PlanarDistanceTo(lookTarget);
        var vert = MathF.Abs(pos.Y - lookTarget.Y);

        // If an interact attempt stalled >3.5s without advancing the phase (e.g. off-center against a door hinge),
        // briefly step back to re-center on approachPos before re-approaching!
        if (snap.TimestampSeconds < _interactRecoverUntil)
        {
            return ($"{label}:Recenter", _steerer.SteerToward(snap, approachPos, dtSeconds, sprint: false));
        }

        // Must be close to the actual object (<= interactDist) OR right on top of the approach point (<= 0.75m)
        var inRange = vert < 2.2f && (distToObject <= interactDist || (distToApproach <= 0.75f && distToObject <= interactDist + 0.6f));
        if (inRange)
        {
            var faceCmd = _steerer.FacePoint(snap, lookTarget, dtSeconds);
            var targetYaw = Math3D.YawBetween(pos, lookTarget);
            var yawErr = MathF.Abs(Math3D.AngleDelta(_steerer.EffectiveCameraYaw, targetYaw));
            var bodyYawErr = MathF.Abs(Math3D.AngleDelta(snap.Player.FacingYaw, targetYaw));
            if (yawErr < 0.55f || distToObject < 0.9f)
            {
                _faceStuckSince = -1;
                if (_interactStuckSince < 0) _interactStuckSince = snap.TimestampSeconds;
                var interactDur = snap.TimestampSeconds - _interactStuckSince;
                if (interactDur > 3.8 && snap.Player.AnimId == 0)
                {
                    _interactStuckSince = -1;
                    _interactRecoverUntil = snap.TimestampSeconds + 1.1;
                    return ($"{label}:RecenterStart", _steerer.SteerToward(snap, approachPos, dtSeconds, sprint: false) with { TapMenuConfirm = true });
                }

                var tap = TryPulseInteract(snap.TimestampSeconds, 0.75);
                // Gently nudge forward if >1.15m away OR if the character body isn't facing the door/bonfire yet.
                // Never hold WalkSlow (LeftAlt) alongside E/W here — Alt+E/Alt+W sends WM_SYSCHAR and plays Windows 11's Background.wav ding!
                var needBodyTurn = yawErr < 0.45f && bodyYawErr > 0.55f;
                var nudge = distToObject > 1.15f ? 0.55f : (needBodyTurn ? 0.40f : 0f);
                return ($"{label}:Interact", faceCmd with { MoveForward = nudge, TapInteract = tap });
            }

            // Guard against lingering Lock-On preventing camera rotation toward fog gate / door!
            if (_faceStuckSince < 0) _faceStuckSince = snap.TimestampSeconds;
            var faceStuckDur = snap.TimestampSeconds - _faceStuckSince;
            if (faceStuckDur > 0.70 && snap.TimestampSeconds - _lastUnlockCameraTime > 1.4)
            {
                _lastUnlockCameraTime = snap.TimestampSeconds;
                return ($"{label}:UnlockCam", faceCmd with { TapLockOn = true });
            }
            if (faceStuckDur > 1.15)
            {
                var tap = TryPulseInteract(snap.TimestampSeconds, 0.75);
                var nudge = distToObject > 1.0f ? 0.55f : 0f;
                return ($"{label}:ForceInteract", faceCmd with { MoveForward = nudge, TapInteract = tap });
            }
            return ($"{label}:Face", faceCmd);
        }

        _faceStuckSince = -1;
        _interactStuckSince = -1;

        // Within 3m of the approach point, steer directly toward the approach point at walking speed for precision
        if (distToApproach < 2.8f && vert < 2.2f)
            return ($"{label}:CloseIn({distToObject:F1}m)", _steerer.SteerToward(snap, approachPos, dtSeconds, sprint: false));

        return ($"{label}:Nav({distToApproach:F1}m)", _nav.NavigateTo(snap, approachPos, dtSeconds, sprint: sprint));
    }

    private (string, ControlCommand) HandleCourtyardLadder(GameSnapshot snap, float dtSeconds)
    {
        var pos = snap.Player.Position;
        var distToBase = pos.PlanarDistanceTo(AsylumConstants.LadderBase);

        // In Dark Souls 1, ladder animations are 7000..7099 (e.g., 7030 = ladder idle, 7031/7032 = climb up).
        // Once mounted on the ladder, HOLD W continuously without tapping Interact until we clear the top!
        var onLadderAnim = snap.Player.AnimId is >= 7000 and <= 7099;
        if (onLadderAnim || snap.Flags.OnCourtyardLadder || (distToBase < 1.25f && pos.Y > 189.80f))
        {
            return ($"Ladder:Climbing(Y={pos.Y:F2},anim={snap.Player.AnimId})", new ControlCommand { MoveForward = 1f });
        }

        if (distToBase <= 1.85f && MathF.Abs(pos.Y - AsylumConstants.LadderBase.Y) < 1.5f)
        {
            var face = _steerer.FacePoint(snap, AsylumConstants.LadderBase, dtSeconds);
            var yawErr = MathF.Abs(Math3D.AngleDelta(_steerer.EffectiveCameraYaw, Math3D.YawBetween(pos, AsylumConstants.LadderBase)));
            if (yawErr < 0.55f)
            {
                var tap = TryPulseInteract(snap.TimestampSeconds, 0.95);
                return ("Ladder:Grab", face with { MoveForward = distToBase > 0.75f ? 0.6f : 0f, TapInteract = tap });
            }
            return ("Ladder:FaceBase", face);
        }

        // Pass cleanly through the center of the stone archway (Z=23.6) before heading to the ladder base (Z=22.1)
        // so string-pulled A* never clips the archway pillar corner at (-8.96, 189.59, 21.98)!
        if (pos.X < -7.4f)
        {
            var archCenter = new Vec3(-6.80f, 189.55f, 23.60f);
            return ($"Ladder:NavArch({pos.PlanarDistanceTo(archCenter):F1}m)", _nav.NavigateTo(snap, archCenter, dtSeconds, sprint: true));
        }

        return ($"Ladder:Nav({distToBase:F1}m)", _nav.NavigateTo(snap, AsylumConstants.LadderApproach, dtSeconds, sprint: true));
    }

    private (string, ControlCommand) HandleDoubleDoors(GameSnapshot snap, float dtSeconds)
    {
        var pos = snap.Player.Position;
        // Once opened (or while pushing through), step straight into the hall to trigger the first encounter
        if (snap.Flags.DoubleDoorsOpened)
        {
            return ("DoubleDoors:EnterHall", _steerer.SteerToward(snap, new Vec3(3.2f, 198.1f, -12.0f), dtSeconds, sprint: true));
        }
        return HandleApproachAndInteract(snap, dtSeconds, AsylumConstants.DoubleDoorsApproach, AsylumConstants.DoubleDoors, "DoubleDoors", interactDist: 1.8f);
    }

    private (string, ControlCommand) HandleFirstEncounterEscape(GameSnapshot snap, float dtSeconds)
    {
        var pos = snap.Player.Position;
        // Wait briefly if door-opening animation hasn't moved us into the hall yet
        if (pos.Z > -5.5f)
            return ("FirstEscape:EnterHall", _steerer.SteerToward(snap, new Vec3(3.2f, 198.1f, -12.0f), dtSeconds, sprint: true));

        // Sprint straight across boss floor toward the left iron gate, then push through to trigger flag 11810312
        var target = pos.X < 13.8f ? AsylumConstants.LeftIronGate : AsylumConstants.LeftIronGateEscape;
        var demon = snap.FindAsylumDemon();
        var cmd = _nav.NavigateTo(snap, target, dtSeconds, sprint: true);

        // Emergency roll if Demon gets close while sprinting for the iron gate
        if (demon is not null && pos.PlanarDistanceTo(demon.Position) < 4.5f && snap.Player.Stamina >= 25 && (snap.TimestampSeconds - _phaseEnteredTime) > 1.2)
        {
            return ("FirstEscape:RollPastDemon", cmd with { TapRoll = true });
        }

        return ($"FirstEscape:SprintToGate(d={pos.PlanarDistanceTo(target):F1}m)", cmd);
    }

    private (string, ControlCommand) HandleTimedLoot(
        GameSnapshot snap,
        float dtSeconds,
        Vec3 lootPos,
        string label,
        ref double interactStarted,
        ref bool lootAttempted)
    {
        var pos = snap.Player.Position;
        var dist = pos.PlanarDistanceTo(lootPos);
        if (dist <= 1.8f && MathF.Abs(pos.Y - lootPos.Y) < 1.8f)
        {
            // At LootShield (30m down the archer hallway): wait for the archer's current arrow to pass/dodge first,
            // then press E IMMEDIATELY at +0.50s post-roll (while the next arrow is still ~2.0s away!).
            var bypassArrowWait = false;
            if (label == "LootShield")
            {
                var archerAlive = snap.Enemies.Any(e => e.EntityId == AsylumConstants.HollowArcherEntityId && e.IsAlive && e.AnimId >= 0);
                if (archerAlive)
                {
                    if (_shieldArrowWaitStart < 0) _shieldArrowWaitStart = snap.TimestampSeconds;
                    var waited = snap.TimestampSeconds - _shieldArrowWaitStart;
                    var sinceCleared = snap.TimestampSeconds - _arrowDodge.LastArrowClearedTime;
                    var arrowJustCleared = sinceCleared is >= 0.50 and <= 1.75;
                    if (!arrowJustCleared && waited < 4.8)
                    {
                        return ($"{label}:WaitPostArrow({waited:F1}s)", _steerer.FacePoint(snap, lootPos, dtSeconds));
                    }
                    // Once we just rolled an arrow, immediately grab the Shield — don't let the next arrow's
                    // ~2.0s draw/flight timer lock out the E press!
                    bypassArrowWait = arrowJustCleared;
                }
            }
            // Don't start the item-pickup kneel right as an imminent arrow is about to arrive (tta <= 1.35s)!
            if (!bypassArrowWait && _arrowDodge.LastImminentImpactSeconds <= 1.35f)
            {
                return ($"{label}:WaitArrow({(_arrowDodge.LastImminentImpactSeconds):F2}s)", _steerer.FacePoint(snap, lootPos, dtSeconds));
            }
            // Start the 3.5s interact timeout ONLY once we're actually allowed to press E (never during arrow wait!)
            if (interactStarted < 0) interactStarted = snap.TimestampSeconds;
            if (snap.TimestampSeconds - interactStarted > 3.5)
            {
                lootAttempted = true;
                return ($"{label}:Done", ControlCommand.Idle);
            }
            var tap = TryPulseInteract(snap.TimestampSeconds, 0.75);
            return ($"{label}:Pickup", _steerer.FacePoint(snap, lootPos, dtSeconds) with { TapInteract = tap });
        }

        // Sprint straight up the archer hallway — ArrowDodgeDetector rolls cleanly through incoming arrows!
        return ($"{label}:Nav({dist:F1}m)", _nav.NavigateTo(snap, lootPos, dtSeconds, sprint: true));
    }

    private (string, ControlCommand) HandleUnequipArmorForFastRoll(GameSnapshot snap)
    {
        var now = snap.TimestampSeconds;
        var p = snap.Player;

        // Wait 0.45s after spawn before opening Start Menu so DSR finishes load-in control unlock
        if (_armorStripSubPhase == 0 && _armorStripMenuStep == 0 && _armorStripEnteredTime >= 0 && now - _armorStripEnteredTime < 0.45)
            return ($"StripArmor:WaitSettle(H={p.HeadArmorId},C={p.ChestArmorId})", ControlCommand.Idle);

        if (now - _lastArmorStripTime < 0.45)
            return ($"StripArmor:P{_armorStripSubPhase}S{_armorStripMenuStep}(slot={_armorStripSlotIdx})", ControlCommand.Idle);

        _lastArmorStripTime = now;

        // Closed-loop, live-memory-verified DSR 1.3.1.0 Armor Stripper for <25% Fast Roll (13 i-frames + faster sprint!):
        //   Equipment Overview grid (verified live):
        //     Row 0: [RH1]  [RH2]
        //     Row 1: [LH1]  [LH2]
        //     Row 2: [Head] [Chest] [Hands] [Legs]  -> [F] (TapMenuUnequip) removes each piece straight to 900000..903000!
        switch (_armorStripSubPhase)
        {
            case 0: // Open Start Menu -> Equipment tab -> Enter Equipment (cursor lands on RH1)
            {
                var step = _armorStripMenuStep++;
                switch (step)
                {
                    case 0:
                        return ("StripArmor:OpenStartMenu", new ControlCommand { TapMenuOpen = true });
                    case 1:
                        _armorRhBeforeMenuRight = p.RightWeaponId;
                        return ("StripArmor:SelectEquipmentTab", new ControlCommand { TapMenuRight = true });
                    case 2:
                        if (_armorRhBeforeMenuRight > 0 && _armorRhBeforeMenuRight != 900000 && p.RightWeaponId != _armorRhBeforeMenuRight)
                        {
                            _armorStripMenuStep = 0;
                            _armorRhBeforeMenuRight = -1;
                            return ("StripArmor:UndoRH2Toggle", new ControlCommand { TapMenuRight = true });
                        }
                        _armorStripSubPhase = 1;
                        _armorStripMenuStep = 0;
                        return ("StripArmor:EnterEquipment", new ControlCommand { TapInteract = true });
                    default:
                        _armorStripSubPhase = 1;
                        _armorStripMenuStep = 0;
                        return ("StripArmor:EnterEquipment", ControlCommand.Idle);
                }
            }

            case 1: // Move cursor Down x2 from RH1 -> LH1 -> Head
            {
                if (!p.HasArmorEquipped)
                {
                    _armorStripSubPhase = 3;
                    return ("StripArmor:AlreadyNaked->Close", new ControlCommand { TapMenuOpen = true });
                }

                var step = _armorStripMenuStep++;
                if (step == 0)
                    return ("StripArmor:MoveRH1ToLH1", new ControlCommand { TapMenuDown = true });

                _armorStripSubPhase = 2;
                _armorStripSlotIdx = 0;
                _armorStripSlotTries = 0;
                return ("StripArmor:MoveLH1ToHead", new ControlCommand { TapMenuDown = true });
            }

            case 2: // Sweep [0:Head, 1:Chest, 2:Hands, 3:Legs] tapping F (TapMenuUnequip) & verifying live bare IDs!
            {
                if (!p.HasArmorEquipped)
                {
                    _armorStripSubPhase = 3;
                    return ("StripArmor:AllNaked->Close", new ControlCommand { TapMenuOpen = true });
                }

                var slotEquipped = IsArmorSlotEquipped(p, _armorStripSlotIdx);
                if (slotEquipped && _armorStripSlotTries < 2)
                {
                    _armorStripSlotTries++;
                    return ($"StripArmor:UnequipSlot{_armorStripSlotIdx}(try={_armorStripSlotTries})", new ControlCommand { TapMenuUnequip = true });
                }

                if (_armorStripSlotIdx < 3)
                {
                    _armorStripSlotIdx++;
                    _armorStripSlotTries = 0;
                    return ($"StripArmor:NextSlot{_armorStripSlotIdx}", new ControlCommand { TapMenuRight = true });
                }

                _armorStripSubPhase = 3;
                return ("StripArmor:SweepDone->Close", new ControlCommand { TapMenuOpen = true });
            }

            default: // Menu closed — verify naked fast-roll state!
            {
                if (p.HasArmorEquipped && _armorStripRetryCount < 1)
                {
                    _armorStripRetryCount++;
                    _armorStripSubPhase = 0;
                    _armorStripMenuStep = 0;
                    _armorStripSlotIdx = 0;
                    _armorStripSlotTries = 0;
                    return ($"StripArmor:Retry{_armorStripRetryCount}", ControlCommand.Idle);
                }

                _armorStripGaveUp = true;
                return ($"StripArmor:Done(Naked={!p.HasArmorEquipped})", ControlCommand.Idle);
            }
        }
    }

    private static bool IsArmorSlotEquipped(PlayerState p, int slotIdx) => slotIdx switch
    {
        0 => p.HasHeadArmor,
        1 => p.HasChestArmor,
        2 => p.HasHandsArmor,
        3 => p.HasLegsArmor,
        _ => false,
    };

    private (string, ControlCommand) HandleEquipWeapon(GameSnapshot snap)
    {
        var now = snap.TimestampSeconds;
        var rhOk = AsylumConstants.StartingClassMainWeapons.Contains(snap.Player.RightWeaponId);
        var needShield = snap.Inventory.HasShield;
        var lhOk = !needShield || AsylumConstants.StartingClassShields.Contains(snap.Player.LeftWeaponId);

        // CRITICAL TIMING GUARD: Wait 0.80s upon entering EquipRealWeapon so the LootWeapon 'E' keypress
        // finishes releasing completely before we tap 'E' to dismiss the item pickup banner!
        // Without this wait, SendInput sees 'E' still held, swallows the dismiss tap, then 'Esc' only closes
        // the banner instead of opening Start Menu, and 'RightArrow' toggles RH1 -> RH2 (empty fists)!
        if (_equipSubPhase == 0 && _equipMenuStep == 0 && _equipEnteredTime >= 0 && now - _equipEnteredTime < 0.80)
            return ($"EquipWeapon:WaitPickupSettle(RH={snap.Player.RightWeaponId},LH={snap.Player.LeftWeaponId})", ControlCommand.Idle);

        if (now - _lastEquipSwapTime < 0.55)
            return ($"EquipWeapon:P{_equipSubPhase}S{_equipMenuStep}(RH={snap.Player.RightWeaponId},LH={snap.Player.LeftWeaponId})", ControlCommand.Idle);

        _lastEquipSwapTime = now;

        // Closed-loop, live-memory-verified DSR 1.3.1.0 Equipment menu controller!
        // Works for ALL starting classes (Knight, Bandit, Warrior, Thief, etc.):
        //   - Detects if RightArrow toggled RH1->RH2 (proving Start Menu wasn't open) and self-recovers!
        //   - Verifies live RightWeaponId is StartingClassMainWeapons AND LeftWeaponId is StartingClassShields
        //     before closing the Equipment menu.
        switch (_equipSubPhase)
        {
            case 0: // Dismiss item banner -> Open Start Menu -> Equipment Tab -> Enter Equipment (cursor lands on RH1)
            {
                var step = _equipMenuStep++;
                switch (step)
                {
                    case 0:
                        return ("EquipWeapon:DismissBanner", new ControlCommand { TapInteract = true });
                    case 1:
                        return ("EquipWeapon:OpenStartMenu", new ControlCommand { TapMenuOpen = true });
                    case 2:
                        _rhBeforeMenuRight = snap.Player.RightWeaponId;
                        return ("EquipWeapon:SelectEquipmentTab", new ControlCommand { TapMenuRight = true });
                    case 3:
                        // Live verification: if pressing RightArrow changed RightWeaponId (e.g. 212000 -> 900000),
                        // the Start Menu was NOT open — RightArrow toggled RH1 -> RH2 in gameplay!
                        // Toggle RightArrow back to RH1 and restart menu open cleanly!
                        if (_rhBeforeMenuRight > 0 && _rhBeforeMenuRight != 900000 && snap.Player.RightWeaponId != _rhBeforeMenuRight)
                        {
                            _equipMenuStep = 0;
                            _rhBeforeMenuRight = -1;
                            return ("EquipWeapon:UndoRH2Toggle", new ControlCommand { TapMenuRight = true });
                        }
                        return AdvanceEquipPhase(1, "EquipWeapon:EnterEquipment", new ControlCommand { TapInteract = true });
                    default:
                        return AdvanceEquipPhase(1, "EquipWeapon:EnterEquipment", ControlCommand.Idle);
                }
            }

            case 1: // Cursor on RH1 -> verify live RightWeaponId is our class main weapon
            {
                if (rhOk)
                {
                    if (!needShield || lhOk)
                    {
                        if (snap.Player.HasArmorEquipped)
                        {
                            _equipArmorSlotIdx = 0;
                            _equipArmorSlotTries = 0;
                            _equipArmorNeedExtraDown = true; // RH1 -> Down -> LH1 -> Down -> Head
                            return AdvanceEquipPhase(5, "EquipWeapon:RHVerified->StripArmor", new ControlCommand { TapMenuDown = true });
                        }
                        return AdvanceEquipPhase(4, "EquipWeapon:RHVerified->Close", new ControlCommand { TapMenuOpen = true });
                    }
                    return AdvanceEquipPhase(2, "EquipWeapon:RHVerified->MoveToLH1", new ControlCommand { TapMenuDown = true });
                }

                if (!_equipSlotOpened)
                {
                    _equipSlotOpened = true;
                    _equipDownSent = 0;
                    _equipDownTries++;
                    if (_equipDownTries > 4)
                        return AdvanceEquipPhase(4, "EquipWeapon:RHGaveUp->Close", new ControlCommand { TapMenuOpen = true });
                    return ($"EquipWeapon:OpenRH1(try={_equipDownTries})", new ControlCommand { TapInteract = true });
                }

                // Inside RH1 picker — exact live-verified DSR 1.3.1.0 4-row Equipment list (sorted by weapon category/ID):
                //   Row 0: [Empty / Bare Fist (900000)]
                //   Row 1: Straight Sword Hilt (212000) [or Longsword/Dagger if BestWeaponId < 212000]
                //   Row 2: Battle Axe / Club / Mace     [or Hilt 212000 if BestWeaponId < 212000]
                //   Row 3: Class Shield (1450000 / 1462000 / etc. — Shields are always at the bottom!)
                // Try 1 from Hilt (212000): Up x1 if ID < Hilt (Longsword/Dagger), Down x1 if ID > Hilt (Battle Axe/Club)!
                // Try 1 from Empty (900000): Down x1 if ID < Hilt, Down x2 if ID > Hilt!
                var weaponAboveHilt = snap.Inventory.BestWeaponId > 0 && snap.Inventory.BestWeaponId < AsylumConstants.WeaponStraightSwordHilt;
                var rhEmpty = snap.Player.RightWeaponId is 900000 or 0;
                var rhTargetSteps = (_equipDownTries == 1 && rhEmpty && !weaponAboveHilt) ? 2 : 1;
                if (_equipDownSent < rhTargetSteps)
                {
                    _equipDownSent++;
                    var useUp = _equipDownTries == 1 && weaponAboveHilt && snap.Player.RightWeaponId == AsylumConstants.WeaponStraightSwordHilt;
                    return (useUp ? "EquipWeapon:RH_Up1" : $"EquipWeapon:RH_Down{_equipDownSent}",
                        useUp ? new ControlCommand { TapMenuUp = true } : new ControlCommand { TapMenuDown = true });
                }

                _equipSlotOpened = false;
                return ("EquipWeapon:RH_Confirm", new ControlCommand { TapInteract = true });
            }

            case 2: // Cursor on LH1 -> verify live LeftWeaponId is our 100%-physical class shield
            {
                if (lhOk)
                {
                    // If picking in LH1 ever stole RH1's weapon, move back UP to RH1 and re-equip our main weapon!
                    if (!rhOk)
                        return AdvanceEquipPhase(3, "EquipWeapon:LHVerified->BackToRH1", new ControlCommand { TapMenuUp = true });
                    if (snap.Player.HasArmorEquipped)
                    {
                        _equipArmorSlotIdx = 0;
                        _equipArmorSlotTries = 0;
                        _equipArmorNeedExtraDown = false; // LH1 -> Down -> Head directly!
                        return AdvanceEquipPhase(5, "EquipWeapon:AllVerified->StripArmor", new ControlCommand { TapMenuDown = true });
                    }
                    return AdvanceEquipPhase(4, "EquipWeapon:AllVerified->Close", new ControlCommand { TapMenuOpen = true });
                }

                if (!_equipSlotOpened)
                {
                    _equipSlotOpened = true;
                    _equipDownSent = 0;
                    _equipDownTries++;
                    if (_equipDownTries > 4)
                    {
                        if (!rhOk)
                            return AdvanceEquipPhase(3, "EquipWeapon:LHGaveUp->BackToRH1", new ControlCommand { TapMenuUp = true });
                        return AdvanceEquipPhase(4, "EquipWeapon:LHGaveUp->Close", new ControlCommand { TapMenuOpen = true });
                    }
                    return ($"EquipWeapon:OpenLH1(try={_equipDownTries})", new ControlCommand { TapInteract = true });
                }

                // Inside LH1 picker (empty slot starts at Row 0 = [Empty 900000]):
                //   Row 0 (Empty) -> Down x3 steps cleanly past Row 1 (Hilt) & Row 2 (Weapon) straight to Row 3 (Shield)
                //   on Try 1 WITHOUT ever touching or stealing RH1's main weapon!
                //   Subsequent tries (fallback for custom inventory sizes): step Down x1 per try until lhOk!
                var lhEmpty = snap.Player.LeftWeaponId is 900000 or 0;
                var lhTargetDowns = (_equipDownTries == 1 && lhEmpty) ? 3 : 1;
                if (_equipDownSent < lhTargetDowns)
                {
                    _equipDownSent++;
                    return ($"EquipWeapon:LH_Down{_equipDownSent}", new ControlCommand { TapMenuDown = true });
                }

                _equipSlotOpened = false;
                return ("EquipWeapon:LH_Confirm", new ControlCommand { TapInteract = true });
            }

            case 3: // Back on RH1 after LH1 shield verified -> re-equip class weapon if LH1 ever stole it
            {
                if (rhOk)
                {
                    if (snap.Player.HasArmorEquipped)
                    {
                        _equipArmorSlotIdx = 0;
                        _equipArmorSlotTries = 0;
                        _equipArmorNeedExtraDown = true; // RH1 -> Down -> LH1 -> Down -> Head
                        return AdvanceEquipPhase(5, "EquipWeapon:RHReVerified->StripArmor", new ControlCommand { TapMenuDown = true });
                    }
                    return AdvanceEquipPhase(4, "EquipWeapon:RHReVerified->Close", new ControlCommand { TapMenuOpen = true });
                }

                if (!_equipSlotOpened)
                {
                    _equipSlotOpened = true;
                    _equipDownSent = 0;
                    _equipDownTries++;
                    if (_equipDownTries > 4)
                        return AdvanceEquipPhase(4, "EquipWeapon:RHReGaveUp->Close", new ControlCommand { TapMenuOpen = true });
                    return ($"EquipWeapon:ReOpenRH1(try={_equipDownTries})", new ControlCommand { TapInteract = true });
                }

                // From Empty (Row 0): Down x1 if weapon < Hilt (Row 1), Down x2 if weapon > Hilt (Row 2) — skips Row 3 Shield!
                var weaponAboveHilt = snap.Inventory.BestWeaponId > 0 && snap.Inventory.BestWeaponId < AsylumConstants.WeaponStraightSwordHilt;
                var rhEmpty = snap.Player.RightWeaponId is 900000 or 0;
                var rhReTargetDowns = (_equipDownTries == 1 && rhEmpty && !weaponAboveHilt) ? 2 : 1;
                if (_equipDownSent < rhReTargetDowns)
                {
                    _equipDownSent++;
                    return ($"EquipWeapon:RHRe_Down{_equipDownSent}", new ControlCommand { TapMenuDown = true });
                }

                _equipSlotOpened = false;
                return ("EquipWeapon:RHRe_Confirm", new ControlCommand { TapInteract = true });
            }

            case 5: // Optional mid-run fallback: strip any remaining armor on Row 2 [Head, Chest, Hands, Legs] via F!
            {
                if (!snap.Player.HasArmorEquipped)
                    return AdvanceEquipPhase(4, "EquipWeapon:ArmorStripped->Close", new ControlCommand { TapMenuOpen = true });

                if (_equipArmorNeedExtraDown)
                {
                    _equipArmorNeedExtraDown = false;
                    return ("EquipWeapon:ArmorMoveToHead", new ControlCommand { TapMenuDown = true });
                }

                if (IsArmorSlotEquipped(snap.Player, _equipArmorSlotIdx) && _equipArmorSlotTries < 2)
                {
                    _equipArmorSlotTries++;
                    return ($"EquipWeapon:UnequipArmor{_equipArmorSlotIdx}", new ControlCommand { TapMenuUnequip = true });
                }

                if (_equipArmorSlotIdx < 3)
                {
                    _equipArmorSlotIdx++;
                    _equipArmorSlotTries = 0;
                    return ($"EquipWeapon:ArmorNext{_equipArmorSlotIdx}", new ControlCommand { TapMenuRight = true });
                }

                return AdvanceEquipPhase(4, "EquipWeapon:ArmorDone->Close", new ControlCommand { TapMenuOpen = true });
            }

            default: // Phase 4: Menu closed — verify final state!
            {
                if ((!rhOk || !lhOk) && _equipRetryCount < 3)
                {
                    _equipRetryCount++;
                    _equipSubPhase = 0;
                    _equipMenuStep = 1; // Skip DismissBanner on retry (Esc already closed the Equipment menu)
                    _equipDownTries = 0;
                    _equipDownSent = 0;
                    _equipSlotOpened = false;
                    return ($"EquipWeapon:Retry{_equipRetryCount}(RH={snap.Player.RightWeaponId},LH={snap.Player.LeftWeaponId})", ControlCommand.Idle);
                }

                _weaponEquipGaveUp = true;
                return ($"EquipWeapon:Done(RH={snap.Player.RightWeaponId},LH={snap.Player.LeftWeaponId})", ControlCommand.Idle);
            }
        }
    }

    private (string, ControlCommand) AdvanceEquipPhase(int nextSubPhase, string label, ControlCommand cmd)
    {
        _equipSubPhase = nextSubPhase;
        _equipDownTries = 0;
        _equipDownSent = 0;
        _equipSlotOpened = false;
        return (label, cmd);
    }

    private (string, ControlCommand) HandleHallwayFogApproach(GameSnapshot snap, float dtSeconds)
    {
        // Kill the corridor bow Hollow (1810112) blocking the hallway BEFORE traversing the fog wall,
        // so it can neither body-block/slash us in front of the fog gate nor keep shooting arrows into the boulder room!
        var threat = FindCorridorFogThreat(snap);
        if (threat is not null)
        {
            if (_neuralCombat is not null)
            {
                _neuralInHollowFight = true;
                var rlCmd = _neuralCombat.Tick(snap, threat, dtSeconds, out var rlState);
                return (rlState, rlCmd);
            }
            var combatCmd = _hollowCombat.Tick(snap, threat, dtSeconds, out var cState);
            return (cState, combatCmd);
        }

        if (_neuralInHollowFight)
        {
            _neuralCombat?.OnEpisodeEnded(victory: true, playerDied: false);
            _neuralInHollowFight = false;
        }

        return HandleApproachAndInteract(snap, dtSeconds, AsylumConstants.HallwayFogApproach, AsylumConstants.HallwayFogGate, "TraverseHallwayFog", interactDist: 1.6f);
    }

    private static EnemyState? FindCorridorFogThreat(GameSnapshot snap)
    {
        var pos = snap.Player.Position;
        EnemyState? best = null;
        var bestDist = float.MaxValue;
        foreach (var e in snap.Enemies)
        {
            if (!e.IsAlive || e.IsAsylumDemon || e.AnimId < 0) continue;
            if (e.EntityId is AsylumConstants.OscarEntityId or 6024 or 1810960 or 1810961 or 6450 or AsylumConstants.StrayDemonEntityId) continue;
            if (e.EntityId is >= 1810200 and <= 1810213) continue;
            if (MathF.Abs(e.Position.Y - pos.Y) > 3.2f) continue;

            var dist = pos.PlanarDistanceTo(e.Position);
            var isCorridorArcher = e.EntityId == AsylumConstants.HollowArcherEntityId;
            // Engage the bow enemy as soon as it's ahead of us in the hallway/upper fog corridor (up to 11.5m),
            // or any Hollow within 5.0m blocking our path to the fog wall!
            var inFrontTowardFog = e.Position.X <= pos.X + 3.0f && e.Position.Z >= 12.0f;
            var engageRadius = (isCorridorArcher && inFrontTowardFog) ? 11.5f : 5.0f;
            if (dist <= engageRadius && dist < bestDist)
            {
                bestDist = dist;
                best = e;
            }
        }
        return best;
    }

    private (string, ControlCommand) HandleBoulderTrap(GameSnapshot snap, float dtSeconds)
    {
        var pos = snap.Player.Position;

        if (!_boulderTriggered)
        {
            // Trigger region 1812120 is a box at (-8.00, 203.22, 7.17) depth=2.0m (Z in [6.17..8.17])
            if (pos.Z <= 7.80f && pos.Y >= 203.05f && MathF.Abs(pos.X - (-8.0f)) < 2.8f)
            {
                _boulderTriggered = true;
                _nav.ClearPath();
                return ("Boulder:TriggeredEvade", _steerer.SteerToward(snap, AsylumConstants.BoulderSafeSpot, dtSeconds, sprint: true));
            }
            return ($"Boulder:StepToTrigger(d={pos.PlanarDistanceTo(AsylumConstants.BoulderTrigger):F1}m)",
                _nav.NavigateTo(snap, AsylumConstants.BoulderTrigger, dtSeconds, sprint: false));
        }

        // Evade completely out of the boulder's roll path (X > -4.5) and wait for wall smash flag 11810211
        if (pos.PlanarDistanceTo(AsylumConstants.BoulderSafeSpot) > 1.8f)
        {
            return ("Boulder:SprintToSafeSpot", _nav.NavigateTo(snap, AsylumConstants.BoulderSafeSpot, dtSeconds, sprint: true));
        }

        // If boulder didn't trigger after 7 seconds (e.g. stopped slightly short), re-approach
        if (snap.TimestampSeconds - _phaseEnteredTime > 9.0 && !snap.Flags.BoulderWallSmashed)
        {
            _boulderTriggered = false;
            _phaseEnteredTime = snap.TimestampSeconds;
        }

        return ("Boulder:WaitWallSmash", _steerer.FacePoint(snap, AsylumConstants.BoulderWall, dtSeconds));
    }

    private (string, ControlCommand) HandleOscarDialogue(GameSnapshot snap, float dtSeconds)
    {
        var pos = snap.Player.Position;
        var dist = pos.PlanarDistanceTo(AsylumConstants.OscarPos);

        // Must get within ~1.3m of Oscar (-4.91, 201.96, 21.49) for the Talk prompt to appear!
        if (dist <= 1.55f && MathF.Abs(pos.Y - AsylumConstants.OscarPos.Y) < 2.2f)
        {
            var face = _steerer.FacePoint(snap, AsylumConstants.OscarPos, dtSeconds);
            var tap = TryPulseInteract(snap.TimestampSeconds, 0.70);
            var nudge = dist > 1.15f ? 0.55f : 0f;
            // Pressing Interact + MenuConfirm starts talk, answers "Yes", and exhausts dialogue for Estus + F2 East Key!
            return ($"Oscar:Talk(d={dist:F1}m)", face with { MoveForward = nudge, TapInteract = tap, TapMenuConfirm = tap });
        }

        if (dist < 3.5f && MathF.Abs(pos.Y - AsylumConstants.OscarPos.Y) < 2.2f)
        {
            return ($"Oscar:CloseIn(d={dist:F1}m)", _steerer.SteerToward(snap, AsylumConstants.OscarPos, dtSeconds, sprint: false));
        }

        return ($"Oscar:Nav({dist:F1}m)", _nav.NavigateTo(snap, AsylumConstants.OscarApproach, dtSeconds, sprint: true));
    }

    private (string, ControlCommand) HandleCombatAwareInteract(
        GameSnapshot snap,
        float dtSeconds,
        Vec3 approachPos,
        Vec3 lookTarget,
        string label,
        float interactDist)
    {
        // Only engage Hollows that are actually blocking near the door/stairs top (don't duel the hallway archer 40m away!)
        if (snap.Player.Position.PlanarDistanceTo(approachPos) < 12.0f && MathF.Abs(snap.Player.Position.Y - approachPos.Y) < 2.5f)
        {
            var threat = snap.NearestHostileEnemy(4.2f, maxVerticalDiff: 2.0f);
            if (threat is not null && _hollowCombat.ShouldEngage(snap, threat, 4.2f))
            {
                if (_neuralCombat is not null)
                {
                    _neuralInHollowFight = true;
                    var rlCmd = _neuralCombat.Tick(snap, threat, dtSeconds, out var rlState);
                    return (rlState, rlCmd);
                }
                var combatCmd = _hollowCombat.Tick(snap, threat, dtSeconds, out var cState);
                return (cState, combatCmd);
            }
        }

        if (_neuralInHollowFight)
        {
            _neuralCombat?.OnEpisodeEnded(victory: true, playerDied: false);
            _neuralInHollowFight = false;
        }

        return HandleApproachAndInteract(snap, dtSeconds, approachPos, lookTarget, label, interactDist);
    }

    private (string, ControlCommand) HandleBossFogApproach(GameSnapshot snap, float dtSeconds)
    {
        var pos = snap.Player.Position;
        var now = snap.TimestampSeconds;
        var distToGate = pos.PlanarDistanceTo(AsylumConstants.BossFogGate);

        // F2 Corner-Leash 1v1 Strategy:
        // The balcony archer (1810104) shoots straight down the east-west F2 hallway (Z ≈ -35.5),
        // while two melee Hollows (1810110 & 1810111) block the narrow corridor.
        // Peeking the 90-deg corner and pulling back ~5m north into (-7.80, 208.55, -29.80) breaks 1810104's
        // line-of-sight completely (0 arrows!) and separates the 2 melee Hollows into staggered 1v1 duels!
        var leashSafeSpot = new Vec3(-7.80f, 208.55f, -29.80f);
        var corridorHollowNear = FindBossCorridorThreat(snap, 8.2f);
        var inExposedHallway = pos.Y > 206.0f && pos.Z <= -33.4f && pos.X >= -6.3f && pos.X < 2.2f;

        // 1. Trigger a corner-leash pull when we peek into the arrow-exposed hallway and see a melee Hollow ahead!
        if (!_f2LeashRetreating && inExposedHallway && corridorHollowNear is not null && _f2LeashPulls < 4
            && corridorHollowNear.Position.Z <= -33.2f)
        {
            _f2LeashRetreating = true;
            _f2LeashRetreatUntil = now + 2.8;
            _f2LeashWaitUntil = now + 5.2;
            _f2LeashPulls++;
            _nav.ClearPath();
        }

        // 2. Actively retreat around the solid stone corner into the arrow-proof north-south hallway!
        if (_f2LeashRetreating)
        {
            if (pos.Z >= -31.2f || now >= _f2LeashRetreatUntil || corridorHollowNear is null)
            {
                _f2LeashRetreating = false;
            }
            else
            {
                var closeChaser = FindBossCorridorThreat(snap, 2.7f);
                var canBlock = AsylumConstants.StartingClassShields.Contains(snap.Player.LeftWeaponId) && !snap.Player.IsTwoHanding && snap.Player.Stamina >= 18;
                // Keep shield raised if a Hollow is right on our heels while rounding the corner, otherwise sprint cleanly behind cover!
                return ($"BossFog:LeashPull{_f2LeashPulls}(d={pos.PlanarDistanceTo(leashSafeSpot):F1}m)",
                    _nav.NavigateTo(snap, leashSafeSpot, dtSeconds, sprint: closeChaser is null) with { Block = closeChaser is not null && canBlock });
            }
        }

        // 3. Fight any blocking F2 Hollow cleanly once behind the corner (arrow-proof!) OR if already in the straight hallway
        var behindCornerCover = pos.Y > 206.0f && pos.Z > -33.6f && pos.Z < -22.0f && pos.X <= -6.4f;
        var inStraightUpperHallway = pos.Y > 206.0f && pos.Z <= -34.4f;
        var engageRange = behindCornerCover ? 4.8f : (inStraightUpperHallway ? 5.2f : 2.3f);
        var threat = FindBossCorridorThreat(snap, engageRange);
        if (threat is not null && _hollowCombat.ShouldEngage(snap, threat, engageRange))
        {
            if (_neuralCombat is not null)
            {
                _neuralInHollowFight = true;
                var rlCmd = _neuralCombat.Tick(snap, threat, dtSeconds, out var rlState);
                return (rlState, rlCmd);
            }
            var combatCmd = _hollowCombat.Tick(snap, threat, dtSeconds, out var cState);
            return (cState, combatCmd);
        }

        if (_neuralInHollowFight)
        {
            _neuralCombat?.OnEpisodeEnded(victory: true, playerDied: false);
            _neuralInHollowFight = false;
        }

        // 4. After retreating behind cover, wait briefly (up to ~2.4s) for the leashed Hollow to round the corner into melee range!
        if (behindCornerCover && now < _f2LeashWaitUntil && corridorHollowNear is not null && corridorHollowNear.Position.X < -2.0f)
        {
            var canBlock = AsylumConstants.StartingClassShields.Contains(snap.Player.LeftWeaponId) && !snap.Player.IsTwoHanding && snap.Player.Stamina >= 50;
            return ($"BossFog:LeashWait(d={pos.PlanarDistanceTo(corridorHollowNear.Position):F1}m)",
                _steerer.FacePoint(snap, new Vec3(-7.6f, pos.Y, -35.2f), dtSeconds) with { Block = canBlock });
        }

        // Once nearby Hollows are cleared and we are close to the Boss Fog Gate, traverse cleanly!
        if (distToGate <= 2.6f && MathF.Abs(pos.Y - AsylumConstants.BossFogGate.Y) < 2.2f)
        {
            return HandleApproachAndInteract(snap, dtSeconds, AsylumConstants.BossFogApproach, AsylumConstants.BossFogGate, "BossFog", interactDist: 1.8f, sprint: false);
        }

        // Top up HP with Estus while safely out of melee range before entering the boss fog gate
        // (chains a back-to-back double-chug if 2+ flasks remain and 1 flask wouldn't reach > 90% HP!)
        if (snap.Player.HpRatio < 0.65f && snap.Inventory.EstusCharges > 0
            && snap.Player.AnimId == 0 && snap.NearestHostileEnemy(5.0f, maxVerticalDiff: 2.0f) is null
            && now - _lastOutOfCombatHealTime > 2.8)
        {
            _lastOutOfCombatHealTime = now;
            if (AsylumConstants.ShouldDoubleChugEstus(snap.Player.Hp, snap.Player.MaxHp, snap.Inventory.EstusCharges))
            {
                _oocDoubleChugArmed = true;
                _oocDoubleChugFireAt = now + 0.58;
                _oocDoubleChugDeadline = now + 1.45;
                _oocDoubleChugInitialEstus = snap.Inventory.EstusCharges;
                return ("BossFog:EstusDoubleChug1", new ControlCommand { TapUseItem = true });
            }
            return ("BossFog:EstusTopUp", new ControlCommand { TapUseItem = true });
        }

        return ($"BossFog:Nav({distToGate:F1}m)", _nav.NavigateTo(snap, AsylumConstants.BossFogApproach, dtSeconds, sprint: true));
    }

    private static EnemyState? FindBossCorridorThreat(GameSnapshot snap, float maxRange)
    {
        var pos = snap.Player.Position;
        EnemyState? best = null;
        var bestDist = maxRange;
        foreach (var e in snap.Enemies)
        {
            if (!e.IsAlive || e.IsAsylumDemon || e.AnimId < 0) continue;
            if (e.EntityId is AsylumConstants.OscarEntityId or 6024 or 1810960 or 1810961 or 6450 or AsylumConstants.StrayDemonEntityId) continue;
            if (e.EntityId is >= 1810200 and <= 1810213) continue;
            // Skip the optional Hollow standing past the Boss Fog Gate (X > 3.85)
            if (e.EntityId == AsylumConstants.HollowF2BalconyGuardEntityId || e.Position.X > 3.85f) continue;
            if (MathF.Abs(e.Position.Y - pos.Y) > 2.0f) continue;

            var d = pos.PlanarDistanceTo(e.Position);
            if (d <= bestDist)
            {
                bestDist = d;
                best = e;
            }
        }
        return best;
    }

    private (string, ControlCommand) HandlePlungingAttack(GameSnapshot snap, float dtSeconds)
    {
        var cmd = _bossAi.TickPlungingAttack(snap, dtSeconds, out var subState);
        return (subState, cmd);
    }

    private (string, ControlCommand) HandleBossFight(GameSnapshot snap, float dtSeconds)
    {
        if (_neuralCombat is not null)
        {
            var demon = snap.FindAsylumDemon();
            if (demon is null || !demon.IsAlive)
            {
                if (snap.Flags.AsylumDemonDefeated)
                {
                    if (_neuralInBossFight)
                    {
                        _neuralCombat.OnEpisodeEnded(victory: true, playerDied: false);
                        _neuralInBossFight = false;
                    }
                    return ("Boss:Defeated", ControlCommand.Idle);
                }

                // Boss flag still active but entity died / transiently occluded: hold position defensively
                // (never walk forward into the dying Demon's lingering hammer follow-through!)
                var canBlock = snap.Player.LeftWeaponId != 0 && snap.Player.LeftWeaponId != 900000 && !snap.Player.IsTwoHanding;
                return ("Boss:Reacquire", new ControlCommand { Block = canBlock });
            }

            _neuralInBossFight = true;
            var rlCmd = _neuralCombat.Tick(snap, demon, dtSeconds, out var rlState);
            return (rlState, rlCmd);
        }

        var cmd = _bossAi.TickBossFight(snap, dtSeconds, out var subState);
        return (subState, cmd);
    }

    private (string, ControlCommand) HandleWalkToCrowCliff(GameSnapshot snap, float dtSeconds)
    {
        var pos = snap.Player.Position;
        // Once we reach the upper cliff promontory, walk carefully straight into trigger box 1812000 (3.50, 212.7, -96.0)
        // with anti-stuck roll disabled so we never roll backward off the cliff edge!
        if ((pos.Z < -91.5f && pos.Y > 210.0f) || pos.PlanarDistanceTo(AsylumConstants.CrowCliffNavEnd) < 2.5f)
        {
            return ($"CrowCliff:TriggerCutscene(d={pos.PlanarDistanceTo(AsylumConstants.CrowCliffTrigger):F1}m)",
                _steerer.SteerToward(snap, AsylumConstants.CrowCliffTrigger, dtSeconds, sprint: false, enableAntiStuck: false));
        }

        var nearCliff = pos.Z < -82.0f;
        return ($"CrowCliff:Nav({pos.PlanarDistanceTo(AsylumConstants.CrowCliffNavEnd):F1}m)",
            _nav.NavigateTo(snap, AsylumConstants.CrowCliffNavEnd, dtSeconds, sprint: !nearCliff));
    }

    private bool TryPulseInteract(double now, double cooldownSeconds)
    {
        if (now - _lastInteractTime >= cooldownSeconds)
        {
            _lastInteractTime = now;
            return true;
        }
        return false;
    }

    private bool TryPulsePopupDismiss(double now, double cooldownSeconds)
    {
        if (now - _lastPopupDismissTime >= cooldownSeconds)
        {
            _lastPopupDismissTime = now;
            return true;
        }
        return false;
    }
}
