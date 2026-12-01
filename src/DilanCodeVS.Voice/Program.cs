using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Whisper.net;

/// <summary>Arguments: model language. For each line (path of a WAV in base64) it returns a JSON line.</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        // The native libraries write warnings; they must not mix with the responses.
        Console.SetOut(Console.Error);
        try
        {
            var language = args.Length > 1 ? args[1] : "auto";
            using (var factory = WhisperFactory.FromPath(args[0]))
            {
                // Read as UTF-8 (a byte order mark is skipped), not with the encoding of the console.
                var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false), true);
                string line;
                while ((line = input.ReadLine()) != null)
                {
                    try
                    {
                        // Only base64 characters: anything else added by the caller (spaces, marks) is ignored.
                        var base64 = new string(Array.FindAll(line.ToCharArray(), c => char.IsLetterOrDigit(c) && c < 128 || c == '+' || c == '/' || c == '='));
                        var path = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
                        var text = new StringBuilder();
                        var detected = language;
                        // The initial prompt biases the spelling of "Dilan" (and "Claude") and the punctuation.
                        using (var processor = factory.CreateBuilder().WithLanguage(language).WithThreads(Math.Max(1, Math.Min(Environment.ProcessorCount - 2, 12))).WithPrompt("Dilan, Claude, Visual Studio, C#.").Build())
                        using (var audio = File.OpenRead(path))
                        {
                            var segments = processor.ProcessAsync(audio).GetAsyncEnumerator();
                            try
                            {
                                while (await segments.MoveNextAsync())
                                {
                                    text.Append(segments.Current.Text);
                                    if (!string.IsNullOrEmpty(segments.Current.Language)) detected = segments.Current.Language;
                                }
                            }
                            finally { await segments.DisposeAsync(); }
                        }
                        output.WriteLine("{\"text\":" + Json(text.ToString().Trim()) + ",\"language\":" + Json(detected) + "}");
                    }
                    catch (Exception ex) { output.WriteLine("{\"error\":" + Json(ex.Message) + "}"); }
                }
            }
            return 0;
        }
        catch (Exception ex)
        {
            output.WriteLine("{\"error\":" + Json(ex.Message) + "}");
            return 1;
        }
    }

    private static string Json(string value)
    {
        var result = new StringBuilder("\"");
        foreach (var c in value ?? "")
        {
            if (c == '"' || c == '\\') result.Append('\\').Append(c);
            else if (c < ' ') result.Append("\\u").Append(((int)c).ToString("x4"));
            else result.Append(c);
        }
        return result.Append('"').ToString();
    }
}
