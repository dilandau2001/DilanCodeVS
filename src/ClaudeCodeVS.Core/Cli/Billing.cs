using System.Collections.Specialized;

namespace ClaudeCodeVS.Core.Cli
{
    /// <summary>
    /// El CLI factura por API si encuentra una clave en el entorno, aunque haya una suscripción iniciada.
    /// Por defecto el plugin la oculta para que solo se use la suscripción.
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
