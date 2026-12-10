using System.Collections.Generic;
using System.Linq;
using DilanCodeVS.Core.Agent;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>The call tree of Profile with Dilan, built from sampled stacks.</summary>
    public class CallTreeTests
    {
        private static List<StackFrame> Stack(params string[] names) =>
            names.Select(n => new StackFrame { Module = n.Split('!')[0], Function = n.Contains("!") ? n.Split('!')[1] : null, File = n.EndsWith("slow") ? @"c:\src\calc.cpp" : null, Line = 12 }).ToList();

        private static CallTree Sample()
        {
            var tree = new CallTree();
            for (var i = 0; i < 70; i++) tree.Add(Stack("calc!main", "calc!run", "calc!slow", "ntoskrnl!", "fltmgr.sys!"));
            for (var i = 0; i < 20; i++) tree.Add(Stack("calc!main", "calc!run", "calc!fast"));
            for (var i = 0; i < 10; i++) tree.Add(Stack("calc!main", "ucrtbase!", "ucrtbase!"));
            return tree;
        }

        [Fact]
        public void Stacks_merge_from_the_root_with_total_and_self_time()
        {
            var tree = Sample();
            Assert.Equal(100, tree.Samples);
            var run = tree.Root.Children["calc!main"].Children["calc!run"];
            Assert.Equal(90, run.Total);
            Assert.Equal(0, run.Self);
            var slow = run.Children["calc!slow"];
            Assert.Equal(70, slow.Total);
            Assert.Equal(@"c:\src\calc.cpp", slow.File);
            // The kernel frames are one node; so are runs of frames without symbols.
            Assert.Equal(70, slow.Children["[kernel]"].Self);
            Assert.Single(tree.Root.Children["calc!main"].Children["ucrtbase!?"].Children.Count == 0 ? new[] { 1 } : new int[0]);
        }

        [Fact]
        public void With_just_my_code_other_modules_are_one_external_node()
        {
            var tree = new CallTree { Own = module => module == "calc" };
            tree.Add(Stack("ntdll!RtlUserThreadStart", "kernel32!BaseThreadInit", "calc!main", "ucrtbase!malloc", "ntoskrnl!", "calc!callback"));
            var main = tree.Root.Children[CallTree.External].Children["calc!main"];
            Assert.Equal(CallTree.External, main.Children.Keys.Single());
            Assert.Equal("calc!callback", main.Children[CallTree.External].Children.Keys.Single());
        }

        [Fact]
        public void The_hot_path_follows_the_child_that_takes_most_of_the_time()
        {
            var path = Sample().HotPath().Select(n => n.Name).ToList();
            Assert.Equal(new[] { "calc!main", "calc!run", "calc!slow", "[kernel]" }, path);
        }

        [Fact]
        public void Functions_have_self_and_total_time_and_the_summary_names_them()
        {
            var tree = Sample();
            var functions = tree.Functions();
            Assert.Equal("[kernel]", functions[0].Name);
            Assert.Contains(functions, f => f.Name == "calc!main" && f.Total == 100 && f.Self == 0);
            var summary = tree.Summary(name => name.StartsWith("calc!"));
            Assert.Contains("100 ms", summary);
            Assert.Contains("calc!slow", summary);
            Assert.Contains(@"c:\src\calc.cpp:12", summary);
            var json = tree.ToJson();
            Assert.Equal(100.0, (double)json["total"]);
        }
    }
}
