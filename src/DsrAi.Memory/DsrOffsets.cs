namespace DsrAi.Memory;

/// <summary>
/// AOB signatures and struct offsets verified directly against DarkSoulsRemastered.exe (v1.03.1)
/// and SoulMemory 1.8.5.
/// </summary>
public static class DsrOffsets
{
    // Verified 1-of-1 AOB signatures in DarkSoulsRemastered.exe
    public const string WorldChrManImpAob = "48 8B 0D ? ? ? ? 0F 28 F1 48 85 C9 74 ? 48 89 7C";
    public const string GameDataManAob = "48 8B 05 ? ? ? ? 48 8B 50 10 48 89 54 24 60";
    public const string MenuManAob = "48 8B 15 ? ? ? ? 89 82 7C 08 00 00";
    public const string ChrFollowCamHolderAob = "48 8B 0D ? ? ? ? E8 ? ? ? ? 48 8B 4E 68 48 8B 05 ? ? ? ? 48 89 48 60";
    public const string LockTgtManAob = "48 8B 0D ? ? ? ? 80 B9 30 14 00 00 00 0F 94 C0 88 81 31 14 00 00";

    // WorldChrManImp offsets (verified live against DSR 1.3.1.0)
    public const int WorldChrMan_BlockArrayPtr = 0x20;
    public const int WorldChrMan_BlockCount = 0x28;
    public const int WorldChrMan_MainChrSet = 0x38;
    public const int WorldChrMan_AuxChrSet = 0x50;
    public const int WorldChrMan_PlayerIns = 0x68;
    public const int WorldChrMan_MapChrSetPtr = 0x188; // Pointer -> { int count; Entry* entries; } with stride 0x38!
    public const int WorldChrMan_MapChrSetEntryStride = 0x38;

    // ChrIns offsets (verified from ChrIns getters @ 0x339b30..0x339c60 & SoulMemory)
    public const int ChrIns_ChrCtrl = 0x68;
    public const int ChrIns_ModelOrHandle = 0x264;
    public const int ChrIns_EntityId = 0x2B0;
    public const int ChrIns_Hp = 0x3E8;
    public const int ChrIns_MaxHp = 0x3EC;
    public const int ChrIns_Mp = 0x3F0;
    public const int ChrIns_MaxMp = 0x3F4;
    public const int ChrIns_Stamina = 0x3F8;
    public const int ChrIns_MaxStamina = 0x3FC;

    // ChrCtrl ([ChrIns + 0x68]) sub-pointers
    public const int ChrCtrl_AnimCtrlA = 0x18;
    public const int ChrCtrl_PosData = 0x28;
    public const int ChrCtrl_AnimCtrlB = 0x48;

    // ChrPosData ([ChrIns + 0x68] -> [+0x28])
    public const int PosData_Angle = 0x04;
    public const int PosData_PosX = 0x10;
    public const int PosData_PosY = 0x14;
    public const int PosData_PosZ = 0x18;

    // ChrFollowCam ([ChrFollowCamHolder] -> [+0x60])
    public const int ChrFollowCamHolder_CamPtr = 0x60;
    public static readonly int[] CameraMatrixCandidateOffsets = [0x10, 0x60];

    // GameDataMan -> PlayerGameData (+0x10) (verified live: PGD+0x328 == 212000 Straight Sword Hilt!)
    public const int GameDataMan_PlayerGameData = 0x10;
    public const int PlayerGameData_WeaponStance = 0x308;       // 1 = 1H, 3 = 2H
    public const int PlayerGameData_LeftHandSlotIndex = 0x30C;  // 0 = LH1, 1 = LH2
    public const int PlayerGameData_RightHandSlotIndex = 0x310; // 0 = RH1, 1 = RH2
    public const int PlayerGameData_LeftWeapon1 = 0x324;
    public const int PlayerGameData_RightWeapon1 = 0x328;
    public const int PlayerGameData_LeftWeapon2 = 0x32C;
    public const int PlayerGameData_RightWeapon2 = 0x330;
    public const int PlayerGameData_HeadArmor = 0x344;   // 900000 = bare head
    public const int PlayerGameData_ChestArmor = 0x348;  // 901000 = bare chest
    public const int PlayerGameData_HandsArmor = 0x34C;  // 902000 = bare hands
    public const int PlayerGameData_LegsArmor = 0x350;   // 903000 = bare legs

    // MenuMan dialog/menu indicators
    public const int MenuMan_MenuOpenFlag = 0x48;
    public const int MenuMan_DialogOpenFlag = 0x78;

    // LockTgtManImp ([0x141C7A138] in DSR 1.3.1.0, verified from GetLockedOnTarget @ 0x40d200)
    public const int LockTgtMan_IsLockedOn = 0x1430;
}
