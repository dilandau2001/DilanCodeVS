using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using ClaudeCodeVS.Core.Voice;

namespace ClaudeCodeVS
{
    /// <summary>
    /// Captura de un micrófono (PCM 16 bits mono, 16 kHz) con waveIn. Abrirlo o cerrarlo puede bloquearse
    /// si el controlador falla, así que nunca se hace en el hilo de la interfaz.
    /// </summary>
    internal sealed class Microphone : IDisposable
    {
        private const int Mapper = -1;
        private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(8);
        private const int CallbackEvent = 0x50000;
        private const int Done = 1;
        private const int Buffers = 6;
        private const int BufferBytes = SpeechSegmenter.SampleRate / 10 * 2; // 100 ms

        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly IntPtr[] _headers = new IntPtr[Buffers];
        private readonly Action<short[]> _samples;
        private readonly Thread _thread;
        private IntPtr _device;
        private volatile bool _stopping;

        /// <summary>Nombres de los micrófonos conectados (recortados por Windows a 31 caracteres).</summary>
        public static List<string> Names()
        {
            var names = new List<string>();
            for (var i = 0; i < waveInGetNumDevs(); i++)
                if (waveInGetDevCaps((IntPtr)i, out var caps, Marshal.SizeOf<DeviceCaps>()) == 0) names.Add(caps.Name);
            return names;
        }

        /// <param name="name">Vacío: el predeterminado de Windows.</param>
        /// <param name="samples">Se llama desde un hilo propio con cada bloque de audio.</param>
        public static async Task<Microphone> OpenAsync(string name, Action<short[]> samples)
        {
            var open = Task.Run(() => new Microphone(name, samples));
            if (await Task.WhenAny(open, Task.Delay(OpenTimeout)).ConfigureAwait(false) == open)
                return await open.ConfigureAwait(false);
            // Si acaba abriéndose más tarde, se cierra.
            _ = open.ContinueWith(t =>
            {
                if (t.Status == TaskStatus.RanToCompletion) t.Result.Dispose();
                else _ = t.Exception;
            }, TaskScheduler.Default);
            throw new InvalidOperationException(
                "The microphone did not respond. Choose another one in the voice settings (right-click the microphone button), or reconnect the device.");
        }

        private Microphone(string name, Action<short[]> samples)
        {
            _samples = samples;
            var format = new WaveFormat
            {
                Tag = 1,
                Channels = 1,
                SampleRate = SpeechSegmenter.SampleRate,
                BytesPerSecond = SpeechSegmenter.SampleRate * 2,
                BlockAlign = 2,
                BitsPerSample = 16,
            };
            var id = string.IsNullOrEmpty(name) ? Mapper : Names().IndexOf(name);
            if (id < 0 && !string.IsNullOrEmpty(name))
            {
                _signal.Dispose();
                throw new InvalidOperationException($"The microphone '{name}' is not connected. Choose another one in the voice settings.");
            }
            var result = waveInOpen(out _device, id, ref format, _signal.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent);
            if (result != 0)
            {
                _signal.Dispose();
                throw new InvalidOperationException(
                    "The microphone could not be opened. Check that one is connected and that desktop apps may use it (Windows Settings > Privacy > Microphone).");
            }

            for (var i = 0; i < Buffers; i++)
            {
                var header = new WaveHeader { Data = Marshal.AllocHGlobal(BufferBytes), Length = BufferBytes };
                _headers[i] = Marshal.AllocHGlobal(Marshal.SizeOf<WaveHeader>());
                Marshal.StructureToPtr(header, _headers[i], false);
                waveInPrepareHeader(_device, _headers[i], Marshal.SizeOf<WaveHeader>());
                waveInAddBuffer(_device, _headers[i], Marshal.SizeOf<WaveHeader>());
            }
            waveInStart(_device);
            _thread = new Thread(Read) { IsBackground = true, Name = "Claude microphone" };
            _thread.Start();
        }

        private void Read()
        {
            var next = 0;
            while (!_stopping)
            {
                _signal.WaitOne(200);
                // Los búferes se completan en el orden en que se entregaron.
                while (!_stopping)
                {
                    var header = Marshal.PtrToStructure<WaveHeader>(_headers[next]);
                    if ((header.Flags & Done) == 0) break;
                    var block = new short[header.Recorded / 2];
                    if (block.Length > 0) Marshal.Copy(header.Data, block, 0, block.Length);
                    waveInAddBuffer(_device, _headers[next], Marshal.SizeOf<WaveHeader>());
                    next = (next + 1) % Buffers;
                    if (block.Length > 0) _samples(block);
                }
            }
        }

        /// <summary>Deja de entregar audio y cierra el dispositivo en segundo plano.</summary>
        public void Dispose()
        {
            _stopping = true;
            _ = Task.Run(Close);
        }

        private void Close()
        {
            if (_device == IntPtr.Zero) return;
            _signal.Set();
            _thread.Join(1000);
            waveInReset(_device);
            foreach (var pointer in _headers)
            {
                var header = Marshal.PtrToStructure<WaveHeader>(pointer);
                waveInUnprepareHeader(_device, pointer, Marshal.SizeOf<WaveHeader>());
                Marshal.FreeHGlobal(header.Data);
                Marshal.FreeHGlobal(pointer);
            }
            waveInClose(_device);
            _device = IntPtr.Zero;
            _signal.Dispose();
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct WaveFormat
        {
            public short Tag;
            public short Channels;
            public int SampleRate;
            public int BytesPerSecond;
            public short BlockAlign;
            public short BitsPerSample;
            public short ExtraSize;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DeviceCaps
        {
            public short Manufacturer;
            public short Product;
            public int DriverVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
            public int Formats;
            public short Channels;
            public short Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHeader
        {
            public IntPtr Data;
            public int Length;
            public int Recorded;
            public IntPtr User;
            public int Flags;
            public int Loops;
            public IntPtr Next;
            public IntPtr Reserved;
        }

        [DllImport("winmm.dll")]
        private static extern int waveInOpen(out IntPtr device, int id, ref WaveFormat format, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveInAddBuffer(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] private static extern int waveInStart(IntPtr device);
        [DllImport("winmm.dll")] private static extern int waveInReset(IntPtr device);
        [DllImport("winmm.dll")] private static extern int waveInClose(IntPtr device);
        [DllImport("winmm.dll")] private static extern int waveInGetNumDevs();
        [DllImport("winmm.dll", EntryPoint = "waveInGetDevCapsW", CharSet = CharSet.Unicode)]
        private static extern int waveInGetDevCaps(IntPtr id, out DeviceCaps caps, int size);
    }
}
