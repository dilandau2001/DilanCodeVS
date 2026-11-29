using System;
using System.Collections.Specialized;
using System.IO;
using System.Threading.Tasks;
using ClaudeCodeVS.Core.Cli;
using Xunit;

namespace ClaudeCodeVS.Tests
{
    public class CompletionTests
    {
        [Fact]
        public void Answer_is_cleaned_of_markdown_fences()
        {
            Assert.Equal("return 1;", Completer.Clean("```csharp\nreturn 1;\n```"));
            Assert.Equal("  x++;", Completer.Clean("  x++;\r\n"));
        }

        [Fact]
        public void Api_keys_are_removed_from_the_child_environment()
        {
            var environment = new StringDictionary { { "ANTHROPIC_API_KEY", "x" }, { "PATH", "p" } };
            Billing.UseSubscriptionOnly(environment);
            Assert.False(environment.ContainsKey("ANTHROPIC_API_KEY"));
            Assert.True(environment.ContainsKey("PATH"));
        }

        /// <summary>El CLI real acepta los argumentos aislados. Solo mensajes de control: no consume cuota.</summary>
        [Fact]
        public async Task Real_cli_accepts_isolated_completion_options()
        {
            if (Environment.GetEnvironmentVariable("CLAUDE_VS_LIVE") != "1") return;
            using var completer = new Completer(ClaudeLocator.Find(), Path.GetTempPath());
            using var session = new ClaudeSession(completer.Options());
            string error = null;
            session.Exited += (code, stderr) => error = stderr;
            session.Start();
            var info = await session.InitializeAsync();
            Assert.NotNull(info["models"]);
            Assert.Null(error);
        }
    }
}