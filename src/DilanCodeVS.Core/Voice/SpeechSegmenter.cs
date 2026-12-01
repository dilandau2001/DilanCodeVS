using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DilanCodeVS.Core.Voice
{
    /// <summary>
    /// Cuts phrases from a 16-bit mono 16 kHz PCM audio stream: it starts when the volume exceeds
    /// the background noise and ends after a silence.
    /// </summary>
    public sealed class SpeechSegmenter
    {
        public const int SampleRate = 16000;
        private const int Window = SampleRate / 50; // 20 ms
        private const int PreRollWindows = 15;
        private const int StartWindows = 4;
        private const int MinimumVoiceWindows = 12;

        private readonly Queue<short[]> _preRoll = new Queue<short[]>();
        private readonly List<short> _utterance = new List<short>();
        private readonly List<short> _pending = new List<short>();
        // Everything heard since the last reset, for a manual send when no phrase was detected.
        private readonly List<short> _heard = new List<short>();
        private double _noise = 100;
        private int _loud;
        private int _quiet;
        private int _voiced;
        private bool _speaking;

        /// <summary>Silence that ends the phrase.</summary>
        public int SilenceMilliseconds { get; set; } = 1200;
        public int MaximumSeconds { get; set; } = 60;
        /// <summary>
        /// Lowest level (RMS of a 20 ms window) that counts as voice, besides three times the background noise.
        /// Headsets with a low gain give speech of about 200-500.
        /// </summary>
        public double MinimumLevel { get; set; } = 150;

        /// <summary>Loudest window since the last reset, to tell the user when the microphone hears nothing.</summary>
        public double PeakLevel { get; private set; }

        /// <summary>Estimated background noise.</summary>
        public double NoiseLevel => _noise;

        // Quietest level heard, rising only very slowly: unlike _noise, quiet speech does not raise it.
        private double _floor = double.MaxValue;
        public bool Speaking => _speaking;

        public event Action<short[]> Utterance;

        public void Add(short[] samples, int count)
        {
            for (var i = 0; i < count; i++)
            {
                _pending.Add(samples[i]);
                if (_pending.Count < Window) continue;
                Process(_pending.ToArray());
                _pending.Clear();
            }
        }

        /// <summary>Delivers what is being said without waiting for the silence.</summary>
        public void Flush()
        {
            if (_speaking) Finish();
        }

        /// <summary>
        /// For a manual send (second press) when no phrase was detected: what was heard since the last reset,
        /// if something was clearly louder than the background noise; null if it was only silence.
        /// </summary>
        public short[] TakeHeard()
        {
            var floor = _floor == double.MaxValue ? 0 : _floor;
            var heard = PeakLevel > Math.Max(60, floor * 4) && _heard.Count >= MinimumVoiceWindows * Window ? _heard.ToArray() : null;
            Reset();
            return heard;
        }

        public void Reset()
        {
            _heard.Clear();
            PeakLevel = 0;
            _preRoll.Clear();
            _utterance.Clear();
            _pending.Clear();
            _loud = _quiet = _voiced = 0;
            _speaking = false;
        }

        private void Process(short[] window)
        {
            var level = Math.Sqrt(window.Average(s => (double)s * s));
            if (level > PeakLevel) PeakLevel = level;
            _floor = level < _floor ? level : _floor * 0.999 + level * 0.001;
            if (_heard.Count < MaximumSeconds * SampleRate) _heard.AddRange(window);
            var loud = level > Math.Max(MinimumLevel, _noise * 3);
            if (!_speaking)
            {
                _preRoll.Enqueue(window);
                if (_preRoll.Count > PreRollWindows) _preRoll.Dequeue();
                if (!loud)
                {
                    _loud = 0;
                    _noise = _noise * 0.95 + level * 0.05;
                    return;
                }
                if (++_loud < StartWindows) return;
                _speaking = true;
                _voiced = _loud;
                _quiet = 0;
                foreach (var previous in _preRoll) _utterance.AddRange(previous);
                _preRoll.Clear();
                return;
            }

            _utterance.AddRange(window);
            if (loud) { _voiced++; _quiet = 0; }
            else _quiet++;
            if (_quiet * 20 >= SilenceMilliseconds || _utterance.Count >= MaximumSeconds * SampleRate) Finish();
        }

        private void Finish()
        {
            var samples = _utterance.ToArray();
            var voiced = _voiced;
            Reset();
            // A knock or a click is not a phrase.
            if (voiced >= MinimumVoiceWindows) Utterance?.Invoke(samples);
        }

        public static void WriteWav(string path, short[] samples)
        {
            using (var writer = new BinaryWriter(File.Create(path)))
            {
                var bytes = samples.Length * 2;
                writer.Write(new[] { 'R', 'I', 'F', 'F' });
                writer.Write(36 + bytes);
                writer.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(SampleRate);
                writer.Write(SampleRate * 2);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write(new[] { 'd', 'a', 't', 'a' });
                writer.Write(bytes);
                foreach (var sample in samples) writer.Write(sample);
            }
        }
    }
}
