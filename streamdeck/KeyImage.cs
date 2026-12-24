using System.Globalization;
using System.Text;

namespace SplitDeskDeck;

/// <summary>Zeichnet das Tastenbild: kleiner Ultrawide-Monitor mit der Fensteranordnung der Szene.</summary>
internal static class KeyImage
{
    private static string N(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    /// <param name="areas">Fenster als Anteile (X, Y, Breite, Höhe), oberstes zuerst; null = Szene unbekannt</param>
    /// <param name="percent">Fortschritt 0–100, -1 = keiner</param>
    public static string Svg(IReadOnlyList<double[]>? areas, bool active, int percent)
    {
        const double x = 10, y = 34, w = 124, h = 48; // Monitorfläche
        var fill = active ? new[] { "#4CC2FF", "#2B8FD0", "#1E6A9E" } : new[] { "#9A9AA2", "#74747C", "#585860" };
        var sb = new StringBuilder("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"144\" height=\"144\" viewBox=\"0 0 144 144\">");
        sb.Append($"<rect width=\"144\" height=\"144\" fill=\"{(active ? "#10283A" : "#1C1C20")}\"/>");
        sb.Append($"<rect x=\"{N(x - 4)}\" y=\"{N(y - 4)}\" width=\"{N(w + 8)}\" height=\"{N(h + 8)}\" rx=\"6\" fill=\"#0B0B0D\" stroke=\"{(active ? "#4CC2FF" : "#8A8A92")}\" stroke-width=\"3\"/>");
        if (areas == null)
        {
            sb.Append($"<path d=\"M{N(72 - 10)} {N(y + 14)} l20 20 m0 -20 l-20 20\" stroke=\"#E0A030\" stroke-width=\"5\" stroke-linecap=\"round\"/>");
        }
        else
        {
            for (int i = areas.Count - 1; i >= 0; i--)
            {
                var a = areas[i];
                if (a.Length != 4) continue;
                double l = Math.Clamp(a[0], 0, 1), t = Math.Clamp(a[1], 0, 1), r = Math.Clamp(a[0] + a[2], 0, 1), b = Math.Clamp(a[1] + a[3], 0, 1);
                double bw = (r - l) * w - 3, bh = (b - t) * h - 3;
                if (bw < 3 || bh < 3) continue;
                sb.Append($"<rect x=\"{N(x + l * w + 1.5)}\" y=\"{N(y + t * h + 1.5)}\" width=\"{N(bw)}\" height=\"{N(bh)}\" rx=\"2\" fill=\"{fill[i % 3]}\" stroke=\"#0B0B0D\" stroke-width=\"1.5\"/>");
            }
        }
        if (percent >= 0)
        {
            sb.Append("<rect x=\"10\" y=\"8\" width=\"124\" height=\"9\" rx=\"4.5\" fill=\"#44444C\"/>");
            sb.Append($"<rect x=\"10\" y=\"8\" width=\"{N(Math.Max(9, 124 * Math.Min(percent, 100) / 100.0))}\" height=\"9\" rx=\"4.5\" fill=\"#4CC2FF\"/>");
        }
        return sb.Append("</svg>").ToString();
    }

    public static string DataUri(string svg) => "data:image/svg+xml;base64," + Convert.ToBase64String(Encoding.UTF8.GetBytes(svg));

    /// <summary>Langen Namen auf höchstens zwei Zeilen verteilen.</summary>
    public static string Title(string name)
    {
        name = name.Trim();
        if (name.Length <= 9) return name;
        int cut = name.LastIndexOf(' ', Math.Min(10, name.Length - 1));
        if (cut <= 0) return name.Length <= 11 ? name : name[..10] + "…";
        var second = name[(cut + 1)..];
        return name[..cut] + "\n" + (second.Length <= 10 ? second : second[..9] + "…");
    }
}
