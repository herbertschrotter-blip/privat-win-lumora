using System.Globalization;
using System.Text;

namespace Lumora.Imaging.Merge.Panorama.Hugin;

/// <summary>
/// Eine Zeile eines Hugin-Projekts (PTO, Panorama-Tools-Skript): Art (<c>p</c>, <c>m</c>, <c>i</c>, <c>c</c>, <c>v</c>, …) und Felder
/// „Schlüssel + Wert“ (<c>w800</c>, <c>v=0</c> = verknüpft mit Bild 0, <c>n"src000.tif"</c>). Unbekannte Felder bleiben erhalten.
/// </summary>
internal sealed class PtoLine
{
    private readonly List<KeyValuePair<string, string>> _fields;

    private PtoLine(char kind, List<KeyValuePair<string, string>> fields, string? raw)
    {
        Kind = kind;
        _fields = fields;
        Raw = raw;
    }

    /// <summary>Zeilenart (erstes Zeichen).</summary>
    public char Kind { get; }

    /// <summary>Kommentar bzw. Leerzeile: unverändert, ohne Felder.</summary>
    public string? Raw { get; }

    public IReadOnlyList<KeyValuePair<string, string>> Fields => _fields;

    public static PtoLine Create(char kind, params (string Key, string Value)[] fields)
        => new(kind, fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)).ToList(), null);

    public static PtoLine Parse(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed[0] == '#' || trimmed.Length < 2 || !char.IsWhiteSpace(trimmed[1]))
        {
            return new PtoLine(trimmed.Length > 0 ? trimmed[0] : '#', [], line);
        }

        var fields = new List<KeyValuePair<string, string>>();
        foreach (var token in Tokens(trimmed[1..]))
        {
            var k = 0;
            while (k < token.Length && char.IsAsciiLetter(token[k]))
            {
                k++;
            }

            fields.Add(new KeyValuePair<string, string>(token[..k], token[k..]));
        }

        return new PtoLine(trimmed[0], fields, null);
    }

    /// <summary>Felder durch Leerzeichen getrennt; Anführungszeichen schützen Leerzeichen (<c>n"TIFF_m c:LZW"</c>).</summary>
    private static IEnumerable<string> Tokens(string text)
    {
        var current = new StringBuilder();
        var quoted = false;
        foreach (var ch in text)
        {
            if (ch == '"')
            {
                quoted = !quoted;
                current.Append(ch);
                continue;
            }

            if (!quoted && char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    public bool Has(string key) => _fields.Any(f => f.Key == key);

    /// <summary>Wert ohne Schlüssel (<c>"800"</c>, <c>"=0"</c>, <c>"\"name\""</c>) oder null.</summary>
    public string? Get(string key)
    {
        foreach (var f in _fields)
        {
            if (f.Key == key)
            {
                return f.Value;
            }
        }

        return null;
    }

    /// <summary>Zahl (null, wenn nicht vorhanden, verknüpft oder keine Zahl).</summary>
    public double? Number(string key)
        => Get(key) is { } v && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>Verknüpfung „=k“: Bild k, sonst null.</summary>
    public int? Link(string key)
        => Get(key) is { Length: > 1 } v && v[0] == '=' && int.TryParse(v.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var k) ? k : null;

    /// <summary>Text in Anführungszeichen (<c>n"…"</c>) ohne die Zeichen.</summary>
    public string? Text(string key)
        => Get(key) is { Length: >= 2 } v && v[0] == '"' && v[^1] == '"' ? v[1..^1] : null;

    public void Set(string key, string value)
    {
        for (var i = 0; i < _fields.Count; i++)
        {
            if (_fields[i].Key == key)
            {
                _fields[i] = new KeyValuePair<string, string>(key, value);
                return;
            }
        }

        _fields.Add(new KeyValuePair<string, string>(key, value));
    }

    public void Set(string key, double value) => Set(key, Format(value));

    public void SetText(string key, string text) => Set(key, "\"" + text + "\"");

    public void Remove(string key) => _fields.RemoveAll(f => f.Key == key);

    public PtoLine Clone() => new(Kind, _fields.ToList(), Raw);

    /// <summary>Zahl im PTO-Format (Invariante Kultur, ohne Exponent bei üblichen Größen).</summary>
    public static string Format(double value)
        => Math.Abs(value - Math.Round(value)) < 1e-12 && Math.Abs(value) < 1e15
            ? ((long)Math.Round(value)).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.###############", CultureInfo.InvariantCulture);

    public override string ToString()
        => Raw ?? Kind + " " + string.Join(' ', _fields.Select(f => f.Key + f.Value));
}

/// <summary>
/// Ein Hugin-Projekt (PTO) als Zeilenliste: Panorama (<c>p</c>), Optionen (<c>m</c>), Bilder (<c>i</c>), Kontrollpunkte (<c>c</c>),
/// zu optimierende Größen (<c>v</c>). Hugin schreibt Bildpfade absolut in der ANSI-Codepage — Lumora liest nur den Dateinamen
/// (<see cref="NormalizeImageNames"/>) und schreibt selbst nur Namen ohne Pfad, aufgelöst gegen den Ordner des Projekts.
/// </summary>
internal sealed class PtoProject
{
    /// <summary>Felder einer Bildzeile, die eine Optik beschreiben und deshalb zwischen Bildern derselben Optik verknüpft sind.</summary>
    internal static readonly string[] LensKeys = ["v", "Ra", "Rb", "Rc", "Rd", "Re", "a", "b", "c", "d", "e", "g", "t", "Va", "Vb", "Vc", "Vd", "Vx", "Vy"];

    private PtoProject(List<PtoLine> lines)
    {
        Lines = lines;
    }

    public List<PtoLine> Lines { get; }

    public PtoLine Panorama => Lines.First(l => l.Kind == 'p' && l.Raw is null);

    public IReadOnlyList<PtoLine> Images => Lines.Where(l => l.Kind == 'i' && l.Raw is null).ToList();

    public IReadOnlyList<PtoLine> ControlPoints => Lines.Where(l => l.Kind == 'c' && l.Raw is null).ToList();

    public static PtoProject Parse(string text)
        => new(text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Where(l => l.Length > 0).Select(PtoLine.Parse).ToList());

    /// <summary>Liest eine von Hugin geschriebene Datei (ANSI; Lumora braucht daraus nur ASCII-Werte).</summary>
    public static PtoProject Load(string path) => Parse(File.ReadAllText(path, Encoding.Latin1));

    public static PtoProject Create(IEnumerable<PtoLine> lines) => new(lines.ToList());

    public void Save(string path) => File.WriteAllText(path, ToString(), Encoding.ASCII);

    public PtoProject Clone() => new(Lines.Select(l => l.Clone()).ToList());

    public override string ToString() => string.Join("\n", Lines.Select(l => l.ToString())) + "\n";

    /// <summary>Bildpfade auf den Dateinamen kürzen (Hugin schreibt sie absolut).</summary>
    public void NormalizeImageNames()
    {
        foreach (var image in Images)
        {
            if (image.Text("n") is { } name)
            {
                var slash = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
                image.SetText("n", slash >= 0 ? name[(slash + 1)..] : name);
            }
        }
    }

    /// <summary>Wert eines Bildfelds, Verknüpfungen aufgelöst (null = nicht vorhanden).</summary>
    public double? Resolved(int image, string key)
    {
        var images = Images;
        var seen = 0;
        while (image >= 0 && image < images.Count && seen++ < images.Count)
        {
            var line = images[image];
            if (line.Link(key) is { } k)
            {
                image = k;
                continue;
            }

            return line.Number(key);
        }

        return null;
    }

    /// <summary>
    /// Nur diese Bilder behalten (Reihenfolge wie in <paramref name="keep"/>): Verknüpfungen werden auf das erste behaltene Bild derselben
    /// Optik umgehängt (es bekommt die Werte), Kontrollpunkte zwischen behaltenen Bildern umnummeriert, übrige fallen weg.
    /// </summary>
    public PtoProject KeepImages(IReadOnlyList<int> keep)
    {
        var images = Images;
        var map = keep.Select((old, i) => (old, i)).ToDictionary(t => t.old, t => t.i);
        var kept = new List<PtoLine>();
        var anchorOf = new Dictionary<(string Key, int OldAnchor), int>();
        foreach (var old in keep)
        {
            var line = images[old].Clone();
            foreach (var key in LensKeys.Concat(["Eev", "Er", "Eb"]))
            {
                if (images[old].Link(key) is not { } oldAnchor)
                {
                    // selbst Anker: Werte bleiben; andere, die auf dieses Bild zeigen, hängen sich unten daran
                    anchorOf.TryAdd((key, old), map[old]);
                    continue;
                }

                if (anchorOf.TryGetValue((key, oldAnchor), out var newAnchor))
                {
                    line.Set(key, "=" + newAnchor.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    // Anker fällt weg: dieses Bild wird neuer Anker mit dem aufgelösten Wert
                    line.Set(key, PtoLine.Format(Resolved(old, key) ?? 0));
                    anchorOf[(key, oldAnchor)] = map[old];
                }
            }

            kept.Add(line);
        }

        var result = new List<PtoLine>();
        var imagesWritten = false;
        foreach (var line in Lines)
        {
            if (line.Raw is null && line.Kind == 'i')
            {
                if (!imagesWritten)
                {
                    result.AddRange(kept);
                    imagesWritten = true;
                }

                continue;
            }

            if (line.Raw is null && line.Kind == 'c')
            {
                if (line.Number("n") is { } n && line.Number("N") is { } nn && map.TryGetValue((int)n, out var a) && map.TryGetValue((int)nn, out var b))
                {
                    var c = line.Clone();
                    c.Set("n", a);
                    c.Set("N", b);
                    result.Add(c);
                }

                continue;
            }

            if (line.Raw is null && line.Kind == 'v')
            {
                continue; // zu optimierende Größen bestimmt autooptimiser selbst
            }

            if (line.Raw is { } raw && raw.StartsWith("#-hugin", StringComparison.Ordinal))
            {
                continue; // Angaben der Oberfläche je Bild (gehören zur folgenden i-Zeile, deren Reihenfolge sich ändert)
            }

            result.Add(line.Clone());
        }

        return new PtoProject(result);
    }

    /// <summary>
    /// Zu optimierende Größen für <c>autooptimiser -n</c> setzen (je Größe eine <c>v</c>-Zeile wie „v0“, „y3“, abgeschlossen mit einer leeren
    /// <c>v</c>-Zeile) — vorhandene <c>v</c>-Zeilen fallen weg; sie stehen vor den Kontrollpunkten.
    /// </summary>
    public void SetOptimizeVariables(IEnumerable<string> variables)
    {
        Lines.RemoveAll(l => l.Raw is null && l.Kind == 'v');
        var at = Lines.FindIndex(l => l.Raw is null && l.Kind == 'c');
        var vLines = variables.Select(v => PtoLine.Parse("v " + v)).Append(PtoLine.Parse("v ")).ToList();
        Lines.InsertRange(at < 0 ? Lines.Count : at, vLines);
    }

    /// <summary>Ohne Kontrollpunkte und Optimierungs-Zeilen (für das Rezept und das Zusammensetzen).</summary>
    public PtoProject WithoutControlPoints()
        => new(Lines.Where(l => l.Raw is null && l.Kind is not ('c' or 'v')).Select(l => l.Clone()).ToList());

    /// <summary>
    /// Bilder in anderer Größe (Vorschau-Lesegröße → volle Auflösung): Breite und Höhe ersetzen, die Verschiebung der Bildmitte (d, e,
    /// in Pixeln) mitskalieren, Dateinamen setzen. Der Bildwinkel (v) und die Verzeichnung (a, b, c) hängen nicht von der Größe ab.
    /// </summary>
    public PtoProject WithImages(IReadOnlyList<(string FileName, int Width, int Height)> images)
    {
        var copy = Clone();
        var lines = copy.Images;
        if (lines.Count != images.Count)
        {
            throw new InvalidOperationException("Bildzahl passt nicht zum Projekt.");
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var oldWidth = line.Number("w") ?? images[i].Width;
            var factor = oldWidth > 0 ? images[i].Width / oldWidth : 1;
            foreach (var key in new[] { "d", "e" })
            {
                if (line.Link(key) is null && line.Number(key) is { } shift)
                {
                    line.Set(key, shift * factor);
                }
            }

            line.Set("w", images[i].Width);
            line.Set("h", images[i].Height);
            line.SetText("n", images[i].FileName);
        }

        return copy;
    }
}
