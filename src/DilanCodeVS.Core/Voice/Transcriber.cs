using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Voice
{
    public sealed class Transcript
    {
        public string Text { get; set; }
        public string Language { get; set; }
    }

    /// <summary>
    /// Talks to DilanCodeVS.Voice.exe, which keeps the model loaded. It runs in another process so the
    /// native libraries and their dependencies do not mix with those of Visual Studio.
    /// </summary>
    public sealed class Transcriber : IDisposable
    {
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private readonly Process _process;
        // Written without a byte order mark, whatever the console encoding of Visual Studio is.
        private readonly StreamWriter _input;

        public Transcriber(string executable, string modelPath, string language)
        {
            if (!File.Exists(executable)) throw new FileNotFoundException("Voice helper not found: " + executable);
            _process = Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                Arguments = $"\"{modelPath}\" {(language == "es" || language == "en" ? language : "auto")}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = new UTF8Encoding(false),
            });
            _input = new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = false };
        }

        public bool IsRunning => !_process.HasExited;

        public async Task<Transcript> TranscribeAsync(string wavPath)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // In base64 so it does not depend on the console encoding with non-ASCII paths.
                await _input.WriteLineAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(wavPath))).ConfigureAwait(false);
                await _input.FlushAsync().ConfigureAwait(false);
                var line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line == null) throw new InvalidOperationException("The voice helper stopped unexpectedly.");
                var answer = JObject.Parse(line);
                if (answer["error"] != null) throw new InvalidOperationException("Transcription failed: " + (string)answer["error"]);
                return new Transcript { Text = (string)answer["text"] ?? "", Language = (string)answer["language"] };
            }
            finally
            {
                _gate.Release();
            }
        }

        public void Dispose()
        {
            try { if (!_process.HasExited) _process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            _process.Dispose();
        }
    }
}
