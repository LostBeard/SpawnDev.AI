using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using static SpawnDev.AI.Server.Json.TextRule;

namespace SpawnDev.AI.Server.Json;

/// <summary>A JSON schema that this server cannot hold a model to. The message says which part of it.</summary>
public sealed class JsonSchemaException(string message) : Exception(message);

/// <summary>
/// The rules of JSON, and of the JSON that a schema asks for, as <see cref="TextRule"/>s.
/// </summary>
/// <remarks>
/// <para>Held to: <c>type</c> (also several), <c>properties</c>, <c>required</c>, <c>additionalProperties</c>, <c>items</c>, <c>prefixItems</c>,
/// <c>minItems</c>, <c>maxItems</c>, <c>enum</c>, <c>const</c>, <c>pattern</c> and <c>format</c> (<see cref="TextPattern"/>), <c>minLength</c>, <c>maxLength</c>, the limits of an integer, <c>anyOf</c>,
/// <c>oneOf</c>, <c>allOf</c>, <c>$ref</c> inside the schema and <c>nullable</c>. The properties come in the order of the schema. An object that names
/// its properties has no others unless <c>additionalProperties</c> says so.</para>
/// <para>What limits a value but not its form (<c>multipleOf</c>, the limits of a number, <c>uniqueItems</c>) is not
/// held to: <see cref="NotHeldTo"/> names it. What changes the form in a way that is not listed here is refused.</para>
/// <para>Between two parts of the text there is nothing, one space, or a new line with its indentation: a model that may write any amount of
/// white space can go on with it for ever.</para>
/// </remarks>
internal sealed class JsonRules
{
    private static readonly TextRule Space = Or(Nothing, Text(" "), Then(Text("\n"), Times(OneOf(" \t"), 0, 64)));
    private static readonly TextRule Digit = OneOf("0123456789"), Hex = OneOf("0123456789abcdefABCDEF"), Quote = Text("\""), Tail = Bytes((0x80, 0xBF));
    private static readonly TextRule Escape = Then(Text("\\"), Or(OneOf("\"\\/bfnrt"), Then(Text("u"), Or(
        Then(OneOf("0123456789abcefABCEF"), Hex, Hex, Hex), Then(OneOf("dD"), OneOf("01234567"), Hex, Hex),
        Then(OneOf("dD"), OneOf("89abAB"), Hex, Hex, Text("\\u"), OneOf("dD"), OneOf("cdefCDEF"), Hex, Hex)))));   // two halves of one character
    // one character that is not ASCII, as UTF-8 allows it
    private static readonly TextRule Beyond = Or(Then(Bytes((0xC2, 0xDF)), Tail), Then(Text([0xE0]), Bytes((0xA0, 0xBF)), Tail),
        Then(Bytes((0xE1, 0xEC), (0xEE, 0xEF)), Tail, Tail), Then(Text([0xED]), Bytes((0x80, 0x9F)), Tail), Then(Text([0xF0]), Bytes((0x90, 0xBF)), Tail, Tail),
        Then(Bytes((0xF1, 0xF3)), Tail, Tail, Tail), Then(Text([0xF4]), Bytes((0x80, 0x8F)), Tail, Tail));
    private static readonly TextRule Character = Or(Bytes((0x20, 0x21), (0x23, 0x5B), (0x5D, 0x7F)), Escape, Beyond);
    private static readonly TextRule AnyString = Then(Quote, Times(Character, 0), Quote);
    private const int MostDigits = 16;   // more say nothing in a double, and a model can go on with digits for ever
    private static readonly TextRule Whole = Then(Maybe(Text("-")), Or(Text("0"), Then(OneOf("123456789"), Times(Digit, 0, MostDigits - 1))));
    private static readonly TextRule Number = Then(Whole, Maybe(Then(Text("."), Times(Digit, 1, MostDigits))), Maybe(Then(OneOf("eE"), Maybe(OneOf("+-")), Times(Digit, 1, 2))));
    private static readonly TextRule Boolean = Or(Text("true"), Text("false")), Null = Text("null");
    private static readonly TextRule AnyObject, AnyArray, AnyValue;

    static JsonRules()
    {
        var value = new Later();
        AnyObject = Object([], value);
        AnyArray = Array([], value, 0, NoLimit);
        AnyValue = Or(AnyObject, AnyArray, AnyString, Number, Boolean, Null);
        value.Rule = AnyValue;
        AnyText = Whitespaced(AnyObject);
    }

    /// <summary>Any JSON object: what "answer in JSON" without a schema means.</summary>
    public static TextRule AnyText { get; }

    // what stands between a model's reasoning and its answer: some lines, mostly
    private static TextRule Whitespaced(TextRule rule) => Then(Times(OneOf(" \t\r\n"), 0, 8), rule);

    private readonly JsonElement _root;
    private readonly Dictionary<string, Later> _named = [];
    private readonly SortedSet<string> _notHeldTo = [];

    /// <summary>The parts of the schema that the text is not held to, such as <c>multipleOf</c>.</summary>
    public IReadOnlyCollection<string> NotHeldTo => _notHeldTo;

    /// <summary>The rule for a text that <paramref name="schema"/> allows.</summary>
    public TextRule Rule { get; }

    public JsonRules(JsonElement schema)
    {
        _root = schema;
        TextRule rule;
        try { rule = Of(schema, "the schema"); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KeyNotFoundException) { throw new JsonSchemaException($"this is not a valid JSON schema: {e.Message}"); }
        var start = new TextWalker(rule).Start;
        if (start.MustEnd) throw new JsonSchemaException("no JSON fits this schema");
        Rule = Whitespaced(rule);
    }

    private static readonly string[] Values = ["multipleOf", "uniqueItems"];
    private static readonly string[] Forms = ["not", "if", "then", "else", "patternProperties", "propertyNames", "dependentRequired", "dependentSchemas", "dependencies",
        "contains", "minContains", "maxContains", "unevaluatedProperties", "unevaluatedItems", "minProperties", "maxProperties", "$dynamicRef", "$recursiveRef"];

    private TextRule Of(JsonElement schema, string where)
    {
        if (schema.ValueKind == JsonValueKind.True) return AnyValue;
        if (schema.ValueKind != JsonValueKind.Object) throw new JsonSchemaException($"{where} is not a JSON schema");
        foreach (var form in Forms) if (schema.TryGetProperty(form, out _)) throw new JsonSchemaException($"'{form}' in {where} is not supported");
        foreach (var value in Values) if (schema.TryGetProperty(value, out var given) && given.ValueKind != JsonValueKind.False) _notHeldTo.Add(value);

        if (schema.TryGetProperty("nullable", out var nullable) && nullable.ValueKind == JsonValueKind.True) return Or(Without(schema, where, "nullable"), Null);
        if (schema.TryGetProperty("$ref", out var reference)) return Named(reference.GetString() ?? "", where);
        if (schema.TryGetProperty("const", out var constant)) return Literal(constant);
        if (schema.TryGetProperty("enum", out var allowed))
        {
            if (allowed.ValueKind != JsonValueKind.Array || allowed.GetArrayLength() == 0) throw new JsonSchemaException($"'enum' in {where} names no values");
            return Or(allowed.EnumerateArray().Select(Literal).ToArray());
        }
        if (schema.TryGetProperty("allOf", out var all)) return Of(Together(schema, all, where), where);
        foreach (var choice in new[] { "anyOf", "oneOf" })
            if (schema.TryGetProperty(choice, out var options))
            {
                if (options.ValueKind != JsonValueKind.Array || options.GetArrayLength() == 0) throw new JsonSchemaException($"'{choice}' in {where} has no options");
                // "properties" beside "anyOf" counts for each of the options
                bool shared = schema.EnumerateObject().Any(p => p.Name != choice && !Says(p.Name));
                return Or(options.EnumerateArray().Select((option, i) => Of(shared ? Merge([Drop(schema, choice), option], where) : option, $"{where}, {choice} {i + 1}")).ToArray());
            }
        if (!schema.TryGetProperty("type", out var type))
            return OfType(schema.TryGetProperty("properties", out _) || schema.TryGetProperty("additionalProperties", out _) ? "object"
                : schema.TryGetProperty("items", out _) || schema.TryGetProperty("prefixItems", out _) ? "array"
                : schema.TryGetProperty("minLength", out _) || schema.TryGetProperty("maxLength", out _) || schema.TryGetProperty("pattern", out _) ? "string"
                : schema.TryGetProperty("minimum", out _) || schema.TryGetProperty("maximum", out _) ? "number" : "any", schema, where);
        if (type.ValueKind == JsonValueKind.Array) return Or(type.EnumerateArray().Select(t => OfType(t.GetString(), schema, where)).ToArray());
        return OfType(type.GetString(), schema, where);
    }

    // words that describe a schema and allow nothing more or less
    private static bool Says(string name) => name is "title" or "description" or "default" or "examples" or "example" or "deprecated" or "readOnly" or "writeOnly"
        or "$schema" or "$id" or "$defs" or "definitions" or "$comment" or "$anchor" or "discriminator" or "strict" or "type";

    private TextRule OfType(string? type, JsonElement schema, string where)
    {
        switch (type)
        {
            case "any": return AnyValue;
            case "null": return Null;
            case "boolean": return Boolean;
            case "string":
                int least = Count(schema, "minLength", where) ?? 0, most = Count(schema, "maxLength", where) ?? NoLimit;
                if (least > most) throw new JsonSchemaException($"'minLength' in {where} is more than 'maxLength'");
                string? pattern = schema.TryGetProperty("pattern", out var asked) ? asked.GetString() : null, format = schema.TryGetProperty("format", out var kind) ? kind.GetString() : null;
                if (format != null && (pattern != null || TextPattern.OfFormat(format) == null)) _notHeldTo.Add($"format {format}");
                pattern ??= TextPattern.OfFormat(format);
                if (pattern == null) return least == 0 && most == NoLimit ? AnyString : Then(Quote, Times(Character, least, most), Quote);
                if (least != 0 || most != NoLimit) _notHeldTo.Add("the length of a string with a pattern");
                return Then(Quote, TextPattern.Read(pattern, where), Quote);
            case "number":
                foreach (var limit in new[] { "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum" }) if (schema.TryGetProperty(limit, out _)) _notHeldTo.Add($"{limit} of a number");
                return Number;
            case "integer":
                var (low, high) = (Limit(schema, "minimum", "exclusiveMinimum", 1, where), Limit(schema, "maximum", "exclusiveMaximum", -1, where));
                if (low > high) throw new JsonSchemaException($"no integer in {where} fits its limits");
                return low == null && high == null ? Whole : Between(low, high);
            case "array":
                var first = schema.TryGetProperty("prefixItems", out var prefix) ? prefix.EnumerateArray().Select((item, i) => Of(item, $"{where}, item {i + 1}")).ToArray() : [];
                TextRule? items = AnyValue;
                if (schema.TryGetProperty("items", out var item)) items = item.ValueKind == JsonValueKind.False ? null : Of(item, $"the items of {where}");
                int fewest = Count(schema, "minItems", where) ?? 0, greatest = Count(schema, "maxItems", where) ?? NoLimit;
                if (items == null && greatest > first.Length) greatest = first.Length;
                if (fewest > greatest) throw new JsonSchemaException($"{where} asks for {fewest} items and allows {greatest}");
                return Array(first, items, fewest, greatest);
            case "object":
                var required = schema.TryGetProperty("required", out var names) ? names.EnumerateArray().Select(n => n.GetString() ?? "").ToHashSet() : [];
                var properties = new List<(string Name, TextRule Value, bool Required)>();
                if (schema.TryGetProperty("properties", out var given))
                    foreach (var property in given.EnumerateObject())
                    {
                        if (property.Value.ValueKind == JsonValueKind.False) continue;
                        properties.Add((property.Name, Of(property.Value, $"'{property.Name}'"), required.Remove(property.Name)));
                    }
                bool open = !schema.TryGetProperty("additionalProperties", out var others);
                var other = open ? (properties.Count == 0 && !schema.TryGetProperty("properties", out _) ? AnyValue : null)
                    : others.ValueKind == JsonValueKind.False ? null : Of(others, $"the other properties of {where}");
                foreach (var name in required) properties.Add((name, other ?? AnyValue, true));   // required, and described nowhere
                return Object(properties, other);
            default: throw new JsonSchemaException($"type '{type}' in {where} is not known");
        }
    }

    private static TextRule Object(IReadOnlyList<(string Name, TextRule Value, bool Required)> properties, TextRule? other)
    {
        TextRule comma = Then(Space, Text(","), Space), colon = Then(Space, Text(":"), Space);
        TextRule Member(TextRule name, TextRule value) => Then(name, colon, value);
        // from the last property to the first: what can follow when a property has been written already, and when none has
        TextRule after = Nothing, first = Nothing;
        if (other != null)
        {
            var more = Member(OtherName(properties.Select(p => p.Name)), other);
            after = Times(Then(comma, more), 0);
            first = Maybe(Then(more, after));
        }
        for (int i = properties.Count - 1; i >= 0; i--)
        {
            var (name, value, required) = properties[i];
            var member = Member(Text(Written(name)), value);
            TextRule with = Then(comma, member, after), start = Then(member, after);
            first = required ? start : Or(start, first);
            after = required ? with : Or(with, after);
        }
        return Then(Text("{"), Space, first, Space, Text("}"));
    }

    /// <summary>The name of a property that is none of <paramref name="taken"/>.</summary>
    private static TextRule OtherName(IEnumerable<string> taken)
    {
        var names = taken.Select(Written).Select(w => w[1..^1]).ToArray();
        if (names.Length == 0) return AnyString;
        TextRule After(string[] left)   // what remains of the names that begin as this one does
        {
            if (left.Length == 0) return Then(Times(Character, 0), Quote);
            var options = new List<TextRule>();
            if (!left.Contains("")) options.Add(Quote);
            var next = left.Where(n => n != "").GroupBy(n => n[0]).ToArray();
            var other = Enumerable.Range(0x20, 0x60).Where(c => c is not ('"' or '\\') && !next.Any(g => g.Key == c)).Select(c => (c, c)).ToArray();
            options.Add(Then(Bytes(other), Times(Character, 0), Quote));
            // A taken name with \ at this place: another one can have \ and another sign here, but not \u (none of the names above is written with it)
            if (next.FirstOrDefault(g => g.Key is '\\') is { } escaped)
            {
                var signs = escaped.GroupBy(n => n[1]).ToArray();
                var free = string.Concat("\"\\/bfnrt".Where(c => !signs.Any(s => s.Key == c)));
                if (free.Length > 0) options.Add(Then(Text("\\"), OneOf(free), Times(Character, 0), Quote));
                foreach (var sign in signs) if (sign.Key != 'u') options.Add(Then(Text("\\" + sign.Key), After(sign.Select(n => n[2..]).ToArray())));
            }
            else options.Add(Then(Escape, Times(Character, 0), Quote));
            // beyond ASCII: no other name begins like a taken one up to there and goes on with such a character
            if (!next.Any(g => g.Key > 0x7F)) options.Add(Then(Beyond, Times(Character, 0), Quote));
            foreach (var group in next) if (group.Key is < (char)0x80 and not '\\') options.Add(Then(Text(group.Key.ToString()), After(group.Select(n => n[1..]).ToArray())));
            return Or(options.ToArray());
        }
        return Then(Quote, After(names));
    }

    private static TextRule Array(TextRule[] first, TextRule? items, int least, int most)
    {
        TextRule comma = Then(Space, Text(","), Space);
        // the items after the described ones
        int restLeast = Math.Max(0, least - first.Length), restMost = most == NoLimit ? NoLimit : Math.Max(0, most - first.Length);
        TextRule rest = items == null || restMost == 0 ? Nothing : Times(Then(comma, items), restLeast, restMost);
        TextRule inside;
        if (first.Length == 0)
        {
            if (items == null || most == 0) return Then(Text("["), Space, Text("]"));
            var some = Then(items, Times(Then(comma, items), Math.Max(0, least - 1), most == NoLimit ? NoLimit : most - 1));
            inside = least == 0 ? Maybe(some) : some;
        }
        else
        {
            inside = rest;
            for (int i = first.Length - 1; i >= 0; i--)
            {
                if (i >= most) { inside = Nothing; continue; }
                var with = i == 0 ? Then(first[i], inside) : Then(comma, first[i], inside);
                inside = i >= least ? Maybe(with) : with;
            }
        }
        return Then(Text("["), Space, inside, Space, Text("]"));
    }

    /// <summary>The integers from <paramref name="low"/> to <paramref name="high"/>; null has no limit but the number of digits.</summary>
    private static TextRule Between(long? low, long? high)
    {
        long most = 9_999_999_999_999_999;   // MostDigits nines
        long from = Math.Max(low ?? -most, -most), to = Math.Min(high ?? most, most);
        var options = new List<TextRule>();
        if (from < 0) options.Add(Then(Text("-"), Digits(Math.Max(1, -to), -from)));
        if (to >= 0) options.Add(Digits(Math.Max(0, from), to));
        return Or(options.ToArray());
    }

    // The numbers from low to high, both at least 0, written without a leading zero
    private static TextRule Digits(long low, long high)
    {
        var options = new List<TextRule>();
        for (long start = low; start <= high;)
        {
            int length = start.ToString(CultureInfo.InvariantCulture).Length;
            long end = Math.Min(high, length >= 18 ? long.MaxValue : Power(length) - 1);
            options.Add(Same(start.ToString(CultureInfo.InvariantCulture), end.ToString(CultureInfo.InvariantCulture)));
            start = end + 1;
        }
        return Or(options.ToArray());
        static long Power(int n) { long p = 1; while (n-- > 0) p *= 10; return p; }
        // numbers of the same length
        static TextRule Same(string a, string b)
        {
            if (a.Length == 0) return Nothing;
            if (a.All(c => c == '0') && b.All(c => c == '9')) return Times(Digit, a.Length, a.Length);
            if (a[0] == b[0]) return Then(Text(a[..1]), Same(a[1..], b[1..]));
            var parts = new List<TextRule> { Then(Text(a[..1]), Same(a[1..], new string('9', a.Length - 1))) };
            if (b[0] - a[0] > 1) parts.Add(Then(Bytes((a[0] + 1, b[0] - 1)), Times(Digit, a.Length - 1, a.Length - 1)));
            parts.Add(Then(Text(b[..1]), Same(new string('0', a.Length - 1), b[1..])));
            return Or(parts.ToArray());
        }
    }

    private static long? Limit(JsonElement schema, string name, string exclusive, int inward, string where)
    {
        decimal? Read(string n) => !schema.TryGetProperty(n, out var v) ? null
            : v.ValueKind == JsonValueKind.Number ? v.TryGetDecimal(out var d) ? d : v.GetDouble() > 0 ? decimal.MaxValue : decimal.MinValue
            : v.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null ? null : throw new JsonSchemaException($"'{n}' in {where} is not a number");
        decimal? limit = Read(name), beyond = Read(exclusive);
        bool old = schema.TryGetProperty(exclusive, out var flag) && flag.ValueKind == JsonValueKind.True;   // draft 4: "exclusiveMinimum": true
        decimal? whole = limit is { } l ? (inward > 0 ? Math.Ceiling(l) : Math.Floor(l)) : null;
        if (old && whole == limit) whole += inward;
        if (beyond is { } b) { var next = inward > 0 ? Math.Floor(b) + 1 : Math.Ceiling(b) - 1; whole = whole is { } w ? (inward > 0 ? Math.Max(w, next) : Math.Min(w, next)) : next; }
        return whole is { } value ? (long)Math.Clamp(value, -1_000_000_000_000_000_000m, 1_000_000_000_000_000_000m) : null;
    }

    private static int? Count(JsonElement schema, string name, string where)
    {
        if (!schema.TryGetProperty(name, out var given) || given.ValueKind == JsonValueKind.Null) return null;
        if (given.ValueKind == JsonValueKind.Number && given.TryGetDouble(out var count) && count >= 0 && count == Math.Floor(count)) return count >= int.MaxValue ? NoLimit : (int)count;
        throw new JsonSchemaException($"'{name}' in {where} is not a whole number");
    }

    private TextRule Named(string reference, string where)
    {
        if (_named.TryGetValue(reference, out var known)) return known;
        var target = Resolve(reference, where);
        var later = _named[reference] = new Later();
        later.Rule = Of(target, $"'{reference}'");
        return later;
    }

    private TextRule Without(JsonElement schema, string where, string name) => Of(Drop(schema, name), where);

    private static JsonElement Drop(JsonElement schema, string name) =>
        JsonSerializer.SerializeToElement(schema.EnumerateObject().Where(p => p.Name != name).ToDictionary(p => p.Name, p => p.Value));

    private JsonElement Together(JsonElement schema, JsonElement all, string where)
    {
        if (all.ValueKind != JsonValueKind.Array || all.GetArrayLength() == 0) throw new JsonSchemaException($"'allOf' in {where} has no parts");
        return Merge([Drop(schema, "allOf"), .. all.EnumerateArray()], where);
    }

    // One schema that asks for what all of them ask for
    private JsonElement Merge(IEnumerable<JsonElement> parts, string where)
    {
        var merged = new Dictionary<string, JsonElement>();
        int follow = 0;
        foreach (var given in parts)
        {
            var part = given;
            while (part.ValueKind == JsonValueKind.Object && part.TryGetProperty("$ref", out var reference))
            {
                if (++follow > 64) throw new JsonSchemaException($"'$ref' in {where} leads in a circle");
                part = Resolve(reference.GetString() ?? "", where);
            }
            if (part.ValueKind == JsonValueKind.True) continue;
            if (part.ValueKind != JsonValueKind.Object) throw new JsonSchemaException($"a part of {where} is not a JSON schema");
            if (part.TryGetProperty("allOf", out var nested)) part = Together(part, nested, where);
            foreach (var property in part.EnumerateObject())
            {
                if (!merged.TryGetValue(property.Name, out var before) || JsonElement.DeepEquals(before, property.Value) || (Says(property.Name) && property.Name != "type"))
                    merged[property.Name] = property.Value;
                else if (property.Name == "required")
                    merged["required"] = JsonSerializer.SerializeToElement(before.EnumerateArray().Concat(property.Value.EnumerateArray()).Select(n => n.GetString()).Distinct());
                else if (property.Name == "properties")
                {
                    var both = before.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
                    foreach (var p in property.Value.EnumerateObject()) both[p.Name] = both.TryGetValue(p.Name, out var twice) ? Merge([twice, p.Value], $"'{p.Name}'") : p.Value;
                    merged["properties"] = JsonSerializer.SerializeToElement(both);
                }
                else throw new JsonSchemaException($"'{property.Name}' is given twice for {where}, with different values");
            }
        }
        return JsonSerializer.SerializeToElement(merged);
    }

    private JsonElement Resolve(string reference, string where)
    {
        var target = _root;
        if (!reference.StartsWith('#')) throw new JsonSchemaException($"'$ref' in {where} leads out of the schema: {reference}");
        foreach (var step in reference[1..].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Uri.UnescapeDataString(step).Replace("~1", "/").Replace("~0", "~");
            if (target.ValueKind == JsonValueKind.Object && target.TryGetProperty(name, out var inside)) target = inside;
            else if (target.ValueKind == JsonValueKind.Array && int.TryParse(name, out int index) && index >= 0 && index < target.GetArrayLength()) target = target[index];
            else throw new JsonSchemaException($"'$ref' in {where} leads nowhere: {reference}");
        }
        return target;
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static string Written(string text) => JsonSerializer.Serialize(text, Plain);
    private static TextRule Literal(JsonElement value) => Text(JsonSerializer.Serialize(value, Plain));
}
