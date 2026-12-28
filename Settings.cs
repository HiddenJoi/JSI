using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

internal sealed class Settings
{
    public string Model { get; set; }
    public string Prompt { get; set; }
    public bool OnlyCode { get; set; }

    internal static readonly string FileName = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JSI", "settings.json");

    public Settings()
    {
        Model = "gpt-4o";
        Prompt = "Реши задачу на изображении на C++17. Соблюдай формат ввода и вывода. " +
                 "Дай только исходный код без Markdown и комментариев. Используй простые имена переменных до 5 символов. " +
                 "Для вопросов используй формат «Номер) Ответ».";
        OnlyCode = true;
    }

    internal static Settings Load(string path)
    {
        if (!File.Exists(path)) return new Settings();
        var settings = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(path));
        if (settings == null || String.IsNullOrWhiteSpace(settings.Model) ||
            String.IsNullOrWhiteSpace(settings.Prompt)) throw new InvalidDataException();
        return settings;
    }

    internal void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(this), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
