using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using ClaudeCodeVS.Core.Terminal;
using Xunit;

namespace ClaudeCodeVS.Tests
{
    public class TerminalTests
    {
        [Fact]
        public async Task PseudoConsoleRunsACommandWithItsEnvironment()
        {
            var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry v in Environment.GetEnvironmentVariables()) environment[(string)v.Key] = (string)v.Value;
            environment["CLAUDE_VS_PROBE"] = "valor-de-prueba";

            var output = new StringBuilder();
            var seen = new TaskCompletionSource<bool>();
            using (var console = new PseudoConsole())
            {
                console.Output += text =>
                {
                    lock (output)
                    {
                        output.Append(text);
                        if (output.ToString().Contains("[valor-de-prueba]")) seen.TrySetResult(true);
                    }
                };
                console.Start("cmd.exe /q", Path.GetTempPath(), environment);
                console.Resize(100, 25);
                console.Write("echo [%CLAUDE_VS_PROBE%]\r");
                await seen.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
        }
    }
}
