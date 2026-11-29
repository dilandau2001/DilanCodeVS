using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Speech.Synthesis;
using System.Threading;
using System.Windows.Threading;
using ClaudeCodeVS.Core.Voice;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    public enum VoiceInteraction
    {
        [Description("Shortcut, spoken reply")] SpokenReply,
        [Description("Shortcut, written reply")] WrittenReply,
        [Description("Always listening for 'Claude'")] Continuous,
        [Description("Windows dictation (no download)")] WindowsDictation,
    }

    /// <summary>El orden coincide con VoiceModels.All.</summary>
    public enum VoiceModelSize { Tiny, Base, Small, SmallFull }

    public enum VoiceLanguage { Auto, Spanish, English }

    /// <summary>
    /// Conversación por voz: micrófono, transcripción local y lectura de respuestas. Todo en el hilo de la
    /// interfaz salvo la captura y la transcripción. Nunca se aprueban permisos por voz.
    /// </summary>
    internal sealed class VoiceController : IDisposable
    {
        private static readonly TimeSpan NoSpeechTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan UnloadAfter = TimeSpan.FromMinutes(10);

        private readonly ClaudeCodePackage _package;
        private readonly SpeechSegmenter _segmenter = new SpeechSegmenter();
        private readonly DispatcherTimer _timeout;
        private readonly DispatcherTimer _unload;
        private Microphone _microphone;
        private bool _opening;
        private int _generation;
        private Transcriber _transcriber;
        private string _transcriberKey;
        private SpeechSynthesizer _synthesizer;
        private volatile bool _muted;
        private bool _continuous;
        private int _pending;
        private string _language;
        private bool _warnedNoVoice;

        public VoiceController(ClaudeCodePackage package)
        {
            _package = package;
            _timeout = new DispatcherTimer { Interval = NoSpeechTimeout };
            _timeout.Tick += (s, e) =>
            {
                if (!_segmenter.Speaking) Stop("Voice: nothing heard.");
            };
            _unload = new DispatcherTimer { Interval = UnloadAfter };
            _unload.Tick += (s, e) =>
            {
                if (Listening || _pending > 0) return;
                _unload.Stop();
                Unload();
            };
            _segmenter.Utterance += samples => OnUiThread(() => OnUtterance(samples));
        }

        public bool Listening => _microphone != null;

        private void OnUiThread(Action action) => _package.Run(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            action();
        });

        /// <summary>Estado para el panel: off, listening, wake, transcribing o speaking.</summary>
        public event Action<string> StateChanged;
        /// <summary>Texto que hay que enviar a la conversación activa.</summary>
        public event Action<string> Heard;
        public event Action StopRequested;
        public event Action<string> Notice;
        /// <summary>Falta descargar el modelo: el panel abre sus ajustes de voz.</summary>
        public event Action SetupNeeded;

        /// <summary>Aviso de permiso pendiente en el idioma que se está hablando.</summary>
        public string AttentionText => _language == "es"
            ? "Claude necesita tu permiso. Revísalo en el panel."
            : "Claude needs your permission. Check the panel.";

        public static VoiceModel ModelFor(VoiceModelSize size) => VoiceModels.All[(int)size];

        private static string Helper => Path.Combine(Path.GetDirectoryName(typeof(VoiceController).Assembly.Location), "Voice", "ClaudeCodeVS.Voice.exe");

        /// <summary>El atajo y el botón del micrófono.</summary>
        public void Toggle()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var options = _package.Options;
            if (options.VoiceInteraction == VoiceInteraction.WindowsDictation)
            {
                Dictation.Toggle();
                return;
            }
            if (_synthesizer?.State == SynthesizerState.Speaking)
            {
                // Interrumpir la lectura para contestar.
                _synthesizer.SpeakAsyncCancelAll();
                if (Listening) return;
            }
            if (_opening)
            {
                Stop();
                return;
            }
            if (Listening)
            {
                // Segunda pulsación: enviar ya lo dicho (o apagar la escucha continua).
                if (!_continuous && _segmenter.Speaking) _segmenter.Flush();
                else Stop();
                return;
            }
            if (!VoiceModels.IsInstalled(ModelFor(options.VoiceModel)))
            {
                SetupNeeded?.Invoke();
                return;
            }

            _continuous = options.VoiceInteraction == VoiceInteraction.Continuous;
            Load();
            _segmenter.Reset();
            _muted = false;
            _package.Run(() => OpenMicrophoneAsync(options.VoiceMicrophone));
        }

        private async Task OpenMicrophoneAsync(string name)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var generation = ++_generation;
            _opening = true;
            Report("opening");
            Microphone microphone = null;
            try
            {
                microphone = await Microphone.OpenAsync(name, block =>
                {
                    if (!_muted && generation == _generation) _segmenter.Add(block, block.Length);
                });
            }
            catch
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (generation == _generation)
                {
                    _opening = false;
                    Report("off");
                }
                throw;
            }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            // Se canceló mientras se abría.
            if (generation != _generation)
            {
                microphone.Dispose();
                return;
            }
            _opening = false;
            _microphone = microphone;
            if (!_continuous) _timeout.Start();
            Report(_continuous ? "wake" : "listening");
        }

        public void Stop(string notice = null)
        {
            _timeout.Stop();
            _generation++;
            _opening = false;
            _microphone?.Dispose();
            _microphone = null;
            _segmenter.Reset();
            Report(_pending > 0 ? "transcribing" : "off");
            if (notice != null) Notice?.Invoke(notice);
        }

        /// <summary>Descarta el modelo cargado (al cambiar de modelo o idioma, o para borrarlo).</summary>
        public void Unload()
        {
            _transcriber?.Dispose();
            _transcriber = null;
        }

        private void Load()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var options = _package.Options;
            var model = VoiceModels.PathOf(ModelFor(options.VoiceModel));
            var language = options.VoiceLanguage == VoiceLanguage.Spanish ? "es" : options.VoiceLanguage == VoiceLanguage.English ? "en" : "auto";
            var key = model + "|" + language;
            if (_transcriber == null || !_transcriber.IsRunning || _transcriberKey != key)
            {
                Unload();
                _transcriber = new Transcriber(Helper, model, language);
                _transcriberKey = key;
            }
            _unload.Stop();
            _unload.Start();
        }

        private void OnUtterance(short[] samples)
        {
            if (!Listening) return;
            if (!_continuous) Stop();
            _package.Run(() => TranscribeAsync(samples, _continuous));
        }

        private async Task TranscribeAsync(short[] samples, bool continuous)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Load();
            var transcriber = _transcriber;
            var path = Path.Combine(Path.GetTempPath(), "claude-vs-voice-" + Guid.NewGuid().ToString("N") + ".wav");
            _pending++;
            if (!continuous) Report("transcribing");
            Transcript transcript;
            try
            {
                SpeechSegmenter.WriteWav(path, samples);
                await System.Threading.Tasks.TaskScheduler.Default;
                transcript = await transcriber.TranscribeAsync(path);
            }
            finally
            {
                // El audio no se conserva.
                File.Delete(path);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _pending--;
                if (!Listening) Report("off");
            }

            _language = transcript.Language;
            var text = VoiceText.Clean(transcript.Text);
            if (continuous)
            {
                text = VoiceText.AfterWakeWord(text);
                if (text == null) return;
            }
            if (string.IsNullOrEmpty(text))
            {
                if (!continuous) Notice?.Invoke("Voice: nothing understood.");
                return;
            }
            if (VoiceText.Command(text) == VoiceCommand.Stop) StopRequested?.Invoke();
            else Heard?.Invoke(text);
        }

        /// <summary>Lee en voz alta con una voz de Windows del idioma hablado; si no la hay, calla.</summary>
        public void Speak(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (string.IsNullOrWhiteSpace(text)) return;
            if (_synthesizer == null)
            {
                _synthesizer = new SpeechSynthesizer();
                _synthesizer.SetOutputToDefaultAudioDevice();
                _synthesizer.SpeakCompleted += (s, e) => OnUiThread(() =>
                {
                    if (_synthesizer.State == SynthesizerState.Speaking) return;
                    // Volver a escuchar sin los restos de la propia voz.
                    _segmenter.Reset();
                    _muted = false;
                    Report(Listening ? (_continuous ? "wake" : "listening") : "off");
                });
            }

            var language = _language ?? "en";
            var voice = _synthesizer.GetInstalledVoices()
                .FirstOrDefault(v => v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == language);
            if (voice == null)
            {
                if (!_warnedNoVoice)
                    Notice?.Invoke($"No Windows voice is installed for '{language}', so replies are not read aloud. Add one in Windows Settings > Time & language > Speech.");
                _warnedNoVoice = true;
                return;
            }
            _synthesizer.SpeakAsyncCancelAll();
            _synthesizer.SelectVoice(voice.VoiceInfo.Name);
            // El micrófono se silencia para no oírse a sí mismo.
            _muted = true;
            Report("speaking");
            _synthesizer.SpeakAsync(text);
        }

        public void Silence() => _synthesizer?.SpeakAsyncCancelAll();

        private void Report(string state) => StateChanged?.Invoke(state);

        public void Dispose()
        {
            _timeout.Stop();
            _unload.Stop();
            _microphone?.Dispose();
            _microphone = null;
            _synthesizer?.Dispose();
            Unload();
        }
    }
}
