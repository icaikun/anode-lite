using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Anode.Core.Native;

/// <summary>
/// Cheap per-PID process facts. .NET's Process.SessionId, ProcessName and PrivateMemorySize64 each take a snapshot of
/// every process on the machine (NtQuerySystemInformation); with ~500 processes that costs about 8 ms per call, and
/// window enumeration made several such calls per window. These read one process directly instead.
/// Results may be cached only within a single call; never across requests, because PIDs are reused.
/// </summary>
internal static class ProcessFacts
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ErrorInvalidParameter = 87;

    internal sealed class Info
    {
        public required uint Pid { get; init; }
        public int? SessionId;
        public long? StartTicksUtc;
        public string? Name;
        public bool NameRead;
    }

    /// <summary>The session that owns <paramref name="pid"/>, or null when the process no longer exists.</summary>
    public static int? SessionId(uint pid) =>
        Native.ProcessIdToSessionId(pid, out uint session) ? (int)session : null;

    public static Info Get(uint pid, Dictionary<uint, Info>? cache)
    {
        if (cache is not null && cache.TryGetValue(pid, out var known)) return known;
        var info = new Info { Pid = pid };
        cache?.Add(pid, info);
        return info;
    }

    /// <summary>Session of the process; throws ArgumentException when it is not running, as Process.GetProcessById did.</summary>
    public static int Session(Info info)
    {
        if (info.SessionId is int known) return known;
        int session = SessionId(info.Pid) ?? throw new ArgumentException($"Process with an Id of {info.Pid} is not running.");
        info.SessionId = session;
        return session;
    }

    /// <summary>
    /// Creation time in UTC ticks, the same value as Process.StartTime.ToUniversalTime().Ticks. Throws Win32Exception
    /// when access is denied, ArgumentException when the process is gone and InvalidOperationException when it exited.
    /// </summary>
    public static long StartTicksUtc(Info info)
    {
        if (info.StartTicksUtc is long known) return known;
        using var handle = Open(info.Pid);
        if (!GetProcessTimes(handle, out long creation, out long exit, out _, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (exit != 0) throw new InvalidOperationException($"Process {info.Pid} has exited.");
        long ticks = DateTime.FromFileTimeUtc(creation).Ticks;
        info.StartTicksUtc = ticks;
        return ticks;
    }

    /// <summary>Executable name without extension, as Process.ProcessName gives it, or null when it cannot be read.</summary>
    public static string? Name(Info info)
    {
        if (info.NameRead) return info.Name;
        try { return RequireName(info); }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException or InvalidOperationException)
        {
            info.NameRead = true;
            return null;
        }
    }

    /// <summary>
    /// Executable name without extension. Distinguishes an exited process (InvalidOperationException) or missing PID
    /// (ArgumentException) from an unreadable/access-denied process (Win32Exception) so window enumeration does not
    /// mistake an unreadable window for a closed one.
    /// </summary>
    public static string RequireName(Info info)
    {
        if (info.NameRead && info.Name is not null) return info.Name;
        using var handle = Open(info.Pid);
        var buffer = new StringBuilder(1024);
        uint size = (uint)buffer.Capacity;
        if (!QueryFullProcessImageName(handle, 0, buffer, ref size))
        {
            int err = Marshal.GetLastPInvokeError();
            if (GetProcessTimes(handle, out _, out long exit, out _, out _) && exit != 0)
                throw new InvalidOperationException($"Process {info.Pid} has exited.");
            throw new Win32Exception(err);
        }
        info.Name = Path.GetFileNameWithoutExtension(buffer.ToString());
        info.NameRead = true;
        return info.Name;
    }

    public static string? Name(uint pid) => Name(new Info { Pid = pid });

    /// <summary>Private committed bytes of a process this host owns a handle to.</summary>
    public static long PrivateBytes(SafeProcessHandle handle)
    {
        var counters = new ProcessMemoryCountersEx { Cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>() };
        if (!K32GetProcessMemoryInfo(handle, ref counters, counters.Cb))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return (long)counters.PrivateUsage;
    }

    private static SafeProcessHandle Open(uint pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error == ErrorInvalidParameter) throw new ArgumentException($"Process with an Id of {pid} is not running.");
        throw new Win32Exception(error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint Cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, ref ProcessMemoryCountersEx counters, uint size);
}
