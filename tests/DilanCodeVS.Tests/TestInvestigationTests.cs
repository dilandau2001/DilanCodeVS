using System;
using System.IO;
using System.Linq;
using DilanCodeVS.Core.Agent;
using DilanCodeVS.Core.Cli;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>Where a failing test fails in the code and whether the branch changed it.</summary>
    public class TestInvestigationTests : IDisposable
    {
        private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tinv-" + Guid.NewGuid().ToString("N"))).FullName;

        public void Dispose()
        {
            try
            {
                foreach (var file in Directory.GetFiles(_folder, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(_folder, true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
        }

        private string Write(string relative, string text)
        {
            var path = Path.Combine(_folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
            return path;
        }

        [Fact]
        public void Stack_frames_point_to_source_in_English_and_Spanish()
        {
            var orders = Write(@"src\Orders.cs", "a\nb\n");
            var trace = $"   at Shop.Orders.Checkout(Order order) in {orders}:line 12\n" +
                        $"   en Shop.Tests.OrderTests.Checkout_applies_discount() en {orders}:línea 7\n" +
                        "   at System.RuntimeMethodHandle.InvokeMethod(Object target)\n" +
                        "   at Other.Lib.Run() in D:\\a\\lib\\Run.cs:line 3\n";

            var frames = TestInvestigation.SourceFrames(trace, _folder);

            Assert.Equal(3, frames.Count);
            Assert.Equal("Shop.Orders.Checkout(Order order)", frames[0].Method);
            Assert.Equal(12, frames[0].Line);
            Assert.True(frames[0].InSolution);
            Assert.Equal(7, frames[1].Line);
            Assert.False(frames[2].InSolution);
        }

        [Fact]
        public void A_unified_diff_gives_the_changed_lines_of_the_new_text()
        {
            var diff = new BranchDiff { Root = _folder };
            TestInvestigation.ParseUnifiedDiff(
                "diff --git a/src/Orders.cs b/src/Orders.cs\n--- a/src/Orders.cs\n+++ b/src/Orders.cs\n@@ -10,2 +10,3 @@ class\n-x\n+y\n@@ -40 +41 @@\n-a\n+b\n",
                _folder, diff);
            var file = Path.Combine(_folder, @"src\Orders.cs");

            Assert.Equal(new[] { (10, 3), (41, 1) }, diff.Files[file].ToArray());
            Assert.Equal("changed", diff.Touches(file, 12));
            Assert.Equal("near", diff.Touches(file, 14));
            Assert.Equal("file", diff.Touches(file, 30));
            Assert.Null(diff.Touches(Path.Combine(_folder, "Other.cs"), 1));
        }

        [Fact]
        public void The_branch_changes_and_the_failure_are_put_together()
        {
            if (TestInvestigation.Git(_folder, "--version") == null) return; // git not installed
            string Git(params string[] args) => TestInvestigation.Git(_folder, new[] { "-c", "user.email=t@example.com", "-c", "user.name=t", "-c", "commit.gpgsign=false" }.Concat(args).ToArray());
            Git("init", "-q", "-b", "main");
            var orders = Write(@"src\Orders.cs", string.Join("\n", Enumerable.Range(1, 20).Select(i => "line " + i)) + "\n");
            Write(@"src\Untouched.cs", "class U {}\n");
            Git("add", "-A");
            Git("commit", "-q", "-m", "base");
            Git("checkout", "-q", "-b", "feature");
            File.WriteAllText(orders, File.ReadAllText(orders).Replace("line 12", "line 12 changed"));
            Git("commit", "-q", "-am", "discount");
            Write(@"src\New.cs", "class N {}\n");

            var diff = TestInvestigation.BranchChanges(_folder);

            Assert.NotNull(diff);
            Assert.Equal("main", diff.Base);
            Assert.Single(diff.Commits);
            Assert.Equal("changed", diff.Touches(Path.GetFullPath(orders), 12));
            Assert.Contains(diff.Untracked, u => u.EndsWith("New.cs"));
            var summary = TestInvestigation.Describe(diff);
            Assert.Contains(@"src\Orders.cs (+1 -1) lines 12", summary);
            Assert.Contains("New.cs (new, not in git yet)", summary);
            Assert.DoesNotContain("Untouched", summary);

            var report = new JObject
            {
                ["failed"] = 1,
                ["failures"] = new JArray(new JObject
                {
                    ["test"] = "OrderTests.Checkout",
                    ["message"] = "Expected 10, got 12",
                    ["stackTrace"] = $"   at Shop.Orders.Checkout() in {orders}:line 12",
                }),
            };
            TestInvestigation.Annotate(report, _folder, diff);
            var failure = report["failures"][0];
            Assert.Contains("line 12 changed", (string)failure["failsAt"]);
            Assert.Contains("this line changed", failure["changedInBranch"][0].ToString());
        }

        [Fact]
        public void The_changes_not_committed_yet_staged_or_not_are_marked()
        {
            if (TestInvestigation.Git(_folder, "--version") == null) return; // git not installed
            string Git(params string[] args) => TestInvestigation.Git(_folder, new[] { "-c", "user.email=t@example.com", "-c", "user.name=t", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false" }.Concat(args).ToArray());
            Git("init", "-q", "-b", "main");
            var body = string.Join("\n", Enumerable.Range(1, 30).Select(i => "line " + i)) + "\n";
            var orders = Write(@"src\Orders.cs", body);
            var tax = Write(@"src\Tax.cs", body);
            var price = Write(@"src\Price.cs", body);
            Git("add", "-A");
            Git("commit", "-q", "-m", "base");
            Git("checkout", "-q", "-b", "feature");
            File.WriteAllText(orders, body.Replace("line 3\n", "line 3 committed\n"));
            Git("commit", "-q", "-am", "discount");
            File.WriteAllText(orders, File.ReadAllText(orders).Replace("line 25", "line 25 staged"));
            Git("add", "src/Orders.cs");
            File.WriteAllText(tax, body.Replace("line 10", "line 10 not staged"));
            File.WriteAllText(price, body.Replace("line 5", "line 5 staged"));
            Git("add", "src/Price.cs");
            File.WriteAllText(price, File.ReadAllText(price).Replace("line 20", "line 20 not staged"));
            Write(@"src\New.cs", "class N {}\n");

            var diff = TestInvestigation.BranchChanges(_folder);
            var full = Path.GetFullPath(orders);

            Assert.Equal("staged", diff.Local[full]);
            Assert.Equal("not staged", diff.Local[Path.GetFullPath(tax)]);
            Assert.Equal("staged and not staged", diff.Local[Path.GetFullPath(price)]);
            Assert.Equal(" [not committed yet: staged]", diff.LocalNote(full, 25));
            Assert.Equal(" [the file also has changes not committed yet (staged)]", diff.LocalNote(full, 3));
            Assert.Equal(" [new file, not in git yet]", diff.LocalNote(Path.Combine(_folder, @"src\New.cs")));
            var summary = TestInvestigation.Describe(diff);
            Assert.Contains("file(s) with changes not committed yet", summary);
            Assert.Contains("by ", summary.Split('\n').First(l => l.Contains("Orders.cs")));
            Assert.Contains("[not committed yet: staged, lines 25]", summary);
            Assert.Contains(@"src\Tax.cs (+1 -1) lines 10 [not committed yet: not staged]", summary);

            var report = new JObject
            {
                ["failed"] = 1,
                ["failures"] = new JArray(new JObject { ["test"] = "T", ["message"] = "boom", ["stackTrace"] = $"   at Shop.Orders.Run() in {orders}:line 25" }),
            };
            TestInvestigation.Annotate(report, _folder, diff);
            var failure = report["failures"][0];
            Assert.Contains("this line changed", failure["changedInBranch"][0].ToString());
            Assert.Contains("[not committed yet: staged]", failure["changedInBranch"][0].ToString());
            Assert.Contains("Tax.cs lines 10 [not committed yet: not staged]", (string)failure["otherChangesInBranch"]);
            Assert.Contains("git diff HEAD", (string)failure["localChanges"]);
        }

        [Fact]
        public void An_assertion_in_a_resaved_test_points_to_the_code_the_branch_changed_and_its_commit()
        {
            if (TestInvestigation.Git(_folder, "--version") == null) return; // git not installed
            string Git(params string[] args) => TestInvestigation.Git(_folder, new[] { "-c", "user.email=t@example.com", "-c", "user.name=t", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false" }.Concat(args).ToArray());
            Git("init", "-q", "-b", "main");
            var lines = Enumerable.Range(1, 20).Select(i => "line " + i).ToList();
            var test = Write(@"tests\CheckoutTests.cs", string.Join("\n", lines) + "\n");
            var checkout = Write(@"src\Checkout.cs", "var vat = Tax.Vat(goods);\nreturn vat;\n");
            Git("add", "-A");
            Git("commit", "-q", "-m", "base");
            Git("checkout", "-q", "-b", "feature");
            File.WriteAllText(checkout, "var vat = Tax.Vat(goods / units) * units;\nreturn vat;\n");
            Git("commit", "-q", "-am", "Checkout: VAT per unit (same totals)");
            // The test is saved again with other line endings and a new name on line 2: the assertion on line 12 did not change.
            lines[1] = "line 2 renamed";
            File.WriteAllText(test, string.Join("\r\n", lines) + "\r\n");
            Git("commit", "-q", "-am", "Tests: clearer names");

            var diff = TestInvestigation.BranchChanges(_folder);
            Assert.Equal("file", diff.Touches(Path.GetFullPath(test), 12));
            Assert.Contains("Checkout: VAT per unit (same totals)", TestInvestigation.Describe(diff));

            var report = new JObject
            {
                ["failures"] = new JArray(new JObject
                {
                    ["test"] = "CheckoutTests.Two_mugs",
                    ["message"] = "Expected 20.41, got 20.42",
                    ["stackTrace"] = $"   at CheckoutTests.Two_mugs() in {test}:line 12",
                }),
            };
            TestInvestigation.Annotate(report, _folder, diff);
            var failure = report["failures"][0];
            Assert.DoesNotContain("this line changed", failure["changedInBranch"].ToString());
            Assert.Contains("Tests: clearer names", failure["changedInBranch"].ToString());
            var others = (string)failure["otherChangesInBranch"];
            Assert.Contains(@"src\Checkout.cs lines 1", others);
            Assert.Contains("Checkout: VAT per unit (same totals)", others);
        }

        [Fact]
        public void A_google_test_failure_of_a_solution_generated_in_buildDebug_points_to_the_branch_changes()
        {
            if (TestInvestigation.Git(_folder, "--version") == null) return; // git not installed
            string Git(params string[] args) => TestInvestigation.Git(_folder, new[] { "-c", "user.email=t@example.com", "-c", "user.name=t", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false" }.Concat(args).ToArray());
            Git("init", "-q", "-b", "master");
            Write(".gitignore", "buildDebug/\n");
            var test = Write(@"tests\pricing_test.cpp", string.Join("\n", Enumerable.Range(1, 15).Select(i => "line " + i)) + "\n");
            var pricing = Write(@"src\calc\pricing.cpp", "if (quantity >= 10) return 5;\nreturn 0;\n");
            Write(@"buildDebug\tests\calc_tests.vcxproj", "<Project />");
            Git("add", "-A");
            Git("commit", "-q", "-m", "base");
            Git("checkout", "-q", "-b", "feature/discount-table");
            File.WriteAllText(pricing, "if (quantity > 10) return 5;\nreturn 0;\n");
            Git("commit", "-q", "-am", "Refactor: discount tiers in a table (no functional change)");

            var solutionFolder = Path.Combine(_folder, "buildDebug");
            var diff = TestInvestigation.BranchChanges(solutionFolder);
            var report = GoogleTestReport.Parse(
                "<testsuites><testsuite name=\"BulkDiscount\"><testcase name=\"TenUnitsGetFivePercent\" classname=\"BulkDiscount\">" +
                $"<failure message=\"{test}:11&#x0A;Expected equality of these values:&#x0A;  5\" /></testcase></testsuite></testsuites>");
            TestInvestigation.Annotate(report, solutionFolder, diff);

            var failure = report["failures"][0];
            Assert.Contains("line 11", (string)failure["failsAt"]);
            Assert.Contains(@"src\calc\pricing.cpp lines 1", failure["changedInBranch"].ToString());
            Assert.Contains("no functional change", failure["changedInBranch"].ToString());
            Assert.Contains("Branch: feature/discount-table", TestInvestigation.Describe(diff));
        }

        [Fact]
        public void Renamed_files_and_names_with_accents_do_not_break_the_branch_changes()
        {
            // At work: after the tests ran, "Illegal characters in path" (git writes renames as "old => new" and quotes
            // names with accents), and the whole runTests failed.
            if (TestInvestigation.Git(_folder, "--version") == null) return; // git not installed
            string Git(params string[] args) => TestInvestigation.Git(_folder, new[] { "-c", "user.email=t@example.com", "-c", "user.name=t", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false" }.Concat(args).ToArray());
            Git("init", "-q", "-b", "main");
            Directory.CreateDirectory(Path.Combine(_folder, "src"));
            File.WriteAllText(Path.Combine(_folder, "src", "Old.cs"), "class Old\n{\n    int A() => 1;\n    int B() => 2;\n    int C() => 3;\n}\n");
            Git("add", "-A");
            Git("commit", "-q", "-m", "base");
            Git("checkout", "-q", "-b", "feature");
            Git("mv", "src/Old.cs", "src/New.cs");
            File.WriteAllText(Path.Combine(_folder, "src", "Cálculo.cs"), "class Calculo { }\n");
            Git("add", "-A");
            Git("commit", "-q", "-m", "rename and accents");
            File.WriteAllText(Path.Combine(_folder, "src", "Señal.cs"), "class Senal { }\n");   // untracked

            var diff = TestInvestigation.BranchChanges(_folder);

            var files = diff.Files.Keys.Concat(diff.Stats.Keys).Concat(diff.Untracked).Concat(diff.FileCommits.Keys).ToList();
            Assert.DoesNotContain(files, f => f.IndexOfAny(new[] { '"', '<', '>', '|' }) >= 0);
            Assert.Contains(Path.Combine(_folder, "src", "New.cs"), diff.Stats.Keys);
            Assert.Contains(Path.Combine(_folder, "src", "Cálculo.cs"), diff.Files.Keys);
            Assert.Contains(Path.Combine(_folder, "src", "Señal.cs"), diff.Untracked);
        }

        [Fact]
        public void A_name_git_printed_becomes_a_path_or_nothing()
        {
            Assert.Equal("dir/Cálculo.cs", TestInvestigation.Unquote("\"dir/C\\303\\241lculo.cs\""));
            Assert.Equal("plain.cs", TestInvestigation.Unquote("plain.cs"));
            Assert.Equal(Path.Combine("C:\\r", "dir", "Cálculo.cs"), TestInvestigation.FullPath("C:\\r", "\"dir/C\\303\\241lculo.cs\""));
            Assert.Null(TestInvestigation.FullPath("C:\\r", "src/{Old.cs => New.cs}"));
            Assert.Null(TestInvestigation.FullPath("C:\\r", "  "));
        }

        [Fact]
        public void Several_test_names_become_one_filter()
        {
            Assert.Equal("FullyQualifiedName~A|FullyQualifiedName~B.C", TestInvestigation.VsTestFilter("A | B.C"));
            Assert.Equal("FullyQualifiedName~Only", TestInvestigation.VsTestFilter("Only"));
            Assert.Equal(new[] { "A", "B" }, TestInvestigation.Names("A, B"));
        }
    }
}
