using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace ClaudeCodeVS.Core.Voice
{
    public sealed class VoiceModel
    {
        public string Id { get; set; }
        public string Label { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; }
        public string FileName => $"ggml-{Id}.bin";
        public string Url => "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/" + FileName;
        public int Megabytes => (int)Math.Round(Size / 1e6);
    }

    /// <summary>Modelos de Whisper que el usuario puede descargar cuando quiera usar la voz.</summary>
    public static class VoiceModels
    {
        public static readonly IReadOnlyList<VoiceModel> All = new[]
        {
            Model("tiny-q5_1", "Tiny (fastest, low accuracy)", 32152673, "818710568da3ca15689e31a743197b520007872ff9576237bda97bd1b469c3d7"),
            Model("base-q5_1", "Base (fast)", 59707625, "422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898"),
            Model("small-q5_1", "Small (recommended)", 190085487, "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb"),
            Model("small", "Small full (slightly better, heavier)", 487601967, "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b"),
        };

        public static string DefaultFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeCodeVS", "models");

        public static VoiceModel Find(string id) => All.FirstOrDefault(m => m.Id == id);

        public static string PathOf(VoiceModel model, string folder = null) => Path.Combine(folder ?? DefaultFolder, model.FileName);

        public static bool IsInstalled(VoiceModel model, string folder = null)
        {
            var file = new FileInfo(PathOf(model, folder));
            return file.Exists && file.Length == model.Size;
        }

        public static void Delete(VoiceModel model, string folder = null) => File.Delete(PathOf(model, folder));

        /// <summary>Descarga a un fichero temporal y solo lo instala si tamaño y SHA-256 coinciden.</summary>
        public static async Task DownloadAsync(VoiceModel model, IProgress<int> progress, CancellationToken cancellationToken,
            string folder = null, HttpMessageHandler handler = null)
        {
            folder = folder ?? DefaultFolder;
            Directory.CreateDirectory(folder);
            var target = PathOf(model, folder);
            var partial = target + ".download";
            try
            {
                using (var client = handler == null ? new HttpClient() : new HttpClient(handler, false))
                using (var response = await client.GetAsync(model.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                using (var sha = SHA256.Create())
                {
                    response.EnsureSuccessStatusCode();
                    long total = 0;
                    var percent = -1;
                    var buffer = new byte[81920];
                    using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var output = File.Create(partial))
                    {
                        int read;
                        while ((read = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            await output.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                            sha.TransformBlock(buffer, 0, read, null, 0);
                            total += read;
                            var now = (int)Math.Min(100, total * 100 / model.Size);
                            if (now != percent) progress?.Report(percent = now);
                        }
                    }
                    sha.TransformFinalBlock(buffer, 0, 0);
                    var hash = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                    if (total != model.Size || hash != model.Sha256)
                        throw new InvalidDataException("The downloaded model does not match the expected file and was discarded.");
                }
                File.Delete(target);
                File.Move(partial, target);
            }
            finally
            {
                File.Delete(partial);
            }
        }

        private static VoiceModel Model(string id, string label, long size, string sha) =>
            new VoiceModel { Id = id, Label = label, Size = size, Sha256 = sha };
    }
}
