using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LibreHaptics.Player.Quest.Services;

/// <summary>
/// Czysty komparator wersji SemVer 2.0 / numerycznych (bez zależności Androida, w pełni testowalny na <c>net8.0</c>).
/// Poprawnie obsługuje prefiks <c>v</c>, dowolną liczbę segmentów numerycznych (<c>1.7</c>, <c>1.10.0</c>, <c>1.7.4.1</c>),
/// metadane kompilacji <c>+1.21.4</c> (ignorowane w porządku zgodnie z SemVer 2.0) oraz etykiety pre-release (<c>-beta.1</c>).
/// </summary>
public static partial class GameVersionComparer
{
    private sealed record ParsedVersion(int[] CoreParts, string[] PreReleaseParts);

    [GeneratedRegex(@"(?<![0-9A-Za-z])v?([0-9]+(?:\.[0-9]+){1,3}(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex GenericVersionRegex();

    /// <summary>
    /// Normalizuje wyświetlanie numeru wersji do postaci <c>vX.Y.Z</c> bez podwajania prefiksu <c>v</c>.
    /// </summary>
    public static string FormatDisplayVersion(string? version)
    {
        string trimmed = version?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;
        return trimmed.StartsWith('v') || trimmed.StartsWith('V')
            ? "v" + trimmed[1..]
            : "v" + trimmed;
    }

    /// <summary>
    /// Zwraca czystą wersję bez wiodącego prefiksu <c>v</c>/<c>V</c>.
    /// </summary>
    public static string NormalizeRaw(string? version)
    {
        string trimmed = version?.Trim() ?? string.Empty;
        if (trimmed.Length > 1 && (trimmed[0] == 'v' || trimmed[0] == 'V') && char.IsDigit(trimmed[1]))
            return trimmed[1..];
        return trimmed;
    }

    /// <summary>
    /// Porównuje dwie wersje semantyczne: &gt;0 gdy <paramref name="left"/> jest nowsza, &lt;0 gdy starsza, 0 gdy równoważne.
    /// </summary>
    public static int Compare(string? left, string? right)
    {
        string a = NormalizeRaw(left);
        string b = NormalizeRaw(right);

        if (string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b)) return 0;
        if (string.IsNullOrEmpty(a)) return -1;
        if (string.IsNullOrEmpty(b)) return 1;

        if (!TryParse(a, out var pa) || !TryParse(b, out var pb))
        {
            return StringComparer.OrdinalIgnoreCase.Compare(a, b);
        }

        int maxCore = Math.Max(pa.CoreParts.Length, pb.CoreParts.Length);
        for (int i = 0; i < maxCore; i++)
        {
            int va = i < pa.CoreParts.Length ? pa.CoreParts[i] : 0;
            int vb = i < pb.CoreParts.Length ? pb.CoreParts[i] : 0;
            if (va != vb) return va.CompareTo(vb);
        }

        // Zgodnie z SemVer 2.0: brak pre-release (wersja stabilna) > dowolna wersja pre-release
        bool aPre = pa.PreReleaseParts.Length > 0;
        bool bPre = pb.PreReleaseParts.Length > 0;
        if (!aPre && !bPre) return 0;
        if (!aPre && bPre) return 1;
        if (aPre && !bPre) return -1;

        int minPre = Math.Min(pa.PreReleaseParts.Length, pb.PreReleaseParts.Length);
        for (int i = 0; i < minPre; i++)
        {
            string sa = pa.PreReleaseParts[i];
            string sb = pb.PreReleaseParts[i];
            bool na = int.TryParse(sa, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ia);
            bool nb = int.TryParse(sb, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ib);

            if (na && nb)
            {
                if (ia != ib) return ia.CompareTo(ib);
            }
            else if (na != nb)
            {
                // SemVer 2.0: identyfikatory numeryczne mają niższy priorytet niż alfanumeryczne
                return na ? -1 : 1;
            }
            else
            {
                int cmp = StringComparer.OrdinalIgnoreCase.Compare(sa, sb);
                if (cmp != 0) return cmp;
            }
        }

        return pa.PreReleaseParts.Length.CompareTo(pb.PreReleaseParts.Length);
    }

    /// <summary>
    /// Zwraca <c>true</c> WYŁĄCZNIE wtedy, gdy obie wersje są niepuste oraz <paramref name="remoteVersion"/> jest ostro nowsza od <paramref name="installedVersion"/>.
    /// </summary>
    public static bool IsRemoteNewer(string? remoteVersion, string? installedVersion)
    {
        if (string.IsNullOrWhiteSpace(remoteVersion) || string.IsNullOrWhiteSpace(installedVersion))
            return false;

        return Compare(remoteVersion, installedVersion) > 0;
    }

    /// <summary>
    /// Próbuje wyciągnąć numer wersji z nazwy pliku moda (najpierw wg opcjonalnego <paramref name="versionRegex"/>,
    /// potem po usunięciu <paramref name="prefix"/>, a na końcu generycznym wzorcem SemVer).
    /// </summary>
    public static string? TryExtractVersionFromFileName(string? fileName, string? prefix = null, string? versionRegex = null)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        string nameOnly = Path.GetFileName(fileName);

        if (!string.IsNullOrWhiteSpace(versionRegex))
        {
            try
            {
                var match = Regex.Match(nameOnly, versionRegex, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200));
                if (match.Success)
                {
                    string captured = match.Groups.Count > 1 && !string.IsNullOrWhiteSpace(match.Groups[1].Value)
                        ? match.Groups[1].Value
                        : match.Value;
                    return NormalizeRaw(captured);
                }
            }
            catch
            {
                // Nieprawidłowy regex w zewnętrznym JSON nie może zatrzymać skanowania
            }
        }

        string candidate = Path.GetFileNameWithoutExtension(nameOnly);
        if (!string.IsNullOrWhiteSpace(prefix) &&
            candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            candidate = candidate[prefix.Length..].TrimStart('-', '_', ' ');
            // Odetnij ewentualne build metadata (+1.21.4) dla czystego wyświetlenia lub parsuj całość
            int plusIdx = candidate.IndexOf('+');
            string corePart = plusIdx > 0 ? candidate[..plusIdx] : candidate;
            if (TryParse(NormalizeRaw(corePart), out _))
            {
                return NormalizeRaw(candidate);
            }
        }

        var generic = GenericVersionRegex().Match(candidate);
        if (generic.Success)
        {
            return NormalizeRaw(generic.Groups[1].Value);
        }

        return null;
    }

    /// <summary>
    /// Odczytuje numer wersji z zawartości pliku znacznika tekstowego (np. <c>.lh_mod_foo.version</c>) lub pliku JSON (np. <c>mod.json</c> z <paramref name="jsonProperty"/>).
    /// </summary>
    public static string? TryExtractVersionFromContent(string? content, string? jsonProperty = null)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        string trimmed = content.Trim();

        if (!string.IsNullOrWhiteSpace(jsonProperty) || trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    string propName = string.IsNullOrWhiteSpace(jsonProperty) ? "version" : jsonProperty.Trim();
                    JsonElement current = doc.RootElement;
                    bool found = true;

                    foreach (string segment in propName.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (current.ValueKind == JsonValueKind.Object &&
                            TryGetPropertyCaseInsensitive(current, segment, out var next))
                        {
                            current = next;
                        }
                        else
                        {
                            found = false;
                            break;
                        }
                    }

                    if (found)
                    {
                        if (current.ValueKind == JsonValueKind.String)
                        {
                            string? raw = current.GetString();
                            if (!string.IsNullOrWhiteSpace(raw))
                                return NormalizeRaw(raw);
                        }
                        else if (current.ValueKind == JsonValueKind.Number)
                        {
                            return NormalizeRaw(current.GetRawText());
                        }
                    }

                    // Poprawny obiekt JSON bez szukanego pola nie może spaść do zwrócenia "{" jako numeru wersji.
                    return null;
                }
            }
            catch
            {
                if (!string.IsNullOrWhiteSpace(jsonProperty))
                    return null;
            }
        }

        string firstLine = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(firstLine)) return null;
        return NormalizeRaw(firstLine);
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool TryParse(string raw, out ParsedVersion parsed)
    {
        parsed = null!;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        // Odetnij build metadata (+...)
        int plusIdx = raw.IndexOf('+');
        string withoutBuild = plusIdx >= 0 ? raw[..plusIdx] : raw;

        // Rozdziel opcjonalny pre-release (-...)
        int dashIdx = withoutBuild.IndexOf('-');
        string coreStr = dashIdx >= 0 ? withoutBuild[..dashIdx] : withoutBuild;
        string preStr = dashIdx >= 0 ? withoutBuild[(dashIdx + 1)..] : string.Empty;

        string[] coreTokens = coreStr.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (coreTokens.Length == 0) return false;

        var coreNums = new int[coreTokens.Length];
        for (int i = 0; i < coreTokens.Length; i++)
        {
            if (!int.TryParse(coreTokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int num) || num < 0)
                return false;
            coreNums[i] = num;
        }

        string[] preParts = string.IsNullOrWhiteSpace(preStr)
            ? Array.Empty<string>()
            : preStr.Split('.', StringSplitOptions.RemoveEmptyEntries);

        parsed = new ParsedVersion(coreNums, preParts);
        return true;
    }
}
