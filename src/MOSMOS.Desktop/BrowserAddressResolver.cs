using System.IO;
using System.Net;
using System.Text.RegularExpressions;

namespace MOSMOS.Desktop;

public enum BrowserTargetKind
{
    Web,
    LocalFile,
    Search,
}

/// <summary>A resolved browser destination: a web address, a local HTML file, or a web search.</summary>
public sealed record BrowserTarget(
    BrowserTargetKind Kind,
    Uri Uri,
    string Address,
    string? LocalFilePath = null);

/// <summary>
/// Turns what the user typed in the built-in browser's address bar into a concrete target.
/// Relative local paths resolve against the active workspace; bare hosts become HTTPS; other text searches.
/// </summary>
public static partial class BrowserAddressResolver
{
    private const string SearchBaseUrl = "https://duckduckgo.com/?q=";

    private static readonly string[] HtmlExtensions = [".html", ".htm", ".xhtml"];

    public static bool IsHtmlFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim().Trim('"', '\'');
        var extension = Path.GetExtension(trimmed);
        return extension.Length > 0
            && HtmlExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    public static bool TryResolve(
        string? input,
        string? workspaceRoot,
        out BrowserTarget target,
        out string error)
    {
        target = null!;
        error = string.Empty;
        var raw = NormalizeInput(input);
        if (raw.Length == 0)
        {
            error = "Enter a web address or a local HTML file path.";
            return false;
        }

        if (raw.Contains('\0'))
        {
            error = "The address contains an invalid character.";
            return false;
        }

        if (raw.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var fileUri) || !fileUri.IsFile)
            {
                error = $"'{raw}' is not a valid file address.";
                return false;
            }

            return TryResolveLocalFile(fileUri.LocalPath, out target, out error);
        }

        if (raw.StartsWith("//", StringComparison.Ordinal))
        {
            return TryResolveWebAddress("https:" + raw, out target, out error);
        }

        if (IsExplicitLocalPath(raw) || IsWindowsDrivePath(raw))
        {
            return TryResolveLocalPath(raw, workspaceRoot, out target, out error);
        }

        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return TryResolveWebAddress(raw, out target, out error);
        }

        if (HasUnsupportedScheme(raw))
        {
            error = $"Only http, https and local file addresses are supported; '{raw}' cannot be opened here.";
            return false;
        }

        // An existing file or folder wins over host heuristics so a file named like "example.com" stays local.
        if (TryResolveExistingLocalCandidate(raw, workspaceRoot, out target, out error))
        {
            return true;
        }

        // A bare file name such as "missing.html" is a local path, not a host name.
        if (!HasPathSeparator(raw) && HasKnownLocalExtension(raw))
        {
            return TryResolveLocalPath(raw, workspaceRoot, out target, out error);
        }

        if (TryResolveLoopback(raw, out target))
        {
            return true;
        }

        if (LooksLikeNumericHost(raw))
        {
            return TryResolveWebAddress("http://" + raw, out target, out error);
        }

        if (LooksLikeDomainAuthority(raw))
        {
            return TryResolveWebAddress("https://" + raw, out target, out error);
        }

        if (HasPathSeparator(raw) || IsHtmlFile(raw) || HasKnownLocalExtension(raw))
        {
            return TryResolveLocalPath(raw, workspaceRoot, out target, out error);
        }

        return TryCreateSearch(raw, out target);
    }

    private static string NormalizeInput(string? input)
    {
        var raw = (input ?? string.Empty).Trim();
        if (raw.Length >= 2
            && ((raw[0] == '"' && raw[^1] == '"') || (raw[0] == '\'' && raw[^1] == '\'')))
        {
            raw = raw[1..^1].Trim();
        }

        return raw;
    }

    private static bool IsExplicitLocalPath(string raw) =>
        raw.StartsWith("./", StringComparison.Ordinal)
        || raw.StartsWith(@".\", StringComparison.Ordinal)
        || raw.StartsWith("../", StringComparison.Ordinal)
        || raw.StartsWith(@"..\", StringComparison.Ordinal)
        || raw.StartsWith(@"\\", StringComparison.Ordinal)
        || raw.StartsWith('/')
        || raw.StartsWith('\\');

    private static bool IsWindowsDrivePath(string raw) =>
        raw.Length >= 2
        && char.IsLetter(raw[0])
        && raw[1] == ':'
        && (raw.Length == 2 || raw[2] is '\\' or '/');

    private static bool HasPathSeparator(string raw) => raw.Contains('/') || raw.Contains('\\');

    private static bool HasKnownLocalExtension(string raw)
    {
        var extension = Path.GetExtension(raw);
        return extension.Length > 1
            && BrowserFileExtensions.Contains(extension[1..], StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryResolveExistingLocalCandidate(
        string raw,
        string? workspaceRoot,
        out BrowserTarget target,
        out string error)
    {
        target = null!;
        error = string.Empty;
        try
        {
            if (Path.IsPathRooted(raw))
            {
                return TryResolveLocalFile(raw, out target, out error);
            }

            if (string.IsNullOrWhiteSpace(workspaceRoot))
            {
                return false;
            }

            var combined = Path.GetFullPath(Path.Combine(workspaceRoot, raw));
            if (!File.Exists(combined) && !Directory.Exists(combined))
            {
                return false;
            }

            return TryResolveLocalFile(combined, out target, out error);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool TryResolveLocalPath(
        string raw,
        string? workspaceRoot,
        out BrowserTarget target,
        out string error)
    {
        target = null!;
        error = string.Empty;

        string fullPath;
        try
        {
            if (Path.IsPathRooted(raw))
            {
                fullPath = Path.GetFullPath(raw);
            }
            else if (!string.IsNullOrWhiteSpace(workspaceRoot))
            {
                fullPath = Path.GetFullPath(Path.Combine(workspaceRoot, raw));
            }
            else
            {
                error = $"'{raw}' is a relative path and no project folder is open; use an absolute path or a URL.";
                return false;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"'{raw}' is not a valid file path.";
            return false;
        }

        return TryResolveLocalFile(fullPath, out target, out error);
    }

    private static bool TryResolveLocalFile(string path, out BrowserTarget target, out string error)
    {
        target = null!;
        error = string.Empty;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"'{path}' is not a valid file path.";
            return false;
        }

        if (Directory.Exists(fullPath))
        {
            var index = FindIndexFile(fullPath);
            if (index is null)
            {
                error = $"'{fullPath}' is a folder; open an HTML file inside it.";
                return false;
            }

            fullPath = index;
        }
        else if (!File.Exists(fullPath))
        {
            error = $"File not found: {fullPath}";
            return false;
        }

        if (!Uri.TryCreate(fullPath, UriKind.Absolute, out var fileUri) || !fileUri.IsFile)
        {
            error = $"'{fullPath}' could not be opened as a local file.";
            return false;
        }

        target = new BrowserTarget(BrowserTargetKind.LocalFile, fileUri, fullPath, fullPath);
        return true;
    }

    private static string? FindIndexFile(string directory)
    {
        foreach (var name in new[] { "index.html", "index.htm", "index.xhtml" })
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool TryResolveWebAddress(string candidate, out BrowserTarget target, out string error)
    {
        target = null!;
        error = string.Empty;

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            error = $"'{candidate}' is not a valid web address.";
            return false;
        }

        target = new BrowserTarget(BrowserTargetKind.Web, uri, uri.AbsoluteUri);
        return true;
    }

    private static bool TryResolveLoopback(string raw, out BrowserTarget target)
    {
        target = null!;
        var authority = StripUserInfo(raw[..FindAuthorityEnd(raw)]);
        var host = StripPort(authority) ?? authority;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "0.0.0.0", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "[::1]", StringComparison.Ordinal))
        {
            return TryResolveWebAddress("http://" + raw, out target, out _);
        }

        return false;
    }

    private static bool LooksLikeNumericHost(string raw)
    {
        var authority = StripUserInfo(raw[..FindAuthorityEnd(raw)]);
        var host = StripPort(authority);
        return host is not null
            && IPAddress.TryParse(host.Trim('[', ']'), out _);
    }

    private static bool LooksLikeDomainAuthority(string raw)
    {
        var authority = StripUserInfo(raw[..FindAuthorityEnd(raw)]);
        if (authority.Length == 0 || authority.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var colon = authority.LastIndexOf(':');
        if (colon >= 0)
        {
            if (authority.IndexOf(':') != colon && !authority.StartsWith('['))
            {
                return false;
            }

            var port = authority[(colon + 1)..];
            if (port.Length == 0 || port.Any(ch => !char.IsDigit(ch)))
            {
                return false;
            }

            authority = authority[..colon];
        }

        if (authority.Length == 0 || !authority.Contains('.'))
        {
            return false;
        }

        var labels = authority.Split('.', StringSplitOptions.None);
        if (labels.Length < 2)
        {
            return false;
        }

        foreach (var label in labels)
        {
            if (label.Length == 0 || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }

            if (label.Any(ch => !(char.IsLetterOrDigit(ch) || ch == '-')))
            {
                return false;
            }
        }

        var tld = labels[^1];
        return tld.All(char.IsLetter) && tld.Length >= 2;
    }

    private static int FindAuthorityEnd(string raw)
    {
        var index = raw.IndexOfAny(['/', '?', '#']);
        return index < 0 ? raw.Length : index;
    }

    private static string StripUserInfo(string authority)
    {
        var at = authority.LastIndexOf('@');
        return at >= 0 ? authority[(at + 1)..] : authority;
    }

    private static string? StripPort(string authority)
    {
        var colon = authority.LastIndexOf(':');
        if (colon < 0)
        {
            return authority;
        }

        if (authority.IndexOf(':') != colon && !authority.StartsWith('['))
        {
            return null;
        }

        var port = authority[(colon + 1)..];
        return port.Length > 0 && port.All(char.IsDigit) ? authority[..colon] : null;
    }

    private static bool HasUnsupportedScheme(string raw)
    {
        var match = SchemePattern().Match(raw);
        if (!match.Success || raw.Any(char.IsWhiteSpace))
        {
            return false;
        }

        // A host with a port ("example.com:8080" or "localhost:3000") is handled by the host rules, not as a scheme.
        var colon = raw.IndexOf(':');
        if (colon >= 0 && IsPortSuffix(raw, colon + 1))
        {
            return false;
        }

        return true;
    }

    private static bool IsPortSuffix(string raw, int start)
    {
        if (start >= raw.Length || !char.IsDigit(raw[start]))
        {
            return false;
        }

        var index = start;
        while (index < raw.Length && char.IsDigit(raw[index]))
        {
            index++;
        }

        return index == raw.Length || raw[index] is '/' or '?' or '#';
    }

    private static bool TryCreateSearch(string query, out BrowserTarget target)
    {
        target = null!;
        if (!Uri.TryCreate(SearchBaseUrl + Uri.EscapeDataString(query), UriKind.Absolute, out var uri))
        {
            return false;
        }

        target = new BrowserTarget(BrowserTargetKind.Search, uri, uri.AbsoluteUri);
        return true;
    }

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.\-]*:", RegexOptions.CultureInvariant)]
    private static partial Regex SchemePattern();

    private const string BrowserFileExtensions =
        "html|htm|xhtml|svg|pdf|txt|md|json|xml|css|js|png|jpg|jpeg|webp|gif|bmp|ico";
}
