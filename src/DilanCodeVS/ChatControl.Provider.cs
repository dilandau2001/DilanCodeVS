using System.Linq;
using Microsoft.VisualStudio.Shell;

namespace DilanCodeVS
{
    /// <summary>Choosing the provider and its model from the combos of the chat.</summary>
    internal sealed partial class ChatControl
    {
        private void OnProviderChanged()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            // Each CLI process started with the previous provider: they are closed and reopened on the next message.
            foreach (var conversation in _conversations.Values) conversation.Dispose();
            PostSettings();
            _ = PostAccountAsync();
        }

        /// <summary>The configured providers with their models, for the combos at the bottom of the chat.</summary>
        private object[] ProvidersForChat(out string activeId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var configuration = _package.ProviderConfiguration;
            activeId = configuration.Active.Id;
            return configuration.Providers
                .Select(p => (object)new { id = p.Id, name = p.Name, kind = p.Kind.ToString(), models = p.Models, model = p.Model })
                .ToArray();
        }
    }
}
