using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Sockless.Nexus.Integrations.TpLink;

/// <summary>
/// The values that a page of the switch hands to its own script, such as <c>var all_info = {state:[1,1,0]};</c>. They are only read,
/// never run. Texts in them can hold anything a person typed, so it counts quotes and brackets instead of looking for an end.
/// </summary>
public sealed partial class SwitchPage
{
    private const int MaxDepth = 8;
    private readonly Dictionary<string, object> _values = [];
    private readonly string _text;
    private int _at;

    private SwitchPage(string text) => _text = text;

    public static SwitchPage Read(string html)
    {
        var page = new SwitchPage(html);
        while (Variable().Match(html, page._at) is { Success: true } found)
        {
            page._at = found.Index + found.Length;
            try
            {
                if (page.Value(0) is { } value)
                    page._values.TryAdd(found.Groups[1].Value, value);
            }
            catch (FormatException)
            {
                // Something for its own use, such as a calculation. What is needed but missing is noticed by whoever asks for it.
            }
        }
        return page;
    }

    public bool Has(string name) => _values.ContainsKey(name);
    public int? Number(string name, string? field = null) => Find(name, field) is long number ? (int)Math.Clamp(number, int.MinValue, int.MaxValue) : null;
    public List<long> Numbers(string name, string? field = null) => Find(name, field) is List<object?> list && list.TrueForAll(x => x is long) ? [.. list.Cast<long>()] : [];
    public List<string> Texts(string name, string field) => Find(name, field) is List<object?> list && list.TrueForAll(x => x is string) ? [.. list.Cast<string>()] : [];

    private object? Find(string name, string? field)
    {
        var value = _values.GetValueOrDefault(name);
        return field is null ? value : (value as Dictionary<string, object?>)?.GetValueOrDefault(field);
    }

    private object? Value(int depth)
    {
        if (depth > MaxDepth)
            throw new FormatException();
        SkipSpace();
        if (Array().Match(_text, _at) is { Success: true } array)
        {
            _at += array.Length;
            return List(')', depth);
        }
        switch (Peek())
        {
            case '[':
                _at++;
                return List(']', depth);
            case '{':
                _at++;
                return Fields(depth);
            case '"' or '\'':
                return Quoted();
            default:
                var number = NumberText().Match(_text, _at);
                if (!number.Success)
                    throw new FormatException();
                _at += number.Length;
                var isHex = number.Value.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                return long.TryParse(isHex ? number.Value.AsSpan(2) : number.Value, isHex ? NumberStyles.AllowHexSpecifier : NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : throw new FormatException();
        }
    }

    private List<object?> List(char end, int depth)
    {
        List<object?> items = [];
        while (!Ends(end))
        {
            items.Add(Value(depth + 1));
            Separate(end);
        }
        return items;
    }

    private Dictionary<string, object?> Fields(int depth)
    {
        Dictionary<string, object?> fields = [];
        while (!Ends('}'))
        {
            var name = Peek() is '"' or '\'' ? Quoted() : Word();
            SkipSpace();
            if (Peek() != ':')
                throw new FormatException();
            _at++;
            fields[name] = Value(depth + 1);
            Separate('}');
        }
        return fields;
    }

    private bool Ends(char end)
    {
        SkipSpace();
        if (Peek() != end)
            return false;
        _at++;
        return true;
    }

    /// <summary>A comma, or nothing before the end.</summary>
    private void Separate(char end)
    {
        SkipSpace();
        if (Peek() == ',')
            _at++;
        else if (Peek() != end)
            throw new FormatException();
    }

    private string Quoted()
    {
        var (quote, text) = (_text[_at++], new StringBuilder());
        for (; Peek() != quote; _at++)
        {
            if (Peek() == '\\')
                _at++;
            text.Append(Peek());
        }
        _at++;
        return text.ToString();
    }

    private string Word()
    {
        var word = Name().Match(_text, _at);
        if (!word.Success)
            throw new FormatException();
        _at += word.Length;
        return word.Value;
    }

    private char Peek() => _at < _text.Length ? _text[_at] : throw new FormatException();

    private void SkipSpace()
    {
        while (_at < _text.Length && char.IsWhiteSpace(_text[_at]))
            _at++;
    }

    [GeneratedRegex(@"\bvar\s+(\w+)\s*=")]
    private static partial Regex Variable();

    [GeneratedRegex(@"\Gnew\s+Array\s*\(")]
    private static partial Regex Array();

    [GeneratedRegex(@"\G(0[xX][0-9a-fA-F]+|-?\d+)")]
    private static partial Regex NumberText();

    [GeneratedRegex(@"\G\w+")]
    private static partial Regex Name();
}
