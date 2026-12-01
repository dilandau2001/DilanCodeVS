using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>
    /// Guidance for the permission cards and list of secrets the CLI must not read.
    /// It is a visual aid based on patterns, not an isolation.
    /// </summary>
    public static class Safety
    {
        private static readonly Regex Destructive = new Regex(
            @"(\brm\s+-[a-z]*[rf]|\bRemove-Item\b.*-(Recurse|Force)|\bdel\s+/[sqf]|\brmdir\s+/s|\bformat\s+[a-z]:|" +
            @"\bgit\s+(push\s+.*(--force|-f\b)|reset\s+--hard|clean\s+-[a-z]*f|checkout\s+--|branch\s+-D)|" +
            @"\b(drop\s+(table|database)|truncate\s+table)\b|\bshutdown\b|\breg\s+delete\b|\bmkfs\b|\|\s*(iex|Invoke-Expression|sh|bash)\b)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex External = new Regex(
            @"\b(curl|wget|Invoke-WebRequest|Invoke-RestMethod|iwr|irm|git\s+push|npm\s+publish|dotnet\s+nuget\s+push|gh\s+(pr|issue|release)|ssh|scp)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Secret = new Regex(
            @"(^|[\\/])(\.env(\.[\w-]+)?|secrets\.json|id_rsa|id_ed25519|credentials(\.json)?)$|\.(pfx|p12|pem|key|snk)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Rules for --disallowedTools: the usual secrets cannot be read.</summary>
        public static readonly string[] SecretDenyRules =
        {
            "Read(**/.env)", "Read(**/.env.*)", "Read(**/secrets.json)", "Read(**/*.pfx)", "Read(**/*.p12)",
            "Read(**/*.pem)", "Read(**/*.key)", "Read(**/id_rsa)", "Read(**/id_ed25519)",
        };

        /// <summary>A file that usually holds secrets (.env, keys, certificates).</summary>
        public static bool IsSecret(string path) => path != null && Secret.IsMatch(path);

        /// <summary>"high", "medium" or "low".</summary>
        public static string Risk(string tool, JObject input)
        {
            var command = (string)input?["command"];
            if (command != null)
                return Destructive.IsMatch(command) ? "high" : External.IsMatch(command) ? "medium" : "low";
            var path = (string)input?["file_path"];
            if (path != null && Secret.IsMatch(path)) return "high";
            if (tool == "Write" || tool == "Edit" || tool == "MultiEdit" || tool == "NotebookEdit" || tool == "WebFetch") return "medium";
            return "low";
        }
    }
}
