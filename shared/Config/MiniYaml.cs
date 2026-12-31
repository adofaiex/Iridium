using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Iridium.Config
{
    /// <summary>
    /// Lightweight indent-based YAML parser ported from JustEnoughAccuracy's MiniYaml,
    /// with zero external dependencies and full multiline block (`|` / `>`) support.
    /// Supports: object, array, string, number, bool, null.
    /// </summary>
    public sealed class MiniYamlParser
    {
        private readonly string[] _lines;
        private int _lineIndex;

        public MiniYamlParser(string input)
        {
            _lines = (input ?? string.Empty).Split('\n');
        }

        public object? Parse()
        {
            _lineIndex = 0;
            SkipEmptyLines();
            if (_lineIndex >= _lines.Length) return null;
            return ParseValue(0);
        }

        public Dictionary<string, object?>? ParseObjectDocument()
        {
            return Parse() as Dictionary<string, object?>;
        }

        private void SkipEmptyLines()
        {
            while (_lineIndex < _lines.Length)
            {
                var line = TrimEnd(CurrentLine());
                if (string.IsNullOrEmpty(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                    _lineIndex++;
                else
                    break;
            }
        }

        private object? ParseValue(int parentIndent)
        {
            SkipEmptyLines();
            if (_lineIndex >= _lines.Length) return null;

            var line = TrimEnd(CurrentLine());
            var indent = GetIndent(line);
            var content = line.TrimStart();

            if (indent < parentIndent && content.Length > 0)
                return null;

            if (content.StartsWith("- ", StringComparison.Ordinal))
                return ParseArray(indent);

            if (content == "-")
                return ParseArray(indent);

            var colonIdx = FindKeyValueSeparator(content);
            if (colonIdx > 0 && !content.StartsWith("-", StringComparison.Ordinal))
            {
                var beforeColon = content.Substring(0, colonIdx);
                if (beforeColon.IndexOfAny(new[] { '{', '[' }) < 0)
                    return ParseObject(indent);
            }

            return ParseScalar(content);
        }

        private object? ParseScalar(string content)
        {
            _lineIndex++;
            return ParseScalarValue(StripComment(content).Trim());
        }

        private static object? ParseScalarValue(string scalar)
        {
            if (scalar.Length == 0) return null;

            if (scalar.Length >= 2 && scalar[0] == '"' && scalar[scalar.Length - 1] == '"')
                return UnescapeString(scalar.Substring(1, scalar.Length - 2));
            if (scalar.Length >= 2 && scalar[0] == '\'' && scalar[scalar.Length - 1] == '\'')
                return scalar.Substring(1, scalar.Length - 2).Replace("''", "'");

            if (scalar == "{}") return new Dictionary<string, object?>(StringComparer.Ordinal);
            if (scalar == "[]") return new List<object?>();

            var lower = scalar.ToLowerInvariant();
            if (lower is "true" or "yes" or "on") return true;
            if (lower is "false" or "no" or "off") return false;
            if (lower is "null" or "nil" or "~") return null;

            if (long.TryParse(scalar, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longVal))
                return longVal;
            if (double.TryParse(scalar, NumberStyles.Float, CultureInfo.InvariantCulture, out var dblVal))
                return dblVal;

            return scalar;
        }

        private List<object?> ParseArray(int parentIndent)
        {
            var list = new List<object?>();

            while (_lineIndex < _lines.Length)
            {
                SkipEmptyLines();
                if (_lineIndex >= _lines.Length) break;

                var line = TrimEnd(CurrentLine());
                var indent = GetIndent(line);
                var content = line.TrimStart();

                if (indent < parentIndent) break;
                if (indent > parentIndent && !content.StartsWith("- ", StringComparison.Ordinal) && content != "-") break;
                if (!content.StartsWith("- ", StringComparison.Ordinal) && content != "-") break;

                var itemContent = content.Length > 2 ? content.Substring(2).Trim() : string.Empty;
                _lineIndex++;

                if (itemContent.Length == 0 || itemContent[0] == '#')
                {
                    list.Add(ParseValue(indent + 2));
                }
                else if (itemContent[0] is '|' or '>')
                {
                    list.Add(ParseMultilineString(indent + 2, itemContent));
                }
                else if (itemContent.Contains(":") && itemContent[0] is not '"' and not '\'')
                {
                    var ci = FindKeyValueSeparator(itemContent);
                    if (ci > 0 && itemContent.Substring(0, ci).IndexOfAny(new[] { '{', '[' }) < 0)
                        list.Add(ParseInlineObject(itemContent));
                    else
                        list.Add(ParseScalarValue(StripComment(itemContent).Trim()));
                }
                else
                {
                    list.Add(ParseScalarValue(StripComment(itemContent).Trim()));
                }
            }

            return list;
        }

        private Dictionary<string, object?> ParseObject(int parentIndent)
        {
            var obj = new Dictionary<string, object?>(StringComparer.Ordinal);

            while (_lineIndex < _lines.Length)
            {
                SkipEmptyLines();
                if (_lineIndex >= _lines.Length) break;

                var line = TrimEnd(CurrentLine());
                var indent = GetIndent(line);
                var content = line.TrimStart();

                if (indent < parentIndent) break;
                if (indent > parentIndent) { _lineIndex++; continue; }

                var colonIdx = FindKeyValueSeparator(content);
                if (colonIdx < 0) break;

                var rawKey = content.Substring(0, colonIdx).Trim();
                var key = UnquoteKey(rawKey);
                var valueContent = content.Substring(colonIdx + 1).Trim();

                _lineIndex++;

                if (valueContent.Length == 0 || valueContent[0] == '#')
                {
                    obj[key] = ParseValue(indent + 2);
                }
                else if (valueContent[0] is '|' or '>')
                {
                    obj[key] = ParseMultilineString(indent + 2, valueContent);
                }
                else if (valueContent[0] is '"' or '\'')
                {
                    obj[key] = ParseScalarValue(valueContent);
                }
                else if (valueContent == "{}")
                {
                    obj[key] = new Dictionary<string, object?>(StringComparer.Ordinal);
                }
                else if (valueContent == "[]")
                {
                    obj[key] = new List<object?>();
                }
                else if (FindKeyValueSeparator(valueContent) >= 0)
                {
                    obj[key] = ParseInlineObject(StripComment(valueContent).Trim());
                }
                else
                {
                    obj[key] = ParseScalarValue(StripComment(valueContent).Trim());
                }
            }

            return obj;
        }

        private string ParseMultilineString(int minIndent, string indicator)
        {
            bool folded = indicator.StartsWith(">", StringComparison.Ordinal);
            bool stripTrailing = indicator.Contains("-");
            bool keepTrailing = indicator.Contains("+");

            var lines = new List<string>();
            int blockIndent = -1;

            while (_lineIndex < _lines.Length)
            {
                var raw = TrimEnd(CurrentLine());
                if (raw.Trim().Length == 0)
                {
                    lines.Add(string.Empty);
                    _lineIndex++;
                    continue;
                }

                int indent = GetIndent(raw);
                if (indent < minIndent) break;

                if (blockIndent < 0) blockIndent = indent;
                if (indent < blockIndent) break;

                lines.Add(raw.Length >= blockIndent ? raw.Substring(blockIndent) : raw.TrimStart());
                _lineIndex++;
            }

            // Trim trailing blank lines unless '+' chomping was requested.
            int end = lines.Count;
            if (!keepTrailing)
            {
                while (end > 0 && lines[end - 1].Length == 0)
                    end--;
            }

            var sb = new StringBuilder();
            for (int i = 0; i < end; i++)
            {
                if (i > 0)
                {
                    if (folded && lines[i].Length > 0 && lines[i - 1].Length > 0)
                        sb.Append(' ');
                    else
                        sb.Append('\n');
                }
                sb.Append(lines[i]);
            }

            if (!stripTrailing && end > 0 && !folded)
                sb.Append('\n');

            return sb.ToString();
        }

        private static Dictionary<string, object?> ParseInlineObject(string content)
        {
            var obj = new Dictionary<string, object?>(StringComparer.Ordinal);
            var pairs = content.Split(',');

            foreach (var pair in pairs)
            {
                var colonIdx = FindKeyValueSeparator(pair);
                if (colonIdx < 0) continue;
                var key = UnquoteKey(pair.Substring(0, colonIdx).Trim());
                var val = pair.Substring(colonIdx + 1).Trim();
                obj[key] = ParseScalarValue(val);
            }

            return obj;
        }

        private static int FindKeyValueSeparator(string s)
        {
            bool inSingle = false;
            bool inDouble = false;
            bool escaped = false;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (escaped) { escaped = false; continue; }
                if (inDouble)
                {
                    if (ch == '\\') escaped = true;
                    else if (ch == '"') inDouble = false;
                    continue;
                }
                if (inSingle)
                {
                    if (ch == '\'') inSingle = false;
                    continue;
                }
                if (ch == '"') inDouble = true;
                else if (ch == '\'') inSingle = true;
                else if (ch == ':')
                {
                    // Treat ':' followed by whitespace or end-of-line as separator (keeps URLs/paths safer).
                    if (i + 1 >= s.Length || s[i + 1] == ' ' || s[i + 1] == '\t')
                        return i;
                }
            }
            return -1;
        }

        private static string UnquoteKey(string key)
        {
            if (key.Length >= 2 && key[0] == '"' && key[key.Length - 1] == '"')
                return UnescapeString(key.Substring(1, key.Length - 2));
            if (key.Length >= 2 && key[0] == '\'' && key[key.Length - 1] == '\'')
                return key.Substring(1, key.Length - 2).Replace("''", "'");
            return key;
        }

        private string CurrentLine() => _lineIndex < _lines.Length ? _lines[_lineIndex] : string.Empty;

        private static int GetIndent(string line)
        {
            int count = 0;
            for (int i = 0; i < line.Length; i++)
            {
                if (line[i] == ' ') count++;
                else break;
            }
            return count;
        }

        private static string StripComment(string s)
        {
            if (s.Length == 0) return s;
            bool inSingle = false;
            bool inDouble = false;
            bool escaped = false;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (escaped) { escaped = false; continue; }
                if (inDouble)
                {
                    if (ch == '\\') escaped = true;
                    else if (ch == '"') inDouble = false;
                    continue;
                }
                if (inSingle)
                {
                    if (ch == '\'') inSingle = false;
                    continue;
                }
                if (ch == '"') inDouble = true;
                else if (ch == '\'') inSingle = true;
                else if (ch == '#' && (i == 0 || s[i - 1] == ' ' || s[i - 1] == '\t'))
                    return s.Substring(0, i).TrimEnd();
            }
            return s;
        }

        private static string TrimEnd(string s)
            => string.IsNullOrEmpty(s) ? string.Empty : s.TrimEnd('\r');

        private static string UnescapeString(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '\\' && i + 1 < s.Length)
                {
                    char next = s[++i];
                    sb.Append(next switch
                    {
                        '"' => '"',
                        '\\' => '\\',
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        'b' => '\b',
                        'f' => '\f',
                        '0' => '\0',
                        _ => next
                    });
                }
                else
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }
    }

    /// <summary>
    /// Deterministic YAML serializer paired with <see cref="MiniYamlParser"/>.
    /// Automatically double-quotes keys and string values that could be misparsed as
    /// inline objects, comments, booleans, numbers, or null.
    /// </summary>
    public static class MiniYamlWriter
    {
        public static string Serialize(IDictionary<string, object?> root, string? headerComment = null)
        {
            var sb = new StringBuilder(1024);
            if (!string.IsNullOrEmpty(headerComment))
            {
                foreach (var line in headerComment!.Replace("\r\n", "\n").Split('\n'))
                {
                    sb.Append("# ");
                    sb.AppendLine(line);
                }
                sb.AppendLine();
            }
            WriteObject(sb, root, 0);
            return sb.ToString();
        }

        private static void WriteObject(StringBuilder sb, IDictionary<string, object?> obj, int indent)
        {
            foreach (var kv in obj)
            {
                AppendIndent(sb, indent);
                sb.Append(FormatKey(kv.Key));
                sb.Append(':');
                var val = kv.Value;
                if (val is IDictionary<string, object?> childDict)
                {
                    if (childDict.Count == 0)
                        sb.AppendLine(" {}");
                    else
                    {
                        sb.AppendLine();
                        WriteObject(sb, childDict, indent + 2);
                    }
                }
                else if (val is IList<object?> list)
                {
                    if (list.Count == 0)
                        sb.AppendLine(" []");
                    else
                    {
                        sb.AppendLine();
                        WriteList(sb, list, indent + 2);
                    }
                }
                else
                {
                    sb.Append(' ');
                    sb.AppendLine(FormatScalar(val));
                }
            }
        }

        private static void WriteList(StringBuilder sb, IList<object?> list, int indent)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var item = list[i];
                AppendIndent(sb, indent);
                if (item is IDictionary<string, object?> childDict)
                {
                    if (childDict.Count == 0)
                        sb.AppendLine("- {}");
                    else
                    {
                        sb.AppendLine("-");
                        WriteObject(sb, childDict, indent + 2);
                    }
                }
                else if (item is IList<object?> subList)
                {
                    if (subList.Count == 0)
                        sb.AppendLine("- []");
                    else
                    {
                        sb.AppendLine("-");
                        WriteList(sb, subList, indent + 2);
                    }
                }
                else
                {
                    sb.Append("- ");
                    sb.AppendLine(FormatScalar(item));
                }
            }
        }

        public static string FormatKey(string key)
        {
            if (string.IsNullOrEmpty(key) || NeedsQuoting(key, isKey: true))
                return Quote(key ?? string.Empty);
            return key;
        }

        public static string FormatScalar(object? value)
        {
            if (value == null) return "null";
            return value switch
            {
                bool b => b ? "true" : "false",
                byte or sbyte or short or ushort or int or uint or long or ulong
                    => Convert.ToString(value, CultureInfo.InvariantCulture)!,
                float f => float.IsNaN(f) || float.IsInfinity(f) ? "0" : f.ToString("R", CultureInfo.InvariantCulture),
                double d => double.IsNaN(d) || double.IsInfinity(d) ? "0" : d.ToString("R", CultureInfo.InvariantCulture),
                decimal m => m.ToString(CultureInfo.InvariantCulture),
                Enum e => FormatString(e.ToString()),
                string s => FormatString(s),
                _ => FormatString(value.ToString() ?? string.Empty)
            };
        }

        private static string FormatString(string s)
            => NeedsQuoting(s, isKey: false) ? Quote(s) : s;

        private static bool NeedsQuoting(string s, bool isKey)
        {
            if (s.Length == 0) return true;
            if (char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[s.Length - 1])) return true;

            if (s[0] is '-' or '?' or ':' or '[' or ']' or '{' or '}' or ',' or '&' or '*' or '!' or '|' or '>' or '\'' or '"' or '%' or '@' or '`' or '#' or '~')
                return true;

            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch is ':' or '#' or '\n' or '\r' or '\t' or '"' or '\'' or '{' or '}' or '[' or ']' or '\\')
                    return true;
                if (isKey && ch == ',')
                    return true;
            }

            if (!isKey)
            {
                var lower = s.ToLowerInvariant();
                if (lower is "true" or "false" or "yes" or "no" or "on" or "off" or "null" or "nil" or "~")
                    return true;
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                    || double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    return true;
            }

            return false;
        }

        private static string Quote(string s)
        {
            var sb = new StringBuilder(s.Length + 4);
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\0': sb.Append("\\0"); break;
                    default: sb.Append(ch); break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static void AppendIndent(StringBuilder sb, int count)
        {
            for (int i = 0; i < count; i++) sb.Append(' ');
        }
    }

    /// <summary>Type-safe helpers for reading/writing MiniYaml dictionaries.</summary>
    public static class YamlHelper
    {
        public static Dictionary<string, object?>? GetDict(IDictionary<string, object?>? parent, string key)
            => parent != null && parent.TryGetValue(key, out var v) ? v as Dictionary<string, object?> : null;

        public static bool GetBool(IDictionary<string, object?>? parent, string key, bool fallback)
        {
            if (parent == null || !parent.TryGetValue(key, out var v) || v == null) return fallback;
            if (v is bool b) return b;
            if (v is string s)
            {
                var l = s.Trim().ToLowerInvariant();
                if (l is "true" or "yes" or "on" or "1") return true;
                if (l is "false" or "no" or "off" or "0") return false;
            }
            if (v is long lval) return lval != 0;
            return fallback;
        }

        public static int GetInt(IDictionary<string, object?>? parent, string key, int fallback)
        {
            if (parent == null || !parent.TryGetValue(key, out var v) || v == null) return fallback;
            if (v is long l) return (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, l));
            if (v is double d && !double.IsNaN(d) && !double.IsInfinity(d)) return (int)Math.Round(d);
            if (v is string s && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return i;
            return fallback;
        }

        public static float GetFloat(IDictionary<string, object?>? parent, string key, float fallback)
        {
            if (parent == null || !parent.TryGetValue(key, out var v) || v == null) return fallback;
            if (v is double d && !double.IsNaN(d) && !double.IsInfinity(d)) return (float)d;
            if (v is long l) return l;
            if (v is string s && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) return f;
            return fallback;
        }

        public static double GetDouble(IDictionary<string, object?>? parent, string key, double fallback)
        {
            if (parent == null || !parent.TryGetValue(key, out var v) || v == null) return fallback;
            if (v is double d && !double.IsNaN(d) && !double.IsInfinity(d)) return d;
            if (v is long l) return l;
            if (v is string s && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var res)) return res;
            return fallback;
        }

        public static string GetString(IDictionary<string, object?>? parent, string key, string fallback)
        {
            if (parent == null || !parent.TryGetValue(key, out var v) || v == null) return fallback;
            return v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture) ?? fallback;
        }

        public static T GetEnum<T>(IDictionary<string, object?>? parent, string key, T fallback) where T : struct, Enum
        {
            if (parent == null || !parent.TryGetValue(key, out var v) || v == null) return fallback;
            if (v is string s && Enum.TryParse<T>(s, true, out var parsed)) return parsed;
            if (v is long l && Enum.IsDefined(typeof(T), (int)l)) return (T)Enum.ToObject(typeof(T), (int)l);
            return fallback;
        }

        public static Dictionary<string, string> GetStringMap(IDictionary<string, object?>? parent, string key)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var dict = GetDict(parent, key);
            if (dict == null) return result;
            foreach (var kv in dict)
            {
                if (kv.Value != null)
                    result[kv.Key] = kv.Value as string ?? Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? string.Empty;
            }
            return result;
        }

        public static Dictionary<string, object?> ToObjectMap(IDictionary<string, string>? src)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (src == null) return result;
            foreach (var kv in src)
                result[kv.Key] = kv.Value;
            return result;
        }
    }
}
