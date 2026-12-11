using System.Buffers;
using System.Net;
using System.Net.Sockets;

namespace OTPSoftware.Core.Helpers;

/// <summary>
/// Span-based UNC parsing and path/token validation helpers to prevent NTLM leaks,
/// directory traversal, and wildcard injection across SMB/local file operations.
/// </summary>
public static class SecurityPathValidator
{
    private static readonly SearchValues<char> ForbiddenTokenChars = SearchValues.Create(
        [.. Path.GetInvalidFileNameChars(), '*', '?', '/', '\\', ':', '<', '>', '|', '"']);

    private static readonly SearchValues<char> UnsafePathChars = SearchValues.Create("\"\0\r\n");

    private static readonly SearchValues<char> ForbiddenPathSegmentChars = SearchValues.Create(":*?<>|");

    private static readonly SearchValues<char> ForbiddenUncHostChars = SearchValues.Create("[]%/\\@*?<>|");

    private static bool IsDirectorySeparator(char ch) => ch is '\\' or '/';

    /// <summary>
    /// Extracts the server host or IP from standard UNC paths (<c>\\server\share</c>, <c>//server/share</c>,
    /// or mixed slashes). Returns <see cref="string.Empty"/> for local, device (<c>\\?\C:\</c>, <c>\\.\</c>, <c>\??\</c>),
    /// triple-slash (<c>\\\host\share</c>), or whitespace-padded host paths.
    /// </summary>
    public static string ExtractUncServerName(string? uncPath)
    {
        if (string.IsNullOrWhiteSpace(uncPath) || HasUnsafePathChars(uncPath))
            return string.Empty;

        return TryExtractUncHostAndAfterHost(uncPath.AsSpan().TrimStart(), out ReadOnlySpan<char> host, out _)
            ? host.ToString()
            : string.Empty;
    }

    /// <summary>
    /// Extracts the validated first UNC share segment following a valid host (e.g. <c>e</c> from
    /// <c>\\host\e\LOG</c>), or <see cref="string.Empty"/> when missing or invalid.
    /// </summary>
    internal static string ExtractUncShareName(string? uncPath)
    {
        if (string.IsNullOrWhiteSpace(uncPath) || HasUnsafePathChars(uncPath))
            return string.Empty;

        return TryExtractUncShare(uncPath.AsSpan().TrimStart(), out ReadOnlySpan<char> share)
            ? share.ToString()
            : string.Empty;
    }

    /// <summary>
    /// Returns <see langword="true"/> for any path beginning with two directory separators (<c>\\</c>, <c>//</c>, etc.)
    /// unless it is explicitly a local DOS drive device path (<c>\\?\C:\</c> or <c>\\.\C:\</c>).
    /// Used to ensure malformed UNC prefixes never fall through to <c>Directory.Exists</c>/<c>File.Exists</c> and trigger SMB/NTLM auth.
    /// </summary>
    public static bool IsUncLikePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        ReadOnlySpan<char> span = path.AsSpan().TrimStart();
        if (span.Length < 2 || !IsDirectorySeparator(span[0]) || !IsDirectorySeparator(span[1]))
            return false;

        if (span.Length >= 6 &&
            span[2] is '?' or '.' &&
            IsDirectorySeparator(span[3]) &&
            char.IsAsciiLetter(span[4]) &&
            span[5] == ':')
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates single-segment identifiers used in file names or directory search patterns
    /// (e.g., panel serials, camera codes, shift keys) against traversal, separators, and wildcards.
    /// </summary>
    public static bool IsSafeIdentifierToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || HasUnsafePathChars(token))
            return false;

        ReadOnlySpan<char> raw = token.AsSpan();
        if (raw[^1] == '.' || char.IsWhiteSpace(raw[^1]))
            return false;

        ReadOnlySpan<char> span = raw.TrimStart();
        if (span.IsEmpty)
            return false;

        if (span.Equals(".", StringComparison.Ordinal) ||
            span.Contains("..", StringComparison.Ordinal) ||
            span.ContainsAny(ForbiddenTokenChars) ||
            IsReservedWindowsDeviceName(span))
        {
            return false;
        }

        foreach (char ch in span)
        {
            if (char.IsControl(ch))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="segment"/> resolves to a reserved Windows DOS device name
    /// (<c>CON</c>, <c>PRN</c>, <c>AUX</c>, <c>NUL</c>, <c>COM1..COM9</c>, <c>LPT1..LPT9</c>), including with extensions, NTFS alternate data streams, or trailing dots/spaces.
    /// </summary>
    internal static bool IsReservedWindowsDeviceName(ReadOnlySpan<char> segment)
    {
        ReadOnlySpan<char> trimmed = segment.TrimEnd(". ");
        if (trimmed.IsEmpty)
            return false;

        int sepIdx = trimmed.IndexOfAny(['.', ':']);
        ReadOnlySpan<char> baseName = (sepIdx >= 0 ? trimmed[..sepIdx] : trimmed).TrimEnd(' ');

        if (baseName.Length == 3)
        {
            return baseName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                   baseName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                   baseName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                   baseName.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        }

        if (baseName.Length == 4)
        {
            char last = baseName[3];
            if (last is < '1' or > '9')
                return false;

            ReadOnlySpan<char> prefix = baseName[..3];
            return prefix.Equals("COM", StringComparison.OrdinalIgnoreCase) ||
                   prefix.Equals("LPT", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>
    /// Ensures a composed candidate path remains strictly inside <paramref name="rootDir"/> after full canonicalization.
    /// </summary>
    public static bool IsPathWithinRoot(string rootDir, string candidatePath)
    {
        if (!TryNormalizeContainmentPaths(rootDir, candidatePath, out string fullRoot, out string fullCandidate))
            return false;

        if (fullCandidate.Length <= fullRoot.Length)
            return false;

        return fullCandidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) &&
               IsDirectorySeparator(fullCandidate[fullRoot.Length]);
    }

    /// <summary>
    /// Validates that <paramref name="path"/> is a safe local path or a trusted factory UNC endpoint
    /// (loopback, RFC1918 private IPv4, or explicitly present in <paramref name="allowedRoots"/>)
    /// without control characters, relative traversal segments, or Windows device namespace prefixes.
    /// </summary>
    public static bool IsTrustedFactoryPath(string? path, IEnumerable<string>? allowedRoots = null)
    {
        if (string.IsNullOrWhiteSpace(path) || HasUnsafePathChars(path))
            return false;

        string trimmed = path.Trim();
        if (IsDeviceNamespacePrefix(trimmed) ||
            ContainsRelativeTraversalSegment(trimmed))
        {
            return false;
        }

        bool isUnc = IsUncLikePath(trimmed);
        if (HasUnsafePathSegment(trimmed, isUnc))
            return false;

        if (!isUnc)
            return Path.IsPathFullyQualified(trimmed);

        string host = ExtractUncServerName(trimmed);
        string share = ExtractUncShareName(trimmed);
        if (string.IsNullOrWhiteSpace(host) ||
            string.IsNullOrWhiteSpace(share) ||
            !IsValidUncHostSyntax(host))
        {
            return false;
        }

        if (IsLoopbackOrPrivateLanHost(host))
            return true;

        if (allowedRoots is not null)
        {
            foreach (string root in allowedRoots)
            {
                if (string.IsNullOrWhiteSpace(root) || HasUnsafePathChars(root))
                    continue;

                string trimmedRoot = root.Trim();
                if (IsDeviceNamespacePrefix(trimmedRoot) ||
                    ContainsRelativeTraversalSegment(trimmedRoot) ||
                    !IsUncLikePath(trimmedRoot) ||
                    HasUnsafePathSegment(trimmedRoot, isUnc: true))
                {
                    continue;
                }

                string allowedHost = ExtractUncServerName(trimmedRoot);
                string allowedShare = ExtractUncShareName(trimmedRoot);
                if (!string.IsNullOrWhiteSpace(allowedHost) &&
                    !string.IsNullOrWhiteSpace(allowedShare) &&
                    IsValidUncHostSyntax(allowedHost) &&
                    string.Equals(host, allowedHost, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(share, allowedShare, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="path"/> contains any relative parent-directory (<c>..</c>) segment.
    /// </summary>
    public static bool ContainsRelativeTraversalSegment(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        ReadOnlySpan<char> span = path.AsSpan();
        while (!span.IsEmpty)
        {
            int sep = span.IndexOfAny('\\', '/');
            ReadOnlySpan<char> segment = sep >= 0 ? span[..sep] : span;
            if (segment.Trim().Equals("..", StringComparison.Ordinal))
                return true;

            if (sep < 0)
                break;

            span = span[(sep + 1)..];
        }

        return false;
    }

    /// <summary>
    /// Validates that a log file or directory path has no relative traversal segments (<c>..</c>)
    /// and resolves to a safe local drive or trusted factory UNC endpoint.
    /// </summary>
    public static bool IsTrustedLogPath(string? path, IEnumerable<string>? allowedRoots = null) =>
        !string.IsNullOrWhiteSpace(path) &&
        !ContainsRelativeTraversalSegment(path) &&
        IsTrustedFactoryPath(path, allowedRoots);

    /// <summary>
    /// Validates that <paramref name="candidatePath"/> resolves strictly within or equal to <paramref name="root"/>.
    /// </summary>
    public static bool IsPathWithinOrEqualRoot(string? root, string? candidatePath)
    {
        if (!TryNormalizeContainmentPaths(root, candidatePath, out string fullRoot, out string fullCandidate))
            return false;

        if (string.Equals(fullCandidate, fullRoot, StringComparison.OrdinalIgnoreCase))
            return true;

        string rootWithSep = fullRoot + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool HasUnsafePathChars(ReadOnlySpan<char> span)
    {
        if (span.IndexOfAny(UnsafePathChars) >= 0)
            return true;

        foreach (char ch in span)
        {
            if (char.IsControl(ch))
                return true;
        }

        return false;
    }

    internal static bool IsDeviceNamespacePrefix(ReadOnlySpan<char> s)
    {
        if (s.Length >= 4 &&
            IsDirectorySeparator(s[0]) &&
            IsDirectorySeparator(s[1]) &&
            s[2] is '.' or '?' &&
            IsDirectorySeparator(s[3]))
        {
            return true;
        }

        return s.Length >= 4 &&
               IsDirectorySeparator(s[0]) &&
               s[1] == '?' &&
               s[2] == '?' &&
               IsDirectorySeparator(s[3]);
    }

    internal static bool HasUncShareSegment(ReadOnlySpan<char> trimmedUnc) =>
        TryExtractUncShare(trimmedUnc, out _);

    internal static bool IsValidUncHostSyntax(ReadOnlySpan<char> host)
    {
        if (host.IsEmpty || host.ContainsAny(ForbiddenUncHostChars))
            return false;

        foreach (char ch in host)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch))
                return false;
        }

        string hostStr = host.ToString();
        if (IPAddress.TryParse(hostStr, out var ip))
        {
            return ip.AddressFamily switch
            {
                AddressFamily.InterNetwork => string.Equals(hostStr, ip.ToString(), StringComparison.Ordinal),
                AddressFamily.InterNetworkV6 => string.Equals(hostStr, "::1", StringComparison.Ordinal),
                _ => false
            };
        }

        return !host.Contains(':') &&
               !host.Equals(".", StringComparison.Ordinal) &&
               !host.Equals("..", StringComparison.Ordinal);
    }

    private static bool TryExtractUncHostAndAfterHost(
        ReadOnlySpan<char> span,
        out ReadOnlySpan<char> host,
        out ReadOnlySpan<char> afterHost)
    {
        host = ReadOnlySpan<char>.Empty;
        afterHost = ReadOnlySpan<char>.Empty;

        if (span.Length < 3 ||
            !IsDirectorySeparator(span[0]) ||
            !IsDirectorySeparator(span[1]) ||
            IsDeviceNamespacePrefix(span) ||
            IsDirectorySeparator(span[2]))
        {
            return false;
        }

        ReadOnlySpan<char> afterLeading = span[2..];
        int sepIdx = afterLeading.IndexOfAny('\\', '/');
        ReadOnlySpan<char> candidateHost = sepIdx >= 0 ? afterLeading[..sepIdx] : afterLeading;
        if (!IsValidUncHostSyntax(candidateHost))
            return false;

        host = candidateHost;
        afterHost = sepIdx >= 0 ? afterLeading[(sepIdx + 1)..] : ReadOnlySpan<char>.Empty;
        return true;
    }

    private static bool TryExtractUncShare(ReadOnlySpan<char> span, out ReadOnlySpan<char> share)
    {
        share = ReadOnlySpan<char>.Empty;
        if (HasUnsafePathChars(span) ||
            !TryExtractUncHostAndAfterHost(span, out _, out ReadOnlySpan<char> afterHost) ||
            afterHost.IsEmpty)
        {
            return false;
        }

        int shareSepIdx = afterHost.IndexOfAny('\\', '/');
        ReadOnlySpan<char> candidate = shareSepIdx >= 0 ? afterHost[..shareSepIdx] : afterHost;
        if (candidate.IsEmpty ||
            candidate.Length != candidate.Trim().Length ||
            candidate[^1] == '.' ||
            candidate.Equals(".", StringComparison.Ordinal) ||
            candidate.Equals("..", StringComparison.Ordinal) ||
            candidate.ContainsAny(ForbiddenTokenChars) ||
            IsReservedWindowsDeviceName(candidate))
        {
            return false;
        }

        share = candidate;
        return true;
    }

    private static bool HasUnsafePathSegment(ReadOnlySpan<char> trimmedPath, bool isUnc)
    {
        ReadOnlySpan<char> remaining = trimmedPath;
        if (isUnc)
        {
            if (remaining.Length < 3)
                return false;

            remaining = remaining[2..];
            int hostSep = remaining.IndexOfAny('\\', '/');
            if (hostSep < 0)
                return false;

            remaining = remaining[(hostSep + 1)..];
        }
        else if (remaining.Length >= 2 && char.IsAsciiLetter(remaining[0]) && remaining[1] == ':')
        {
            remaining = remaining[2..];
        }

        while (!remaining.IsEmpty)
        {
            int sep = remaining.IndexOfAny('\\', '/');
            ReadOnlySpan<char> segment = sep >= 0 ? remaining[..sep] : remaining;
            if (!segment.IsEmpty &&
                (segment.ContainsAny(ForbiddenPathSegmentChars) || IsReservedWindowsDeviceName(segment)))
            {
                return true;
            }

            if (sep < 0)
                break;

            remaining = remaining[(sep + 1)..];
        }

        return false;
    }

    private static bool TryNormalizeContainmentPaths(
        string? root,
        string? candidatePath,
        out string fullRoot,
        out string fullCandidate)
    {
        fullRoot = string.Empty;
        fullCandidate = string.Empty;

        if (string.IsNullOrWhiteSpace(root) ||
            string.IsNullOrWhiteSpace(candidatePath) ||
            HasUnsafePathChars(root) ||
            HasUnsafePathChars(candidatePath))
        {
            return false;
        }

        string trimmedRoot = root.Trim();
        string trimmedCandidate = candidatePath.Trim();

        if (IsDeviceNamespacePrefix(trimmedRoot) ||
            IsDeviceNamespacePrefix(trimmedCandidate) ||
            ContainsRelativeTraversalSegment(trimmedRoot) ||
            ContainsRelativeTraversalSegment(trimmedCandidate) ||
            !Path.IsPathFullyQualified(trimmedRoot) ||
            !Path.IsPathFullyQualified(trimmedCandidate))
        {
            return false;
        }

        if (IsUncLikePath(trimmedRoot) &&
            (!HasUncShareSegment(trimmedRoot) || !IsValidUncHostSyntax(ExtractUncServerName(trimmedRoot))))
        {
            return false;
        }

        if (IsUncLikePath(trimmedCandidate) &&
            (!HasUncShareSegment(trimmedCandidate) || !IsValidUncHostSyntax(ExtractUncServerName(trimmedCandidate))))
        {
            return false;
        }

        if (HasUnsafePathSegment(trimmedRoot, IsUncLikePath(trimmedRoot)) ||
            HasUnsafePathSegment(trimmedCandidate, IsUncLikePath(trimmedCandidate)))
        {
            return false;
        }

        try
        {
            fullRoot = Path.GetFullPath(trimmedRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            fullCandidate = Path.GetFullPath(trimmedCandidate)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            fullRoot = string.Empty;
            fullCandidate = string.Empty;
            return false;
        }
    }

    private static bool IsLoopbackOrPrivateLanHost(string host)
    {
        if (!IsValidUncHostSyntax(host))
            return false;

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!IPAddress.TryParse(host, out var ip))
            return false;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            if (IPAddress.IsLoopback(ip))
                return true;

            byte[] b = ip.GetAddressBytes();
            return b[0] == 10 ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168);
        }

        return ip.AddressFamily == AddressFamily.InterNetworkV6 &&
               string.Equals(host, "::1", StringComparison.Ordinal);
    }
}
