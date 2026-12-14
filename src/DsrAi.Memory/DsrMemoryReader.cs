using System.Diagnostics;
using DsrAi.Core;
using SoulMemory;
using SoulMemory.DarkSouls1;

namespace DsrAi.Memory;

/// <summary>
/// Live read-only DSR memory reader combining SoulMemory 1.8.5 (event flags, inventory,
/// player loaded, position, HP) with direct ReadProcessMemory queries for enemy ChrIns list,
/// enemy animation timers, player stamina/weapons, and ChrFollowCam forward vector.
/// </summary>
public sealed class DsrMemoryReader : IGameReader
{
    public static readonly IReadOnlySet<string> SupportedVersions = new HashSet<string> { "1.0.0.0", "1.3.0.0", "1.3.1.0" };

    private readonly Remastered _dsr = new();
    private readonly NativeMemory _mem = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // Resolved global pointer addresses (re-scanned automatically on process attach)
    private ulong _worldChrManAddr;
    private ulong _gameDataManAddr;
    private ulong _menuManAddr;
    private ulong _chrFollowCamHolderAddr;
    private ulong _lockTgtManAddr;
    private bool _aobsScanned;

    // Per-enemy animation change tracker so we know exact AnimElapsedSeconds at 60 Hz
    private readonly Dictionary<ulong, (int AnimId, double StartTime)> _animTracker = new();
    private ulong _cachedAsylumDemonPtr;
    private bool _loggedBossMissingDiag;

    // Sticky bonfire state cache (guards against transient SoulMemory Unknown reads during zone transitions)
    private BonfireState _lastBf1State = BonfireState.Unknown;
    private BonfireState _lastBf2State = BonfireState.Unknown;

    private GameSnapshot? _lastSnapshot;

    public nint GameWindowHandle
    {
        get
        {
            var proc = _dsr.GetProcess();
            return proc is { HasExited: false } ? proc.MainWindowHandle : nint.Zero;
        }
    }

    /// <summary>
    /// Clears per-load entity/bonfire caches after a save swap so reloaded runs never reuse stale pointers.
    /// </summary>
    public void ResetTransientCaches()
    {
        _animTracker.Clear();
        _cachedAsylumDemonPtr = 0;
        _loggedBossMissingDiag = false;
        _lastBf1State = BonfireState.Unknown;
        _lastBf2State = BonfireState.Unknown;
        _lastSnapshot = null;
    }

    public GameSnapshot Poll()
    {
        var now = _clock.Elapsed.TotalSeconds;
        try
        {
            var refresh = _dsr.TryRefresh();
            if (refresh.IsErr)
            {
                _aobsScanned = false;
                _mem.Detach();
                var err = refresh.GetErr();
                var status = err.Reason switch
                {
                    RefreshErrorReason.ProcessNotRunning or RefreshErrorReason.ProcessExited => ConnectionStatus.NotRunning,
                    RefreshErrorReason.ScansFailed => ConnectionStatus.AtMenu,
                    _ => ConnectionStatus.Error,
                };
                return EmptySnapshot(now, status, $"{err.Reason}: {err.Message}");
            }

            var proc = _dsr.GetProcess();
            if (proc is null || proc.HasExited)
            {
                _aobsScanned = false;
                _mem.Detach();
                return EmptySnapshot(now, ConnectionStatus.NotRunning, "DSR process not found");
            }

            var version = GetExeVersion(proc);
            if (version is null || !SupportedVersions.Contains(version))
                return EmptySnapshot(now, ConnectionStatus.UnsupportedVersion, $"Unsupported DSR version: {version ?? "?"}");

            if (!_dsr.IsPlayerLoaded())
            {
                _lastBf1State = BonfireState.Unknown;
                _lastBf2State = BonfireState.Unknown;
                return EmptySnapshot(now, ConnectionStatus.AtMenu, $"DSR {version}: at menu or loading");
            }

            EnsureNativeAttached(proc);

            var player = ReadPlayerState();
            var camera = ReadCameraState(player.Position);
            var enemies = ReadEnemies(now, player.Position);
            var flags = ReadAsylumFlags();
            var inventory = ReadInventory();
            var isDialogOrMenu = ReadDialogOrMenuOpen();

            var snap = new GameSnapshot(
                now,
                ConnectionStatus.InGame,
                $"DSR {version}: in game",
                player,
                camera,
                enemies,
                flags,
                inventory,
                isDialogOrMenu);

            _lastSnapshot = snap;
            return snap;
        }
        catch (Exception ex)
        {
            return EmptySnapshot(now, ConnectionStatus.Error, ex.Message);
        }
    }

    public string FormatDiagnostics()
    {
        var snap = _lastSnapshot ?? Poll();
        var lines = new List<string>
        {
            $"Status: {snap.Status} ({snap.Detail})",
            $"Native attached: {_mem.IsAttached} (ModuleBase=0x{_mem.ModuleBase:X})",
            $"AOBs: WorldChrMan=0x{_worldChrManAddr:X}, GameDataMan=0x{_gameDataManAddr:X}, MenuMan=0x{_menuManAddr:X}, CamHolder=0x{_chrFollowCamHolderAddr:X}, LockTgtMan=0x{_lockTgtManAddr:X}",
        };

        if (snap.Status == ConnectionStatus.InGame)
        {
            var p = snap.Player;
            lines.Add($"Player: pos={p.Position} yaw={p.FacingYaw:F2}rad HP={p.Hp}/{p.MaxHp} Stam={p.Stamina}/{p.MaxStamina} Anim={p.AnimId} RH={p.RightWeaponId} LH={p.LeftWeaponId} 2H={p.IsTwoHanding} Armor=({p.HeadArmorId},{p.ChestArmorId},{p.HandsArmorId},{p.LegsArmorId})");
            lines.Add($"Camera: valid={snap.Camera.IsMemoryValid} locked={snap.Camera.IsLockedOn} pos={snap.Camera.Position} fwd={snap.Camera.Forward} yaw={snap.Camera.Yaw:F2}rad");
            lines.Add($"Inventory: CellKey={snap.Inventory.HasCellKey} Estus={snap.Inventory.HasEstusFlask}({snap.Inventory.EstusCharges}) F2EastKey={snap.Inventory.HasF2EastKey} BigPilgrim={snap.Inventory.HasBigPilgrimKey} Weapon={snap.Inventory.HasRealWeapon}({snap.Inventory.BestWeaponId}) Shield={snap.Inventory.HasShield}");
            var f = snap.Flags;
            lines.Add($"Flags: CellDoor={f.CellDoorUnlocked} BF1={f.CourtyardBonfireLit} DoubleDoor={f.DoubleDoorsOpened} LeftGate={f.LeftIronGateEscaped} BF2={f.SecondBonfireLit} Fog1={f.HallwayFogTraversed} Boulder={f.BoulderWallSmashed} Oscar={f.OscarGaveItems} F2East={f.F2EastDoorUnlocked} BossDead={f.AsylumDemonDefeated} ExitDoor={f.ExitDoorsUnlocked} Firelink={f.ArrivedAtFirelinkShrine}");
            lines.Add($"Enemies loaded ({snap.Enemies.Count}):");
            foreach (var e in snap.Enemies.OrderBy(e => e.Position.DistanceTo(p.Position)).Take(12))
            {
                lines.Add($"  eid={e.EntityId} model={e.ModelId} hp={e.Hp}/{e.MaxHp} dist={e.Position.DistanceTo(p.Position):F1}m pos={e.Position} yaw={e.FacingYaw:F2} anim={e.AnimId} ({e.AnimElapsedSeconds:F2}s)");
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    private void EnsureNativeAttached(Process proc)
    {
        if (!_mem.Attach(proc)) return;
        if (_aobsScanned) return;

        _worldChrManAddr = _mem.ScanRipRelative(DsrOffsets.WorldChrManImpAob, 3, 7);
        _gameDataManAddr = _mem.ScanRipRelative(DsrOffsets.GameDataManAob, 3, 7);
        _menuManAddr = _mem.ScanRipRelative(DsrOffsets.MenuManAob, 3, 7);
        // Second RIP-relative instruction inside ChrFollowCamHolderAob is at +16 (disp at +19, len 7)
        _chrFollowCamHolderAddr = _mem.ScanRipRelative(DsrOffsets.ChrFollowCamHolderAob, 19, 23);
        _lockTgtManAddr = _mem.ScanRipRelative(DsrOffsets.LockTgtManAob, 3, 7);
        _aobsScanned = true;
    }

    private PlayerState ReadPlayerState()
    {
        var smPos = _dsr.GetPosition();
        var pos = new Vec3(smPos.X, smPos.Y, smPos.Z);
        var hp = _dsr.GetPlayerHealth();
        var maxHp = Math.Max(hp, 500);
        var stamina = 100;
        var maxStamina = 100;
        var facingYaw = 0f;
        var animId = -1;
        var rhWeapon = 0;
        var lhWeapon = 0;
        var isTwoHanding = false;
        var headArmor = AsylumConstants.ArmorBareHead;
        var chestArmor = AsylumConstants.ArmorBareChest;
        var handsArmor = AsylumConstants.ArmorBareHands;
        var legsArmor = AsylumConstants.ArmorBareLegs;

        if (_mem.IsAttached && _worldChrManAddr != 0)
        {
            var worldChrMan = _mem.ReadPtr(_worldChrManAddr);
            var playerIns = worldChrMan != 0 ? _mem.ReadPtr(worldChrMan + DsrOffsets.WorldChrMan_PlayerIns) : 0;
            if (playerIns != 0)
            {
                var rHp = _mem.ReadInt32(playerIns + DsrOffsets.ChrIns_Hp);
                var rMaxHp = _mem.ReadInt32(playerIns + DsrOffsets.ChrIns_MaxHp);
                var rStam = _mem.ReadInt32(playerIns + DsrOffsets.ChrIns_Stamina);
                var rMaxStam = _mem.ReadInt32(playerIns + DsrOffsets.ChrIns_MaxStamina);

                if (rMaxHp is > 0 and < 50000)
                {
                    hp = rHp;
                    maxHp = rMaxHp;
                }
                if (rMaxStam is > 0 and < 1000)
                {
                    stamina = Math.Clamp(rStam, 0, rMaxStam);
                    maxStamina = rMaxStam;
                }

                var chrCtrl = _mem.ReadPtr(playerIns + DsrOffsets.ChrIns_ChrCtrl);
                if (chrCtrl != 0)
                {
                    var posData = _mem.ReadPtr(chrCtrl + DsrOffsets.ChrCtrl_PosData);
                    if (posData != 0)
                    {
                        var ang = _mem.ReadFloat(posData + DsrOffsets.PosData_Angle);
                        if (float.IsFinite(ang) && MathF.Abs(ang) <= 7f)
                            facingYaw = Math3D.WrapAngle(ang + Math3D.Pi);
                    }
                    animId = TryReadAnimId(chrCtrl);
                }
            }
        }

        if (_mem.IsAttached && _gameDataManAddr != 0)
        {
            var gdm = _mem.ReadPtr(_gameDataManAddr);
            var pgd = gdm != 0 ? _mem.ReadPtr(gdm + DsrOffsets.GameDataMan_PlayerGameData) : 0;
            if (pgd != 0)
            {
                var rhIdx = _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_RightHandSlotIndex);
                var lhIdx = _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_LeftHandSlotIndex);
                rhWeapon = rhIdx == 1
                    ? _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_RightWeapon2)
                    : _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_RightWeapon1);
                lhWeapon = lhIdx == 1
                    ? _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_LeftWeapon2)
                    : _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_LeftWeapon1);
                var stance = _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_WeaponStance);
                isTwoHanding = stance == 3;
                headArmor = _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_HeadArmor);
                chestArmor = _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_ChestArmor);
                handsArmor = _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_HandsArmor);
                legsArmor = _mem.ReadInt32(pgd + DsrOffsets.PlayerGameData_LegsArmor);
            }
        }

        return new PlayerState(
            pos,
            facingYaw,
            hp,
            maxHp,
            stamina,
            maxStamina,
            animId,
            rhWeapon,
            lhWeapon,
            isTwoHanding,
            hp <= 0,
            headArmor,
            chestArmor,
            handsArmor,
            legsArmor);
    }

    private CameraState ReadCameraState(Vec3 playerPos)
    {
        var isLockedOn = false;
        if (_mem.IsAttached && _lockTgtManAddr != 0)
        {
            var lockTgtMan = _mem.ReadPtr(_lockTgtManAddr);
            if (lockTgtMan > 0x10000 && lockTgtMan < 0x7FFFFFFFFFFF)
                isLockedOn = _mem.ReadByte(lockTgtMan + DsrOffsets.LockTgtMan_IsLockedOn) != 0;
        }

        if (_mem.IsAttached && _chrFollowCamHolderAddr != 0)
        {
            var holder = _mem.ReadPtr(_chrFollowCamHolderAddr);
            var followCam = holder != 0 ? _mem.ReadPtr(holder + DsrOffsets.ChrFollowCamHolder_CamPtr) : 0;
            if (followCam != 0)
            {
                foreach (var mtxOff in DsrOffsets.CameraMatrixCandidateOffsets)
                {
                    if (TryReadValidatedCameraMatrix(followCam + (ulong)mtxOff, playerPos, out var cam))
                        return cam with { IsLockedOn = isLockedOn };
                }
            }
        }
        return new CameraState(playerPos, new Vec3(0f, 0f, 1f), 0f, false, isLockedOn);
    }

    private bool TryReadValidatedCameraMatrix(ulong matrixAddr, Vec3 playerPos, out CameraState camera)
    {
        Span<byte> raw = stackalloc byte[64];
        if (!_mem.ReadBytes(matrixAddr, raw))
        {
            camera = default!;
            return false;
        }

        // 4x4 row-major matrix: row0=Right, row1=Up, row2=Forward, row3=Position
        var r0x = BitConverter.ToSingle(raw[0..4]);
        var r0y = BitConverter.ToSingle(raw[4..8]);
        var r0z = BitConverter.ToSingle(raw[8..12]);
        var r2x = BitConverter.ToSingle(raw[32..36]);
        var r2y = BitConverter.ToSingle(raw[36..40]);
        var r2z = BitConverter.ToSingle(raw[40..44]);
        var px = BitConverter.ToSingle(raw[48..52]);
        var py = BitConverter.ToSingle(raw[52..56]);
        var pz = BitConverter.ToSingle(raw[56..60]);

        if (!float.IsFinite(r2x) || !float.IsFinite(r2z) || !float.IsFinite(px))
        {
            camera = default!;
            return false;
        }

        var rightLen = MathF.Sqrt(r0x * r0x + r0y * r0y + r0z * r0z);
        var fwdLen = MathF.Sqrt(r2x * r2x + r2y * r2y + r2z * r2z);
        var dot = MathF.Abs(r0x * r2x + r0y * r2y + r0z * r2z);
        var camPos = new Vec3(px, py, pz);

        if (MathF.Abs(rightLen - 1f) > 0.1f || MathF.Abs(fwdLen - 1f) > 0.1f || dot > 0.1f)
        {
            camera = default!;
            return false;
        }

        // Camera should be near the player (< 30m) and looking generally toward the player
        if (camPos.DistanceTo(playerPos) > 30f)
        {
            camera = default!;
            return false;
        }

        var fwd = new Vec3(r2x, r2y, r2z);
        // Ensure forward points from camera toward player rather than backward (-Z OpenGL convention)
        var toPlayer = playerPos - camPos;
        if (toPlayer.PlanarLength > 0.2f && (fwd.X * toPlayer.X + fwd.Z * toPlayer.Z) < 0f)
            fwd = new Vec3(-fwd.X, -fwd.Y, -fwd.Z);

        var yaw = Math3D.YawFromDirection(fwd.X, fwd.Z);
        camera = new CameraState(camPos, fwd, yaw, true);
        return true;
    }

    private List<EnemyState> ReadEnemies(double now, Vec3 playerPos)
    {
        var results = new List<EnemyState>();
        if (!_mem.IsAttached || _worldChrManAddr == 0) return results;

        var worldChrMan = _mem.ReadPtr(_worldChrManAddr);
        if (worldChrMan == 0) return results;
        var playerIns = _mem.ReadPtr(worldChrMan + DsrOffsets.WorldChrMan_PlayerIns);

        var visited = new HashSet<ulong>();
        if (playerIns != 0) visited.Add(playerIns);

        // Primary map enemy array verified live in DSR 1.3.1.0: WCM[+0x188] -> { int count; Entry* entries; }, stride 0x38
        var mapChrSetPtr = _mem.ReadPtr(worldChrMan + DsrOffsets.WorldChrMan_MapChrSetPtr);
        if (mapChrSetPtr > 0x10000 && mapChrSetPtr < 0x7FFFFFFFFFFF)
        {
            var count = _mem.ReadInt32(mapChrSetPtr);
            var entriesPtr = _mem.ReadPtr(mapChrSetPtr + 0x08);
            if (entriesPtr > 0x10000 && entriesPtr < 0x7FFFFFFFFFFF && count is > 0 and <= 256)
            {
                for (var i = 0; i < count; i++)
                {
                    var chrIns = _mem.ReadPtr(entriesPtr + (ulong)(i * DsrOffsets.WorldChrMan_MapChrSetEntryStride));
                    if (chrIns < 0x10000 || chrIns > 0x7FFFFFFFFFFF) continue;
                    if (!visited.Add(chrIns)) continue;

                    if (TryReadEnemyChrIns(chrIns, now, playerPos, out var enemy))
                        results.Add(enemy);
                }
            }
        }

        // Also scan auxiliary ChrSets (+0x38, +0x50) for dynamically spawned characters
        ScanChrSet(worldChrMan + DsrOffsets.WorldChrMan_MainChrSet, now, playerPos, visited, results);
        ScanChrSet(worldChrMan + DsrOffsets.WorldChrMan_AuxChrSet, now, playerPos, visited, results);

        // Remember Asylum Demon's ChrIns* address (allocated once on map load).
        // During active boss fights, DSR can remove the boss from MapChrSet (+0x188) while its ChrIns* stays live!
        var foundDemon = results.FirstOrDefault(e => e.IsAsylumDemon);
        if (foundDemon is not null)
        {
            _cachedAsylumDemonPtr = foundDemon.Address;
            _loggedBossMissingDiag = false;
        }
        else if (_cachedAsylumDemonPtr != 0 && !visited.Contains(_cachedAsylumDemonPtr))
        {
            if (TryReadEnemyChrIns(_cachedAsylumDemonPtr, now, playerPos, out var cachedDemon) && cachedDemon.IsAsylumDemon)
            {
                results.Add(cachedDemon);
                visited.Add(_cachedAsylumDemonPtr);
            }
            else if (!_loggedBossMissingDiag)
            {
                _loggedBossMissingDiag = true;
                var dHp = _mem.ReadInt32(_cachedAsylumDemonPtr + DsrOffsets.ChrIns_Hp);
                var dMax = _mem.ReadInt32(_cachedAsylumDemonPtr + DsrOffsets.ChrIns_MaxHp);
                var dEid = _mem.ReadInt32(_cachedAsylumDemonPtr + DsrOffsets.ChrIns_EntityId);
                var dCtrl = _mem.ReadPtr(_cachedAsylumDemonPtr + DsrOffsets.ChrIns_ChrCtrl);
                var dPosP = dCtrl > 0x10000 ? _mem.ReadPtr(dCtrl + DsrOffsets.ChrCtrl_PosData) : 0;
                var dx = dPosP > 0x10000 ? _mem.ReadFloat(dPosP + DsrOffsets.PosData_PosX) : float.NaN;
                var dy = dPosP > 0x10000 ? _mem.ReadFloat(dPosP + DsrOffsets.PosData_PosY) : float.NaN;
                var dz = dPosP > 0x10000 ? _mem.ReadFloat(dPosP + DsrOffsets.PosData_PosZ) : float.NaN;
                Console.WriteLine($"\n[DIAG] Cached AsylumDemon 0x{_cachedAsylumDemonPtr:X} failed TryRead: hp={dHp}/{dMax} eid={dEid} ctrl=0x{dCtrl:X} posP=0x{dPosP:X} pos=({dx:F1},{dy:F1},{dz:F1})");
            }
        }

        // Prune dead/despawned entries from animation timer map
        if (_animTracker.Count > 128)
        {
            var liveSet = results.Select(r => r.Address).ToHashSet();
            foreach (var key in _animTracker.Keys.Where(k => !liveSet.Contains(k)).ToList())
                _animTracker.Remove(key);
        }

        return results;
    }

    private void ScanChrSet(ulong chrSetAddr, double now, Vec3 playerPos, HashSet<ulong> visited, List<EnemyState> output)
    {
        // Verified from ChrSet::ctor @ 0x33ebd0:
        //   +0x00: int maxCount/capacity
        //   +0x08: Entry* entries
        //   +0x10: int count
        var maxCount = _mem.ReadInt32(chrSetAddr);
        var entriesPtr = _mem.ReadPtr(chrSetAddr + 0x08);
        var count = _mem.ReadInt32(chrSetAddr + 0x10);

        if (entriesPtr < 0x10000 || entriesPtr > 0x7FFFFFFFFFFF) return;
        var n = count > 0 ? count : maxCount;
        if (n <= 0 || n > 256) return;

        // Entries in DSR ChrSet are 16-byte pairs { ChrIns* ptr; uint64 handle/flags; }
        for (var i = 0; i < n; i++)
        {
            var chrIns = _mem.ReadPtr(entriesPtr + (ulong)(i * 16));
            if (chrIns < 0x10000 || chrIns > 0x7FFFFFFFFFFF) continue;
            if (!visited.Add(chrIns)) continue;

            if (TryReadEnemyChrIns(chrIns, now, playerPos, out var enemy))
                output.Add(enemy);
        }
    }

    private bool TryReadEnemyChrIns(ulong chrIns, double now, Vec3 playerPos, out EnemyState enemy)
    {
        enemy = default!;
        var maxHp = _mem.ReadInt32(chrIns + DsrOffsets.ChrIns_MaxHp);
        var hp = _mem.ReadInt32(chrIns + DsrOffsets.ChrIns_Hp);
        if (maxHp <= 0 || maxHp > 100_000 || hp < 0 || hp > maxHp + 500)
            return false;

        var chrCtrl = _mem.ReadPtr(chrIns + DsrOffsets.ChrIns_ChrCtrl);
        if (chrCtrl < 0x10000) return false;
        var posData = _mem.ReadPtr(chrCtrl + DsrOffsets.ChrCtrl_PosData);
        if (posData < 0x10000) return false;

        var x = _mem.ReadFloat(posData + DsrOffsets.PosData_PosX);
        var y = _mem.ReadFloat(posData + DsrOffsets.PosData_PosY);
        var z = _mem.ReadFloat(posData + DsrOffsets.PosData_PosZ);
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) return false;
        var pos = new Vec3(x, y, z);
        if (pos.DistanceTo(playerPos) > 150f) return false;

        var yaw = _mem.ReadFloat(posData + DsrOffsets.PosData_Angle);
        if (!float.IsFinite(yaw) || MathF.Abs(yaw) > 7f) yaw = 0f;

        var entityId = _mem.ReadInt32(chrIns + DsrOffsets.ChrIns_EntityId);
        var modelId = _mem.ReadInt32(chrIns + DsrOffsets.ChrIns_ModelOrHandle);
        var animId = TryReadAnimId(chrCtrl);

        var animElapsed = 0f;
        if (_animTracker.TryGetValue(chrIns, out var prev) && prev.AnimId == animId)
        {
            animElapsed = (float)(now - prev.StartTime);
        }
        else
        {
            _animTracker[chrIns] = (animId, now);
        }

        enemy = new EnemyState(chrIns, entityId, modelId, pos, Math3D.WrapAngle(yaw + Math3D.Pi), hp, maxHp, animId, animElapsed);
        return true;
    }

    private int TryReadAnimId(ulong chrCtrl)
    {
        // Self-validating lookup across DSR ChrCtrl animation sub-structs
        ReadOnlySpan<(int SubPtr, int AnimOff)> candidates =
        [
            (DsrOffsets.ChrCtrl_AnimCtrlB, 0x80),
            (DsrOffsets.ChrCtrl_AnimCtrlA, 0x80),
            (DsrOffsets.ChrCtrl_AnimCtrlA, 0x14),
        ];

        foreach (var (subPtrOff, animOff) in candidates)
        {
            var sub = _mem.ReadPtr(chrCtrl + (ulong)subPtrOff);
            if (sub < 0x10000 || sub > 0x7FFFFFFFFFFF) continue;
            var id = _mem.ReadInt32(sub + (ulong)animOff);
            if (id is >= 0 and <= 99999)
                return id;
        }
        return -1;
    }

    private AsylumFlags ReadAsylumFlags()
    {
        bool F(uint id) => _dsr.ReadEventFlag(id);
        var ladderStart = F(AsylumConstants.FlagLadderStart);
        var ladderStop = F(AsylumConstants.FlagLadderStop);
        var rawBf1 = _dsr.GetBonfireState(Bonfire.UndeadAsylumCourtyard);
        if (rawBf1 != BonfireState.Unknown) _lastBf1State = rawBf1;
        var rawBf2 = _dsr.GetBonfireState(Bonfire.UndeadAsylumInterior);
        if (rawBf2 != BonfireState.Unknown) _lastBf2State = rawBf2;

        var bf1 = _lastBf1State >= BonfireState.Unlocked;
        var bf2 = _lastBf2State >= BonfireState.Unlocked;

        return new AsylumFlags(
            IntroCutscenePlayed: F(AsylumConstants.FlagIntroCutscenePlayed),
            CellDoorUnlocked: F(AsylumConstants.FlagCellDoorUnlocked),
            CourtyardBonfireLit: bf1,
            DoubleDoorsOpened: F(AsylumConstants.FlagDoubleDoorsOpened),
            DemonFirstDropTriggered: F(AsylumConstants.FlagDemonFirstDrop),
            DemonFirstEncounterActive: F(AsylumConstants.FlagDemonFirstEncounterActive),
            LeftIronGateEscaped: F(AsylumConstants.FlagLeftIronGateEscaped),
            SecondBonfireLit: bf2,
            HallwayFogTraversed: F(AsylumConstants.FlagHallwayFogTraversed),
            BoulderWallSmashed: F(AsylumConstants.FlagBoulderWallSmashed),
            OscarGaveItems: F(AsylumConstants.FlagOscarTalkedA) || F(AsylumConstants.FlagOscarTalkedB) || F(AsylumConstants.FlagOscarTalkedC),
            F2EastDoorUnlocked: F(AsylumConstants.FlagF2EastDoorUnlocked),
            F2WestDoorUnlocked: F(AsylumConstants.FlagF2WestDoorUnlocked),
            ShortcutDoorUnlocked: F(AsylumConstants.FlagShortcutDoorUnlocked),
            BossFightActive: F(AsylumConstants.FlagBossHealthBarActive),
            AsylumDemonDefeated: F(AsylumConstants.FlagAsylumDemonDefeated),
            ExitDoorsUnlocked: F(AsylumConstants.FlagExitDoorsUnlocked),
            ArrivedAtFirelinkShrine: F(AsylumConstants.FlagArrivedAtFirelinkShrine),
            OnCourtyardLadder: ladderStart && !ladderStop);
    }

    private InventorySummary ReadInventory()
    {
        var items = _dsr.GetInventory();
        var hasCellKey = false;
        var hasEstus = false;
        var estusCharges = 0;
        var hasF2EastKey = false;
        var hasBigPilgrimKey = false;
        var hasRealWeapon = false;
        var hasShield = false;
        var bestWeaponId = 0;

        foreach (var item in items)
        {
            if (item.Category == ItemCategory.Key)
            {
                if (item.Id == AsylumConstants.ItemDungeonCellKey) hasCellKey = true;
                else if (item.Id == AsylumConstants.ItemF2EastKey) hasF2EastKey = true;
                else if (item.Id == AsylumConstants.ItemBigPilgrimKey) hasBigPilgrimKey = true;
            }
            else if (item.Id is >= 200 and <= 215 && item.Category is ItemCategory.Consumables or ItemCategory.UsableItems)
            {
                hasEstus = true;
                estusCharges = Math.Max(estusCharges, item.Quantity);
            }
            else if (item.Category == ItemCategory.MeleeWeapons && item.Id != AsylumConstants.WeaponStraightSwordHilt)
            {
                hasRealWeapon = true;
                if (bestWeaponId == 0 || AsylumConstants.StartingClassMainWeapons.Contains(item.Id))
                    bestWeaponId = item.Id;
            }
            else if (item.Category == ItemCategory.Shields)
            {
                hasShield = true;
            }
        }

        return new InventorySummary(
            hasCellKey,
            hasEstus,
            estusCharges,
            hasF2EastKey,
            hasBigPilgrimKey,
            hasRealWeapon,
            hasShield,
            bestWeaponId);
    }

    private bool ReadDialogOrMenuOpen()
    {
        // Keep conservative until verified live so false positives never spam Enter/E during movement
        return false;
    }

    private static string? GetExeVersion(Process proc)
    {
        var info = proc.MainModule?.FileVersionInfo;
        return info is null ? null : $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
    }

    private static GameSnapshot EmptySnapshot(double now, ConnectionStatus status, string detail) =>
        new(
            now,
            status,
            detail,
            new PlayerState(Vec3.Zero, 0f, 0, 0, 0, 0, -1, 0, 0, false, false),
            new CameraState(Vec3.Zero, new Vec3(0f, 0f, 1f), 0f, false),
            [],
            new AsylumFlags(false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false),
            new InventorySummary(false, false, 0, false, false, false, false, 0),
            false);

    public void Dispose() => _mem.Dispose();
}
