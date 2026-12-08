using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using DilanCodeVS.Core.Prompts;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>One name and one request per action, whichever menu calls it.</summary>
    public class DilanActionsTests
    {
        private static readonly DilanAction[] All =
        {
            DilanAction.Explain, DilanAction.FindBugs, DilanAction.FindAndFixBugs, DilanAction.WriteTests, DilanAction.Document,
            DilanAction.Simplify, DilanAction.BetterNames, DilanAction.AdaptPasted, DilanAction.InvestigateTest, DilanAction.FixTest,
            DilanAction.ExplainFailures, DilanAction.FixFailingTests, DilanAction.WriteCommitMessage,
            DilanAction.ReviewChanges, DilanAction.ResolveConflicts,
        };

        [Fact]
        public void Each_action_has_its_own_name_and_says_what_it_is_about()
        {
            Assert.Equal(All.Length, All.Select(a => a.Name).Distinct().Count());
            const string about = "the method Pay (lines 10-20 of C:\\Shop\\Checkout.cs)";
            Assert.Contains(about, DilanAction.Explain.Prompt(about));
            Assert.Contains("the selected code", DilanAction.FindBugs.Prompt());
            Assert.DoesNotContain("{about}", DilanAction.WriteTests.Prompt(about));
            Assert.Contains("runTests", DilanAction.WriteTests.Prompt(about));                       // the tests show in Test Explorer
            // One test, investigated as a person would: run it, look at what changed, debug it if needed, and say who is wrong.
            var investigate = DilanAction.InvestigateTest.Prompt("Shop.Tests.TaxTests.Vat");
            foreach (var step in new[] { "runTests", "failsAt", "changedInBranch", "otherChangesInBranch", "what each commit says it intended", "branchChanges", "git log -L", "debugTest", "logMessage", "Do not change anything" })
                Assert.Contains(step, investigate);
            Assert.Contains("setClipboard", DilanAction.WriteCommitMessage.Prompt());               // shown and copied: one command
            Assert.Contains("reportFindings", DilanAction.ReviewChanges.Prompt());                  // in the Error List: one command
            Assert.Contains("git diff HEAD", DilanAction.ReviewChanges.Prompt());                   // staged changes too, not only git diff
            Assert.Contains("git diff --cached", DilanAction.WriteCommitMessage.Prompt());          // the message is for what will be committed
        }

        [Fact]
        public void Explaining_an_error_uses_its_message_when_known()
        {
            var with = DilanAction.ExplainProblem("C:\\a.cs", 8, "  int x = \"a\";  ", "CS0029: Cannot implicitly convert type 'string' to 'int'");
            Assert.Contains("the problem \"CS0029", with);
            Assert.Contains("line 8 of C:\\a.cs", with);
            Assert.Contains("The line: int x = \"a\";", with);
            Assert.Contains("the error or warning at line 8", DilanAction.ExplainProblem("C:\\a.cs", 8, "x", ""));
        }

        [Fact]
        public void Every_command_has_its_own_name()
        {
            // Visual Studio names a command after its menu and text unless it has a CanonicalName (it ignores CommandName);
            // some of those names come out empty, and a command without a name cannot be added to Test Explorer's menu,
            // so the Test Explorer commands have their own.
            var vsct = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "DilanCodeVS", "DilanCommands.vsct"));
            var buttons = System.Xml.Linq.XDocument.Parse(vsct).Descendants().Where(e => e.Name.LocalName == "Button").ToList();
            Assert.DoesNotContain("<CommandName>", vsct);
            string Name(string id) => buttons.Single(b => (string)b.Attribute("id") == id)
                .Descendants().FirstOrDefault(e => e.Name.LocalName == "CanonicalName")?.Value;
            var names = new[] { "TestExplain", "TestDebug", "TestProfile", "TestFix" }.Select(Name).ToList();
            Assert.DoesNotContain(null, names);
            Assert.All(names, n => Assert.StartsWith(".Dilan.", n));
            Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        [Fact]
        public void The_menus_call_each_action_by_its_name()
        {
            var vsct = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "DilanCodeVS", "DilanCommands.vsct"));
            string Text(string id)
            {
                var m = Regex.Match(vsct, $"<Button guid=\"guidCommands\" id=\"{id}\"[^>]*>.*?<ButtonText>(.*?)</ButtonText>", RegexOptions.Singleline);
                Assert.True(m.Success, "No button " + id);
                return m.Groups[1].Value.StartsWith("Dilan: ", StringComparison.Ordinal) ? m.Groups[1].Value.Substring(7) : m.Groups[1].Value;
            }
            Assert.Equal(DilanAction.Explain.Name, Text("Explain"));
            Assert.Equal(DilanAction.Explain.Name, Text("NodeExplain"));
            Assert.Equal(DilanAction.FindAndFixBugs.Name, Text("Fix"));
            Assert.Equal(DilanAction.FindBugs.Name, Text("ReviewSelection"));
            Assert.Equal(DilanAction.FindBugs.Name, Text("NodeReview"));
            Assert.Equal(DilanAction.WriteTests.Name, Text("Tests"));
            Assert.Equal(DilanAction.WriteTests.Name, Text("NodeTests"));
            Assert.Equal(DilanAction.Document.Name, Text("Document"));
            Assert.Equal(DilanAction.Simplify.Name, Text("Simplify"));
            Assert.Equal(DilanAction.BetterNames.Name, Text("Names"));
            Assert.Equal(DilanAction.AdaptPasted.Name, Text("Adapt"));
            Assert.Equal(TestRequests.Caption(TestAction.Explain), Text("TestExplain"));
            Assert.Equal(TestRequests.Caption(TestAction.Debug), Text("TestDebug"));
            Assert.Equal(TestRequests.Caption(TestAction.Profile), Text("TestProfile"));
            Assert.Equal(TestRequests.Caption(TestAction.Fix), Text("TestFix"));
            Assert.Equal(DilanAction.FixFailingTests.Name, Text("FailingTests"));
            Assert.Equal(DilanAction.ReviewChanges.Name, Text("Review"));
            Assert.Equal(DilanAction.ReviewChanges.Name, Text("GitReview"));
            Assert.Equal(DilanAction.WriteCommitMessage.Name, Text("CommitMessage"));
            Assert.Equal(DilanAction.WriteCommitMessage.Name, Text("GitCommit"));
            Assert.Equal(DilanAction.ResolveConflicts.Name, Text("GitResolve"));
            // The duplicates are gone; suggestions are only on their keys (Ctrl+Alt+Space, Ctrl+Shift+Alt+N).
            Assert.DoesNotContain("id=\"CommitToClipboard\" priority", vsct);
            Assert.DoesNotContain("id=\"ReviewFindings\" priority", vsct);
            Assert.DoesNotMatch(new Regex("<Button guid=\"guidCommands\" id=\"Suggest\"[^>]*>\\s*<Parent", RegexOptions.Singleline), vsct);
            Assert.Contains("<KeyBinding guid=\"guidCommands\" id=\"Suggest\"", vsct);
            // In the editor context menu everything is inside Dilan: only the submenu hangs from the editor's group.
            Assert.Single(Regex.Matches(vsct, "<Parent guid=\"guidCommands\" id=\"EditorGroup\" />"));
            foreach (var id in new[] { "Mention", "Explain", "Fix", "Tests" })
                Assert.Matches(new Regex($"<Button guid=\"guidCommands\" id=\"{id}\"[^>]*>\\s*<Parent guid=\"guidCommands\" id=\"EditorMainSubGroup\" />"), vsct);
        }

        private static string RepositoryRoot()
        {
            for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
                if (File.Exists(Path.Combine(folder.FullName, "src", "DilanCodeVS", "DilanCommands.vsct"))) return folder.FullName;
            throw new InvalidOperationException("Repository not found from " + AppContext.BaseDirectory);
        }
    }
}
