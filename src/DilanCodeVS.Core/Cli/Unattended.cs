using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>
    /// The "Unattended" mode: the agent works while the user is away. It edits, runs commands, builds, tests and debugs without
    /// asking. Nothing waits for an answer: a question gets "decide yourself", a plan is approved, and only what cannot be undone
    /// (deleting folders, git reset --hard, a forced push, dropping tables...) is refused, with a note to leave it for the user.
    /// </summary>
    public static class Unattended
    {
        public const string Mode = "unattended";

        /// <summary>The Claude CLI does not know this mode: it runs with acceptEdits and Dilan answers the rest of its requests.</summary>
        public static string ForCli(string mode) => mode == Mode ? "acceptEdits" : mode;

        /// <summary>
        /// The mode the CLI reported (acceptEdits for this one) as the panel keeps it: the user's choice stays unattended.
        /// </summary>
        public static string FromCli(string reported, string current) =>
            current == Mode && reported == "acceptEdits" ? Mode : reported;

        public const string Away =
            "The user is away (Unattended mode) and cannot answer: decide yourself, taking the option you would recommend, " +
            "go on with the task and say in your final answer what you chose and why.";

        public const string NotUndoable =
            "Not done: in Unattended mode actions that cannot be undone (deleting folders or files in bulk, git reset --hard, " +
            "git clean, a forced push, dropping tables...) are left for the user. Find another way that can be undone, or go on " +
            "without it and say in your final answer what is left for the user to do, with the exact command.";

        /// <summary>The decision for a request of the agent in this mode: allow, or refuse with what to say to the model.</summary>
        public static PermissionDecision Decide(string tool, JObject input)
        {
            if (tool == "AskUserQuestion") return new PermissionDecision { DenyMessage = Away };
            if (tool == "ExitPlanMode") return new PermissionDecision { Allow = true };
            if (Safety.Risk(tool, input) == "high") return new PermissionDecision { DenyMessage = NotUndoable };
            return new PermissionDecision { Allow = true };
        }
    }
}
