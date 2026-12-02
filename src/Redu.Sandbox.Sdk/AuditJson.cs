using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;

namespace Redu.Sandbox;

/// <summary>
/// The JSON of an audit log's answer (GET /v1/sandboxes/{id}/audit), read here rather than by System.Text.Json because
/// each record is hashed as the sandbox service wrote it: every value keeps the text it spans, a number keeps its text,
/// and a string keeps a lone surrogate (which a program in the sandbox can put in a record it reports) as it is. Strict
/// JSON otherwise: no NaN, no trailing comma, no comment.
/// </summary>
internal sealed class AuditJson
{
    /// <summary>The deepest nesting read: the sandbox service's own JSON (Python's) cannot write a record nested near this deep.</summary>
    internal const int MaxDepth = 1000;

    internal enum Kind { Object, Array, String, Number, True, False, Null }

    /// <summary>
    /// One value of a JSON text: its kind, the characters it spans (From up to To), and an object's (key, node) pairs in
    /// their order, an array's nodes, a string's characters (UTF-16, a lone surrogate as it is), a number's text.
    /// </summary>
    internal sealed record Node(Kind Type, int From, int To, List<KeyValuePair<string, Node>>? Fields, List<Node>? Items, string? Text);

    /// <summary>A text that is not JSON this reader takes.</summary>
    internal sealed class InvalidException : FormatException
    {
        internal InvalidException(string message) : base("not a JSON text: " + message)
        {
        }
    }

    /// <summary>Python sorts a dict's keys by code point (a lone surrogate is a code point of its own).</summary>
    internal static readonly IComparer<string> ByCodePoint = Comparer<string>.Create(CompareCodePoints);

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly string _s;
    private int _pos;

    private AuditJson(string s)
    {
        _s = s;
    }

    /// <summary>The bytes of an answer as text: UTF-8, strictly (a byte sequence that is not UTF-8 is not JSON).</summary>
    internal static string Utf8(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (ArgumentException)
        {
            throw new InvalidException("text that is not UTF-8");
        }
    }

    /// <summary>The node of a whole JSON text (one value, with white space around it).</summary>
    internal static Node Parse(string text)
    {
        var r = new AuditJson(text);
        Node n = r.Value(0);
        r.Space();
        if (r._pos != text.Length)
        {
            throw new InvalidException("text after the JSON value, at character " + r._pos.ToString(CultureInfo.InvariantCulture));
        }
        return n;
    }

    /// <summary>
    /// A node as a JsonNode: a JsonObject (a key given twice keeps its last value, as Python's json does), a JsonArray, a
    /// string, a number with its text kept exact, true, false or null.
    /// </summary>
    internal static JsonNode? ToJsonNode(Node n)
    {
        switch (n.Type)
        {
            case Kind.Object:
                var o = new JsonObject();
                foreach (KeyValuePair<string, Node> f in n.Fields!)
                {
                    o[f.Key] = ToJsonNode(f.Value);
                }
                return o;
            case Kind.Array:
                var a = new JsonArray();
                foreach (Node i in n.Items!)
                {
                    a.Add(ToJsonNode(i));
                }
                return a;
            case Kind.String:
                return JsonValue.Create(n.Text);
            case Kind.Number:
                return JsonNode.Parse(n.Text!);
            case Kind.True:
                return JsonValue.Create(true);
            case Kind.False:
                return JsonValue.Create(false);
            default:
                return null;
        }
    }

    /// <summary>
    /// The text the chain hashes: the value as Python's json.dumps(value, sort_keys=True, separators=(",", ":")) writes it,
    /// leaving out the object's own key <paramref name="without"/> (keys sorted by code point at every level, no white
    /// space, ASCII only, floats as Python writes them).
    /// </summary>
    internal static string Canonical(Node n, string? without)
    {
        var sb = new StringBuilder();
        Write(n, without, sb);
        return sb.ToString();
    }

    private static void Write(Node n, string? without, StringBuilder o)
    {
        switch (n.Type)
        {
            case Kind.Object:
                // a key given twice keeps its last value, as Python's json does
                var fields = new SortedDictionary<string, Node>(ByCodePoint);
                foreach (KeyValuePair<string, Node> f in n.Fields!)
                {
                    if (!string.Equals(f.Key, without, StringComparison.Ordinal))
                    {
                        fields[f.Key] = f.Value;
                    }
                }
                o.Append('{');
                bool first = true;
                foreach (KeyValuePair<string, Node> f in fields)
                {
                    if (!first)
                    {
                        o.Append(',');
                    }
                    first = false;
                    Quote(f.Key, o);
                    o.Append(':');
                    Write(f.Value, null, o);
                }
                o.Append('}');
                break;
            case Kind.Array:
                o.Append('[');
                for (int i = 0; i < n.Items!.Count; i++)
                {
                    if (i > 0)
                    {
                        o.Append(',');
                    }
                    Write(n.Items[i], null, o);
                }
                o.Append(']');
                break;
            case Kind.String:
                Quote(n.Text!, o);
                break;
            case Kind.Number:
                o.Append(Number(n.Text!));
                break;
            case Kind.True:
                o.Append("true");
                break;
            case Kind.False:
                o.Append("false");
                break;
            default:
                o.Append("null");
                break;
        }
    }

    private static readonly char[] FloatMarks = { '.', 'e', 'E' };

    internal static bool IsFloat(string text) => text.IndexOfAny(FloatMarks) >= 0;

    /// <summary>
    /// A JSON number as Python writes the value json.loads reads from it: a whole number's digits (0 for -0), or the
    /// float's repr (Infinity past the largest float).
    /// </summary>
    internal static string Number(string text)
    {
        if (!IsFloat(text))
        {
            return text == "-0" ? "0" : text;
        }
        return PythonFloat(double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Python's repr of a float: its shortest digits that read back as the same float, in fixed notation from 1e-4 up to
    /// below 1e16 (with ".0" for a whole number), in exponent notation (1e+16, 2.5e-07) outside.
    /// </summary>
    internal static string PythonFloat(double f)
    {
        if (double.IsNaN(f))
        {
            return "NaN";
        }
        if (double.IsInfinity(f))
        {
            return f > 0 ? "Infinity" : "-Infinity";
        }
        if (f == 0)
        {
            return double.IsNegative(f) ? "-0.0" : "0.0";
        }
        (string digits, int point) = Shortest(Math.Abs(f));
        int n = digits.Length;
        string t;
        if (point <= -4 || point > 16)
        {
            int exp = point - 1;
            t = (n == 1 ? digits : digits[0] + "." + digits.Substring(1)) + "e" + (exp < 0 ? "-" : "+")
                + Math.Abs(exp).ToString("00", CultureInfo.InvariantCulture);
        }
        else if (point <= 0)
        {
            t = "0." + new string('0', -point) + digits;
        }
        else if (point >= n)
        {
            t = digits + new string('0', point - n) + ".0";
        }
        else
        {
            t = digits.Substring(0, point) + "." + digits.Substring(point);
        }
        return f < 0 ? "-" + t : t;
    }

    /// <summary>
    /// The shortest digits of a positive float that read back as it, and where its point goes (the value is 0.DIGITS
    /// times 10 to the point), as Python's repr finds them: the fewest digits, and of those the nearest. At each length
    /// the nearest decimal is tried ("E" formatting rounds correctly), and, when it falls below the float, the next one
    /// up, which a power of two's narrower gap below can make the only one that reads back.
    /// </summary>
    private static (string Digits, int Point) Shortest(double f)
    {
        for (int p = 1; p <= 17; p++)
        {
            (string d, int e) = Decimal(f.ToString("E" + (p - 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
            double near = Read(d, e);
            if (near == f)
            {
                return Trimmed(d, e);
            }
            if (near < f)
            {
                (string u, int ue) = Up(d, e);
                if (Read(u, ue) == f)
                {
                    return Trimmed(u, ue);
                }
            }
        }
        (string d17, int e17) = Decimal(f.ToString("E16", CultureInfo.InvariantCulture));
        return Trimmed(d17, e17);
    }

    /// <summary>The digits of "d.dddE+xxx" and the power of ten of its first digit.</summary>
    private static (string Digits, int Exp) Decimal(string s)
    {
        int e = s.IndexOf('E');
        return (s.Substring(0, e).Replace(".", "", StringComparison.Ordinal), int.Parse(s.Substring(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture));
    }

    private static double Read(string digits, int exp) =>
        double.Parse(digits + "E" + (exp - digits.Length + 1).ToString(CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>The decimal one unit up in its last digit (999 is 1000, one power of ten up, kept at its length).</summary>
    private static (string Digits, int Exp) Up(string d, int e)
    {
        BigInteger v = BigInteger.Parse(d, CultureInfo.InvariantCulture) + 1;
        string u = v.ToString(CultureInfo.InvariantCulture);
        return u.Length > d.Length ? (u.Substring(0, d.Length), e + 1) : (u, e);
    }

    private static (string Digits, int Point) Trimmed(string d, int e)
    {
        string t = d.TrimEnd('0');
        return (t.Length == 0 ? "0" : t, e + 1);
    }

    /// <summary>
    /// A string as Python's json.dumps writes it with ensure_ascii: \" \\ \b \f \n \r \t, space to ~ as they are, every
    /// other UTF-16 unit as \uXXXX in lowercase hex (so a character past U+FFFF is its surrogate pair).
    /// </summary>
    internal static void Quote(string v, StringBuilder o)
    {
        o.Append('"');
        foreach (char c in v)
        {
            switch (c)
            {
                case '"': o.Append("\\\""); break;
                case '\\': o.Append("\\\\"); break;
                case '\b': o.Append("\\b"); break;
                case '\f': o.Append("\\f"); break;
                case '\n': o.Append("\\n"); break;
                case '\r': o.Append("\\r"); break;
                case '\t': o.Append("\\t"); break;
                default:
                    if (c >= 0x20 && c <= 0x7e)
                    {
                        o.Append(c);
                    }
                    else
                    {
                        o.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    break;
            }
        }
        o.Append('"');
    }

    internal static int CompareCodePoints(string? a, string? b)
    {
        a ??= "";
        b ??= "";
        int i = 0;
        int j = 0;
        while (i < a.Length && j < b.Length)
        {
            int ca = CodePointAt(a, i, out int na);
            int cb = CodePointAt(b, j, out int nb);
            if (ca != cb)
            {
                return ca.CompareTo(cb);
            }
            i += na;
            j += nb;
        }
        return (a.Length - i).CompareTo(b.Length - j);
    }

    private static int CodePointAt(string s, int i, out int units)
    {
        if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
        {
            units = 2;
            return char.ConvertToUtf32(s[i], s[i + 1]);
        }
        units = 1;
        return s[i];
    }

    // -- the reader ---------------------------------------------------------------------------------------------------

    private void Space()
    {
        while (_pos < _s.Length && (_s[_pos] == ' ' || _s[_pos] == '\t' || _s[_pos] == '\n' || _s[_pos] == '\r'))
        {
            _pos++;
        }
    }

    private char At(int i) => i < _s.Length ? _s[i] : '\0';

    private static string Where(int i) => i.ToString(CultureInfo.InvariantCulture);

    private Node Value(int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidException("nested deeper than " + MaxDepth.ToString(CultureInfo.InvariantCulture));
        }
        Space();
        int from = _pos;
        if (_pos >= _s.Length)
        {
            throw new InvalidException("no JSON value at character " + Where(_pos));
        }
        switch (_s[_pos])
        {
            case '{':
                return ObjectAt(from, depth);
            case '[':
                return ArrayAt(from, depth);
            case '"':
                string v = StringAt();
                return new Node(Kind.String, from, _pos, null, null, v);
            case 't':
                return Word("true", Kind.True, from);
            case 'f':
                return Word("false", Kind.False, from);
            case 'n':
                return Word("null", Kind.Null, from);
            default:
                return NumberAt(from);
        }
    }

    private Node ObjectAt(int from, int depth)
    {
        _pos++;
        var fields = new List<KeyValuePair<string, Node>>();
        Space();
        if (At(_pos) == '}')
        {
            _pos++;
            return new Node(Kind.Object, from, _pos, fields, null, null);
        }
        while (true)
        {
            Space();
            if (_pos >= _s.Length || _s[_pos] != '"')
            {
                throw new InvalidException("an object key must be a string, at character " + Where(_pos));
            }
            string key = StringAt();
            Space();
            if (_pos >= _s.Length || _s[_pos] != ':')
            {
                throw new InvalidException("expected : at character " + Where(_pos));
            }
            _pos++;
            fields.Add(new KeyValuePair<string, Node>(key, Value(depth + 1)));
            Space();
            bool end = _pos >= _s.Length;
            char c = At(_pos);
            _pos++;
            if (!end && c == '}')
            {
                return new Node(Kind.Object, from, _pos, fields, null, null);
            }
            if (end || c != ',')
            {
                throw new InvalidException("expected , or } at character " + Where(_pos - 1));
            }
        }
    }

    private Node ArrayAt(int from, int depth)
    {
        _pos++;
        var items = new List<Node>();
        Space();
        if (At(_pos) == ']')
        {
            _pos++;
            return new Node(Kind.Array, from, _pos, null, items, null);
        }
        while (true)
        {
            items.Add(Value(depth + 1));
            Space();
            bool end = _pos >= _s.Length;
            char c = At(_pos);
            _pos++;
            if (!end && c == ']')
            {
                return new Node(Kind.Array, from, _pos, null, items, null);
            }
            if (end || c != ',')
            {
                throw new InvalidException("expected , or ] at character " + Where(_pos - 1));
            }
        }
    }

    private Node Word(string w, Kind kind, int from)
    {
        if (string.CompareOrdinal(_s, _pos, w, 0, w.Length) != 0)
        {
            throw new InvalidException("no JSON value at character " + Where(_pos));
        }
        _pos += w.Length;
        return new Node(kind, from, _pos, null, null, null);
    }

    private static bool IsDigit(char c) => c >= '0' && c <= '9';

    /// <summary>-?(0|[1-9][0-9]*)(.[0-9]+)?([eE][-+]?[0-9]+)?, as JSON writes a number.</summary>
    private Node NumberAt(int from)
    {
        int i = _pos;
        if (At(i) == '-')
        {
            i++;
        }
        if (i < _s.Length && _s[i] == '0')
        {
            i++;
        }
        else if (i < _s.Length && _s[i] >= '1' && _s[i] <= '9')
        {
            while (i < _s.Length && IsDigit(_s[i]))
            {
                i++;
            }
        }
        else
        {
            throw new InvalidException("no JSON value at character " + Where(_pos));
        }
        if (i < _s.Length && _s[i] == '.')
        {
            int d = ++i;
            while (i < _s.Length && IsDigit(_s[i]))
            {
                i++;
            }
            if (i == d)
            {
                throw new InvalidException("a number with no digit after its point, at character " + Where(_pos));
            }
        }
        if (i < _s.Length && (_s[i] == 'e' || _s[i] == 'E'))
        {
            i++;
            if (i < _s.Length && (_s[i] == '+' || _s[i] == '-'))
            {
                i++;
            }
            int d = i;
            while (i < _s.Length && IsDigit(_s[i]))
            {
                i++;
            }
            if (i == d)
            {
                throw new InvalidException("a number with no digit in its exponent, at character " + Where(_pos));
            }
        }
        string text = _s.Substring(_pos, i - _pos);
        _pos = i;
        return new Node(Kind.Number, from, _pos, null, null, text);
    }

    /// <summary>A string's characters, its escapes read as Python's json reads them (a lone surrogate stays as it is).</summary>
    private string StringAt()
    {
        var o = new StringBuilder();
        _pos++;
        while (true)
        {
            if (_pos >= _s.Length)
            {
                throw new InvalidException("a string that does not end");
            }
            char c = _s[_pos];
            if (c == '"')
            {
                _pos++;
                return o.ToString();
            }
            if (c == '\\')
            {
                char e = At(_pos + 1);
                _pos += 2;
                switch (e)
                {
                    case '"':
                    case '\\':
                    case '/':
                        o.Append(e);
                        break;
                    case 'b': o.Append('\b'); break;
                    case 'f': o.Append('\f'); break;
                    case 'n': o.Append('\n'); break;
                    case 'r': o.Append('\r'); break;
                    case 't': o.Append('\t'); break;
                    case 'u':
                        o.Append((char)Hex4(_pos));
                        _pos += 4;
                        break;
                    default:
                        throw new InvalidException("a bad escape at character " + Where(_pos - 2));
                }
                continue;
            }
            if (c < 0x20)
            {
                throw new InvalidException("a control character in a string, at character " + Where(_pos));
            }
            o.Append(c);
            _pos++;
        }
    }

    private int Hex4(int i)
    {
        if (i + 4 > _s.Length)
        {
            throw new InvalidException("a bad \\u escape at character " + Where(i - 2));
        }
        int v = 0;
        for (int k = i; k < i + 4; k++)
        {
            char c = _s[k];
            int d = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : c >= 'A' && c <= 'F' ? c - 'A' + 10 : -1;
            if (d < 0)
            {
                throw new InvalidException("a bad \\u escape at character " + Where(i - 2));
            }
            v = v * 16 + d;
        }
        return v;
    }
}
