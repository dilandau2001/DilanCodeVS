using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using ClaudeCodeVS.Core.Voice;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;
using Task = System.Threading.Tasks.Task;

namespace ClaudeCodeVS
{
    /// <summary>Une el panel con la conversación por voz y sus ajustes.</summary>
    internal sealed partial class ChatControl
    {
        private readonly HashSet<string> _spokenTabs = new HashSet<string>();
        private string _voiceTab;
        private CancellationTokenSource _download;
        private int _downloadPercent;

        private void ConnectVoice()
        {
            var voice = _package.Voice;
            voice.StateChanged += OnVoiceState;
            voice.Heard += OnHeard;
            voice.Notice += OnVoiceNotice;
            voice.SetupNeeded += OnVoiceSetup;
            voice.StopRequested += OnVoiceStop;
        }

        private void DisconnectVoice()
        {
            var voice = _package.Voice;
            voice.StateChanged -= OnVoiceState;
            voice.Heard -= OnHeard;
            voice.Notice -= OnVoiceNotice;
            voice.SetupNeeded -= OnVoiceSetup;
            voice.StopRequested -= OnVoiceStop;
            _download?.Cancel();
        }

        private void OnVoiceState(string state) => Post("voiceState", new { state });
        private void OnHeard(string text) => Post("voiceInput", new { text });
        private void OnVoiceNotice(string text) => Post("voiceNotice", new { text });
        private void OnVoiceSetup() => PostVoiceSettings(true, "Download a voice model to talk to Claude.");

        private void OnVoiceStop()
        {
            _package.Voice.Silence();
            Post("voiceStop");
        }

        private void PostVoiceSettings(bool open, string message = null) => _package.Run(async () =>
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var options = _package.Options;
            Post("voiceSettings", new
            {
                open,
                message,
                interaction = options.VoiceInteraction.ToString(),
                model = options.VoiceModel.ToString(),
                language = options.VoiceLanguage.ToString(),
                microphone = options.VoiceMicrophone,
                microphones = Microphone.Names(),
                downloading = _download != null,
                percent = _downloadPercent,
                models = Enum.GetValues(typeof(VoiceModelSize)).Cast<VoiceModelSize>().Select(size =>
                {
                    var model = VoiceController.ModelFor(size);
                    return new { value = size.ToString(), label = model.Label, megabytes = model.Megabytes, installed = VoiceModels.IsInstalled(model) };
                }),
            });
        });

        private async Task HandleVoiceAsync(string type, string tab, JObject message)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            var options = _package.Options;
            switch (type)
            {
                case "voice":
                    _package.Voice.Toggle();
                    break;
                case "voiceSent":
                    // Las respuestas de esta pestaña se leen hasta que se vuelva a escribir en ella.
                    _voiceTab = tab;
                    if (options.VoiceInteraction != VoiceInteraction.WrittenReply) _spokenTabs.Add(tab);
                    break;
                case "voiceOpenSettings":
                    PostVoiceSettings(true);
                    break;
                case "voiceSet":
                {
                    _package.Voice.Stop();
                    _package.Voice.Unload();
                    if (Enum.TryParse((string)message["interaction"], out VoiceInteraction interaction)) options.VoiceInteraction = interaction;
                    if (Enum.TryParse((string)message["model"], out VoiceModelSize size)) options.VoiceModel = size;
                    if (Enum.TryParse((string)message["language"], out VoiceLanguage language)) options.VoiceLanguage = language;
                    if ((string)message["microphone"] is string microphone) options.VoiceMicrophone = microphone;
                    options.SaveSettingsToStorage();
                    PostVoiceSettings(true);
                    break;
                }
                case "voiceDownload":
                    await DownloadVoiceModelAsync();
                    break;
                case "voiceCancel":
                    _download?.Cancel();
                    break;
                case "voiceDelete":
                    _package.Voice.Stop();
                    _package.Voice.Unload();
                    try
                    {
                        VoiceModels.Delete(VoiceController.ModelFor(options.VoiceModel));
                        PostVoiceSettings(true, "Model deleted.");
                    }
                    catch (Exception ex) { PostVoiceSettings(true, "Could not delete the model: " + ex.Message); }
                    break;
            }
        }

        private async Task DownloadVoiceModelAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_download != null) return;
            var model = VoiceController.ModelFor(_package.Options.VoiceModel);
            var download = _download = new CancellationTokenSource();
            _downloadPercent = 0;
            PostVoiceSettings(true);
            var result = "Model ready. Press Ctrl+Shift+Alt+V or the microphone to talk.";
            try
            {
                var progress = new Progress<int>(percent =>
                {
                    _downloadPercent = percent;
                    Post("voiceProgress", new { percent });
                });
                await Task.Run(() => VoiceModels.DownloadAsync(model, progress, download.Token));
            }
            catch (OperationCanceledException) { result = "Download cancelled."; }
            catch (Exception ex) { result = "Download failed: " + ex.Message; }
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            _download = null;
            download.Dispose();
            PostVoiceSettings(true, result);
        }

        private void SpeakResult(string tab, Conversation conversation)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_spokenTabs.Contains(tab)) _package.Voice.Speak(VoiceText.Speakable(conversation.LastResult));
        }

        private void SpeakAttention(string tab)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_spokenTabs.Contains(tab)) _package.Voice.Speak(_package.Voice.AttentionText);
        }
    }
}
