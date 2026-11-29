using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ClaudeCodeVS.Core.Cli;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ClaudeCodeVS.Tests
{
    public class ReviewTests
    {
        private const string Before = "a\nb\nc\nd\ne\n";
        private const string After = "a\nB\nc\nd\ne\nf\n";

        [Fact]
        public void HunksAreLocatedInTheCurrentText()
        {
            var review = new ReviewSet();
            review.Remember("x.cs", Before);
            var hunks = review.Hunks("x.cs", After);
            Assert.Equal(new[] { 1, 5 }, hunks.Select(h => h.NewStart));
            Assert.Equal(new[] { "b" }, hunks[0].Removed);
        }

        [Fact]
        public void KeepingAndUndoingEveryHunkEndsTheReview()
        {
            var review = new ReviewSet();
            review.Remember("x.cs", Before);
            review.Keep("x.cs", After, 0);
            Assert.Single(review.Hunks("x.cs", After));
            var undone = review.Undo("x.cs", After, 0);
            Assert.Equal("a\nB\nc\nd\ne\n", undone);
            Assert.True(review.Trim("x.cs", undone));
            Assert.Empty(review.Files);
        }

        [Fact]
        public void FirstSnapshotWinsAndNewFilesAreMarked()
        {
            var review = new ReviewSet();
            Assert.True(review.Remember("n.cs", null));
            Assert.False(review.Remember("N.CS", "otra cosa"));
            Assert.True(review.WasCreated("n.cs"));
        }

        [Fact]
        public void EditBlocksCanTouchSeveralPlaces()
        {
            const string file = "using System;\r\n\r\nclass C\r\n{\r\n    List<int> x;\r\n}\r\n";
            var answer = "<<<<<<< SEARCH\nusing System;\n=======\nusing System;\nusing System.Collections.Generic;\n>>>>>>> REPLACE\n" +
                         "<<<<<<< SEARCH\n    List<int> x;\n=======\n    private List<int> x;\n>>>>>>> REPLACE";
            var result = EditBlocks.Apply(file, answer);
            Assert.Contains("Generic;\r\n", result);
            Assert.Contains("    private List<int> x;\r\n", result);
        }

        [Theory]
        [InlineData("sin bloques")]
        [InlineData("<<<<<<< SEARCH\nno está\n=======\nx\n>>>>>>> REPLACE")]
        [InlineData("<<<<<<< SEARCH\na\n=======\nx\n>>>>>>> REPLACE")]
        public void BadEditBlocksAreRejected(string answer) =>
            Assert.Throws<InvalidOperationException>(() => EditBlocks.Apply("a\nb\na\n", answer));

        private static string Fake([CallerFilePath] string here = null) =>
            Path.Combine(Path.GetDirectoryName(here), "..", "FakeClaude", "claude-simulado.cmd");

        [Fact]
        public async Task FileIsSnapshotBeforeTheEditIsAllowed()
        {
            var folder = Path.Combine(Path.GetTempPath(), "claude-vs-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "f.txt");
            File.WriteAllText(file, "uno\n");
            try
            {
                var steps = new List<string>();
                var done = new TaskCompletionSource<bool>();
                using (var session = new ClaudeSession(new ClaudeSessionOptions { ExecutablePath = Path.GetFullPath(Fake()), WorkingDirectory = folder }))
                {
                    session.BeforeEdit = path => { steps.Add("before:" + File.ReadAllText(path).Trim()); return Task.CompletedTask; };
                    session.PermissionHandler = (request, ct) =>
                    {
                        steps.Add("permission");
                        return Task.FromResult(new PermissionDecision { Allow = true });
                    };
                    session.MessageReceived += m => { if ((string)m["type"] == "result") done.TrySetResult(true); };
                    session.Start();
                    await session.InitializeAsync();
                    await session.SendUserTextAsync("cambia f.txt uno dos");
                    await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
                }
                Assert.Equal(new[] { "before:uno", "permission" }, steps);
                Assert.Equal("dos\n", File.ReadAllText(file));
            }
            finally { Directory.Delete(folder, true); }
        }

        [Fact]
        public async Task QuickFixRoundTripWithTheFakeCli()
        {
            const string file = "class C\n{\n    int x;\n}\n";
            using (var completer = new Completer(Path.GetFullPath(Fake()), Path.GetTempPath(), "haiku", EditBlocks.SystemPrompt))
            {
                var answer = await completer.CompleteAsync(EditBlocks.BuildPrompt("C.cs", file, 3, "    int x;", "unused"),
                    new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token, keepWarm: false, raw: true);
                Assert.Equal("class C\n{\n    int x; // corregido\n}\n", EditBlocks.Apply(file, answer));
            }
        }
    }
}
