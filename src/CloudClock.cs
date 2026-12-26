using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Luma;

// Windows x64 CloudMusic. Cross-checked offline against Melos (Players/NetEase.cs).
// Each verified image has its own pair of playback fields. No runtime scanning.
sealed class CloudClock : IDisposable
{
    internal sealed record Layout(int Size, string Hash, int Audio, int Position)
    {
        public static Layout? ForVersion(string? version) => version switch
        {
            "3.1.45.205680" => new(0x2714000, "A368A66E175D621C2475CF0B0B0B331FEE725BC0E19DA5D52AFD1FAC5E2A4A79",
                0x22032f0, 0x2196268),
            "3.1.46.205697" => new(0x2726000, "8638B51C043AEC9DFD0534958B13B9B1881F89C65A9793F4BDE51E3B135F209F",
                0x2213590, 0x21a6288),
            _ => null
        };
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint FindWindow(string className, string? title);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("kernel32.dll")]
    static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")]
    static extern bool ReadProcessMemory(SafeProcessHandle process, nint address, out long value, nuint size, out nuint read);

    readonly object gate = new();
    SafeProcessHandle? handle;
    nint audio, positionAddress;
    int owner;
    long retry;
    bool disposed;

    void Close()
    {
        handle?.Dispose();
        handle = null;
        audio = positionAddress = 0;
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; Close(); }
    }

    public void Detach()
    {
        lock (gate) Close();
    }

    bool Attach(int pid)
    {
        using var process = Process.GetProcessById(pid);
        if (!process.ProcessName.Equals("cloudmusic", StringComparison.OrdinalIgnoreCase)) return false;
        using var exe = process.MainModule;
        if (exe == null || Layout.ForVersion(exe.FileVersionInfo.FileVersion) is not { } layout) return false;
        var path = Path.Combine(Path.GetDirectoryName(exe.FileName)!, "cloudmusic.dll");
        var modules = process.Modules;
        try
        {
            foreach (ProcessModule image in modules)
            {
                if (!path.Equals(image.FileName, StringComparison.OrdinalIgnoreCase) ||
                    image.ModuleMemorySize != layout.Size) continue;
                using var file = File.OpenRead(path);
                if (Convert.ToHexString(SHA256.HashData(file)) != layout.Hash) return false;
                handle = OpenProcess(0x10 /* PROCESS_VM_READ */, false, pid);
                if (handle.IsInvalid || process.HasExited) return false;
                audio = image.BaseAddress + layout.Audio;
                positionAddress = image.BaseAddress + layout.Position;
                return true;
            }
            return false;
        }
        finally { foreach (ProcessModule image in modules) image.Dispose(); }
    }

    long Word(nint address, int size = 8)
    {
        if (!ReadProcessMemory(handle!, address, out var value, (nuint)size, out var count) || count != (nuint)size)
            throw new IOException("CloudMusic clock unavailable");
        return value;
    }

    // Read only the numeric prefix of the current track tag for comparison
    // with the existing local lyrics match. Never persist the tag.
    long SongId(nint info)
    {
        long length = Word(info + 0x20);
        if (length is < 1 or > 512) return 0;
        nint text = length <= 15 ? info + 0x10 : (nint)Word(info + 0x10);
        long id = 0;
        for (int i = 0; i < length; i += 8)
        {
            int count = (int)Math.Min(8, length - i);
            long block = Word(text + i, count);
            for (int j = 0; j < count; j++, block >>= 8)
            {
                byte digit = (byte)block;
                if (digit == '_') return id;
                if (digit is < 48 or > 57 || i + j >= 18) return 0;
                id = id * 10 + digit - 48;
            }
        }
        return id;
    }

    public CloudSample? Read()
    {
        lock (gate)
        {
            if (disposed) return null;
            try
            {
                var window = FindWindow("OrpheusBrowserHost", null);
                if (window == 0 || GetWindowThreadProcessId(window, out int pid) == 0)
                {
                    Close();
                    return null;
                }
                if (owner != pid) { Close(); owner = pid; retry = 0; }
                if (Environment.TickCount64 < retry) return null;
                if (handle == null && !Attach(pid))
                {
                    Close();
                    retry = Environment.TickCount64 + 60000;
                    return null;
                }
                int state = (int)Word(audio + 0x60, 4);
                nint info = (nint)Word(audio + 0x50);
                if (state is not (1 or 2) || info == 0) return null;
                long id = SongId(info);
                double duration = BitConverter.Int64BitsToDouble(Word(audio + 0xa8)) * 1000;
                double position = BitConverter.Int64BitsToDouble(Word(positionAddress)) * 1000;
                double tick = PlayClock.Milliseconds;
                if (info != (nint)Word(audio + 0x50) || state != (int)Word(audio + 0x60, 4)) return null;
                return new(id, position, duration, state == 1, tick);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Close();
                retry = Environment.TickCount64 + 5000;
                return null;
            }
        }
    }
}

readonly record struct CloudSample(long Id, double At, double Duration, bool Playing, double Tick);

// Reject stale data even if Windows still lets us read the old clock.
sealed class CloudTimeline
{
    CloudSample? moving;
    string? key;
    long previousId;

    public bool Accept(CloudSample sample, Track track, long matchedId, double now, out bool duplicate)
    {
        duplicate = false;
        if (!track.Cloud || sample.Id <= 0 || sample.Duration is not (>= 1 and <= 86400000) ||
            !double.IsFinite(sample.At) || sample.At < 0 || sample.At > sample.Duration ||
            now - sample.Tick is not (>= 0 and <= 500)) return false;
        if (key != track.Key)
        {
            previousId = moving?.Id ?? 0;
            moving = null;
            key = track.Key;
        }
        if (matchedId > 0 && matchedId != sample.Id ||
            track.Duration > 0 && Math.Abs(track.Duration - sample.Duration) > 2000 ||
            matchedId == 0 && (previousId == sample.Id || moving is { } prior && prior.Id != sample.Id))
            return false;
        if (moving is { } last && sample.Playing && last.Playing &&
            sample.Id == last.Id && sample.At == last.At)
        {
            duplicate = true;
            return sample.Tick - last.Tick <= 1000;
        }
        moving = sample;
        previousId = 0;
        return true;
    }
}
