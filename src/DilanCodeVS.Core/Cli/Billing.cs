using System.Collections.Specialized;

namespace DilanCodeVS.Core.Cli
{
    /// <summary>
    /// The CLI bills through the API if it finds a key in the environment, even when a subscription is signed in.
    /// By default the plugin hides it so only the subscription is used.
    /// </summary>
    public static class Billing
    {
        public static readonly string[] ApiKeyVariables = { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN" };

        public static void UseSubscriptionOnly(StringDictionary environment)
        {
            foreach (var name in ApiKeyVariables) environment.Remove(name);
        }
    }
}
