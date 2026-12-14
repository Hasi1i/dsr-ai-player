using DsrAi.Core;

namespace DsrAi.Brain;

public enum AsylumPhase
{
    WaitingForGame,
    DeadRecovering,
    UnequipArmorForFastRoll,
    LootCellKey,
    UnlockCellDoor,
    ClimbCourtyardLadder,
    LightCourtyardBonfire,
    OpenDoubleDoors,
    EscapeAsylumDemonFirstTime,
    LightSecondBonfire,
    LootClassShield,
    LootClassWeapon,
    EquipRealWeapon,
    TraverseHallwayFog,
    TriggerBoulderTrap,
    TalkToOscar,
    UnlockF2EastDoor,
    TraverseBossFogGate,
    ExecutePlungingAttack,
    FightAsylumDemon,
    OpenExitDoors,
    WalkToCrowCliff,
    ArrivedAtFirelinkShrine,
}

public sealed record AgentDecision(
    AsylumPhase Phase,
    string SubState,
    Vec3? ActiveWaypoint,
    DsrAi.Input.ControlCommand Command);

/// <summary>
/// Stateless, idempotent progression resolver: inspects live event flags, inventory, and 3D
/// player position to decide the exact current Undead Asylum milestone. Automatically handles
/// resumes from any save state or bonfire respawn after death.
/// </summary>
public static class AsylumGoalResolver
{
    public static AsylumPhase Resolve(
        GameSnapshot snap,
        bool weaponLootCompleted,
        bool shieldLootCompleted,
        bool weaponEquipGaveUp = false,
        bool equipMenuInProgress = false,
        bool armorStripGaveUp = false,
        bool armorStripInProgress = false)
    {
        if (snap.Status != ConnectionStatus.InGame)
            return AsylumPhase.WaitingForGame;

        var f = snap.Flags;
        var inv = snap.Inventory;
        var pos = snap.Player.Position;

        if (f.ArrivedAtFirelinkShrine)
            return AsylumPhase.ArrivedAtFirelinkShrine;

        if (snap.Player.IsDead)
            return AsylumPhase.DeadRecovering;

        if (equipMenuInProgress && !weaponEquipGaveUp)
            return AsylumPhase.EquipRealWeapon;

        if (armorStripInProgress && !armorStripGaveUp)
            return AsylumPhase.UnequipArmorForFastRoll;

        // Post-boss escape to Firelink Shrine
        if (f.AsylumDemonDefeated)
        {
            return f.ExitDoorsUnlocked
                ? AsylumPhase.WalkToCrowCliff
                : AsylumPhase.OpenExitDoors;
        }

        // Boss fight / Balcony Plunging Attack (once past first encounter)
        if (f.LeftIronGateEscaped)
        {
            if (AsylumConstants.IsInsideBossBalcony(pos))
                return AsylumPhase.ExecutePlungingAttack;

            if (AsylumConstants.IsInsideBossArenaFloor(pos))
                return AsylumPhase.FightAsylumDemon;

            if (!f.SecondBonfireLit)
                return AsylumPhase.LightSecondBonfire;

            if (!inv.HasShield && !shieldLootCompleted && !inv.HasRealWeapon)
                return AsylumPhase.LootClassShield;

            if (!inv.HasRealWeapon && !weaponLootCompleted)
                return AsylumPhase.LootClassWeapon;

            var rhNeedsEquip = !AsylumConstants.StartingClassMainWeapons.Contains(snap.Player.RightWeaponId);
            var lhNeedsEquip = inv.HasShield && !AsylumConstants.StartingClassShields.Contains(snap.Player.LeftWeaponId);
            var armorNeedsUnequip = snap.Player.HasArmorEquipped;
            if (inv.HasRealWeapon && !weaponEquipGaveUp && (rhNeedsEquip || lhNeedsEquip || armorNeedsUnequip))
                return AsylumPhase.EquipRealWeapon;

            if (!f.HallwayFogTraversed)
                return AsylumPhase.TraverseHallwayFog;

            if (!f.BoulderWallSmashed)
                return AsylumPhase.TriggerBoulderTrap;

            // Oscar sets flag 11810590 on Estus gift BEFORE handing over F2 East Key (2012) on the next line!
            // Stay in TalkToOscar until BOTH Estus Flask AND F2 East Key are in inventory (or F2 door already open).
            if (!f.F2EastDoorUnlocked && !(inv.HasEstusFlask && inv.HasF2EastKey))
                return AsylumPhase.TalkToOscar;

            if (!f.F2EastDoorUnlocked)
                return AsylumPhase.UnlockF2EastDoor;

            return AsylumPhase.TraverseBossFogGate;
        }

        // First encounter escape through the left iron gate (only when actually inside the hall)
        if (AsylumConstants.IsInsideBossArenaFloor(pos) || (f.DemonFirstEncounterActive && pos.Z < -4.0f))
            return AsylumPhase.EscapeAsylumDemonFirstTime;

        // Cell -> Strip armor for Fast Roll (<25% load) -> Ladder -> Courtyard Bonfire -> Double Doors
        if (!f.CellDoorUnlocked)
        {
            if (snap.Player.HasArmorEquipped && !armorStripGaveUp)
                return AsylumPhase.UnequipArmorForFastRoll;

            return inv.HasCellKey
                ? AsylumPhase.UnlockCellDoor
                : AsylumPhase.LootCellKey;
        }

        if ((pos.Y < 195.3f || snap.Player.AnimId is >= 7000 and <= 7099) && !f.CourtyardBonfireLit)
            return AsylumPhase.ClimbCourtyardLadder;

        if (!f.CourtyardBonfireLit)
            return AsylumPhase.LightCourtyardBonfire;

        return AsylumPhase.OpenDoubleDoors;
    }
}
