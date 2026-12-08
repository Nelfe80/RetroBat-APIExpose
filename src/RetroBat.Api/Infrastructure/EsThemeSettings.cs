using System.Xml;

namespace RetroBat.Api.Infrastructure;

/// <summary>The appearance settings ES shares with the classic and native presentations.</summary>
internal sealed record EsThemeSettings(string Theme = "es-theme-carbon", string Palette = "",
    string HelpSystem = "", string Blur = "")
{
    internal string MenuTheme => Theme.Length == 0 ? "es-theme-carbon" : Theme;

    internal static EsThemeSettings Read(string path)
    {
        string theme = "es-theme-carbon", palette = "", helpSystem = "", blur = "";
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // ES releases write either a <config> document or a sequence of settings.
            using var xml = XmlReader.Create(stream, new XmlReaderSettings
            {
                ConformanceLevel = ConformanceLevel.Auto,
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            while (xml.Read())
            {
                if (xml.NodeType != XmlNodeType.Element || xml.GetAttribute("value") is not { } value) continue;
                switch (xml.GetAttribute("name"))
                {
                    case "ThemeSet":
                        var name = value.Trim();
                        if (name.Length != 0)
                            theme = name is not ("." or "..") && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                                !name.Contains('/') && !name.Contains('\\') ? name : "";
                        break;
                    case "ThemeColorSet": palette = value.Trim(); break;
                    case "subset.helpsystem": helpSystem = value.Trim(); break;
                    case "subset.blurfx": blur = value.Trim(); break;
                }
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            // ES may be in the middle of replacing its settings. Discard incomplete selections.
            return new(Theme: "");
        }
        return new(theme, palette, helpSystem, blur);
    }
}
