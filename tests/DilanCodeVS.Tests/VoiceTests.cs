using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Voice;
using Xunit;

namespace DilanCodeVS.Tests
{
    public class VoiceTests
    {
        [Fact]
        public void Wake_word_is_required_and_removed()
        {
            Assert.Equal("build the solution", VoiceText.AfterWakeWord("Claude, build the solution"));
            Assert.Equal("compila", VoiceText.AfterWakeWord("Oye Claude, compila"));
            Assert.Null(VoiceText.AfterWakeWord("Cloud deployment is broken"));
            Assert.Null(VoiceText.AfterWakeWord("I asked Claude yesterday"));
        }

        [Fact]
        public void Noise_annotations_and_stop_commands()
        {
            Assert.Equal("", VoiceText.Clean(" [BLANK_AUDIO] (music) ... "));
            Assert.Equal("add a test", VoiceText.Clean("[noise] add a test"));
            Assert.Equal(VoiceCommand.Stop, VoiceText.Command("Para."));
            Assert.Equal(VoiceCommand.None, VoiceText.Command("stop the service on startup"));
        }

        [Fact]
        public void Spoken_reply_skips_code_and_cuts_at_a_sentence()
        {
            var text = VoiceText.Speakable("## Done\nI fixed `Login`:\n```cs\nvar x = 1;\n```\n| a | b |\nSee [Program.cs](App/Program.cs).");
            Assert.Equal("Done. I fixed Login: See Program.cs.", text);
            var cut = VoiceText.Speakable(string.Concat(Enumerable.Repeat("This is a sentence. ", 40)), 100);
            Assert.True(cut.Length <= 100);
            Assert.EndsWith("sentence.", cut);
        }

        [Fact]
        public void Segmenter_delivers_one_utterance_after_silence()
        {
            var segmenter = new SpeechSegmenter { SilenceMilliseconds = 600 };
            var utterances = new List<short[]>();
            segmenter.Utterance += utterances.Add;

            Feed(segmenter, 0, 1000);
            Feed(segmenter, 50, 100);   // a click is not a phrase
            Feed(segmenter, 0, 1000);
            Assert.Empty(utterances);

            Feed(segmenter, 8000, 900);
            Feed(segmenter, 0, 400);    // short pause inside the phrase
            Feed(segmenter, 8000, 500);
            Feed(segmenter, 0, 700);
            var utterance = Assert.Single(utterances);
            Assert.InRange(utterance.Length / (double)SpeechSegmenter.SampleRate, 2.0, 2.9);
        }

        [Fact]
        public void Segmenter_hears_a_headset_with_low_gain()
        {
            // Measured: a gaming headset gives a background of about 5; quiet speech of a few hundred.
            var segmenter = new SpeechSegmenter { SilenceMilliseconds = 600 };
            var utterances = new List<short[]>();
            segmenter.Utterance += utterances.Add;

            Feed(segmenter, 5, 1000);
            Feed(segmenter, 250, 900);
            Feed(segmenter, 5, 700);

            Assert.Single(utterances);
        }

        [Fact]
        public void Manual_send_takes_quiet_speech_but_not_silence()
        {
            var segmenter = new SpeechSegmenter();
            Feed(segmenter, 5, 1000);
            Feed(segmenter, 100, 1500);   // below the voice threshold, well above the noise
            Assert.False(segmenter.Speaking);
            var heard = segmenter.TakeHeard();
            Assert.NotNull(heard);
            Assert.InRange(heard.Length / (double)SpeechSegmenter.SampleRate, 2.4, 2.6);

            Feed(segmenter, 5, 2000);
            Assert.InRange(segmenter.PeakLevel, 4, 6);
            Assert.Null(segmenter.TakeHeard());
        }

        [Fact]
        public async Task Download_installs_only_a_file_with_the_expected_hash()
        {
            var folder = Path.Combine(Path.GetTempPath(), "voice-test-" + Guid.NewGuid().ToString("N"));
            var bytes = Enumerable.Range(0, 200000).Select(i => (byte)i).ToArray();
            var sha = BitConverter.ToString(SHA256.Create().ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            var good = new VoiceModel { Id = "test", Size = bytes.Length, Sha256 = sha };
            var bad = new VoiceModel { Id = "bad", Size = bytes.Length, Sha256 = new string('0', 64) };
            try
            {
                await VoiceModels.DownloadAsync(good, null, CancellationToken.None, folder, new Fixed(bytes));
                Assert.True(VoiceModels.IsInstalled(good, folder));
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    VoiceModels.DownloadAsync(bad, null, CancellationToken.None, folder, new Fixed(bytes)));
                Assert.Single(Directory.GetFiles(folder));
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }

        private static void Feed(SpeechSegmenter segmenter, int amplitude, int milliseconds)
        {
            var samples = Enumerable.Range(0, milliseconds * 16).Select(i => (short)(i % 2 == 0 ? amplitude : -amplitude)).ToArray();
            segmenter.Add(samples, samples.Length);
        }

        private sealed class Fixed : HttpMessageHandler
        {
            private readonly byte[] _content;
            public Fixed(byte[] content) => _content = content;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_content) });
        }
    }
}
