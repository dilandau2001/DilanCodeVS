using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ClaudeCodeVS.Core.Cli;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ClaudeCodeVS.Tests
{
    public class FeatureTests
    {
        [Theory]
        [InlineData("a\nb\nc\nd\ne\n", "a\nB\nc\nd\nE\nf\n")]
        [InlineData("a\r\nb\r\n", "x\r\na\r\nb\r\n")]
        [InlineData("a\nb", "a\nb\nc")]
        [InlineData("a\nb\nc\n", "c\n")]
        [InlineData("uno\n", "")]
        public void AllHunksRebuildTheProposal(string original, string proposed)
        {
            var hunks = LineDiff.Compute(original, proposed);
            Assert.Equal(proposed, LineDiff.Apply(original, hunks, Enumerable.Range(0, hunks.Count).ToList()));
            Assert.Equal(original, LineDiff.Apply(original, hunks, new int[0]));
        }

        [Fact]
        public void OneHunkCanBeAcceptedAlone()
        {
            const string original = "a\nb\nc\nd\ne\n";
            var hunks = LineDiff.Compute(original, "a\nB\nc\nd\nE\n");
            Assert.Equal(2, hunks.Count);
            Assert.Equal("a\nb\nc\nd\nE\n", LineDiff.Apply(original, hunks, new[] { 1 }));
            Assert.Equal((2, 2), LineDiff.Count(original, "a\nB\nc\nd\nE\n"));
        }

        [Theory]
        [InlineData("Bash", "rm -rf build", "high")]
        [InlineData("Bash", "git push --force origin main", "high")]
        [InlineData("PowerShell", "Remove-Item x -Recurse -Force", "high")]
        [InlineData("Bash", "git push origin main", "medium")]
        [InlineData("Bash", "git status", "low")]
        public void CommandsAreGraded(string tool, string command, string expected) =>
            Assert.Equal(expected, Safety.Risk(tool, new JObject { ["command"] = command }));

        [Theory]
        [InlineData(@"C:\x\.env", "high")]
        [InlineData(@"C:\x\cert.pfx", "high")]
        [InlineData(@"C:\x\Program.cs", "medium")]
        public void SecretFilesAreHighRisk(string path, string expected) =>
            Assert.Equal(expected, Safety.Risk("Edit", new JObject { ["file_path"] = path }));

        [Fact]
        public void TrxSummaryListsFailures()
        {
            const string xml = @"<TestRun xmlns='http://microsoft.com/schemas/VisualStudio/TeamTest/2010'><Results>
<UnitTestResult testName='A' outcome='Passed'/>
<UnitTestResult testName='B' outcome='Failed'><Output><ErrorInfo><Message>boom</Message><StackTrace>at B()</StackTrace></ErrorInfo></Output></UnitTestResult>
<UnitTestResult testName='C' outcome='NotExecuted'/></Results></TestRun>";
            var report = TrxReport.Parse(xml);
            Assert.Equal(3, (int)report["total"]);
            Assert.Equal(1, (int)report["passed"]);
            Assert.Equal(1, (int)report["skipped"]);
            Assert.Equal("boom", (string)report["failures"][0]["message"]);
        }

        [Fact]
        public void PanelStateSurvivesAndDecoratesHistory()
        {
            var root = Path.Combine(Path.GetTempPath(), "claude-vs-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var state = new PanelState();
                state.Tabs.Add(new SavedTab { SessionId = "1", Title = "t", Mode = "plan" });
                state.Names["1"] = "renombrada";
                state.Archived.Add("2");
                state.Save(@"C:\Repo", root);

                var loaded = PanelState.Load(@"c:\repo\", root);
                Assert.Equal("plan", loaded.Tabs.Single().Mode);
                var listed = loaded.Decorate(new[] { new SessionSummary { Id = "1", Title = "x" }, new SessionSummary { Id = "2", Title = "y" } });
                Assert.Equal("renombrada", listed.Single().Title);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void InlineEditKeepsTheRegionShape()
        {
            Assert.Equal("  y();\r\n", InlineEdit.Replacement("```cs\n  y();\n```", "  x();\r\n", "\r\n"));
            Assert.Equal("z", InlineEdit.Replacement("<EDIT>z</EDIT>\n", "x", "\n"));
        }

        /// <summary>Arranca el CLI real con las opciones nuevas; solo mensajes de control, sin modelo.</summary>
        [Fact]
        public async Task CliAcceptsTheNewOptions()
        {
            if (Environment.GetEnvironmentVariable("CLAUDE_VS_LIVE") != "1") return;
            var errors = "";
            var folder = Path.GetTempPath().TrimEnd('\\');
            using (var session = new ClaudeSession(new ClaudeSessionOptions
            {
                ExecutablePath = ClaudeLocator.Find(null),
                WorkingDirectory = folder,
                Effort = "high",
                ProtectSecrets = true,
                AdditionalDirectory = folder,
            }))
            {
                session.Exited += (code, stderr) => errors = stderr;
                // El CLI debe aceptar el aviso previo a las ediciones.
                session.BeforeEdit = path => Task.CompletedTask;
                session.Start();
                var info = await session.InitializeAsync();
                Assert.NotNull(info["commands"]);
                var mcp = await session.McpStatusAsync();
                Assert.NotNull(mcp);
                Assert.True(session.IsRunning, errors);
            }
        }
    }
}
