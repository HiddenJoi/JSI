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

    internal static string MakeBody(Image picture, string model, string prompt)
    {
        if (picture == null) throw new ArgumentNullException("picture");
        var messages = new System.Collections.Generic.List<object>();
        if (!String.IsNullOrWhiteSpace(prompt))
            messages.Add(new {role = "system", content = prompt});

        using (var buffer = new MemoryStream())
        {
            picture.Save(buffer, ImageFormat.Png);
            if (buffer.Length > 10 * 1024 * 1024)
                throw new InvalidOperationException("Снимок превышает 10 МБ.");
            string url = "data:image/png;base64," +
                Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length);
            var image = new {type = "image_url", image_url = new {url}};
            messages.Add(new {role = "user", content = new[] {image}});
        }
        var body = new {
            model = model, store = false, max_completion_tokens = 4096,
            messages = messages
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

    // A short non-answer in a completed text response is distinct from an API refusal.
    internal sealed class NoAnswerException : InvalidOperationException
    {
        internal NoAnswerException() : base("Повторный запрос не дал ответа.") {}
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
        if (Regex.IsMatch(text,@"(?i)безопасност|политик|правил|safety|polic(?:y|ies)")) return false;
        return NoAnswer.IsMatch(text.Trim());
    }

    internal static string Parse(string json, bool checkAnswer=false)
    {
        Chat chat;
        try { chat = new JavaScriptSerializer().Deserialize<Chat>(json); }
        catch (Exception) { throw new InvalidDataException("Сервис вернул некорректный JSON."); }
        var first = chat == null || chat.choices == null || chat.choices.Length == 0
            ? null : chat.choices[0];
        if (first != null && first.finish_reason == "content_filter")
            throw new InvalidDataException("Ответ остановлен фильтром API.");
        if (first != null && first.finish_reason == "length")
            throw new InvalidDataException("Ответ оборвался по лимиту. Попросите более короткий ответ.");
        var msg = first == null ? null : first.message;
        if (msg != null && !String.IsNullOrEmpty(msg.refusal))
            throw new InvalidDataException("Модель отклонила запрос.");
        string text = msg == null ? null : msg.content;
        if (String.IsNullOrWhiteSpace(text)) throw new InvalidDataException("В ответе нет текста.");
        if (checkAnswer && first.finish_reason=="stop" && IsShortNonAnswer(text))
            throw new NoAnswerException();
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", Environment.NewLine);
    }

    internal static async Task<string> AskForTray(HttpClient client, string key, string body, CancellationToken token, bool retryEnabled)
    {
        if (!retryEnabled) return await Ask(client,key,body,token,false).ConfigureAwait(false);
        try {
            return await Ask(client,key,body,token,true).ConfigureAwait(false);
        }
        catch (NoAnswerException) { /* Only this case gets one more attempt. */ }
        await Task.Delay(500,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await Ask(client,key,body,token,true).ConfigureAwait(false);
    }

    static async Task<string> Ask(HttpClient client, string key, string body, CancellationToken token, bool checkAnswer)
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
                return Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false),checkAnswer);
            }
        }
    }
}
