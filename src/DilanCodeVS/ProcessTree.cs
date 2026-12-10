using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace DilanCodeVS
{
    /// <summary>The processes a process started, and theirs (the .NET test host of vstest.console), from a Toolhelp snapshot.</summary>
    internal static class ProcessTree
    {
        public static List<int> Descendants(int root)
        {
            var parents = new Dictionary<int, int>();
            var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return new List<int>();
            try
            {
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
                for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                    parents[(int)entry.ProcessId] = (int)entry.ParentProcessId;
            }
            finally { CloseHandle(snapshot); }
            var found = new List<int>();
            var known = new HashSet<int> { root };
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var pair in parents)
                    // conhost is the console window of a console program, not part of it; it is attached all the same, harmless.
                    if (!known.Contains(pair.Key) && known.Contains(pair.Value)) { known.Add(pair.Key); found.Add(pair.Key); grew = true; }
            }
            return found;
        }

        private const uint SnapProcess = 0x00000002;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
