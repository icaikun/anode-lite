using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

internal static class ConsoleOnly
{
    private const int SM_REMOTESESSION = 0x1000;
    private const uint INVALID_SESSION = 0xFFFFFFFF;

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    private sealed class EntryRecord
    {
        public string Name { get; set; }
        public string ValueKind { get; set; }
        public string RawCommand { get; set; }
    }

    private sealed class EntriesFile
    {
        public List<EntryRecord> Entries { get; set; }
    }

    private static string ConfigDir()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ConsoleOnlyStartup");
    }

    private static void LogLine(string text)
    {
        try
        {
            string dir = ConfigDir();
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "launch.log");
            File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + text + Environment.NewLine, Encoding.UTF8);
        }
        catch { }
    }

    private static bool IsPhysicalConsoleSession(out int currentSession, out uint consoleSession, out int remoteMetric)
    {
        currentSession = Process.GetCurrentProcess().SessionId;
        consoleSession = WTSGetActiveConsoleSessionId();
        for (int i = 0; i < 3 && consoleSession == INVALID_SESSION; i++)
        {
            Thread.Sleep(200);
            consoleSession = WTSGetActiveConsoleSessionId();
        }
        remoteMetric = GetSystemMetrics(SM_REMOTESESSION);
        if (consoleSession == INVALID_SESSION) return false;
        if ((uint)currentSession != consoleSession) return false;
        if (remoteMetric != 0) return false;
        return true;
    }

    private static int Main(string[] args)
    {
        string entryName = null;
        bool dryRun = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--entry", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                entryName = args[++i];
            }
            else if (args[i].Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
            {
                dryRun = true;
            }
        }

        if (string.IsNullOrWhiteSpace(entryName)) return 2;

        int currentSession;
        uint consoleSession;
        int remoteMetric;
        bool allowed = IsPhysicalConsoleSession(out currentSession, out consoleSession, out remoteMetric);

        if (!allowed)
        {
            LogLine("SKIP entry=" + entryName + " session=" + currentSession + " console=" + consoleSession + " remote=" + remoteMetric);
            return 0;
        }

        string entriesPath = Path.Combine(ConfigDir(), "entries.json");
        if (!File.Exists(entriesPath))
        {
            LogLine("ERR missing entries.json for entry=" + entryName);
            return 1;
        }

        EntryRecord found = null;
        try
        {
            var serializer = new JavaScriptSerializer();
            var parsed = serializer.Deserialize<EntriesFile>(File.ReadAllText(entriesPath, Encoding.UTF8));
            if (parsed != null && parsed.Entries != null)
            {
                foreach (var e in parsed.Entries)
                {
                    if (string.Equals(e.Name, entryName, StringComparison.OrdinalIgnoreCase))
                    {
                        found = e;
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            LogLine("ERR parse entries.json entry=" + entryName + " msg=" + ex.Message);
            return 1;
        }

        if (found == null || string.IsNullOrWhiteSpace(found.RawCommand))
        {
            LogLine("ERR unknown entry=" + entryName);
            return 1;
        }

        string cmd = string.Equals(found.ValueKind, "ExpandString", StringComparison.OrdinalIgnoreCase)
            ? Environment.ExpandEnvironmentVariables(found.RawCommand)
            : found.RawCommand;

        if (dryRun)
        {
            LogLine("DRYRUN ALLOW entry=" + entryName + " session=" + currentSession + " console=" + consoleSession + " remote=" + remoteMetric + " cmd=" + cmd);
            return 0;
        }

        var si = new STARTUPINFO();
        si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
        PROCESS_INFORMATION pi;
        var sb = new StringBuilder(cmd);
        bool ok = CreateProcessW(null, sb, IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, null, ref si, out pi);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            LogLine("ERR CreateProcessW entry=" + entryName + " win32=" + err);
            return 1;
        }

        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        LogLine("LAUNCH entry=" + entryName + " session=" + currentSession + " pid=" + pi.dwProcessId);
        return 0;
    }
}
