using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DilanCodeVS.Core.Providers
{
    /// <summary>Translates requests of the Anthropic messages API to the OpenAI one (chat completions) and back.</summary>
    public static class OpenAITranslator
    {
        public static JObject ToOpenAI(JObject request, bool useMaxCompletionTokens = false)
        {
            var messages = new JArray();
            var system = Text(request["system"]);
            if (system.Length > 0) messages.Add(new JObject { ["role"] = "system", ["content"] = system });

            foreach (var message in (request["messages"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var role = (string)message["role"];
                var content = message["content"];
                if (content is JValue)
                {
                    messages.Add(new JObject { ["role"] = role, ["content"] = (string)content });
                    continue;
                }
                var blocks = (content as JArray ?? new JArray()).OfType<JObject>().ToList();
                if (role == "assistant") messages.Add(Assistant(blocks));
                else
                {
                    // Tool results go right after the call, before the user's text.
                    foreach (var result in blocks.Where(b => (string)b["type"] == "tool_result"))
                        messages.Add(new JObject
                        {
                            ["role"] = "tool",
                            ["tool_call_id"] = result["tool_use_id"],
                            ["content"] = ((bool?)result["is_error"] == true ? "Error: " : "") + Text(result["content"]),
                        });
                    var parts = new JArray();
                    foreach (var block in blocks)
                    {
                        var type = (string)block["type"];
                        if (type == "text" && ((string)block["text"])?.Length > 0) parts.Add(new JObject { ["type"] = "text", ["text"] = block["text"] });
                        else if (type == "image" && (string)block["source"]?["type"] == "base64")
                            parts.Add(new JObject
                            {
                                ["type"] = "image_url",
                                ["image_url"] = new JObject { ["url"] = $"data:{block["source"]["media_type"]};base64,{block["source"]["data"]}" },
                            });
                    }
                    if (parts.Count == 1 && (string)parts[0]["type"] == "text") messages.Add(new JObject { ["role"] = "user", ["content"] = parts[0]["text"] });
                    else if (parts.Count > 0) messages.Add(new JObject { ["role"] = "user", ["content"] = parts });
                }
            }

            var result2 = new JObject
            {
                ["model"] = request["model"],
                ["messages"] = messages,
                ["stream"] = (bool?)request["stream"] == true,
            };
            if ((bool?)request["stream"] == true) result2["stream_options"] = new JObject { ["include_usage"] = true };
            if (request["max_tokens"] != null) result2[useMaxCompletionTokens ? "max_completion_tokens" : "max_tokens"] = request["max_tokens"];
            foreach (var name in new[] { "temperature", "top_p" })
                if (request[name] != null) result2[name] = request[name];
            if (request["stop_sequences"] is JArray stop && stop.Count > 0) result2["stop"] = stop;

            if (request["tools"] is JArray tools && tools.Count > 0)
            {
                // Only tools with a schema: server tools (web search...) do not exist outside Anthropic.
                var functions = new JArray(tools.OfType<JObject>().Where(t => t["input_schema"] != null).Select(t => new JObject
                {
                    ["type"] = "function",
                    ["function"] = new JObject
                    {
                        ["name"] = t["name"],
                        ["description"] = t["description"] ?? "",
                        ["parameters"] = t["input_schema"],
                    },
                }));
                if (functions.Count > 0) result2["tools"] = functions;
                var choice = request["tool_choice"] as JObject;
                switch ((string)choice?["type"])
                {
                    case "any": result2["tool_choice"] = "required"; break;
                    case "none": result2["tool_choice"] = "none"; break;
                    case "tool":
                        result2["tool_choice"] = new JObject { ["type"] = "function", ["function"] = new JObject { ["name"] = choice["name"] } };
                        break;
                }
            }
            return result2;
        }

        private static JObject Assistant(List<JObject> blocks)
        {
            var text = string.Concat(blocks.Where(b => (string)b["type"] == "text").Select(b => (string)b["text"]));
            var message = new JObject { ["role"] = "assistant", ["content"] = text.Length > 0 ? text : null };
            var calls = new JArray(blocks.Where(b => (string)b["type"] == "tool_use").Select(b => new JObject
            {
                ["id"] = b["id"],
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = b["name"],
                    ["arguments"] = (b["input"] ?? new JObject()).ToString(Formatting.None),
                },
            }));
            if (calls.Count > 0) message["tool_calls"] = calls;
            return message;
        }

        /// <summary>Text of a field that can be a string or a list of blocks.</summary>
        public static string Text(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return "";
            if (token.Type == JTokenType.String) return (string)token;
            if (token is JArray blocks)
                return string.Join("\n", blocks.OfType<JObject>().Select(b =>
                    (string)b["type"] == "text" ? (string)b["text"] : (string)b["type"] == "image" ? "[image]" : "").Where(t => t.Length > 0));
            return token.ToString();
        }

        public static string StopReason(string finish)
        {
            switch (finish)
            {
                case "tool_calls":
                case "function_call": return "tool_use";
                case "length": return "max_tokens";
                default: return "end_turn";
            }
        }

        /// <summary>Complete response (no streaming).</summary>
        public static JObject FromOpenAI(JObject response, string model)
        {
            var choice = response["choices"]?.FirstOrDefault() as JObject ?? new JObject();
            var message = choice["message"] as JObject ?? new JObject();
            var content = new JArray();
            var text = (string)message["content"];
            if (!string.IsNullOrEmpty(text)) content.Add(new JObject { ["type"] = "text", ["text"] = text });
            foreach (var call in (message["tool_calls"] as JArray ?? new JArray()).OfType<JObject>())
                content.Add(new JObject
                {
                    ["type"] = "tool_use",
                    ["id"] = call["id"] ?? "call_" + Guid.NewGuid().ToString("N"),
                    ["name"] = call["function"]?["name"],
                    ["input"] = ParseArguments((string)call["function"]?["arguments"]),
                });
            return new JObject
            {
                ["id"] = "msg_" + Guid.NewGuid().ToString("N"),
                ["type"] = "message",
                ["role"] = "assistant",
                ["model"] = model,
                ["content"] = content,
                ["stop_reason"] = StopReason((string)choice["finish_reason"]),
                ["stop_sequence"] = null,
                ["usage"] = Usage(response["usage"]),
            };
        }

        internal static JObject Usage(JToken usage) => new JObject
        {
            ["input_tokens"] = (int?)usage?["prompt_tokens"] ?? 0,
            ["output_tokens"] = (int?)usage?["completion_tokens"] ?? 0,
        };

        private static JToken ParseArguments(string arguments)
        {
            if (string.IsNullOrWhiteSpace(arguments)) return new JObject();
            try { return JToken.Parse(arguments); }
            catch (JsonException) { return new JObject { ["raw"] = arguments }; }
        }

        /// <summary>Approximate count for /v1/messages/count_tokens: about 4 characters per token.</summary>
        public static int EstimateTokens(JObject request) =>
            (Text(request["system"]).Length + (request["messages"]?.ToString(Formatting.None).Length ?? 0)
             + (request["tools"]?.ToString(Formatting.None).Length ?? 0)) / 4;
    }

    /// <summary>Turns the OpenAI streaming chunks into Anthropic SSE events.</summary>
    public sealed class OpenAIStreamTranslator
    {
        private readonly string _model;
        private readonly List<(string name, JObject data)> _events = new List<(string, JObject)>();
        private bool _started;
        private int _index = -1;
        private string _open;            // "text", "tool" or null
        private int _openCall = -1;      // OpenAI index of the open call
        private string _finish;
        private JToken _usage;

        public OpenAIStreamTranslator(string model) => _model = model;

        /// <summary>Processes a chunk and returns the events it generates.</summary>
        public IReadOnlyList<(string name, JObject data)> Feed(JObject chunk)
        {
            _events.Clear();
            Start();
            if (chunk["usage"] is JObject usage && usage.HasValues) _usage = usage;
            var choice = chunk["choices"]?.FirstOrDefault() as JObject;
            if (choice == null) return _events.ToList();
            var delta = choice["delta"] as JObject ?? new JObject();

            var text = (string)delta["content"];
            if (!string.IsNullOrEmpty(text))
            {
                if (_open != "text")
                {
                    Close();
                    Open("text", new JObject { ["type"] = "text", ["text"] = "" });
                }
                Emit("content_block_delta", new JObject { ["type"] = "content_block_delta", ["index"] = _index, ["delta"] = new JObject { ["type"] = "text_delta", ["text"] = text } });
            }

            foreach (var call in (delta["tool_calls"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var callIndex = (int?)call["index"] ?? 0;
                if (_open != "tool" || callIndex != _openCall)
                {
                    Close();
                    _openCall = callIndex;
                    Open("tool", new JObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = (string)call["id"] ?? "call_" + Guid.NewGuid().ToString("N"),
                        ["name"] = call["function"]?["name"],
                        ["input"] = new JObject(),
                    });
                }
                var arguments = (string)call["function"]?["arguments"];
                if (!string.IsNullOrEmpty(arguments))
                    Emit("content_block_delta", new JObject
                    {
                        ["type"] = "content_block_delta", ["index"] = _index,
                        ["delta"] = new JObject { ["type"] = "input_json_delta", ["partial_json"] = arguments },
                    });
            }

            if ((string)choice["finish_reason"] is string finish) _finish = finish;
            return _events.ToList();
        }

        /// <summary>Closes the message when the stream ends.</summary>
        public IReadOnlyList<(string name, JObject data)> Finish()
        {
            _events.Clear();
            Start();
            Close();
            Emit("message_delta", new JObject
            {
                ["type"] = "message_delta",
                ["delta"] = new JObject { ["stop_reason"] = OpenAITranslator.StopReason(_finish), ["stop_sequence"] = null },
                // What the server counted of the request too: without it the context meter only saw the answers (0-2%).
                ["usage"] = new JObject { ["input_tokens"] = (int?)_usage?["prompt_tokens"] ?? 0, ["output_tokens"] = (int?)_usage?["completion_tokens"] ?? 0 },
            });
            Emit("message_stop", new JObject { ["type"] = "message_stop" });
            return _events.ToList();
        }

        private void Start()
        {
            if (_started) return;
            _started = true;
            Emit("message_start", new JObject
            {
                ["type"] = "message_start",
                ["message"] = new JObject
                {
                    ["id"] = "msg_" + Guid.NewGuid().ToString("N"),
                    ["type"] = "message",
                    ["role"] = "assistant",
                    ["model"] = _model,
                    ["content"] = new JArray(),
                    ["stop_reason"] = null,
                    ["stop_sequence"] = null,
                    ["usage"] = new JObject { ["input_tokens"] = 0, ["output_tokens"] = 0 },
                },
            });
        }

        private void Open(string kind, JObject block)
        {
            _open = kind;
            _index++;
            Emit("content_block_start", new JObject { ["type"] = "content_block_start", ["index"] = _index, ["content_block"] = block });
        }

        private void Close()
        {
            if (_open == null) return;
            Emit("content_block_stop", new JObject { ["type"] = "content_block_stop", ["index"] = _index });
            _open = null;
        }

        private void Emit(string name, JObject data) => _events.Add((name, data));
    }
}
