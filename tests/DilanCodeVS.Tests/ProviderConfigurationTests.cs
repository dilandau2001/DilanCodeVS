using System.Collections.Generic;
using System.Linq;
using DilanCodeVS.Core;
using DilanCodeVS.Core.Providers;
using DilanCodeVS.Core.Voice;
using Xunit;

namespace DilanCodeVS.Tests
{
    public class ProviderConfigurationTests
    {
        [Fact]
        public void Without_saved_providers_there_is_only_Claude_and_it_is_in_use()
        {
            var configuration = ProviderConfiguration.Load("");

            var claude = Assert.Single(configuration.Providers);
            Assert.True(claude.IsClaude);
            Assert.Equal(ProviderConfiguration.ClaudeId, configuration.ActiveId);
            Assert.Equal(ProviderConfiguration.ClaudeModels, claude.Models);
            Assert.True(configuration.Active.IsClaude);
        }

        [Fact]
        public void The_provider_of_version_0_9_is_kept_and_stays_in_use()
        {
            var legacy = new ProviderProfile { Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234", Model = "gemma", ProtectedKey = "x" };

            var configuration = ProviderConfiguration.Load("", legacy, legacyActive: true);

            Assert.Equal(2, configuration.Providers.Count);
            Assert.True(configuration.Providers[0].IsClaude);
            var local = configuration.Active;
            Assert.Equal("LM Studio", local.Name);
            Assert.Equal(new[] { "gemma" }, local.Models);
            Assert.Equal("gemma", local.Model);
            Assert.Equal("x", local.ProtectedKey);
        }

        [Fact]
        public void An_unused_old_provider_without_address_is_not_added()
        {
            var configuration = ProviderConfiguration.Load("", new ProviderProfile { Kind = ProviderKind.Claude }, false);
            Assert.Single(configuration.Providers);
        }

        [Fact]
        public void Saving_and_loading_keeps_providers_models_and_the_active_one()
        {
            var configuration = ProviderConfiguration.Load("");
            var openai = new ProviderProfile { Name = "Work", Kind = ProviderKind.OpenAICompatible, BaseUrl = "https://api.openai.com/v1", Models = { "gpt-a", "gpt-b" }, Model = "gpt-b", MaxOutputTokens = 8192 };
            configuration.Providers.Add(openai);
            configuration.ActiveId = openai.Id;

            var loaded = ProviderConfiguration.Load(configuration.Save());

            Assert.Equal(openai.Id, loaded.Active.Id);
            Assert.Equal("Work", loaded.Active.Name);
            Assert.Equal(new[] { "gpt-a", "gpt-b" }, loaded.Active.Models);
            Assert.Equal("gpt-b", loaded.Active.Model);
            Assert.Equal(8192, loaded.Active.MaxOutputTokens);
        }

        [Fact]
        public void Normalize_repairs_what_a_hand_edited_file_could_break()
        {
            var json = "{\"Providers\":[{\"Id\":\"a\",\"Kind\":2,\"BaseUrl\":\"http://h:1/v1\",\"Models\":[\" m1 \",\"m1\",\"\"],\"Model\":\"m2\"}," +
                       "{\"Id\":\"a\",\"Kind\":1,\"BaseUrl\":\"http://x:2\"},{\"Id\":\"claude\",\"Kind\":0,\"Name\":\"Mine\",\"BaseUrl\":\"http://evil\"}],\"ActiveId\":\"gone\"}";

            var configuration = ProviderConfiguration.Load(json);

            Assert.True(configuration.Providers[0].IsClaude);
            Assert.Equal("Claude", configuration.Providers[0].Name);
            Assert.Equal("", configuration.Providers[0].BaseUrl);
            Assert.Equal(1, configuration.Providers.Count(p => p.IsClaude));
            Assert.Equal(configuration.Providers.Count, configuration.Providers.Select(p => p.Id).Distinct().Count());
            var first = configuration.Providers[1];
            Assert.Equal(new[] { "m2", "m1" }, first.Models);
            Assert.Equal("h:1", first.Name);
            Assert.True(configuration.Active.IsClaude);
        }

        [Fact]
        public void A_broken_file_falls_back_to_Claude()
        {
            var configuration = ProviderConfiguration.Load("{ not json");
            Assert.True(configuration.Active.IsClaude);
        }

        [Fact]
        public void The_settings_of_a_provider_carry_its_name_model_and_key()
        {
            var profile = new ProviderProfile { Name = "Local", Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234", Model = "gemma" };

            var settings = profile.ToSettings("key");

            Assert.Equal("gemma · Local", settings.Label);
            Assert.Equal("key", settings.ApiKey);
            Assert.Equal("other", profile.ToSettings("key", "other").Model);
        }

        [Fact]
        public void Another_provider_never_receives_the_Claude_login()
        {
            var environment = new Dictionary<string, string> { ["CLAUDE_CODE_OAUTH_TOKEN"] = "claude-session" };
            var profile = new ProviderProfile { Name = "Local", Kind = ProviderKind.AnthropicCompatible, BaseUrl = "http://localhost:1234", Model = "gemma" };

            ModelProvider.Apply(environment, false, profile.ToSettings(""));

            Assert.False(environment.ContainsKey("CLAUDE_CODE_OAUTH_TOKEN"));
            Assert.Equal(ModelProvider.ConfigDirectory, environment["CLAUDE_CONFIG_DIR"]);
            Assert.Equal("no-key", environment["ANTHROPIC_API_KEY"]);
        }

        [Fact]
        public void Every_preset_has_a_valid_address_or_asks_for_one()
        {
            foreach (var preset in ProviderConfiguration.Presets)
            {
                Assert.NotEqual(ProviderKind.Claude, preset.Kind);
                Assert.True(preset.Url.Length == 0 || System.Uri.IsWellFormedUriString(preset.Url, System.UriKind.Absolute), preset.Name);
            }
        }

        [Fact]
        public void Data_folder_is_named_after_the_extension()
        {
            Assert.EndsWith("DilanCodeVS", Product.DataFolder.TrimEnd('\\'), System.StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void The_data_of_the_old_name_is_moved_without_overwriting()
        {
            // A temporary folder: the test must not move the real data of this computer.
            var parent = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dilan-migrate-" + System.Guid.NewGuid().ToString("N"));
            var old = System.IO.Path.Combine(parent, "ClaudeCodeVS");
            var folder = System.IO.Path.Combine(parent, "DilanCodeVS");
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(old, "models"));
                System.IO.File.WriteAllText(System.IO.Path.Combine(old, "models", "small.bin"), "model");
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(old, "state"));
                System.IO.File.WriteAllText(System.IO.Path.Combine(old, "state", "tabs.json"), "old");
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(folder, "state"));
                System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "state", "tabs.json"), "new");
                System.IO.File.WriteAllText(System.IO.Path.Combine(old, "state", "other.json"), "kept");

                Assert.Equal(folder, Product.Migrate(parent));

                Assert.Equal("model", System.IO.File.ReadAllText(System.IO.Path.Combine(folder, "models", "small.bin")));
                Assert.Equal("new", System.IO.File.ReadAllText(System.IO.Path.Combine(folder, "state", "tabs.json")));
                Assert.Equal("kept", System.IO.File.ReadAllText(System.IO.Path.Combine(folder, "state", "other.json")));
                // The old file stays because the new folder already had one; the moved ones are gone.
                Assert.Equal("old", System.IO.File.ReadAllText(System.IO.Path.Combine(old, "state", "tabs.json")));
                Assert.False(System.IO.Directory.Exists(System.IO.Path.Combine(old, "models")));
            }
            finally { System.IO.Directory.Delete(parent, true); }
        }

        [Fact]
        public void Wake_word_is_Dilan_and_the_old_name_still_works()
        {
            Assert.Equal("build the solution", VoiceText.AfterWakeWord("Dilan, build the solution"));
            Assert.Equal("compila", VoiceText.AfterWakeWord("Oye Dylan, compila"));
            Assert.Equal("compila", VoiceText.AfterWakeWord("Claude, compila"));
            Assert.Null(VoiceText.AfterWakeWord("I asked Dilan yesterday"));
        }
    }
}
