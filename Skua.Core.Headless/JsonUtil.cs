using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skua.Core.Headless;

/// <summary>
/// Lenient reads over AQW's JSON, where the same field can arrive as a number, a numeric string or a boolean
/// ("1", 1, true) depending on the packet.
/// </summary>
public static class JsonUtil
{
    public static string? AsString(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        return value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.Number => value.ToJsonString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    public static int? AsIntOrNull(JsonNode? node)
    {
        long? l = AsLongOrNull(node);
        return l is null ? null : (int)Math.Clamp(l.Value, int.MinValue, int.MaxValue);
    }

    public static int AsInt(JsonNode? node, int fallback = 0)
    {
        return AsIntOrNull(node) ?? fallback;
    }

    public static long? AsLongOrNull(JsonNode? node)
    {
        double? d = AsDoubleOrNull(node);
        if (d is null || double.IsNaN(d.Value) || double.IsInfinity(d.Value))
            return null;
        return (long)Math.Truncate(d.Value);
    }

    public static long AsLong(JsonNode? node, long fallback = 0)
    {
        return AsLongOrNull(node) ?? fallback;
    }

    public static double? AsDoubleOrNull(JsonNode? node)
    {
        if (node is not JsonValue value)
            return null;
        switch (value.GetValueKind())
        {
            case JsonValueKind.Number:
                return value.TryGetValue(out double d) ? d : double.Parse(value.ToJsonString(), CultureInfo.InvariantCulture);
            case JsonValueKind.String:
                string s = value.GetValue<string>();
                return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : null;
            case JsonValueKind.True:
                return 1;
            case JsonValueKind.False:
                return 0;
            default:
                return null;
        }
    }

    /// <summary>True for <c>true</c>, non-zero numbers and the strings "true"/"1".</summary>
    public static bool AsBool(JsonNode? node, bool fallback = false)
    {
        if (node is not JsonValue value)
            return fallback;
        return value.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => AsDoubleOrNull(value) is double d && d != 0,
            JsonValueKind.String => value.GetValue<string>() is string s
                && (s.Equals("true", StringComparison.OrdinalIgnoreCase) || (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && n != 0)),
            _ => fallback,
        };
    }

    /// <summary>Deep copy of an object node, or an empty object.</summary>
    public static JsonObject CloneObject(JsonNode? node)
    {
        return node is JsonObject obj ? (JsonObject)obj.DeepClone() : new JsonObject();
    }

    /// <summary>Copies every property of <paramref name="patch"/> onto <paramref name="target"/> (shallow merge, deep copies).</summary>
    public static void Merge(JsonObject target, JsonObject? patch)
    {
        if (patch is null)
            return;
        foreach (KeyValuePair<string, JsonNode?> pair in patch)
            target[pair.Key] = pair.Value?.DeepClone();
    }

    /// <summary>Same lookup by number whether the key is stored as "5" or 5.</summary>
    public static bool SameId(JsonNode? node, long id)
    {
        return AsLongOrNull(node) == id;
    }

    /// <summary>
    /// Compact JSON text for a node (null becomes <c>null</c>) exactly as the game's AS3 <c>JSON.stringify</c> writes it:
    /// strings escape only <c>"</c>, <c>\</c> and control characters (<c>\b \f \n \r \t</c>, others <c>\u00xx</c>),
    /// leaving <c>&amp; ' &lt; &gt; +</c> and non-ASCII as they are (System.Text.Json's default writer escapes those);
    /// numbers as AS3's Number to string (<c>5</c>, not <c>5.0</c>; <c>1e+21</c>).
    /// </summary>
    public static string ToJson(JsonNode? node)
    {
        StringBuilder sb = new();
        WriteAs3(sb, node);
        return sb.ToString();
    }

    private static void WriteAs3(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject o:
                sb.Append('{');
                bool first = true;
                foreach (KeyValuePair<string, JsonNode?> pair in o)
                {
                    if (!first)
                        sb.Append(',');
                    first = false;
                    Quote(sb, pair.Key);
                    sb.Append(':');
                    WriteAs3(sb, pair.Value);
                }
                sb.Append('}');
                return;
            case JsonArray a:
                sb.Append('[');
                for (int i = 0; i < a.Count; i++)
                {
                    if (i > 0)
                        sb.Append(',');
                    WriteAs3(sb, a[i]);
                }
                sb.Append(']');
                return;
            case JsonValue v:
                switch (v.GetValueKind())
                {
                    case JsonValueKind.String:
                        Quote(sb, v.GetValue<string>());
                        return;
                    case JsonValueKind.Number:
                        sb.Append(As3Number(v.ToJsonString()));
                        return;
                    case JsonValueKind.True:
                        sb.Append("true");
                        return;
                    case JsonValueKind.False:
                        sb.Append("false");
                        return;
                    default:
                        sb.Append("null");
                        return;
                }
        }
    }

    // ES5 Quote(), which AVM2's JSON.stringify follows.
    private static void Quote(StringBuilder sb, string s)
    {
        sb.Append('"');
        int start = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c >= 0x20 && c != '"' && c != '\\')
                continue;
            sb.Append(s, start, i - start);
            start = i + 1;
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
            }
        }
        sb.Append(s, start, s.Length - start);
        sb.Append('"');
    }

    /// <summary>A JSON number's text as AS3 writes the Number it parses to (ECMAScript Number::toString).</summary>
    internal static string As3Number(string json)
    {
        bool plainInteger = json.Length > 0 && json.Length < 16 && json.AsSpan(json[0] == '-' ? 1 : 0).IndexOfAnyExcept("0123456789") < 0
            && !(json.StartsWith("-0", StringComparison.Ordinal) && json.Length == 2);
        if (plainInteger)
            return json;
        if (!double.TryParse(json, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || double.IsNaN(d) || double.IsInfinity(d))
            return "null";
        if (d == 0)
            return "0";
        // Shortest round-trip digits and exponent, then ECMAScript's layout (decimal for 1e-6 <= |d| < 1e21).
        string shortest = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
        int ePos = shortest.IndexOfAny(['E', 'e']);
        string mantissa = ePos < 0 ? shortest : shortest[..ePos];
        int exp10 = ePos < 0 ? 0 : int.Parse(shortest[(ePos + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        int dot = mantissa.IndexOf('.');
        string all = dot < 0 ? mantissa : mantissa.Remove(dot, 1);
        string digits = all.TrimStart('0');
        int intDigits = dot < 0 ? mantissa.Length : dot;
        // Leading zeros of a fraction (0.00012) shift the decimal point: it sits after n digits of `digits`.
        int n = intDigits + exp10 - (all.Length - digits.Length);
        digits = digits.TrimEnd('0');
        if (digits.Length == 0)
            return "0";
        int k = digits.Length;
        string body;
        if (k <= n && n <= 21)
            body = digits + new string('0', n - k);
        else if (0 < n && n <= 21)
            body = digits[..n] + "." + digits[n..];
        else if (-6 < n && n <= 0)
            body = "0." + new string('0', -n) + digits;
        else
        {
            int e = n - 1;
            string m = k == 1 ? digits : digits[..1] + "." + digits[1..];
            body = m + "e" + (e >= 0 ? "+" : "-") + Math.Abs(e).ToString(CultureInfo.InvariantCulture);
        }
        return d < 0 ? "-" + body : body;
    }
}
