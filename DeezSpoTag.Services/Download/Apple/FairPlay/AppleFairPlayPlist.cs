// Ported from amcore-hiro-go v1.2.0 internal/plist/plist.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C# (System.Xml). Upstream is
// licensed under the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in this
// directory.

using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>
/// Apple XML plist 1.0 encoder/decoder mirroring upstream formatting:
/// sorted dictionary keys, tab indentation, base64 data wrapped at 76 chars.
/// Decoded values are Dictionary&lt;string,object?&gt;, List&lt;object?&gt;,
/// string, long/ulong, double, bool, byte[], or DateTimeOffset.
/// </summary>
public static class AppleFairPlayPlist
{
    private const string XmlHeader = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n";
    private const string PlistHeader =
        "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n";

    public static byte[] MarshalXml(object? value)
    {
        var buffer = new StringBuilder();
        buffer.Append(XmlHeader);
        buffer.Append(PlistHeader);
        buffer.Append("<plist version=\"1.0\">\n");
        EncodeValue(buffer, value, 0);
        buffer.Append("</plist>\n");
        return Encoding.UTF8.GetBytes(buffer.ToString());
    }

    private static void WriteIndent(StringBuilder buffer, int depth)
    {
        for (var i = 0; i < depth; i++)
        {
            buffer.Append('\t');
        }
    }

    private static string EscapeXml(string text)
    {
        // Mirrors Go encoding/xml EscapeText replacements.
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': builder.Append("&#34;"); break;
                case '\'': builder.Append("&#39;"); break;
                case '&': builder.Append("&amp;"); break;
                case '<': builder.Append("&lt;"); break;
                case '>': builder.Append("&gt;"); break;
                case '\t': builder.Append("&#x9;"); break;
                case '\n': builder.Append("&#xA;"); break;
                case '\r': builder.Append("&#xD;"); break;
                default: builder.Append(c); break;
            }
        }

        return builder.ToString();
    }

    private static void EncodeValue(StringBuilder buffer, object? value, int depth)
    {
        switch (value)
        {
            case Dictionary<string, object?> dict:
                WriteIndent(buffer, depth);
                if (dict.Count == 0)
                {
                    buffer.Append("<dict/>\n");
                    return;
                }

                buffer.Append("<dict>\n");
                foreach (var key in dict.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    WriteIndent(buffer, depth + 1);
                    buffer.Append("<key>");
                    buffer.Append(EscapeXml(key));
                    buffer.Append("</key>\n");
                    EncodeValue(buffer, dict[key], depth + 1);
                }

                WriteIndent(buffer, depth);
                buffer.Append("</dict>\n");
                return;
            case List<object?> list:
                WriteIndent(buffer, depth);
                if (list.Count == 0)
                {
                    buffer.Append("<array/>\n");
                    return;
                }

                buffer.Append("<array>\n");
                foreach (var item in list)
                {
                    EncodeValue(buffer, item, depth + 1);
                }

                WriteIndent(buffer, depth);
                buffer.Append("</array>\n");
                return;
            case string text:
                WriteIndent(buffer, depth);
                buffer.Append("<string>");
                buffer.Append(EscapeXml(text));
                buffer.Append("</string>\n");
                return;
            case bool flag:
                WriteIndent(buffer, depth);
                buffer.Append(flag ? "<true/>\n" : "<false/>\n");
                return;
            case byte[] data:
                WriteIndent(buffer, depth);
                buffer.Append("<data>\n");
                var encoded = Convert.ToBase64String(data);
                const int lineWidth = 76;
                for (var i = 0; i < encoded.Length; i += lineWidth)
                {
                    var end = Math.Min(i + lineWidth, encoded.Length);
                    WriteIndent(buffer, depth);
                    buffer.Append(encoded.AsSpan(i, end - i));
                    buffer.Append('\n');
                }

                WriteIndent(buffer, depth);
                buffer.Append("</data>\n");
                return;
            case DateTimeOffset moment:
                WriteIndent(buffer, depth);
                buffer.Append("<date>");
                buffer.Append(moment.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                buffer.Append("</date>\n");
                return;
            case int intValue:
                WriteIndent(buffer, depth);
                buffer.Append("<integer>");
                buffer.Append(intValue.ToString(CultureInfo.InvariantCulture));
                buffer.Append("</integer>\n");
                return;
            case long longValue:
                WriteIndent(buffer, depth);
                buffer.Append("<integer>");
                buffer.Append(longValue.ToString(CultureInfo.InvariantCulture));
                buffer.Append("</integer>\n");
                return;
            case uint uintValue:
                WriteIndent(buffer, depth);
                buffer.Append("<integer>");
                buffer.Append(uintValue.ToString(CultureInfo.InvariantCulture));
                buffer.Append("</integer>\n");
                return;
            case ulong ulongValue:
                WriteIndent(buffer, depth);
                buffer.Append("<integer>");
                buffer.Append(ulongValue.ToString(CultureInfo.InvariantCulture));
                buffer.Append("</integer>\n");
                return;
            case double doubleValue:
                WriteIndent(buffer, depth);
                buffer.Append("<real>");
                buffer.Append(doubleValue.ToString("R", CultureInfo.InvariantCulture));
                buffer.Append("</real>\n");
                return;
            case float floatValue:
                WriteIndent(buffer, depth);
                buffer.Append("<real>");
                buffer.Append(floatValue.ToString("R", CultureInfo.InvariantCulture));
                buffer.Append("</real>\n");
                return;
            default:
                throw new ArgumentException($"plist: unsupported type {value?.GetType().FullName ?? "null"}");
        }
    }

    public static object? UnmarshalXml(byte[] data)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore };
        using var stream = new MemoryStream(data);
        using var reader = XmlReader.Create(stream, settings);
        var doc = XDocument.Load(reader);
        var root = doc.Root ?? throw new ArgumentException("plist: empty document");
        if (root.Name.LocalName == "plist")
        {
            var firstChild = root.Elements().FirstOrDefault()
                ?? throw new ArgumentException("plist: empty <plist>");
            return DecodeElement(firstChild);
        }

        return DecodeElement(root);
    }

    public static Dictionary<string, object?> UnmarshalXmlDict(byte[] data)
    {
        var value = UnmarshalXml(data);
        return value as Dictionary<string, object?>
            ?? throw new ArgumentException($"plist: expected root dict, got {value?.GetType().FullName ?? "null"}");
    }

    private static object? DecodeElement(XElement element)
    {
        switch (element.Name.LocalName)
        {
            case "dict":
                {
                    var result = new Dictionary<string, object?>();
                    XElement? pendingKey = null;
                    foreach (var child in element.Elements())
                    {
                        if (pendingKey is null)
                        {
                            if (child.Name.LocalName != "key")
                            {
                                throw new ArgumentException($"plist: expected <key> in <dict>, got <{child.Name.LocalName}>");
                            }

                            pendingKey = child;
                        }
                        else
                        {
                            result[pendingKey.Value] = DecodeElement(child);
                            pendingKey = null;
                        }
                    }

                    if (pendingKey is not null)
                    {
                        throw new ArgumentException($"plist: key \"{pendingKey.Value}\" has no value in <dict>");
                    }

                    return result;
                }
            case "array":
                return element.Elements().Select(DecodeElement).ToList();
            case "string":
                return element.Value;
            case "integer":
                {
                    var text = element.Value.Trim();
                    if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed))
                    {
                        return signed;
                    }

                    if (ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsigned))
                    {
                        return unsigned;
                    }

                    throw new ArgumentException($"plist: invalid integer \"{text}\"");
                }
            case "real":
                {
                    var text = element.Value.Trim();
                    if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real))
                    {
                        return real;
                    }

                    throw new ArgumentException($"plist: invalid real \"{text}\"");
                }
            case "true":
                return true;
            case "false":
                return false;
            case "data":
                {
                    var compact = new string(element.Value.Where(c => c is not (' ' or '\t' or '\r' or '\n')).ToArray());
                    if (compact.Length == 0)
                    {
                        return Array.Empty<byte>();
                    }

                    try
                    {
                        return Convert.FromBase64String(compact);
                    }
                    catch (FormatException)
                    {
                        var trimmed = compact.TrimEnd('=');
                        var remainder = trimmed.Length % 4;
                        if (remainder == 1)
                        {
                            throw;
                        }

                        var padded = remainder == 0 ? trimmed : trimmed.PadRight(trimmed.Length + (4 - remainder), '=');
                        return Convert.FromBase64String(padded);
                    }
                }
            case "date":
                {
                    var text = element.Value.Trim();
                    if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment))
                    {
                        return moment.ToUniversalTime();
                    }

                    throw new ArgumentException($"plist: invalid date \"{text}\"");
                }
            default:
                throw new ArgumentException($"plist: unknown element <{element.Name.LocalName}>");
        }
    }
}
