using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

internal sealed class Settings
{
    public string Model { get; set; }
    public string Prompt { get; set; }
    public bool RetryOnNonAnswer { get; set; }

    internal static readonly string FileName = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JSI", "settings.json");

    public Settings()
    {
        Model = "gpt-4o";
        Prompt = "";
    }

    internal static Settings Load(string path)
    {
        if (!File.Exists(path)) return new Settings();
        var settings = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(path));
        if (settings == null || String.IsNullOrWhiteSpace(settings.Model)) throw new InvalidDataException();
        settings.Prompt = settings.Prompt ?? "";
        // Migrate only the exact old built-in instruction, leaving user edits intact.
        using (var hash = SHA256.Create())
        {
            var digest = hash.ComputeHash(Encoding.UTF8.GetBytes(settings.Prompt));
            if (Convert.ToBase64String(digest) == "p8baA2xxkLObeAAQ6BfkaMTLPVYXnYUBffStUp5sZt8=")
                settings.Prompt = "";
        }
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
