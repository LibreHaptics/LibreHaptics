// Copyright (C) 2026 Paweł / WeaVR (LibreHaptics)
// SPDX-License-Identifier: AGPL-3.0-only
// Additional attribution, origin, and trademark terms apply: see NOTICE.

using System.Text;

namespace LibreHaptics.Player.Core.Services.Desktop;

public sealed record SteamLibraryFolderEntry(
    string Path,
    IReadOnlyCollection<int> AppIds);

public sealed record SteamAppManifestInfo(
    int AppId,
    string Name,
    string InstallDir,
    string StateFlags,
    string BuildId,
    long SizeOnDisk);

/// <summary>
/// Pure Valve KeyValues parser for <c>libraryfolders.vdf</c> (legacy and modern schemas)
/// and <c>appmanifest_&lt;appid&gt;.acf</c>, enforcing strict file read size limits.
/// </summary>
public static class ValveVdfParser
{
    public const int MaxAppManifestBytes = 64 * 1024;
    public const int MaxLibraryFoldersBytes = 256 * 1024;

    public static bool TryReadBoundedText(string filePath, int maxBytes, out string text)
    {
        text = string.Empty;
        if (string.IsNullOrWhiteSpace(filePath) || maxBytes <= 0 || !File.Exists(filePath))
            return false;

        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > maxBytes)
                return false;

            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] buffer = new byte[Math.Min(maxBytes + 1, (int)Math.Max(info.Length, 4096))];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0)
                    break;
                total += read;
            }

            if (total > maxBytes)
                return false;

            int offset = (total >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF) ? 3 : 0;
            text = Encoding.UTF8.GetString(buffer, offset, total - offset).TrimStart('\uFEFF');
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<SteamLibraryFolderEntry> ParseLibraryFoldersFromFile(string vdfPath)
    {
        if (!TryReadBoundedText(vdfPath, MaxLibraryFoldersBytes, out string text))
            return Array.Empty<SteamLibraryFolderEntry>();

        return ParseLibraryFolders(text);
    }

    public static IReadOnlyList<SteamLibraryFolderEntry> ParseLibraryFolders(string? vdfText)
    {
        if (string.IsNullOrWhiteSpace(vdfText))
            return Array.Empty<SteamLibraryFolderEntry>();

        if (!TryParseRootObject(vdfText, out var root))
            return Array.Empty<SteamLibraryFolderEntry>();

        if (TryGetChildObjectIgnoreCase(root, "libraryfolders", out var innerRoot))
        {
            root = innerRoot;
        }

        var entries = new List<SteamLibraryFolderEntry>();
        foreach (var kvp in root.Children)
        {
            if (kvp.Value is VdfNode childObj)
            {
                if (!childObj.Values.TryGetValue("path", out string? libPath) || string.IsNullOrWhiteSpace(libPath))
                    continue;

                var appIds = new HashSet<int>();
                if (TryGetChildObjectIgnoreCase(childObj, "apps", out var appsObj))
                {
                    foreach (var appKey in appsObj.Values.Keys)
                    {
                        if (int.TryParse(appKey.Trim(), out int appId) && appId > 0)
                            appIds.Add(appId);
                    }
                }

                entries.Add(new SteamLibraryFolderEntry(libPath.Trim(), appIds));
            }
            else if (kvp.Value is string legacyPath &&
                     int.TryParse(kvp.Key.Trim(), out int slot) &&
                     slot >= 0 &&
                     !string.IsNullOrWhiteSpace(legacyPath))
            {
                entries.Add(new SteamLibraryFolderEntry(legacyPath.Trim(), Array.Empty<int>()));
            }
        }

        return entries;
    }

    public static SteamAppManifestInfo? ParseAppManifestFromFile(string acfPath)
    {
        if (!TryReadBoundedText(acfPath, MaxAppManifestBytes, out string text))
            return null;

        return ParseAppManifest(text);
    }

    public static SteamAppManifestInfo? ParseAppManifest(string? acfText)
    {
        if (string.IsNullOrWhiteSpace(acfText))
            return null;

        if (!TryParseRootObject(acfText, out var root))
            return null;

        if (TryGetChildObjectIgnoreCase(root, "AppState", out var appState))
        {
            root = appState;
        }

        if (!root.Values.TryGetValue("appid", out string? appIdRaw) ||
            !int.TryParse(appIdRaw.Trim(), out int appId) ||
            appId <= 0)
        {
            return null;
        }

        if (!root.Values.TryGetValue("installdir", out string? installDir) ||
            string.IsNullOrWhiteSpace(installDir))
        {
            return null;
        }

        string safeInstallDir = installDir.Trim();
        if (safeInstallDir.Contains("..", StringComparison.Ordinal) ||
            safeInstallDir.Contains('/') ||
            safeInstallDir.Contains('\\') ||
            Path.IsPathRooted(safeInstallDir))
        {
            return null;
        }

        root.Values.TryGetValue("name", out string? name);
        root.Values.TryGetValue("StateFlags", out string? stateFlags);
        root.Values.TryGetValue("buildid", out string? buildId);
        root.Values.TryGetValue("SizeOnDisk", out string? sizeRaw);
        _ = long.TryParse(sizeRaw?.Trim(), out long sizeOnDisk);

        return new SteamAppManifestInfo(
            AppId: appId,
            Name: name?.Trim() ?? string.Empty,
            InstallDir: safeInstallDir,
            StateFlags: stateFlags?.Trim() ?? string.Empty,
            BuildId: buildId?.Trim() ?? string.Empty,
            SizeOnDisk: sizeOnDisk);
    }

    private sealed class VdfNode
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, object> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static bool TryGetChildObjectIgnoreCase(VdfNode parent, string key, out VdfNode child)
    {
        if (parent.Children.TryGetValue(key, out object? raw) && raw is VdfNode node)
        {
            child = node;
            return true;
        }

        child = null!;
        return false;
    }

    private static bool TryParseRootObject(string text, out VdfNode root)
    {
        var tokens = Tokenize(text);
        int index = 0;
        root = ParseObjectBody(tokens, ref index, stopAtClosingBrace: false);
        return root.Values.Count > 0 || root.Children.Count > 0;
    }

    private static VdfNode ParseObjectBody(List<(bool IsBrace, char Brace, string Text)> tokens, ref int index, bool stopAtClosingBrace)
    {
        var node = new VdfNode();
        while (index < tokens.Count)
        {
            var cur = tokens[index];
            if (cur.IsBrace)
            {
                if (cur.Brace == '}')
                {
                    if (stopAtClosingBrace)
                    {
                        index++;
                        return node;
                    }
                    index++;
                    continue;
                }

                // Unexpected '{' without key: skip balanced group
                index++;
                _ = ParseObjectBody(tokens, ref index, stopAtClosingBrace: true);
                continue;
            }

            string key = cur.Text;
            index++;
            if (index >= tokens.Count)
                break;

            var next = tokens[index];
            if (next.IsBrace && next.Brace == '{')
            {
                index++;
                var child = ParseObjectBody(tokens, ref index, stopAtClosingBrace: true);
                node.Children[key] = child;
            }
            else if (next.IsBrace && next.Brace == '}')
            {
                if (stopAtClosingBrace)
                {
                    index++;
                    return node;
                }
                index++;
            }
            else
            {
                string val = next.Text;
                index++;
                node.Values[key] = val;
                node.Children[key] = val;
            }
        }

        return node;
    }

    private static List<(bool IsBrace, char Brace, string Text)> Tokenize(string text)
    {
        var tokens = new List<(bool IsBrace, char Brace, string Text)>();
        var sb = new StringBuilder();
        int i = 0;
        int len = text.Length;

        while (i < len)
        {
            char c = text[i];

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Line comment // ...
            if (c == '/' && i + 1 < len && text[i + 1] == '/')
            {
                i += 2;
                while (i < len && text[i] != '\n' && text[i] != '\r')
                    i++;
                continue;
            }

            if (c is '{' or '}')
            {
                tokens.Add((true, c, string.Empty));
                i++;
                continue;
            }

            if (c == '"')
            {
                i++;
                sb.Clear();
                while (i < len)
                {
                    char ch = text[i];
                    if (ch == '\\' && i + 1 < len)
                    {
                        char esc = text[i + 1];
                        sb.Append(esc switch
                        {
                            'n' => '\n',
                            'r' => '\r',
                            't' => '\t',
                            '\\' => '\\',
                            '"' => '"',
                            _ => esc
                        });
                        i += 2;
                        continue;
                    }

                    if (ch == '"')
                    {
                        i++;
                        break;
                    }

                    sb.Append(ch);
                    i++;
                }

                tokens.Add((false, '\0', sb.ToString()));
                continue;
            }

            // Unquoted token
            sb.Clear();
            while (i < len)
            {
                char ch = text[i];
                if (char.IsWhiteSpace(ch) || ch is '{' or '}' or '"')
                    break;
                if (ch == '/' && i + 1 < len && text[i + 1] == '/')
                    break;

                sb.Append(ch);
                i++;
            }

            tokens.Add((false, '\0', sb.ToString()));
        }

        return tokens;
    }
}
