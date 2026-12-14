namespace DsrAi.Core;

public enum ConnectionStatus
{
    NotRunning,
    UnsupportedVersion,
    AtMenu,
    Loading,
    InGame,
    Error,
}

public sealed record PlayerState(
    Vec3 Position,
    float FacingYaw,
    int Hp,
    int MaxHp,
    int Stamina,
    int MaxStamina,
    int AnimId,
    int RightWeaponId,
    int LeftWeaponId,
    bool IsTwoHanding,
    bool IsDead,
    int HeadArmorId = AsylumConstants.ArmorBareHead,
    int ChestArmorId = AsylumConstants.ArmorBareChest,
    int HandsArmorId = AsylumConstants.ArmorBareHands,
    int LegsArmorId = AsylumConstants.ArmorBareLegs)
{
    public float HpRatio => MaxHp > 0 ? (float)Hp / MaxHp : 0f;
    public float StaminaRatio => MaxStamina > 0 ? (float)Stamina / MaxStamina : 0f;
    public bool HasHeadArmor => HeadArmorId > 0 && HeadArmorId != AsylumConstants.ArmorBareHead;
    public bool HasChestArmor => ChestArmorId > 0 && ChestArmorId != AsylumConstants.ArmorBareChest;
    public bool HasHandsArmor => HandsArmorId > 0 && HandsArmorId != AsylumConstants.ArmorBareHands;
    public bool HasLegsArmor => LegsArmorId > 0 && LegsArmorId != AsylumConstants.ArmorBareLegs;
    public bool HasArmorEquipped => HasHeadArmor || HasChestArmor || HasHandsArmor || HasLegsArmor;
}

public sealed record CameraState(
    Vec3 Position,
    Vec3 Forward,
    float Yaw,
    bool IsMemoryValid,
    bool IsLockedOn = false);

public sealed record EnemyState(
    ulong Address,
    int EntityId,
    int ModelId,
    Vec3 Position,
    float FacingYaw,
    int Hp,
    int MaxHp,
    int AnimId,
    float AnimElapsedSeconds)
{
    public bool IsAlive => Hp > 0;
    public float HpRatio => MaxHp > 0 ? (float)Hp / MaxHp : 0f;
    public bool IsAsylumDemon => EntityId == AsylumConstants.AsylumDemonEntityId || ModelId == 2232;
}

public sealed record AsylumFlags(
    bool IntroCutscenePlayed,          // 11810002
    bool CellDoorUnlocked,             // 11810103
    bool CourtyardBonfireLit,          // 11810992
    bool DoubleDoorsOpened,            // 11810112
    bool DemonFirstDropTriggered,      // 11810314
    bool DemonFirstEncounterActive,    // 11810315
    bool LeftIronGateEscaped,          // 11810312
    bool SecondBonfireLit,             // 11810984
    bool HallwayFogTraversed,          // 11810090
    bool BoulderWallSmashed,           // 11810211
    bool OscarGaveItems,               // 11810590 || 11810591 || 11810592
    bool F2EastDoorUnlocked,           // 11810106
    bool F2WestDoorUnlocked,           // 11810104
    bool ShortcutDoorUnlocked,         // 11810105
    bool BossFightActive,              // 11815396
    bool AsylumDemonDefeated,          // 16
    bool ExitDoorsUnlocked,            // 11810110
    bool ArrivedAtFirelinkShrine,      // 11810000
    bool OnCourtyardLadder);           // 11810010 && !11810011

public sealed record InventorySummary(
    bool HasCellKey,
    bool HasEstusFlask,
    int EstusCharges,
    bool HasF2EastKey,
    bool HasBigPilgrimKey,
    bool HasRealWeapon,
    bool HasShield,
    int BestWeaponId);

public sealed record GameSnapshot(
    double TimestampSeconds,
    ConnectionStatus Status,
    string Detail,
    PlayerState Player,
    CameraState Camera,
    IReadOnlyList<EnemyState> Enemies,
    AsylumFlags Flags,
    InventorySummary Inventory,
    bool IsDialogOrMenuOpen)
{
    public EnemyState? FindAsylumDemon() =>
        Enemies.FirstOrDefault(e => e.IsAsylumDemon && e.IsAlive);

    public EnemyState? NearestHostileEnemy(float maxPlanarDist, float maxVerticalDiff = 3.5f)
    {
        EnemyState? best = null;
        var bestDist = maxPlanarDist;
        foreach (var e in Enemies)
        {
            if (!e.IsAlive) continue;
            // Filter out non-hostile NPCs, invisible c1000 bonfire/Snuggly dummies, Stray Demon, and disabled second-visit enemies
            if (e.EntityId is AsylumConstants.OscarEntityId or 6024 or 1810960 or 1810961 or 6450 or AsylumConstants.StrayDemonEntityId)
                continue;
            if (e.EntityId is >= 1810200 and <= 1810213)
                continue;
            if (e.AnimId < 0)
                continue; // Disabled / unloaded backread character
            if (MathF.Abs(e.Position.Y - Player.Position.Y) > maxVerticalDiff) continue;
            var d = Player.Position.PlanarDistanceTo(e.Position);
            if (d < bestDist)
            {
                bestDist = d;
                best = e;
            }
        }
        return best;
    }
}
