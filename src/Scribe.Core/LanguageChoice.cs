namespace Scribe.Core;

/// <summary>
/// The meeting language that the user declares in the menu (W-08). The pipeline of this build
/// has no language detector, so the declaration is the pin. The choice is kept in the state
/// folder so that it survives a restart.
/// </summary>
public static class LanguageChoice
{
    public const string FileName = "language.txt";

    public static string Load(ScribeConfig config)
    {
        try
        {
            var path = Path.Combine(config.StateDir, FileName);
            if (File.Exists(path))
            {
                var code = File.ReadAllText(path).Trim();
                if (config.Languages.Contains(code)) return code;
                Log.Warn($"{path} holds '{code}', which [transcribe.locales] does not list; using {config.DefaultLanguage}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"cannot read the language choice: {ex.Message}");
        }
        return config.DefaultLanguage;
    }

    public static void Save(ScribeConfig config, string code)
    {
        if (!config.Languages.Contains(code))
            throw new ArgumentException($"'{code}' is not in [transcribe.locales]", nameof(code));
        FileOps.AtomicWrite(Path.Combine(config.StateDir, FileName), System.Text.Encoding.UTF8.GetBytes(code + "\n"));
    }

    /// <summary>A name for the menu. Unknown codes show as the code itself.</summary>
    public static string DisplayName(string code) => code switch
    {
        "fr" => "French",
        "en" => "English",
        "de" => "German",
        "es" => "Spanish",
        "it" => "Italian",
        _ => code,
    };
}
