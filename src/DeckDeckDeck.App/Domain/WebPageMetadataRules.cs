// 역할: 웹페이지 URL 검증, HTML 메타 태그(제목·대표 이미지·크리에이터 프로필) 추출 및 봇 차단 페이지 판별 규칙을 정의합니다.
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace DeckDeckDeck.App.Domain;

public sealed record WebPageParsedMetadata(
    string? Title,
    string? ImageUrl,
    bool IsGenericFallbackImage);

public static partial class WebPageMetadataRules
{
    private static readonly string[] TitleSuffixes =
    [
        " - YouTube",
        " | Patreon",
        " - Patreon",
        " / X",
        " / Twitter",
        " - Twitch",
        " | pixivFANBOX",
        " - pixiv",
        " | Ko-fi",
        " | Substack"
    ];

    private static readonly string[] BotChallengeMarkers =
    [
        "Just a moment...",
        "Attention Required! | Cloudflare",
        "cf-browser-verification",
        "challenge-platform",
        "_cf_chl_opt"
    ];

    public static bool IsPublicWebUri(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        var host = uri.Host;
        if (string.IsNullOrWhiteSpace(host)
            || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!IPAddress.TryParse(host, out var address))
        {
            return true;
        }

        return !IsPrivateOrLoopbackIp(address);
    }

    public static bool IsCreatorProfilePage(Uri? uri)
    {
        if (uri is null || !uri.IsAbsoluteUri)
        {
            return false;
        }

        var host = NormalizeHost(uri.Host);
        var path = uri.AbsolutePath.Trim('/');

        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return host switch
        {
            "patreon.com" => !IsPatreonSystemPath(path),
            "youtube.com" or "m.youtube.com" => path.StartsWith("@", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("channel/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("c/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("user/", StringComparison.OrdinalIgnoreCase),
            "twitch.tv" or "x.com" or "twitter.com" or "ko-fi.com" or "buymeacoffee.com" =>
                !path.Contains('/', StringComparison.Ordinal) || path.StartsWith("@", StringComparison.Ordinal),
            "fantia.jp" => path.StartsWith("fanclubs/", StringComparison.OrdinalIgnoreCase),
            "pixiv.net" => path.StartsWith("users/", StringComparison.OrdinalIgnoreCase),
            _ when host.EndsWith(".fanbox.cc", StringComparison.OrdinalIgnoreCase) && host != "fanbox.cc" => true,
            _ when host.EndsWith(".substack.com", StringComparison.OrdinalIgnoreCase) && host != "substack.com" => true,
            "substack.com" => path.StartsWith("@", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    public static bool IsBotChallengeHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return false;
        }

        return BotChallengeMarkers.Any(marker => html.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    public static WebPageParsedMetadata TryExtractMetadata(Uri pageUri, string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return new WebPageParsedMetadata(null, null, false);
        }

        var sanitizedHtml = StripNonMetadataBlocks(html);
        var metaTags = ParseAttributes(MetaTagRegex().Matches(sanitizedHtml));
        var linkTags = ParseAttributes(LinkTagRegex().Matches(sanitizedHtml));

        var rawTitle = FindMetaContent(metaTags, "og:title")
            ?? FindMetaContent(metaTags, "twitter:title")
            ?? ExtractTitleElement(sanitizedHtml);
        var title = CleanTitle(rawTitle);

        var rawImage = FindMetaContent(metaTags, "og:image:secure_url")
            ?? FindMetaContent(metaTags, "og:image")
            ?? FindMetaContent(metaTags, "twitter:image")
            ?? FindMetaContent(metaTags, "twitter:image:src")
            ?? FindLinkHref(linkTags, "apple-touch-icon")
            ?? FindLinkHref(linkTags, "icon")
            ?? FindLinkHref(linkTags, "shortcut icon");

        var resolvedImageUrl = ResolveAbsoluteHttpUrl(pageUri, rawImage);
        var isGenericFallback = IsGenericPlatformFallbackImage(pageUri, resolvedImageUrl);

        return new WebPageParsedMetadata(title, resolvedImageUrl, isGenericFallback);
    }

    public static string BuildGoogleFaviconUrl(Uri pageUri) =>
        $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(pageUri.Host)}&sz=128";

    private static bool IsPrivateOrLoopbackIp(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] == 10
                || bytes[0] == 127
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 169 && bytes[1] == 254)
                || bytes[0] == 0;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            {
                return true;
            }

            var firstByte = address.GetAddressBytes()[0];
            return (firstByte & 0xFE) == 0xFC;
        }

        return false;
    }

    private static string NormalizeHost(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? host[4..].ToLowerInvariant()
            : host.ToLowerInvariant();

    private static bool IsPatreonSystemPath(string trimmedPath)
    {
        var firstSegment = trimmedPath.Split('/', 2, StringSplitOptions.RemoveEmptyEntries)[0];
        return firstSegment.ToLowerInvariant() is
            "home" or "login" or "signup" or "explore" or "search" or "notifications"
            or "messages" or "settings" or "policy" or "privacy" or "terms" or "pricing" or "about";
    }

    private static List<Dictionary<string, string>> ParseAttributes(MatchCollection matches)
    {
        var list = new List<Dictionary<string, string>>(matches.Count);
        foreach (Match match in matches)
        {
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match attr in AttributeRegex().Matches(match.Value))
            {
                var name = attr.Groups["name"].Value;
                var value = attr.Groups["dq"].Success
                    ? attr.Groups["dq"].Value
                    : attr.Groups["sq"].Success
                        ? attr.Groups["sq"].Value
                        : attr.Groups["uq"].Value;
                attrs[name] = WebUtility.HtmlDecode(value).Trim();
            }

            if (attrs.Count > 0)
            {
                list.Add(attrs);
            }
        }

        return list;
    }

    private static string? FindMetaContent(List<Dictionary<string, string>> metaTags, string key)
    {
        foreach (var attrs in metaTags)
        {
            if (!attrs.TryGetValue("content", out var content) || string.IsNullOrWhiteSpace(content))
            {
                continue;
            }

            if ((attrs.TryGetValue("property", out var prop) && prop.Equals(key, StringComparison.OrdinalIgnoreCase))
                || (attrs.TryGetValue("name", out var name) && name.Equals(key, StringComparison.OrdinalIgnoreCase)))
            {
                return content;
            }
        }

        return null;
    }

    private static string? FindLinkHref(List<Dictionary<string, string>> linkTags, string relValue)
    {
        foreach (var attrs in linkTags)
        {
            if (!attrs.TryGetValue("rel", out var rel)
                || !attrs.TryGetValue("href", out var href)
                || string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            if (rel.Equals(relValue, StringComparison.OrdinalIgnoreCase)
                || rel.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Any(token => token.Equals(relValue, StringComparison.OrdinalIgnoreCase)))
            {
                return href;
            }
        }

        return null;
    }

    private static string? ExtractTitleElement(string html)
    {
        var match = TitleTagRegex().Match(html);
        if (!match.Success)
        {
            return null;
        }

        var decoded = WebUtility.HtmlDecode(match.Groups["title"].Value).Trim();
        return string.IsNullOrWhiteSpace(decoded) ? null : decoded;
    }

    private static string? CleanTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var cleaned = Regex.Replace(title.Trim(), @"\s+", " ");
        foreach (var suffix in TitleSuffixes)
        {
            if (cleaned.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && cleaned.Length > suffix.Length)
            {
                cleaned = cleaned[..^suffix.Length].Trim();
                break;
            }
        }

        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static string? ResolveAbsoluteHttpUrl(Uri pageUri, string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!Uri.TryCreate(pageUri, trimmed, out var resolved) || !IsPublicWebUri(resolved))
        {
            return null;
        }

        return resolved.AbsoluteUri;
    }

    private static bool IsGenericPlatformFallbackImage(Uri pageUri, string? imageUrl)
    {
        if (string.IsNullOrWhiteSpace(imageUrl))
        {
            return false;
        }

        var host = NormalizeHost(pageUri.Host);
        if (host is "youtube.com" or "m.youtube.com"
            && imageUrl.Contains("/img/desktop/yt_1200.png", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (host == "patreon.com"
            && (imageUrl.Contains("patreon_logo", StringComparison.OrdinalIgnoreCase)
                || imageUrl.Contains("patreon-logo", StringComparison.OrdinalIgnoreCase)
                || imageUrl.Contains("favicon", StringComparison.OrdinalIgnoreCase)
                || imageUrl.Contains("default-avatar", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static string StripNonMetadataBlocks(string html)
    {
        var withoutComments = HtmlCommentRegex().Replace(html, string.Empty);
        var withoutScripts = ScriptBlockRegex().Replace(withoutComments, string.Empty);
        return StyleBlockRegex().Replace(withoutScripts, string.Empty);
    }

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"<script\b[^>]*>.*?</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptBlockRegex();

    [GeneratedRegex(@"<style\b[^>]*>.*?</style>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex StyleBlockRegex();

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LinkTagRegex();

    [GeneratedRegex(@"<title\b[^>]*>(?<title>.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex TitleTagRegex();

    [GeneratedRegex(@"(?<name>[a-zA-Z0-9:_-]+)\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<uq>[^\s>]+))", RegexOptions.Singleline)]
    private static partial Regex AttributeRegex();
}
