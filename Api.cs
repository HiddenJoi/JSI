using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal static class Api
{
    internal const string Endpoint = "https://api.openai.com/v1/chat/completions";

    internal static string MakeBody(string text, Image picture, string model, string prompt)
    {
        if (picture == null && String.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("Вставьте снимок или напишите условие.");
        var parts = new System.Collections.Generic.List<object>();
        if (text != null)
            parts.Add(new { type = "text", text = String.IsNullOrWhiteSpace(text)
                            ? "Реши задачу на изображении." : text });
        if (picture != null)
        {
            using (var buffer = new MemoryStream())
            {
                picture.Save(buffer, ImageFormat.Png);
                if (buffer.Length > 10 * 1024 * 1024)
                    throw new InvalidOperationException("Снимок больше 10 МБ. Выделите только условие.");
                string url = "data:image/png;base64," +
                    Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length);
                parts.Add(new { type = "image_url", image_url = new { url } });
            }
        }
        var body = new {
            model = model, store = false, max_completion_tokens = 4096,
            messages = new object[] {
                new {role = "system", content = prompt},
                new {role = "user", content = parts}
            }
        };
        return new JavaScriptSerializer {MaxJsonLength = 20000000}.Serialize(body);
    }

    public class Chat { public Choice[] choices { get; set; } }
    public class Choice {
        public string finish_reason { get; set; }
        public Answer message { get; set; }
    }
    public class Answer {
        public string content { get; set; }
        public string refusal { get; set; }
    }

    // Keep formatting decisions separate from the prompt sent to the model.
    internal static string CodeBlock(string content)
    {
        string normalized=content.Replace("\r\n","\n").Replace('\r','\n');
        if (Regex.IsMatch(normalized,@"\A\s*\d+\)")) return normalized;
        var blocks=Regex.Matches(normalized,
            @"(?ms)^[ \t]*(?<fence>`{3,}|~{3,})[ \t]*(?<lang>[^\n]*)\n(?<body>.*?)^[ \t]*\k<fence>[ \t]*$");
        string best=null;
        int priority=-1;
        foreach(Match block in blocks)
        {
            string language=block.Groups["lang"].Value.Trim().ToLowerInvariant();
            string body=block.Groups["body"].Value.Trim('\n');
            if (String.IsNullOrWhiteSpace(body)) continue;
            bool cpp=language.StartsWith("cpp") || language.StartsWith("c++") || language=="cxx" || language=="cc";
            int rank=cpp ? 3 : language.Length==0 ? 2 : 1;
            if (rank>priority || (rank==priority && body.Length>best.Length)) {
                best=body;
                priority=rank;
            }
        }
        if (best!=null) return best;
        var include=Regex.Match(normalized,@"(?m)^[ \t]*#\s*include[ \t]*[<""]");
        if (include.Success && include.Index>0)
        {
            string prefix=normalized.Substring(0,include.Index).Trim();
            if (prefix.EndsWith(":") && !Regex.IsMatch(prefix,@"(?m)^\s*(#|/)|[;{}]"))
                return normalized.Substring(include.Index).TrimEnd();
        }
        return normalized;
    }

    // A short non-answer in a completed text response is distinct from an API refusal.
    internal sealed class NoAnswerException : InvalidOperationException
    {
        internal NoAnswerException() : base("Вместо решения снова пришёл короткий ответ без кода. Ввод не начат.") {}
    }

    static readonly Regex NoAnswer = new Regex(
        @"\A(?:(?:извини(?:те)?|простите|к сожалению|мне жаль|сожалею)[\s,.!:—–-]+(?:но\s+)?)?" +
        @"(?:я\s+)?(?:не\s+(?:могу|смогу)|не\s+в\s+состоянии)\s+(?:вам\s+|тебе\s+)?(?:помочь|выполнить|ответить|обработать|распознать|решить)\b" +
        @"|\A(?:(?:i(?:'m|’m| am)\s+)?sorry[\s,.!:—–-]+(?:but\s+)?)?i(?:\s+can(?:not|'t|’t| not)|(?: am|'m|’m) unable to)\s+(?:help|assist|fulfill?|comply|answer|process|solve)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsShortNonAnswer(string text)
    {
        if (String.IsNullOrWhiteSpace(text) || text.Length>400) return false;
        if (text.IndexOfAny(new[]{'\x60','#','{','}',';','~','<','>'})>=0) return false;
        if (Regex.IsMatch(text,@"(?im)^\s*(?://|/\*|int\s+main)|безопасност|политик|правил|safety|polic(?:y|ies)")) return false;
        return NoAnswer.IsMatch(text.Trim());
    }

    internal static string Parse(string json, bool codeOnly=true, bool checkAnswer=false)
    {
        Chat chat;
        try { chat = new JavaScriptSerializer().Deserialize<Chat>(json); }
        catch (Exception) { throw new InvalidDataException("Сервис вернул некорректный JSON."); }
        var first = chat == null || chat.choices == null || chat.choices.Length == 0
            ? null : chat.choices[0];
        if (first != null && first.finish_reason == "content_filter")
            throw new InvalidDataException("Ответ остановлен фильтром API.");
        if (first != null && first.finish_reason == "length")
            throw new InvalidDataException("Ответ оборвался по лимиту. Уточните или сократите задачу.");
        var msg = first == null ? null : first.message;
        if (msg != null && !String.IsNullOrEmpty(msg.refusal))
            throw new InvalidDataException("Модель отклонила запрос.");
        string code = msg == null ? "" : (msg.content ?? "").Trim();
        if (checkAnswer && first != null && first.finish_reason=="stop" && IsShortNonAnswer(code))
            throw new NoAnswerException();
        if (codeOnly) code=CodeBlock(code);
        if (code.Length == 0) throw new InvalidDataException("В ответе нет текста.");
        return code.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
    }

    internal static async Task<string> AskForTray(HttpClient client, string key, string body, CancellationToken token, bool codeOnly)
    {
        try {
            return await Ask(client,key,body,token,codeOnly,true).ConfigureAwait(false);
        }
        catch (NoAnswerException) { /* Only this case gets one more attempt. */ }
        await Task.Delay(500,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await Ask(client,key,body,token,codeOnly,true).ConfigureAwait(false);
    }

    internal static async Task<string> Ask(HttpClient client, string key, string body, CancellationToken token, bool codeOnly=true, bool checkAnswer=false)
    {
        if (String.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("Укажите ключ OpenAI API.");
        foreach (char c in key)
            if (c <= 32 || c >= 127)
                throw new InvalidOperationException("Проверьте ключ. В нём есть недопустимые символы.");
        using (var request = new HttpRequestMessage(HttpMethod.Post, Endpoint))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using (var response = await client.SendAsync(request, token).ConfigureAwait(false))
            {
                switch ((int)response.StatusCode)
                {
                    case 401: throw new InvalidOperationException("Ключ не принят. Проверьте ключ OpenAI API.");
                    case 403: case 404: throw new InvalidOperationException("Нет доступа к модели или сервису.");
                    case 429: throw new InvalidOperationException("Достигнут лимит запросов или исчерпана квота API.");
                    case 400: case 413: throw new InvalidOperationException("API отклонил запрос. Проверьте размер и содержание снимка.");
                }
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException("Ошибка OpenAI API, HTTP " + (int)response.StatusCode);
                return Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false),codeOnly,checkAnswer);
            }
        }
    }
}
