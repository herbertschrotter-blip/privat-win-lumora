using System.Runtime.InteropServices;
using System.Text;

namespace Lumora.Imaging.Merge.Panorama.Hugin;

/// <summary>
/// Pfade für die Hugin-Werkzeuge (Stufe 3 Teil C): Sie öffnen Dateien über die ANSI-Codepage des Systems und machen Pfade aus dem
/// Projekt absolut — ein Ordner mit Zeichen außerhalb dieser Codepage (Emojis; in Westeuropa gehen Umlaute) ist für sie unerreichbar,
/// auch über relative Namen. Lumora gibt ihnen deshalb nur Ordner, deren Pfad sich verlustfrei in der Codepage schreiben lässt, notfalls
/// den kurzen 8.3-Namen desselben Ordners (gleicher Ort, nichts außerhalb — auch im Container der versteckten Bibliothek).
/// </summary>
internal static class HuginPaths
{
    /// <summary>
    /// Pfad für die Werkzeuge: unverändert, wenn er in der ANSI-Codepage darstellbar ist, sonst der kurze 8.3-Name (nur wenn das Laufwerk
    /// kurze Namen führt und der Ordner existiert); null, wenn beides nicht geht.
    /// </summary>
    public static string? ToolSafe(string path)
    {
        if (IsAnsiSafe(path))
        {
            return path;
        }

        var shortPath = ShortPath(path);
        return shortPath is not null && IsAnsiSafe(shortPath) ? shortPath : null;
    }

    /// <summary>Lässt sich der Text verlustfrei in der ANSI-Codepage des Systems schreiben (ASCII immer)?</summary>
    public static bool IsAnsiSafe(string text)
    {
        if (text.All(c => c < 0x80))
        {
            return true;
        }

        try
        {
            // die Codepage des Systems (wie die Werkzeuge sie sehen), nicht die der Kultur des Lumora-Prozesses
            var codePage = (int)GetACP();
            var encoding = codePage == 65001
                ? new UTF8Encoding(false, throwOnInvalidBytes: true)
                : (Encoding?)CodePagesEncodingProvider.Instance.GetEncoding(codePage)?.Clone();
            if (encoding is null)
            {
                return false;
            }

            encoding.EncoderFallback = EncoderFallback.ExceptionFallback;
            encoding.GetByteCount(text);
            return true;
        }
        catch (Exception ex) when (ex is EncoderFallbackException or ArgumentException or NotSupportedException or EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    private static string? ShortPath(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
        {
            return null;
        }

        var buffer = new char[1024];
        var length = GetShortPathName(path, buffer, (uint)buffer.Length);
        return length is > 0 and < 1024 ? new string(buffer, 0, (int)length) : null;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetShortPathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathName(string longPath, [Out] char[] shortPath, uint length);

    [DllImport("kernel32.dll")]
    private static extern uint GetACP();
}
