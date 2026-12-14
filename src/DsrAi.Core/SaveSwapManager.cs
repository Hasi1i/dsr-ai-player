using System.Security.Cryptography;
using System.Text.Json;

namespace DsrAi.Core;

public sealed record SaveSnapshotMetadata(
    string Name,
    DateTimeOffset CapturedUtc,
    long FileSizeBytes,
    string Sha256,
    string? Phase = null,
    Vec3? Position = null,
    int? Hp = null,
    int? MaxHp = null,
    int? Estus = null,
    bool? BossDefeated = null,
    bool? ArrivedAtFirelink = null,
    string? Notes = null);

public sealed record SaveSwapResult(
    bool Success,
    string Message,
    string? Sha256 = null,
    long BytesCopied = 0);

/// <summary>
/// Safe, SpeedSouls-style local save-file manager for Dark Souls Remastered (DRAKS0005.sl2).
/// Strictly file-level (zero RAM writes, zero game binary edits):
///   - Auto-detects the active SteamID save under Documents\NBGI\DARK SOULS REMASTERED\&lt;id&gt;\DRAKS0005.sl2
///   - Always preserves an immutable original backup (saves/backups/original_DRAKS0005.sl2) before any swap
///   - Validates BND4 magic bytes, retries around transient DSR autosave locks, and verifies SHA-256 integrity
/// </summary>
public sealed class SaveSwapManager
{
    public const string ActiveSaveFileName = "DRAKS0005.sl2";
    private static readonly byte[] Bnd4Magic = [(byte)'B', (byte)'N', (byte)'D', (byte)'4'];
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public string SavesDirectory { get; }
    public string BackupsDirectory { get; }
    public string OriginalBackupPath => Path.Combine(BackupsDirectory, "original_DRAKS0005.sl2");
    public string? ActiveSavePath { get; }

    public SaveSwapManager(string savesDirectory, string? explicitActiveSavePath = null)
    {
        SavesDirectory = Path.GetFullPath(savesDirectory);
        BackupsDirectory = Path.Combine(SavesDirectory, "backups");
        ActiveSavePath = !string.IsNullOrWhiteSpace(explicitActiveSavePath)
            ? Path.GetFullPath(explicitActiveSavePath)
            : DetectActiveDsrSavePath();
    }

    /// <summary>
    /// Auto-detects the active Dark Souls Remastered save file (DRAKS0005.sl2) inside a numeric
    /// Steam account folder under Documents\NBGI\DARK SOULS REMASTERED.
    /// </summary>
    public static string? DetectActiveDsrSavePath()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var myDocs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(myDocs))
            roots.Add(Path.Combine(myDocs, "NBGI", "DARK SOULS REMASTERED"));

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            roots.Add(Path.Combine(profile, "Documents", "NBGI", "DARK SOULS REMASTERED"));
            roots.Add(Path.Combine(profile, "OneDrive", "Documents", "NBGI", "DARK SOULS REMASTERED"));
        }

        var candidates = new List<FileInfo>();
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var subDir in Directory.EnumerateDirectories(root))
            {
                var folderName = Path.GetFileName(subDir);
                // Ignore _backups or non-numeric helper folders — real Steam account folders are all digits
                if (string.IsNullOrEmpty(folderName) || !folderName.All(char.IsDigit))
                    continue;

                var saveFile = Path.Combine(subDir, ActiveSaveFileName);
                if (File.Exists(saveFile))
                    candidates.Add(new FileInfo(saveFile));
            }
        }

        return candidates
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .FirstOrDefault()
            ?.FullName;
    }

    public static string SanitizeName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            throw new ArgumentException("Save name cannot be empty.", nameof(rawName));

        var cleaned = new string(rawName.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        cleaned = cleaned.Trim('_');
        if (string.IsNullOrWhiteSpace(cleaned))
            throw new ArgumentException($"Invalid save name '{rawName}'.", nameof(rawName));
        return cleaned;
    }

    public string GetSaveFilePath(string name) => Path.Combine(SavesDirectory, SanitizeName(name) + ".sl2");
    public string GetSaveMetaPath(string name) => Path.Combine(SavesDirectory, SanitizeName(name) + ".json");

    public bool SaveExists(string name) => File.Exists(GetSaveFilePath(name));

    /// <summary>
    /// Ensures the user's original DRAKS0005.sl2 is backed up ONCE to saves/backups/original_DRAKS0005.sl2.
    /// Never overwrites an existing original backup.
    /// </summary>
    public SaveSwapResult EnsureOriginalBackup()
    {
        if (File.Exists(OriginalBackupPath))
            return new SaveSwapResult(true, $"Original backup already preserved at {OriginalBackupPath}", ComputeSha256(OriginalBackupPath), new FileInfo(OriginalBackupPath).Length);

        if (string.IsNullOrWhiteSpace(ActiveSavePath) || !File.Exists(ActiveSavePath))
            return new SaveSwapResult(false, "Cannot create original backup: active DRAKS0005.sl2 not found.");

        Directory.CreateDirectory(BackupsDirectory);
        var res = CopyVerified(ActiveSavePath, OriginalBackupPath, validateBnd4: true);
        if (res.Success)
        {
            var meta = new SaveSnapshotMetadata(
                "original_DRAKS0005",
                DateTimeOffset.UtcNow,
                res.BytesCopied,
                res.Sha256!,
                Notes: $"Immutable original backup captured from {ActiveSavePath}");
            File.WriteAllText(Path.ChangeExtension(OriginalBackupPath, ".json"), JsonSerializer.Serialize(meta, JsonOpts));
        }
        return res;
    }

    /// <summary>
    /// Creates an additional timestamped session backup before starting a live practice loop.
    /// </summary>
    public SaveSwapResult CreateSessionBackup()
    {
        var orig = EnsureOriginalBackup();
        if (!orig.Success) return orig;

        if (string.IsNullOrWhiteSpace(ActiveSavePath) || !File.Exists(ActiveSavePath))
            return new SaveSwapResult(false, "Active DRAKS0005.sl2 not found.");

        Directory.CreateDirectory(BackupsDirectory);
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss");
        var dest = Path.Combine(BackupsDirectory, $"session_{stamp}_DRAKS0005.sl2");
        return CopyVerified(ActiveSavePath, dest, validateBnd4: true);
    }

    /// <summary>
    /// Captures the active DRAKS0005.sl2 into saves/&lt;name&gt;.sl2 along with optional live telemetry metadata.
    /// </summary>
    public SaveSwapResult CaptureSave(string name, GameSnapshot? liveSnapshot = null, string? phase = null, string? notes = null)
    {
        if (string.IsNullOrWhiteSpace(ActiveSavePath) || !File.Exists(ActiveSavePath))
            return new SaveSwapResult(false, "Active DRAKS0005.sl2 not found. Pass --save-target <path> or check Documents\\NBGI\\DARK SOULS REMASTERED.");

        var backupRes = EnsureOriginalBackup();
        if (!backupRes.Success) return backupRes;

        var safeName = SanitizeName(name);
        Directory.CreateDirectory(SavesDirectory);

        var destPath = GetSaveFilePath(safeName);
        var tmpPath = destPath + ".tmp";
        var copyRes = CopyVerified(ActiveSavePath, tmpPath, validateBnd4: true);
        if (!copyRes.Success)
        {
            TryDelete(tmpPath);
            return copyRes;
        }

        File.Move(tmpPath, destPath, overwrite: true);

        var inGame = liveSnapshot is { Status: ConnectionStatus.InGame };
        var meta = new SaveSnapshotMetadata(
            Name: safeName,
            CapturedUtc: DateTimeOffset.UtcNow,
            FileSizeBytes: copyRes.BytesCopied,
            Sha256: copyRes.Sha256!,
            Phase: phase,
            Position: inGame ? liveSnapshot!.Player.Position : null,
            Hp: inGame ? liveSnapshot!.Player.Hp : null,
            MaxHp: inGame ? liveSnapshot!.Player.MaxHp : null,
            Estus: inGame ? liveSnapshot!.Inventory.EstusCharges : null,
            BossDefeated: inGame ? liveSnapshot!.Flags.AsylumDemonDefeated : null,
            ArrivedAtFirelink: inGame ? liveSnapshot!.Flags.ArrivedAtFirelinkShrine : null,
            Notes: notes);

        File.WriteAllText(GetSaveMetaPath(safeName), JsonSerializer.Serialize(meta, JsonOpts));
        return new SaveSwapResult(true, $"Captured '{safeName}' -> {destPath} ({copyRes.BytesCopied:N0} bytes, sha256={copyRes.Sha256![..12]})", copyRes.Sha256, copyRes.BytesCopied);
    }

    /// <summary>
    /// Swaps saves/&lt;name&gt;.sl2 over the active DRAKS0005.sl2 with BND4 validation, retry on file locks,
    /// and post-copy SHA-256 verification. Call ONLY when Dark Souls Remastered is at the Title Screen or closed.
    /// </summary>
    public SaveSwapResult SwapInSave(string name)
    {
        if (string.IsNullOrWhiteSpace(ActiveSavePath))
            return new SaveSwapResult(false, "Active DRAKS0005.sl2 path is unknown. Pass --save-target <path>.");

        var safeName = SanitizeName(name);
        var srcPath = GetSaveFilePath(safeName);
        if (!File.Exists(srcPath))
            return new SaveSwapResult(false, $"Practice save '{safeName}' not found at {srcPath}.");

        if (!IsValidBnd4File(srcPath, out var reason))
            return new SaveSwapResult(false, $"Refusing to swap invalid save '{safeName}': {reason}");

        if (File.Exists(ActiveSavePath))
        {
            var backupRes = EnsureOriginalBackup();
            if (!backupRes.Success) return backupRes;
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ActiveSavePath)!);
        }

        var copyRes = CopyVerified(srcPath, ActiveSavePath, validateBnd4: true);
        if (!copyRes.Success) return copyRes;

        return new SaveSwapResult(
            true,
            $"Swapped '{safeName}' -> {ActiveSavePath} ({copyRes.BytesCopied:N0} bytes, sha256={copyRes.Sha256![..12]})",
            copyRes.Sha256,
            copyRes.BytesCopied);
    }

    /// <summary>
    /// Restores the immutable original backup (saves/backups/original_DRAKS0005.sl2) back into ActiveSavePath.
    /// </summary>
    public SaveSwapResult RestoreOriginalSave()
    {
        if (string.IsNullOrWhiteSpace(ActiveSavePath))
            return new SaveSwapResult(false, "Active DRAKS0005.sl2 path is unknown.");

        if (!File.Exists(OriginalBackupPath))
            return new SaveSwapResult(false, $"Original backup not found at {OriginalBackupPath}.");

        var copyRes = CopyVerified(OriginalBackupPath, ActiveSavePath, validateBnd4: true);
        if (!copyRes.Success) return copyRes;

        return new SaveSwapResult(
            true,
            $"Restored original save -> {ActiveSavePath} ({copyRes.BytesCopied:N0} bytes, sha256={copyRes.Sha256![..12]})",
            copyRes.Sha256,
            copyRes.BytesCopied);
    }

    /// <summary>
    /// Waits until DRAKS0005.sl2 has stopped being modified by DSR (e.g., right after quitting to the title screen)
    /// and can be opened exclusively before performing a swap.
    /// </summary>
    public bool WaitForActiveSaveQuiet(double quietSeconds = 1.0, double maxWaitSeconds = 5.0)
    {
        if (string.IsNullOrWhiteSpace(ActiveSavePath) || !File.Exists(ActiveSavePath))
            return true;

        var start = DateTimeOffset.UtcNow;
        var lastWrite = File.GetLastWriteTimeUtc(ActiveSavePath);
        var quietSince = DateTimeOffset.UtcNow;

        while ((DateTimeOffset.UtcNow - start).TotalSeconds < maxWaitSeconds)
        {
            var curWrite = File.GetLastWriteTimeUtc(ActiveSavePath);
            if (curWrite != lastWrite)
            {
                lastWrite = curWrite;
                quietSince = DateTimeOffset.UtcNow;
            }
            else if ((DateTimeOffset.UtcNow - quietSince).TotalSeconds >= quietSeconds && CanOpenExclusive(ActiveSavePath))
            {
                return true;
            }
            Thread.Sleep(100);
        }

        return CanOpenExclusive(ActiveSavePath);
    }

    public IReadOnlyList<SaveSnapshotMetadata> ListSaves()
    {
        if (!Directory.Exists(SavesDirectory))
            return [];

        var results = new List<SaveSnapshotMetadata>();
        foreach (var sl2 in Directory.EnumerateFiles(SavesDirectory, "*.sl2", SearchOption.TopDirectoryOnly).OrderBy(f => f))
        {
            var name = Path.GetFileNameWithoutExtension(sl2);
            var metaPath = Path.ChangeExtension(sl2, ".json");
            SaveSnapshotMetadata? meta = null;
            if (File.Exists(metaPath))
            {
                try
                {
                    meta = JsonSerializer.Deserialize<SaveSnapshotMetadata>(File.ReadAllText(metaPath));
                }
                catch
                {
                    // Fall back to filesystem metadata below
                }
            }

            if (meta is null)
            {
                var fi = new FileInfo(sl2);
                meta = new SaveSnapshotMetadata(name, fi.LastWriteTimeUtc, fi.Length, ComputeSha256(sl2));
            }
            results.Add(meta);
        }
        return results;
    }

    public SaveSnapshotMetadata? TryLoadMetadata(string name)
    {
        var metaPath = GetSaveMetaPath(name);
        if (!File.Exists(metaPath)) return null;
        try
        {
            return JsonSerializer.Deserialize<SaveSnapshotMetadata>(File.ReadAllText(metaPath));
        }
        catch
        {
            return null;
        }
    }

    public static bool IsValidBnd4File(string path, out string reason)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists)
        {
            reason = "file does not exist";
            return false;
        }
        if (fi.Length < 64)
        {
            reason = $"file too small ({fi.Length} bytes)";
            return false;
        }

        Span<byte> header = stackalloc byte[4];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var read = fs.Read(header);
            if (read < 4 || !header.SequenceEqual(Bnd4Magic))
            {
                reason = "missing BND4 magic header";
                return false;
            }
        }

        reason = "";
        return true;
    }

    private static SaveSwapResult CopyVerified(string srcPath, string destPath, bool validateBnd4, int maxAttempts = 35, int retryDelayMs = 120)
    {
        if (validateBnd4 && !IsValidBnd4File(srcPath, out var invalidReason))
            return new SaveSwapResult(false, $"Source save '{srcPath}' is invalid: {invalidReason}");

        Exception? lastError = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var srcHash = ComputeSha256(srcPath);
                var srcBytes = File.ReadAllBytes(srcPath);
                File.WriteAllBytes(destPath, srcBytes);
                var dstHash = ComputeSha256(destPath);

                if (!string.Equals(srcHash, dstHash, StringComparison.OrdinalIgnoreCase))
                    return new SaveSwapResult(false, $"SHA-256 verification mismatch after copying to {destPath}.");

                return new SaveSwapResult(true, $"Copied {srcBytes.Length:N0} bytes to {destPath}", dstHash, srcBytes.Length);
            }
            catch (IOException ex)
            {
                lastError = ex;
                Thread.Sleep(retryDelayMs);
            }
            catch (UnauthorizedAccessException ex)
            {
                lastError = ex;
                Thread.Sleep(retryDelayMs);
            }
        }

        return new SaveSwapResult(false, $"Failed copying save after {maxAttempts} attempts: {lastError?.Message}");
    }

    private static bool CanOpenExclusive(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string ComputeSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
