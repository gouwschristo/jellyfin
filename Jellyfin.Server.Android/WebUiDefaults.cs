using System;
using System.IO;
using System.Xml.Linq;

namespace Jellyfin.Server.Android;

/// <summary>
/// Default branding for the web client, which itself is shipped unmodified. Platform-independent, so that it can be tested.
/// </summary>
internal static class WebUiDefaults
{
    /// <summary>
    /// The web client makes the page transparent during video playback, and Chrome then colors the Android navigation bar white.
    /// </summary>
    public const string PlaybackCss = ".transparentDocument { color-scheme: dark; }";

    /// <summary>
    /// Adds <see cref="PlaybackCss"/> to the custom CSS of the server. Done only once, so that the user can remove it.
    /// </summary>
    /// <returns><c>true</c> if the branding was changed.</returns>
    public static bool Apply(string brandingFile, string appliedMarker)
    {
        if (File.Exists(appliedMarker))
        {
            return false;
        }

        var document = File.Exists(brandingFile) ? XDocument.Load(brandingFile) : new XDocument(new XElement("BrandingOptions"));
        var root = document.Root!;
        var element = root.Element("CustomCss");
        var css = element?.Value ?? string.Empty;
        var isMissing = !css.Contains(".transparentDocument", StringComparison.Ordinal);
        if (isMissing)
        {
            if (element is null)
            {
                element = new XElement("CustomCss");
                root.Add(element);
            }

            // An element without content may be marked as nil, which would hide the new value.
            element.RemoveAttributes();
            element.Value = string.IsNullOrWhiteSpace(css) ? PlaybackCss : css.TrimEnd() + "\n" + PlaybackCss;

            var temporaryFile = brandingFile + ".tmp";
            document.Save(temporaryFile);
            File.Move(temporaryFile, brandingFile, overwrite: true);
        }

        File.WriteAllText(appliedMarker, string.Empty);
        return isMissing;
    }
}
