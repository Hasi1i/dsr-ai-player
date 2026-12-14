namespace DsrAi.Core;

/// <summary>
/// Authoritative Undead Asylum (m18_01_00_00) coordinates, entity IDs, event flags, and item IDs
/// extracted directly from m18_01_00_00.msb, m18_01_00_00.emevd.dcx, and English FMG tables.
/// </summary>
public static class AsylumConstants
{
    // --- Event Flags (from m18_01_00_00.emevd.dcx) ---
    public const uint FlagIntroCutscenePlayed = 11810002;
    public const uint FlagCellDoorUnlocked = 11810103;
    public const uint FlagLadderStart = 11810010;
    public const uint FlagLadderStop = 11810011;
    public const uint FlagCourtyardBonfireLit = 11810992;
    public const uint FlagDoubleDoorsOpened = 11810112;
    public const uint FlagDemonFirstDrop = 11810314;
    public const uint FlagDemonFirstEncounterActive = 11810315;
    public const uint FlagLeftIronGateEscaped = 11810312;
    public const uint FlagSecondBonfireLit = 11810984;
    public const uint FlagHallwayFogTraversed = 11810090;
    public const uint FlagBoulderWallSmashed = 11810211;
    public const uint FlagOscarTalkedA = 11810590;
    public const uint FlagOscarTalkedB = 11810591;
    public const uint FlagOscarTalkedC = 11810592;
    public const uint FlagShortcutDoorUnlocked = 11810105;
    public const uint FlagF2EastDoorUnlocked = 11810106;
    public const uint FlagF2WestDoorUnlocked = 11810104;
    public const uint FlagBossHealthBarActive = 11815396;
    public const uint FlagAsylumDemonDefeated = 16;
    public const uint FlagExitDoorsUnlocked = 11810110;
    public const uint FlagArrivedAtFirelinkShrine = 11810000;

    // --- Entity IDs (from m18_01_00_00.msb) ---
    public const int AsylumDemonEntityId = 1810800;
    public const int StrayDemonEntityId = 1810810;
    public const int OscarEntityId = 6023;
    public const int HollowArcherEntityId = 1810112;
    public const int HollowStairsGuardEntityId = 1810103;
    public const int HollowF2Corridor1EntityId = 1810110;
    public const int HollowF2Corridor2EntityId = 1810111;
    public const int HollowF2BalconyGuardEntityId = 1810104;

    // --- Key Item IDs (from GoodNames FMG) ---
    public const int ItemEstusEmpty = 200;
    public const int ItemEstusFull = 201;
    public const int EstusHealAmount = 300; // Live-verified +0 Estus Flask heal in DSR
    public const float EstusDoubleChugTargetRatio = 0.90f;

    /// <summary>
    /// Returns true when the player has at least 2 Estus charges and a single +0 flask (300 HP)
    /// would NOT restore HP above 90% of MaxHP — in which case chaining two chugs back-to-back
    /// skips the flask-draw/stow animation frames.
    /// </summary>
    public static bool ShouldDoubleChugEstus(int hp, int maxHp, int estusCharges) =>
        estusCharges >= 2 && maxHp > 0 && (hp + EstusHealAmount) <= maxHp * EstusDoubleChugTargetRatio;

    public const int ItemDungeonCellKey = 2010;
    public const int ItemBigPilgrimKey = 2011;
    public const int ItemF2EastKey = 2012;
    public const int ItemF2WestKey = 2016;
    public const int WeaponStraightSwordHilt = 212000;

    // Live-verified DSR 1.3.1.0 bare-skin (unequipped) armor slot IDs in PlayerGameData (+0x344..+0x350)
    public const int ArmorBareHead = 900000;
    public const int ArmorBareChest = 901000;
    public const int ArmorBareHands = 902000;
    public const int ArmorBareLegs = 903000;

    // Starting class main weapons dropped in Asylum (WeaponNames FMG)
    public static readonly IReadOnlySet<int> StartingClassMainWeapons = new HashSet<int>
    {
        100000, // Dagger
        103000, // Bandit's Knife
        201000, // Longsword
        202000, // Broadsword
        400000, // Scimitar
        700000, // Hand Axe
        701000, // Battle Axe
        800000, // Club
        801000, // Mace
    };

    public static readonly IReadOnlySet<int> StartingClassShields = new HashSet<int>
    {
        1400000, // East-West Shield
        1404000, // Target Shield
        1406000, // Cracked Round Shield
        1408000, // Leather Shield
        1409000, // Plank Shield
        1450000, // Heater Shield
        1452000, // Tower Kite Shield
        1462000, // Spider Shield
    };

    // --- Exact World Coordinates (from m18_01_00_00.msb) ---
    public static readonly Vec3 CellStart = new(-15.45f, 184.70f, -46.80f);
    public static readonly Vec3 CellKeyCorpse = new(-13.60f, 184.74f, -45.24f);
    public static readonly Vec3 CellDoor = new(-14.50f, 185.24f, -42.47f);
    public static readonly Vec3 CellDoorApproach = new(-13.90f, 185.20f, -43.20f);

    public static readonly Vec3 LadderBase = new(-0.31f, 189.49f, 21.99f);
    public static readonly Vec3 LadderApproach = new(-1.10f, 189.49f, 22.10f);
    public static readonly Vec3 LadderTop = new(-0.40f, 196.00f, 20.80f);

    public static readonly Vec3 CourtyardBonfire = new(3.10f, 195.91f, 7.44f);
    public static readonly Vec3 CourtyardBonfireApproach = new(2.60f, 196.05f, 8.60f);

    public static readonly Vec3 DoubleDoors = new(3.19f, 198.08f, -4.03f);
    public static readonly Vec3 DoubleDoorsApproach = new(3.15f, 198.15f, -2.80f);

    public static readonly Vec3 LeftIronGate = new(15.37f, 198.38f, -25.53f);
    public static readonly Vec3 LeftIronGateEscape = new(18.20f, 198.10f, -25.60f);

    public static readonly Vec3 SecondBonfire = new(33.34f, 193.15f, -26.47f);
    public static readonly Vec3 SecondBonfireApproach = new(33.60f, 193.20f, -25.30f);

    public static readonly Vec3 ShieldPickup = new(37.61f, 192.66f, -11.85f);
    public static readonly Vec3 WeaponPickup = new(38.60f, 195.42f, 17.00f);

    public static readonly Vec3 HallwayFogGate = new(5.87f, 201.78f, 19.63f);
    public static readonly Vec3 HallwayFogApproach = new(6.60f, 201.78f, 19.63f);

    public static readonly Vec3 BoulderTrigger = new(-8.00f, 203.22f, 7.17f);
    public static readonly Vec3 BoulderSafeSpot = new(-2.80f, 201.80f, 15.20f);
    public static readonly Vec3 BoulderWall = new(-9.37f, 201.78f, 16.50f);

    public static readonly Vec3 OscarPos = new(-4.91f, 201.96f, 21.49f);
    public static readonly Vec3 OscarApproach = new(-5.40f, 201.50f, 20.40f);

    public static readonly Vec3 F2EastDoor = new(-7.75f, 208.43f, -8.65f);
    public static readonly Vec3 F2EastDoorApproach = new(-7.75f, 208.43f, -7.20f);
    public static readonly Vec3 F2WestDoorBlocker = new(14.48f, 208.25f, -21.55f);
    public static readonly Vec3 ShortcutDoorBlocker = new(-9.32f, 195.75f, -0.75f);

    public static readonly Vec3 BossFogGate = new(3.16f, 209.74f, -34.26f);
    public static readonly Vec3 BossFogApproach = new(3.20f, 209.00f, -35.20f);

    public static readonly Vec3 BossBalconyCenter = new(3.20f, 208.90f, -29.50f);
    public static readonly Vec3 BossBalconyDropEdge = new(3.10f, 208.90f, -25.40f);
    public static readonly Vec3 BossArenaCenter = new(3.10f, 198.10f, -18.70f);
    public static readonly Vec3 DemonInitialBelowBalcony = new(3.00f, 197.98f, -27.00f);

    public static readonly Vec3 ExitDoors = new(3.19f, 198.08f, -33.42f);
    public static readonly Vec3 ExitDoorsApproach = new(3.20f, 198.15f, -32.20f);

    public static readonly Vec3 CrowCliffNavEnd = new(3.30f, 212.40f, -95.40f);
    public static readonly Vec3 CrowCliffTrigger = new(3.50f, 212.70f, -96.00f);

    // Region helper checks (exact MSB boxes, strict Z > -33.6 past boss fog gate at Z=-34.26, Y >= 205.5 avoids demon-shoulder flicker at Y=203.1)
    public static bool IsInsideBossBalcony(Vec3 p) =>
        p.X is >= -2.5f and <= 9.0f
        && p.Z is >= -33.6f and <= -21.5f
        && p.Y is >= 205.5f and <= 214.0f;

    public static bool IsInsideBossArenaFloor(Vec3 p) =>
        Math3D.InsideBox(p, new Vec3(3.10f, 197.00f, -18.70f), 25.0f, 10.5f, 29.4f) && p.Y < 205.5f && p.Y > 195.0f;

    public static bool IsInsideCrowTrigger(Vec3 p) =>
        Math3D.InsideBox(p, CrowCliffTrigger, 5.0f, 5.0f, 10.0f);
}
