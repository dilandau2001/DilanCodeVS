using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DilanCodeVS.Core.Cli;
using DilanCodeVS.Core.Ide;
using DilanCodeVS.Core.Prompts;
using Newtonsoft.Json.Linq;
using Xunit;

namespace DilanCodeVS.Tests
{
    /// <summary>1.3.9: questions get answers, the agent waits for the IDE, and Unattended never asks.</summary>
    public class UnattendedAndWaitTests
    {
        [Theory]
        [InlineData("¿Por qué falla este test?")]
        [InlineData("por qué pasa esto")]
        [InlineData("Why does Invoice.Total return 0 here?")]
        [InlineData("explain what GramsToKg does")]
        [InlineData("¿Qué hace este cambio en Orders.cs?")]
        [InlineData("¿Puedes explicarme por qué el cambio rompe el cálculo?")]
        [InlineData("how is the shipping computed")]
        [InlineData("Dime dónde se calcula el IVA")]
        public void A_question_is_answered_not_edited(string text) => Assert.True(UserIntent.IsQuestion(text));

        [Theory]
        [InlineData("¿Por qué falla? Arréglalo")]
        [InlineData("dime por qué falla y arréglalo")]
        [InlineData("¿Puedes arreglar el test?")]
        [InlineData("can you fix the failing test?")]
        [InlineData("Why does it fail? Fix it please.")]
        [InlineData("Quiero que lo corrijas")]
        [InlineData("añade un test para el caso vacío")]
        [InlineData("Refactoriza Calendar.IsBusinessDay")]
        [InlineData("vale, hazlo")]
        [InlineData("go ahead")]
        [InlineData("Implement the reorder feature")]
        public void A_request_for_a_change_is_not_a_question(string text) => Assert.False(UserIntent.IsQuestion(text));

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("/compact")]
        [InlineData("El test de facturas falla desde ayer")]
        public void Other_messages_are_not_questions(string text) => Assert.False(UserIntent.IsQuestion(text));

        [Fact]
        public void The_reply_language_is_the_one_the_user_wrote_in()
        {
            var block = UserIntent.LanguageReminder("¿Por qué  falla\nel \"test\"?");
            Assert.StartsWith("<reply_language>", block);
            Assert.Contains("\"¿Por qué falla el 'test'?\"", block);
            Assert.EndsWith("…\"</reply_language>", UserIntent.LanguageReminder(new string('a', 300)));
        }

        [Fact]
        public void Unattended_allows_everything_but_what_cannot_be_undone_and_never_waits_for_an_answer()
        {
            Assert.True(Unattended.Decide("Edit", new JObject { ["file_path"] = @"C:\src\a.cs" }).Allow);
            Assert.True(Unattended.Decide("Bash", new JObject { ["command"] = "dotnet test" }).Allow);
            Assert.True(Unattended.Decide("Bash", new JObject { ["command"] = "git push origin feature" }).Allow);
            Assert.True(Unattended.Decide("mcp__visualstudio__runTests", new JObject { ["filter"] = "Invoice" }).Allow);
            Assert.True(Unattended.Decide("ExitPlanMode", new JObject()).Allow);

            var question = Unattended.Decide("AskUserQuestion", new JObject());
            Assert.False(question.Allow);
            Assert.Contains("decide yourself", question.DenyMessage);

            var wipe = Unattended.Decide("Bash", new JObject { ["command"] = "git reset --hard HEAD~3" });
            Assert.False(wipe.Allow);
            Assert.Contains("cannot be undone", wipe.DenyMessage);
            Assert.False(Unattended.Decide("Write", new JObject { ["file_path"] = @"C:\src\.env" }).Allow);
        }

        [Fact]
        public void The_claude_cli_runs_unattended_as_accept_edits_and_the_panel_keeps_the_choice()
        {
            Assert.Equal("acceptEdits", Unattended.ForCli("unattended"));
            Assert.Equal("plan", Unattended.ForCli("plan"));
            Assert.Equal("unattended", Unattended.FromCli("acceptEdits", "unattended"));
            Assert.Equal("default", Unattended.FromCli("default", "unattended"));
            Assert.Equal("acceptEdits", Unattended.FromCli("acceptEdits", "default"));
        }

        private static Func<Task<IdeActivity>> Script(params IdeActivity[] states)
        {
            var queue = new Queue<IdeActivity>(states);
            var last = new IdeActivity();
            return () => Task.FromResult(queue.Count > 0 ? last = queue.Dequeue() : last);
        }

        private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1);

        [Fact]
        public async Task It_waits_until_the_build_that_is_running_ends()
        {
            var probe = Script(new IdeActivity { Building = true }, new IdeActivity { Building = true }, new IdeActivity());
            var outcome = await IdeWait.UntilAsync("build", probe, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), Tick, CancellationToken.None);
            Assert.True(outcome.WasRunning);
            Assert.True(outcome.Finished);
            Assert.False(outcome.TimedOut);
        }

        [Fact]
        public async Task A_build_that_starts_a_moment_later_is_waited_for_and_none_at_all_is_not()
        {
            var late = Script(new IdeActivity(), new IdeActivity(), new IdeActivity { Building = true }, new IdeActivity());
            Assert.True((await IdeWait.UntilAsync("build", late, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), Tick, CancellationToken.None)).Finished);

            var never = await IdeWait.UntilAsync("build", Script(), TimeSpan.FromSeconds(10), TimeSpan.Zero, Tick, CancellationToken.None);
            Assert.False(never.WasRunning);
            Assert.False(never.Finished);
        }

        [Fact]
        public async Task The_tests_wait_through_the_build_Test_Explorer_does_first()
        {
            var probe = Script(new IdeActivity { Building = true }, new IdeActivity { Building = true }, new IdeActivity { TestsRunning = true }, new IdeActivity());
            var outcome = await IdeWait.UntilAsync("tests", probe, TimeSpan.FromSeconds(10), TimeSpan.Zero, Tick, CancellationToken.None);
            Assert.True(outcome.Finished);
        }

        [Fact]
        public async Task A_wait_ends_at_its_limit_and_idle_waits_for_everything()
        {
            var forever = Script(new IdeActivity { DebuggerRunning = true });
            var outcome = await IdeWait.UntilAsync("debugger", forever, TimeSpan.FromMilliseconds(30), TimeSpan.Zero, Tick, CancellationToken.None);
            Assert.True(outcome.TimedOut);
            Assert.True(outcome.WasRunning);

            var idle = Script(new IdeActivity { TestsRunning = true }, new IdeActivity { Building = true }, new IdeActivity());
            Assert.True((await IdeWait.UntilAsync("idle", idle, TimeSpan.FromSeconds(10), TimeSpan.Zero, Tick, CancellationToken.None)).Finished);
            await Assert.ThrowsAsync<ArgumentException>(() => IdeWait.UntilAsync("lunch", Script(), TimeSpan.FromSeconds(1), TimeSpan.Zero, Tick, CancellationToken.None));
        }

        [Fact]
        public void The_limits_and_the_state_text()
        {
            Assert.Equal(TimeSpan.FromSeconds(900), IdeWait.Limit(null));
            Assert.Equal(TimeSpan.FromSeconds(3600), IdeWait.Limit(99999));
            Assert.Equal(TimeSpan.FromSeconds(1), IdeWait.Limit(-5));
            Assert.Equal("idle", new IdeActivity().ToString());
            Assert.Equal("building, running tests", new IdeActivity { Building = true, TestsRunning = true }.ToString());
        }
    }
}
