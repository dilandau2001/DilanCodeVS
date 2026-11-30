using System;
using System.Runtime.InteropServices;

namespace DilanCodeVS
{
    /// <summary>Talking to the agent: turns on Windows dictation (Win+H) on the text box.</summary>
    internal static class Dictation
    {
        private const byte LeftWindows = 0x5B;
        private const byte KeyH = 0x48;
        private const uint KeyUp = 2;

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

        public static void Toggle()
        {
            keybd_event(LeftWindows, 0, 0, UIntPtr.Zero);
            keybd_event(KeyH, 0, 0, UIntPtr.Zero);
            keybd_event(KeyH, 0, KeyUp, UIntPtr.Zero);
            keybd_event(LeftWindows, 0, KeyUp, UIntPtr.Zero);
        }
    }
}