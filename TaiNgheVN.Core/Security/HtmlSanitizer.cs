using System.Net;
using System.Text;

namespace TaiNgheVN.Core.Security;

/// <summary>
/// Allowlist HTML sanitizer cho mô tả sản phẩm do admin nhập.
/// Không dùng regex: tokenize thẻ + thuộc tính, chỉ giữ thẻ/thuộc tính an toàn,
/// loại bỏ hoàn toàn nội dung script/style/iframe/object/embed/svg/math và mọi
/// thuộc tính sự kiện (on*) hay URL nguy hiểm (javascript:, data:, vbscript:).
/// </summary>
public static class HtmlSanitizer
{
    private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "br", "strong", "b", "em", "i", "u", "s", "ul", "ol", "li",
        "h2", "h3", "h4", "h5", "h6", "a", "img", "blockquote", "code", "pre",
        "table", "thead", "tbody", "tr", "th", "td", "hr", "span", "div",
        "figure", "figcaption", "small", "sub", "sup"
    };

    private static readonly HashSet<string> DropContentTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "iframe", "object", "embed", "svg", "math", "template", "noscript", "textarea", "title"
    };

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "br", "hr", "img"
    };

    private static readonly Dictionary<string, HashSet<string>> AllowedAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["*"] = new(StringComparer.OrdinalIgnoreCase) { "class", "title" },
        ["a"] = new(StringComparer.OrdinalIgnoreCase) { "href", "target", "rel" },
        ["img"] = new(StringComparer.OrdinalIgnoreCase) { "src", "alt", "width", "height", "loading" },
        ["th"] = new(StringComparer.OrdinalIgnoreCase) { "colspan", "rowspan" },
        ["td"] = new(StringComparer.OrdinalIgnoreCase) { "colspan", "rowspan" },
        ["ol"] = new(StringComparer.OrdinalIgnoreCase) { "start" }
    };

    public static string Sanitize(string? html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;
        var sb = new StringBuilder(html.Length);
        int i = 0, len = html.Length;

        while (i < len)
        {
            var lt = html.IndexOf('<', i);
            if (lt < 0)
            {
                sb.Append(html, i, len - i);
                break;
            }
            if (lt > i) sb.Append(html, i, lt - i);
            i = lt;

            // Comment
            if (i + 3 < len && html[i + 1] == '!' && html[i + 2] == '-' && html[i + 3] == '-')
            {
                var endComment = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = endComment < 0 ? len : endComment + 3;
                continue;
            }

            // Closing tag
            if (i + 1 < len && html[i + 1] == '/')
            {
                var p = i + 2;
                var nameStart = p;
                while (p < len && (char.IsLetterOrDigit(html[p]) || html[p] == '-' || html[p] == ':')) p++;
                var name = html[nameStart..p];
                var gt = html.IndexOf('>', p);
                if (gt < 0)
                {
                    // Malformed/unterminated closing tag: drop it.
                    i = len;
                    continue;
                }
                if (AllowedTags.Contains(name) && !VoidTags.Contains(name))
                    sb.Append("</").Append(name.ToLowerInvariant()).Append('>');
                i = gt + 1;
                continue;
            }

            // Opening tag (must start with a letter)
            if (i + 1 < len && char.IsLetter(html[i + 1]))
            {
                var p = i + 1;
                var nameStart = p;
                while (p < len && (char.IsLetterOrDigit(html[p]) || html[p] == '-' || html[p] == ':')) p++;
                var rawName = html[nameStart..p];
                var name = rawName.ToLowerInvariant();

                // Parse attributes until '>' (respect quotes). If a stray '<' appears
                // outside quotes, treat the tag as malformed and restart at that '<'.
                var attrs = new List<(string Name, string Value)>();
                bool selfClosing = false, malformed = false, terminated = false;
                while (p < len)
                {
                    while (p < len && char.IsWhiteSpace(html[p])) p++;
                    if (p >= len) break;
                    var c = html[p];
                    if (c == '>') { terminated = true; p++; break; }
                    if (c == '<') { malformed = true; break; }
                    if (c == '/') { selfClosing = true; p++; continue; }
                    if (!(char.IsLetter(c) || c == '_' || c == ':' || c == '-')) { p++; continue; }

                    var anStart = p;
                    while (p < len && (char.IsLetterOrDigit(html[p]) || html[p] is '-' or '_' or ':' or '.')) p++;
                    var attrName = html[anStart..p];
                    while (p < len && char.IsWhiteSpace(html[p])) p++;
                    string attrValue = string.Empty;
                    if (p < len && html[p] == '=')
                    {
                        p++;
                        while (p < len && char.IsWhiteSpace(html[p])) p++;
                        if (p < len && (html[p] == '"' || html[p] == '\''))
                        {
                            var quote = html[p++];
                            var vs = p;
                            while (p < len && html[p] != quote) p++;
                            attrValue = html[vs..p];
                            if (p < len) p++;
                        }
                        else
                        {
                            var vs = p;
                            while (p < len && !char.IsWhiteSpace(html[p]) && html[p] != '>' && html[p] != '<') p++;
                            attrValue = html[vs..p];
                        }
                    }
                    attrs.Add((attrName, attrValue));
                }

                if (malformed)
                {
                    // Emit escaped '<' and continue scanning from the nested '<'
                    sb.Append("&lt;");
                    i++;
                    continue;
                }
                if (!terminated)
                {
                    // Unterminated tag at EOF: drop it (never output raw '<').
                    i = len;
                    continue;
                }

                if (DropContentTags.Contains(name))
                {
                    if (!selfClosing)
                    {
                        // Skip everything until the matching closing tag (or EOF).
                        var closeIdx = FindClosingTag(html, p, name);
                        i = closeIdx < 0 ? len : closeIdx;
                    }
                    else
                    {
                        i = p;
                    }
                    continue;
                }

                if (!AllowedTags.Contains(name))
                {
                    // Unknown tag: drop the tag marker, keep inner content.
                    i = p;
                    continue;
                }

                var outputAttrs = new List<string>();
                string? targetValue = null;
                foreach (var (an, av) in attrs)
                {
                    var attrName = an.ToLowerInvariant();
                    if (attrName.StartsWith("on", StringComparison.Ordinal)) continue;
                    var tagAllowed = IsAttrAllowed(name, attrName);
                    if (!tagAllowed) continue;

                    if (attrName == "href" || attrName == "src")
                    {
                        if (!IsSafeUrl(av, attrName == "href" && name == "a")) continue;
                    }
                    else if (attrName == "target")
                    {
                        if (!string.Equals(av.Trim(), "_blank", StringComparison.OrdinalIgnoreCase)) continue;
                        targetValue = "_blank";
                    }
                    else if (attrName is "width" or "height" or "colspan" or "rowspan" or "start")
                    {
                        if (!av.Trim().All(char.IsDigit)) continue;
                    }
                    else if (attrName == "loading")
                    {
                        if (!(string.Equals(av.Trim(), "lazy", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(av.Trim(), "eager", StringComparison.OrdinalIgnoreCase))) continue;
                    }

                    outputAttrs.Add($"{attrName}=\"{WebUtility.HtmlEncode(WebUtility.HtmlDecode(av))}\"");
                }
                if (targetValue == "_blank" && !outputAttrs.Any(a => a.StartsWith("rel=", StringComparison.Ordinal)))
                    outputAttrs.Add("rel=\"noopener noreferrer\"");

                sb.Append('<').Append(name);
                foreach (var a in outputAttrs) sb.Append(' ').Append(a);
                sb.Append('>');
                i = p;
                continue;
            }

            // Lone '<' not starting a tag: encode it.
            sb.Append("&lt;");
            i++;
        }

        return sb.ToString();
    }

    private static bool IsAttrAllowed(string tag, string attr)
    {
        if (AllowedAttributes.TryGetValue(tag, out var set) && set.Contains(attr)) return true;
        return AllowedAttributes["*"].Contains(attr);
    }

    private static int FindClosingTag(string html, int from, string tagName)
    {
        // Returns index right after the closing tag, or -1 if not found.
        var needle = "</" + tagName;
        var idx = from;
        while (true)
        {
            var found = html.IndexOf(needle, idx, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return -1;
            var after = found + needle.Length;
            if (after >= html.Length) return -1;
            var c = html[after];
            if (char.IsWhiteSpace(c) || c == '>')
            {
                var gt = html.IndexOf('>', after);
                return gt < 0 ? -1 : gt + 1;
            }
            idx = found + 1;
        }
    }

    private static bool IsSafeUrl(string? raw, bool allowMailtoTel)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        // Decode HTML entities & strip control/whitespace chars before scheme check
        var decoded = WebUtility.HtmlDecode(raw).Trim();
        var compact = new StringBuilder(decoded.Length);
        foreach (var ch in decoded)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch)) continue;
            compact.Append(ch);
        }
        var s = compact.ToString();
        if (s.Length == 0) return false;

        var colon = s.IndexOf(':');
        var firstSlash = s.IndexOf('/');
        var firstHash = s.IndexOf('#');
        var firstQuery = s.IndexOf('?');
        // No scheme before path/query/hash => relative URL, safe.
        if (colon < 0 || (firstSlash >= 0 && colon > firstSlash) || (firstHash >= 0 && colon > firstHash) || (firstQuery >= 0 && colon > firstQuery))
        {
            // Avoid protocol-relative //evil.com? It is not script execution, but
            // block external protocol-relative URLs to stay same-origin.
            if (s.StartsWith("//", StringComparison.Ordinal)) return false;
            return true;
        }

        var scheme = s[..colon].ToLowerInvariant();
        if (scheme is "http" or "https") return true;
        if (allowMailtoTel && scheme is "mailto" or "tel") return true;
        return false;
    }
}
