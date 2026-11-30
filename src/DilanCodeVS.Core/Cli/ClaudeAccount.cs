using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>
    /// Whether the Claude Code CLI is signed in with a Claude account, from "claude auth status --json".
    /// The extension never stores the login: the CLI keeps it.
    /// </summary>
    public sealed class ClaudeAccountStatus
    {
        public bool LoggedIn { get; set; }
        public string Email { get; set; } = "";

        /// <summary>claude.ai (subscription) or console (API billing).</summary>
        public string Method { get; set; } = "";

        /// <summary>pro, max, team, enterprise… Empty when unknown.</summary>
        public string Plan { get; set; } = "";

        public DateTimeOffset? ExpiresAt { get; set; }

        /// <summary>Reads the JSON of the CLI. Anything unreadable counts as not signed in.</summary>
        public static ClaudeAccountStatus Parse(string json)
        {
            var status = new ClaudeAccountStatus();
            if (string.IsNullOrWhiteSpace(json)) return status;
            var start = json.IndexOf('{');
            var end = json.LastIndexOf('}');
            if (start < 0 || end < start) return status;
            try
            {
                var data = JObject.Parse(json.Substring(start, end - start + 1));
                status.LoggedIn = (bool?)data["loggedIn"] == true;
                status.Email = (string)data["email"] ?? "";
                status.Method = (string)data["authMethod"] ?? "";
                status.Plan = (string)data["planTier"] ?? (string)data["subscriptionType"] ?? "";
                if (DateTimeOffset.TryParse((string)data["loginExpiresAt"], out var expires)) status.ExpiresAt = expires;
            }
            catch (JsonException) { status.LoggedIn = false; }
            return status;
        }

        /// <summary>One line for the interface, such as "Signed in as ana@example.com (Pro plan)".</summary>
        public string Summary
        {
            get
            {
                if (!LoggedIn) return "Not signed in.";
                var who = Email.Length > 0 ? " as " + Email : "";
                var plan = Plan.Length > 0 ? " (" + char.ToUpperInvariant(Plan[0]) + Plan.Substring(1) + " plan)" : "";
                var how = string.Equals(Method, "console", StringComparison.OrdinalIgnoreCase) ? " with an Anthropic Console account (API billing)" : "";
                return "Signed in" + who + plan + how + ".";
            }
        }
    }
}
