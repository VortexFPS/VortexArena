# Run a program on a Windows desktop of its own, so that no window of it can appear, or take the keyboard, on the
# desktop in use. Its output goes to this script's output. Everything it started ends with it, or at the time limit.
#
#   pwsh -File tools/lib/hidden-desktop.ps1 <seconds> <log file> <program> [arguments...]
param([int]$Limit, [string]$Log, [string]$Program, [Parameter(ValueFromRemainingArguments)][string[]]$Rest)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
public static class HiddenDesktop
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Startup { public int cb; public string r, desktop, title; public int x, y, w, h, cx, cy, fill, flags; public short show, r2; public IntPtr r3, i, o, e; }
    [StructLayout(LayoutKind.Sequential)] struct Proc { public IntPtr process, thread; public int pid, tid; }
    [StructLayout(LayoutKind.Sequential)] struct Security { public int n; public IntPtr d; public int inherit; }
    [StructLayout(LayoutKind.Sequential)]
    struct Limits { public long a, b; public int flags; public UIntPtr c, d; public int e; public UIntPtr f; public int g, h; public long i0, i1, i2, i3, i4, i5; public UIntPtr j, k, l, m; }
    [DllImport("user32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateDesktopW(string n, IntPtr d, IntPtr m, int f, uint access, IntPtr s);
    [DllImport("user32")] static extern bool CloseDesktop(IntPtr h);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateFileW(string n, uint a, int share, ref Security s, int c, int f, IntPtr t);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr p, IntPtr t, bool inherit, int flags, IntPtr env, string dir, ref Startup s, out Proc r);
    [DllImport("kernel32", SetLastError = true)] static extern IntPtr CreateJobObjectW(IntPtr s, IntPtr n);
    [DllImport("kernel32", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr j, int c, ref Limits l, int n);
    [DllImport("kernel32", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr j, IntPtr p);
    [DllImport("kernel32")] static extern uint ResumeThread(IntPtr t);
    [DllImport("kernel32")] static extern uint WaitForSingleObject(IntPtr h, int ms);
    [DllImport("kernel32")] static extern bool GetExitCodeProcess(IntPtr p, out int code);
    [DllImport("kernel32")] static extern bool TerminateProcess(IntPtr p, int code);
    [DllImport("kernel32")] static extern bool CloseHandle(IntPtr h);
    static void Check(bool ok, string what) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), what); }

    public static int Run(string command, string dir, string log, int seconds)
    {
        string name = "vx-quiet-" + Environment.ProcessId;
        IntPtr desk = CreateDesktopW(name, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
        Check(desk != IntPtr.Zero, "CreateDesktop");
        var sec = new Security { n = Marshal.SizeOf<Security>(), inherit = 1 };
        IntPtr file = CreateFileW(log, 0x40000000, 3, ref sec, 2, 0x80, IntPtr.Zero);
        IntPtr nul = CreateFileW("NUL", 0x80000000, 3, ref sec, 3, 0, IntPtr.Zero);
        Check(file != (IntPtr)(-1), "log file");
        IntPtr job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        var lim = new Limits { flags = 0x2000 };                      // end everything in the job when it closes
        Check(SetInformationJobObject(job, 9, ref lim, Marshal.SizeOf<Limits>()), "SetInformationJobObject");
        var s = new Startup { cb = Marshal.SizeOf<Startup>(), desktop = name, flags = 0x100, i = nul, o = file, e = file };
        // suspended until it is in the job, so that no child can escape; no console window
        Check(CreateProcessW(null, new StringBuilder(command), IntPtr.Zero, IntPtr.Zero, true, 0x08000004, IntPtr.Zero, dir, ref s, out Proc p), "CreateProcess");
        if (!AssignProcessToJobObject(job, p.process)) { TerminateProcess(p.process, 1); Check(false, "AssignProcessToJobObject"); }
        ResumeThread(p.thread);
        int code = 124;
        if (WaitForSingleObject(p.process, seconds * 1000) == 0) GetExitCodeProcess(p.process, out code);
        foreach (var h in new[] { job, p.thread, p.process, file, nul }) CloseHandle(h);
        CloseDesktop(desk);
        return code;
    }
}
'@
function Quote([string]$a) {
    if ($a -ne '' -and $a -notmatch '[\s"]') { return $a }
    '"' + ($a -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
}
$line = (@($Program) + @($Rest | Where-Object { $null -ne $_ }) | ForEach-Object { Quote $_ }) -join ' '
exit [HiddenDesktop]::Run($line, (Get-Location).Path, $Log, $Limit)
