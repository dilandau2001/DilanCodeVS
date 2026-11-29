using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace ClaudeCodeVS.Core.Terminal
{
    /// <summary>Un proceso conectado a una pseudoconsola de Windows (ConPTY).</summary>
    public sealed class PseudoConsole : IDisposable
    {
        private readonly object _gate = new object();
        private IntPtr _console;
        private IntPtr _process;
        private FileStream _input;
        private FileStream _output;
        private bool _disposed;

        /// <summary>Texto que escribe el proceso (con secuencias VT). Llega en un hilo propio.</summary>
        public event Action<string> Output;

        /// <param name="environment">Bloque de entorno completo para el proceso.</param>
        public void Start(string commandLine, string workingDirectory, IDictionary<string, string> environment, short columns = 120, short rows = 30)
        {
            Check(CreatePipe(out var inputRead, out var inputWrite, IntPtr.Zero, 0));
            Check(CreatePipe(out var outputRead, out var outputWrite, IntPtr.Zero, 0));
            var result = CreatePseudoConsole(new Coord { X = columns, Y = rows }, inputRead, outputWrite, 0, out _console);
            // La pseudoconsola duplica estos extremos.
            inputRead.Dispose();
            outputWrite.Dispose();
            if (result != 0) throw new Win32Exception(result);

            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            var attributes = Marshal.AllocHGlobal(size);
            var block = Marshal.StringToHGlobalUni(EnvironmentBlock(environment));
            try
            {
                Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size));
                Check(UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x00020016 /* PSEUDOCONSOLE */, _console, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero));
                var startup = new StartupInfoEx { AttributeList = attributes };
                startup.StartupInfo.Size = Marshal.SizeOf(typeof(StartupInfoEx));
                // Sin manejadores estándar propios el hijo usa los de la pseudoconsola.
                startup.StartupInfo.Flags = 0x100 /* STARTF_USESTDHANDLES */;
                Check(CreateProcess(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, false,
                    0x00080000 /* EXTENDED_STARTUPINFO_PRESENT */ | 0x00000400 /* CREATE_UNICODE_ENVIRONMENT */,
                    block, workingDirectory, ref startup, out var info));
                _process = info.Process;
                CloseHandle(info.Thread);
                DeleteProcThreadAttributeList(attributes);
            }
            finally
            {
                Marshal.FreeHGlobal(attributes);
                Marshal.FreeHGlobal(block);
            }

            _input = new FileStream(inputWrite, FileAccess.Write);
            _output = new FileStream(outputRead, FileAccess.Read);
            new Thread(Read) { IsBackground = true, Name = "Claude terminal" }.Start();
        }

        private static string EnvironmentBlock(IDictionary<string, string> environment) =>
            string.Concat(environment.OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase).Select(v => v.Key + "=" + v.Value + "\0")) + "\0";

        private void Read()
        {
            var bytes = new byte[8192];
            var characters = new char[8192];
            // El decodificador conserva los caracteres partidos entre dos lecturas.
            var decoder = Encoding.UTF8.GetDecoder();
            try
            {
                int read;
                while ((read = _output.Read(bytes, 0, bytes.Length)) > 0)
                {
                    var count = decoder.GetChars(bytes, 0, read, characters, 0);
                    if (count > 0) Output?.Invoke(new string(characters, 0, count));
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        public void Write(string text)
        {
            lock (_gate)
            {
                if (_disposed || _input == null) return;
                var bytes = new UTF8Encoding(false).GetBytes(text);
                try
                {
                    _input.Write(bytes, 0, bytes.Length);
                    _input.Flush();
                }
                catch (IOException) { }
            }
        }

        public void Resize(short columns, short rows)
        {
            lock (_gate)
            {
                if (!_disposed && _console != IntPtr.Zero && columns > 0 && rows > 0)
                    ResizePseudoConsole(_console, new Coord { X = columns, Y = rows });
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                // Cerrar la consola termina los procesos conectados.
                if (_console != IntPtr.Zero) ClosePseudoConsole(_console);
                _input?.Dispose();
                _output?.Dispose();
                if (_process != IntPtr.Zero) CloseHandle(_process);
            }
        }

        private static void Check(bool ok)
        {
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Coord { public short X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
            public short ShowWindow, Reserved2Size;
            public IntPtr Reserved2, StdInput, StdOutput, StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx { public StartupInfo StartupInfo; public IntPtr AttributeList; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation { public IntPtr Process, Thread; public int ProcessId, ThreadId; }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, int size);

        [DllImport("kernel32.dll")]
        private static extern int CreatePseudoConsole(Coord size, SafeFileHandle input, SafeFileHandle output, uint flags, out IntPtr console);

        [DllImport("kernel32.dll")]
        private static extern int ResizePseudoConsole(IntPtr console, Coord size);

        [DllImport("kernel32.dll")]
        private static extern void ClosePseudoConsole(IntPtr console);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcess(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
            bool inheritHandles, uint flags, IntPtr environment, string currentDirectory, ref StartupInfoEx startupInfo, out ProcessInformation information);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
