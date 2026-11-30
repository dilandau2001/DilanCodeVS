using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Ide
{
    /// <summary>Extra tool the IDE offers to the model (build, debug, symbols…).</summary>
    public sealed class IdeTool
    {
        private readonly Func<JObject, CancellationToken, Task<JToken>> _handler;
        private readonly string[] _properties;
        private readonly string[] _required;

        /// <param name="parameters">"name:type" or "name:type!" if required.</param>
        public IdeTool(string name, string description, bool readOnly,
            Func<JObject, CancellationToken, Task<JToken>> handler, params string[] parameters)
        {
            Name = name;
            Description = description;
            ReadOnly = readOnly;
            _handler = handler;
            _properties = parameters.Select(p => p.TrimEnd('!')).ToArray();
            _required = parameters.Where(p => p.EndsWith("!")).Select(p => p.Split(':')[0]).ToArray();
        }

        public string Name { get; }
        public string Description { get; }
        /// <summary>Read only: allowed without asking the user.</summary>
        public bool ReadOnly { get; }

        public Task<JToken> InvokeAsync(JObject arguments, CancellationToken cancellationToken)
        {
            var missing = _required.FirstOrDefault(r => arguments[r] == null);
            if (missing != null) throw new ArgumentException("Missing argument: " + missing);
            return _handler(arguments, cancellationToken);
        }

        internal JObject Describe() => IdeToolCatalog.Tool(Name, Description, _required, _properties);
    }
}
