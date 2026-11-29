using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Whisper.net;

/// <summary>Argumentos: modelo idioma. Por cada línea (ruta de un WAV en base64) devuelve una línea JSON.</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        // Las librerías nativas escriben avisos; no deben mezclarse con las respuestas.
        Console.SetOut(Console.Error);
        try
        {
            var language = args.Length > 1 ? args[1] : "auto";
            using (var factory = WhisperFactory.FromPath(args[0]))
            {
                string line;
                while ((line = Console.ReadLine()) != null)
                {
                    try
                    {
                        var path = Encoding.UTF8.GetString(Convert.FromBase64String(line));
                        var text = new StringBuilder();
                        var detected = language;
                        // El texto inicial sesga la grafía de «Claude» y la puntuación.
                        using (var processor = factory.CreateBuilder().WithLanguage(language).WithThreads(Math.Max(1, Math.Min(Environment.ProcessorCount - 2, 12))).WithPrompt("Claude, Visual Studio, C#.").Build())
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
