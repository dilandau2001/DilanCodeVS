using System.Linq;
using DilanCodeVS.Core.Providers;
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
            var active = configuration.Active.Id;
            activeId = active;
            // Paid models only when the user turned them on; a paid API with no free model is not offered.
            return configuration.Providers
                .Select(p => new { p, models = p.Models.Where(m => !ProviderCost.Blocked(p.Kind, p.BaseUrl, m)).ToList() })
                .Where(x => x.p.IsClaude || x.p.Id == active || x.models.Count > 0 || !ProviderCost.Blocked(x.p.Kind, x.p.BaseUrl, x.p.Model))
                .Select(x => (object)new { id = x.p.Id, name = x.p.Name, kind = x.p.Kind.ToString(), models = x.models, model = x.p.Model })
                .ToArray();
        }
    }
}
