using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DsrAi.Memory;

/// <summary>
/// Strictly read-only Win32 process memory reader and RIP-relative AOB scanner.
/// Never opens a process with write permissions and never modifies game memory.
/// </summary>
public sealed class NativeMemory : IDisposable
{
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;

    private nint _handle;
    private byte[]? _moduleCache;
    private ulong _moduleBase;

    public int ProcessId { get; private set; }
    public ulong ModuleBase => _moduleBase;
    public int ModuleSize { get; private set; }
    public bool IsAttached => _handle != nint.Zero;

    public bool Attach(Process process)
    {
        if (IsAttached && ProcessId == process.Id && !process.HasExited)
            return true;

        Detach();
        try
        {
            var mainModule = process.MainModule;
            if (mainModule is null) return false;

            _handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, process.Id);
            if (_handle == nint.Zero) return false;

            ProcessId = process.Id;
            _moduleBase = (ulong)mainModule.BaseAddress.ToInt64();
            ModuleSize = mainModule.ModuleMemorySize;
            _moduleCache = null;
            return true;
        }
        catch
        {
            Detach();
            return false;
        }
    }

    public void Detach()
    {
        if (_handle != nint.Zero)
        {
            CloseHandle(_handle);
            _handle = nint.Zero;
        }
        ProcessId = 0;
        _moduleBase = 0;
        ModuleSize = 0;
        _moduleCache = null;
    }

    public bool ReadBytes(ulong address, Span<byte> buffer)
    {
        if (_handle == nint.Zero || address < 0x10000 || address > 0x7FFFFFFFFFFF)
            return false;
        return ReadProcessMemory(_handle, (nint)address, ref MemoryMarshal.GetReference(buffer), buffer.Length, out var read)
            && read == buffer.Length;
    }

    public bool TryRead<T>(ulong address, out T value) where T : unmanaged
    {
        Span<byte> buf = stackalloc byte[Marshal.SizeOf<T>()];
        if (ReadBytes(address, buf))
        {
            value = MemoryMarshal.Read<T>(buf);
            return true;
        }
        value = default;
        return false;
    }

    public ulong ReadPtr(ulong address) => TryRead<ulong>(address, out var v) ? v : 0;
    public int ReadInt32(ulong address) => TryRead<int>(address, out var v) ? v : 0;
    public float ReadFloat(ulong address) => TryRead<float>(address, out var v) ? v : 0f;
    public byte ReadByte(ulong address) => TryRead<byte>(address, out var v) ? v : (byte)0;

    public ulong FollowPointers(ulong basePtrAddress, params int[] offsets)
    {
        var cur = ReadPtr(basePtrAddress);
        if (cur == 0) return 0;
        for (var i = 0; i < offsets.Length; i++)
        {
            var nextAddr = (ulong)((long)cur + offsets[i]);
            if (i == offsets.Length - 1)
                return nextAddr;
            cur = ReadPtr(nextAddr);
            if (cur == 0) return 0;
        }
        return cur;
    }

    /// <summary>
    /// Scans the main module image for an AOB pattern (space-separated hex bytes with '?' wildcards)
    /// and resolves a 64-bit RIP-relative global address at (match + ripOffset, instructionLength).
    /// </summary>
    public ulong ScanRipRelative(string pattern, int ripOffset = 3, int instructionLength = 7)
    {
        var image = GetModuleImage();
        if (image is null) return 0;

        ParsePattern(pattern, out var bytes, out var mask);
        var limit = image.Length - bytes.Length;
        for (var i = 0; i <= limit; i++)
        {
            var matched = true;
            for (var j = 0; j < bytes.Length; j++)
            {
                if (mask[j] && image[i + j] != bytes[j])
                {
                    matched = false;
                    break;
                }
            }
            if (!matched) continue;

            var disp = BitConverter.ToInt32(image, i + ripOffset);
            var instrVa = _moduleBase + (ulong)i;
            return (ulong)((long)instrVa + instructionLength + disp);
        }

        return 0;
    }

    private byte[]? GetModuleImage()
    {
        if (_moduleCache is not null) return _moduleCache;
        if (_handle == nint.Zero || ModuleSize <= 0) return null;

        // Read in 64 KB chunks so unmapped guard pages do not abort the entire module dump
        var buf = new byte[ModuleSize];
        const int chunk = 0x10000;
        for (var off = 0; off < ModuleSize; off += chunk)
        {
            var len = Math.Min(chunk, ModuleSize - off);
            ReadProcessMemory(_handle, (nint)(_moduleBase + (ulong)off), ref buf[off], len, out _);
        }
        _moduleCache = buf;
        return _moduleCache;
    }

    private static void ParsePattern(string pattern, out byte[] bytes, out bool[] mask)
    {
        var tokens = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bytes = new byte[tokens.Length];
        mask = new bool[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] is "?" or "??")
            {
                mask[i] = false;
            }
            else
            {
                bytes[i] = Convert.ToByte(tokens[i], 16);
                mask[i] = true;
            }
        }
    }

    public void Dispose() => Detach();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(nint hProcess, nint lpBaseAddress, ref byte lpBuffer, int nSize, out nint lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);
}
