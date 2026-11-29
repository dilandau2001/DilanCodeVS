using System;
using System.IO;
using System.Linq;
using ClaudeCodeVS.Core.Cli;
using Xunit;

namespace ClaudeCodeVS.Tests
{
    public class ExtraTests
    {
        [Fact]
        public void Coverage_merges_reports_and_lists_uncovered_lines()
        {
            const string first = "<coverage><packages><package><classes><class filename=\"C:\\a.cs\"><lines>" +
                "<line number=\"1\" hits=\"1\"/><line number=\"2\" hits=\"0\"/><line number=\"3\" hits=\"0\"/><line number=\"4\" hits=\"0\"/>" +
                "</lines></class></classes></package></packages></coverage>";
            const string second = "<coverage><packages><package><classes><class filename=\"C:\\a.cs\"><lines>" +
                "<line number=\"2\" hits=\"5\"/></lines></class></classes></package></packages></coverage>";

            var report = CoverageReport.Summarize(new[] { first, second }, "a.cs");

            Assert.Equal(50.0, (double)report["percent"]);
            Assert.Equal("3-4", (string)report["files"][0]["uncovered"]);
            Assert.Equal("1-3, 7", CoverageReport.Ranges(new[] { 7, 1, 2, 3 }));
        }

        [Fact]
        public void Skills_and_rules_can_be_installed_disabled_and_removed()
        {
            var temp = Path.Combine(Path.GetTempPath(), "custom-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var source = Directory.CreateDirectory(Path.Combine(temp, "source", "review")).FullName;
                File.WriteAllText(Path.Combine(source, "SKILL.md"), "x");
                var home = Path.Combine(temp, "home");
                Customizations.InstallSkill(source, home);
                Directory.CreateDirectory(Path.Combine(home, "rules"));
                File.WriteAllText(Path.Combine(home, "rules", "style.md"), "y");

                var items = Customizations.List(home, null);
                Assert.Equal(new[] { "review", "style" }, items.Select(i => i.Name));

                Customizations.SetEnabled(items[0].Path, false);
                var skill = Customizations.List(home, null)[0];
                Assert.False(skill.Enabled);

                var backup = Customizations.Remove(skill, Path.Combine(temp, "removed"));
                Assert.True(File.Exists(Path.Combine(backup, "SKILL.md.off")));
                Assert.Single(Customizations.List(home, null));
                Assert.Throws<InvalidDataException>(() => Customizations.InstallSkill(Path.Combine(home, "rules"), home));
            }
            finally
            {
                Directory.Delete(temp, true);
            }
        }

        [Fact]
        public void Old_conversations_are_archived_unless_grouped()
        {
            var now = new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc);
            var sessions = new[]
            {
                new SessionSummary { Id = "old", LastWriteUtc = now.AddDays(-20) },
                new SessionSummary { Id = "kept", LastWriteUtc = now.AddDays(-20) },
                new SessionSummary { Id = "new", LastWriteUtc = now },
            };
            var state = new PanelState();
            state.Groups["kept"] = "Release";

            Assert.True(state.ArchiveOld(sessions, 14, now));
            Assert.Equal(new[] { "old" }, state.Archived);
            Assert.False(new PanelState().ArchiveOld(sessions, 0, now));
        }

        [Fact]
        public void Change_navigation_moves_across_files_and_wraps()
        {
            var changes = new[] { (@"C:\b.cs", 4), (@"C:\a.cs", 10), (@"C:\a.cs", 2) };

            Assert.Equal((@"C:\a.cs", 10), ReviewSet.Step(changes, @"C:\a.cs", 2, true));
            Assert.Equal((@"C:\b.cs", 4), ReviewSet.Step(changes, @"C:\a.cs", 10, true));
            Assert.Equal((@"C:\a.cs", 2), ReviewSet.Step(changes, @"C:\b.cs", 4, true));
            Assert.Equal((@"C:\b.cs", 4), ReviewSet.Step(changes, @"C:\a.cs", 2, false));
            Assert.Equal((@"C:\a.cs", 2), ReviewSet.Step(changes, null, -1, true));
            Assert.Null(ReviewSet.Step(new (string, int)[0], null, -1, true));
        }
    }
}
