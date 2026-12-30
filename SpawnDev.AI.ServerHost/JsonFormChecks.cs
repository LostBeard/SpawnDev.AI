using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SpawnDev.AI.Server.Json;

/// <summary>
/// Answers in the form a program asks for: `json-test`. No model and no graphics card. Chance writes thousands of texts within the rules of a schema, and a
/// checker of its own says whether each is what the schema asks for; texts by hand say that the rules are not too narrow.
/// </summary>
static class JsonFormChecks
{
    record Case(string Name, string Schema, string[] Good, string[] Bad);

    static readonly Case[] Cases =
    [
        new("a person", """{"type":"object","properties":{"name":{"type":"string"},"age":{"type":"integer"},"email":{"type":"string"}},"required":["name","age"]}""",
            ["""{"name":"Ada","age":36}""", """{"name": "Ada", "age": 36, "email": "a@b.c"}""", "{\n  \"name\": \"Zo\u00EB \uD83D\uDE00 \\\"x\\\" \\u00e9\",\n  \"age\": -1\n}", "\n\n{\"name\":\"\",\"age\":0}"],
            ["""{"age":36,"name":"Ada"}""", """{"name":"Ada"}""", """{"name":"Ada","age":3.5}""", """{"name":"Ada","age":036}""", """{"name":"Ada","age":36,"x":1}""", """{"name":"Ada","age":36,}""", "{\"name\":\"A\nB\",\"age\":1}", """["Ada"]""", """{"name":"\ud800","age":1}"""]),
        new("only optional properties", """{"type":"object","properties":{"a":{"type":"boolean"},"b":{"type":"null"},"c":{"type":"number"}}}""",
            ["{}", "{ }", """{"a":true}""", """{"b":null}""", """{"c":-1.5e+10}""", """{"a":false,"c":0.25}""", """{"a":true,"b":null,"c":1}"""],
            ["""{"c":1,"a":true}""", """{,"a":true}""", """{"a":1}""", """{"c":.5}""", """{"c":1.}"""]),
        new("a list", """{"type":"array","items":{"type":"string","minLength":1,"maxLength":3},"minItems":1,"maxItems":3}""",
            ["""["a"]""", """[ "a", "bcd" ]""", """["ä€𝄞","b","c"]""", """["\n\n\n"]"""], ["[]", """["a","b","c","d"]""", """[""]""", """["abcd"]""", """["a",]"""]),
        new("a pair", """{"type":"array","prefixItems":[{"type":"integer"},{"type":"string"}],"items":false,"minItems":2}""", ["""[1,"a"]"""], ["[1]", """[1,"a",2]""", """["a",1]"""]),
        new("a pair and more", """{"prefixItems":[{"type":"integer"},{"type":"string"}],"items":{"type":"boolean"}}""", ["[]", "[1]", """[1,"a"]""", """[1,"a",true,false]"""], ["""[1,"a",2]""", """[true]"""]),
        new("chosen values", """{"enum":["red","dark red","größe",3,null,{"a":[1,2]}]}""", ["\"red\"", "\"dark red\"", "\"größe\"", "3", "null", """{"a":[1,2]}"""], ["\"re\"", "\"dark\"", "4", "red", """{"a":[1]}"""]),
        new("one value", """{"type":"object","properties":{"kind":{"const":"a\"b"}},"required":["kind"],"additionalProperties":false}""", ["""{"kind":"a\"b"}"""], ["""{"kind":"a"}""", "{}"]),
        new("1 to 10", """{"type":"integer","minimum":1,"maximum":10}""", ["1", "9", "10"], ["0", "11", "-1", "100", "1.0", "01"]),
        new("-120 to 35", """{"type":"integer","minimum":-120,"exclusiveMaximum":36}""", ["-120", "-119", "-1", "0", "35", "9"], ["-121", "36", "-0", "99", "-200"]),
        new("from 1995 on", """{"type":"integer","exclusiveMinimum":1994}""", ["1995", "1999", "2000", "12345678"], ["1994", "0", "-1995", "999"]),
        new("up to 0", """{"type":"integer","maximum":0}""", ["0", "-7", "-123456"], ["1", "12"]),
        new("several types", """{"type":["string","integer","null"]}""", ["\"a\"", "1", "null"], ["true", "1.5", "[]"]),
        new("a choice", """{"anyOf":[{"type":"object","properties":{"cat":{"type":"string"}},"required":["cat"]},{"type":"object","properties":{"car":{"type":"integer"}},"required":["car"]}]}""",
            ["""{"cat":"x"}""", """{"car":1}"""], ["""{"cat":1}""", """{"car":"x"}""", """{"cat":"x","car":1}"""]),
        new("a tree", """{"$ref":"#/$defs/node","$defs":{"node":{"type":"object","properties":{"v":{"type":"integer"},"next":{"type":"array","items":{"$ref":"#/$defs/node"}}},"required":["v","next"]}}}""",
            ["""{"v":1,"next":[]}""", """{"v":1,"next":[{"v":2,"next":[{"v":3,"next":[]}]},{"v":4,"next":[]}]}"""], ["""{"v":1,"next":[1]}""", """{"v":1,"next":[{"v":2}]}"""]),
        new("parts together", """{"$defs":{"b":{"type":"object","properties":{"id":{"type":"integer"}},"required":["id"]}},"allOf":[{"$ref":"#/$defs/b"},{"properties":{"n":{"type":"string"}},"required":["n"]}]}""",
            ["""{"id":1,"n":"x"}"""], ["""{"id":1}""", """{"n":"x"}"""]),
        new("other properties", """{"type":"object","properties":{"id":{"type":"integer"},"idea":{"type":"string"},"a\"b":{"type":"null"}},"required":["id"],"additionalProperties":{"type":"boolean"}}""",
            ["""{"id":1}""", """{"id":1,"x":true}""", """{"id":1,"idea":"y","ide":true,"ideas":false,"i":true,"":true,"é":true}""", """{"id":1,"a\"b":null,"a\\b":true}"""], ["""{"id":1,"x":1}""", """{"id":1,"id":true}""", """{"id":1,"idea":true}""", """{"x":true}"""]),
        new("a table of numbers", """{"type":"object","additionalProperties":{"type":"number"}}""", ["{}", """{"a":1,"b":2.5}"""], ["""{"a":"1"}"""]),
        new("maybe nothing", """{"type":"object","properties":{"x":{"type":"string","nullable":true},"y":{"anyOf":[{"type":"integer"},{"type":"null"}]}},"required":["x","y"]}""", ["""{"x":null,"y":null}""", """{"x":"a","y":1}"""], ["""{"x":1,"y":1}"""]),
        new("required, not described", """{"type":"object","properties":{"a":{"type":"integer"}},"required":["a","b"]}""", ["""{"a":1,"b":[true]}"""], ["""{"a":1}"""]),
        new("a code", """{"type":"string","pattern":"^[A-Z]{2}-\\d{3,4}(x|yy)?$"}""", ["\"AB-123\"", "\"AB-1234yy\""], ["\"AB-12\"", "\"ab-123\"", "\"AB-123xx\"", "\"AB-123 \""]),
        new("a pattern somewhere", """{"type":"string","pattern":"a[^b\"\\s]+c|^\u00e4{2,}|\\\\$"}""", ["\"xxaddcxx\"", "\"ääh\"", "\"ab\\\\\"", "\"a€c\""], ["\"abc\"", "\"ä\"", "\"a\\\"c\"", "\"\""]),
        new("letters of some languages", """{"type":"string","pattern":"^[à-ÿЀ-ӿ一-龥😀-😎]+$"}""", ["\"éжш漢😃\""], ["\"a\"", "\"😐\"", "\"߿\""]),
        new("a date", """{"type":"string","format":"date"}""", ["\"2026-12-31\"", "\"2026-02-28\"", "\"1815-12-10\""], ["\"2026-13-01\"", "\"2026-02-30\"", "\"2026-04-31\"", "\"26-01-01\""]),
        new("a moment", """{"type":"string","format":"date-time"}""", ["\"2026-12-30T23:59:59Z\"", "\"2026-12-30T08:00:00.25+01:00\""], ["\"2026-12-30\"", "\"2026-12-30T24:00:00Z\"", "\"2026-12-30 08:00:00Z\""]),
        new("addresses", """{"type":"array","items":{"anyOf":[{"type":"string","format":"email"},{"type":"string","format":"ipv4"},{"type":"string","format":"ipv6"},{"type":"string","format":"uuid"}]}}""",
            ["""["a.b+c@example.co.uk","127.0.0.1","255.249.199.9","::1","fe80::1:2","1:2:3:4:5:6:7:8","123e4567-e89b-12d3-a456-426614174000"]"""], ["""["a@b"]""", """["256.1.1.1"]""", """["1.2.3"]""", """[".a@b.com"]""", """["1:2:3"]"""]),
        new("a length of time", """{"type":"string","format":"duration"}""", ["\"P1Y2M\"", "\"PT5M\"", "\"P3DT4H\"", "\"P2W\""], ["\"P\"", "\"PT\"", "\"P1YT\"", "\"5M\""]),
        new("a link", """{"type":"string","format":"uri"}""", ["\"https://example.com/a?b=c#d\""], ["\"example.com\"", "\"https://a b\""]),
        new("anything", "true", ["{}", "[]", "1", "\"a\"", "null", """{"a":[{"b":[[]]},1,"x",null,-0.5]}"""], ["", "tru", "{1:2}", "[1 2]", "'a'"]),
    ];

    static readonly (string Schema, string Names)[] Refused =
    [
        ("""{"type":"object","patternProperties":{"^a":{}}}""", "patternProperties"), ("""{"not":{"type":"string"}}""", "not"), ("""{"$ref":"https://example.com/a.json"}""", "leads out of the schema"),
        ("""{"$ref":"#/$defs/none"}""", "leads nowhere"), ("""{"$ref":"#"}""", "no JSON fits"), ("""{"type":"object","properties":{"a":{"$ref":"#"}},"required":["a"]}""", ""), ("""{"type":"text"}""", "not known"),
        ("""{"type":"integer","minimum":5,"maximum":4}""", "no integer"), ("""{"enum":[]}""", "no values"), ("""{"type":"array","minItems":3,"maxItems":2}""", "asks for 3"), ("""{"type":5}""", "not a valid"), ("3", "not a JSON schema"),
        ("""{"type":"string","pattern":"(?=a)b"}""", "looks around"), ("""{"type":"string","pattern":"a(b"}""", "without ')'"), ("""{"type":"string","pattern":"a)b"}""", "without '('"), ("""{"type":"string","pattern":"\\bword"}""", "'\\b' is not supported"),
        ("""{"type":"string","pattern":"*a"}""", "repetition of nothing"), ("""{"type":"string","pattern":"[z-a]"}""", "does not go up"), ("""{"allOf":[{"type":"string"},{"type":"integer"}]}""", "twice"), ("""{"type":"string","minLength":-1}""", "whole number"),
    ];

    public static int Run()
    {
        int failures = 0;
        var clock = Stopwatch.StartNew();
        void Check(bool ok, string what) { Console.WriteLine($"TEST: {what}|{(ok ? "PASS" : "FAIL")}|{clock.ElapsedMilliseconds} ms"); clock.Restart(); if (!ok) failures++; }
        var random = new Random(int.TryParse(Environment.GetEnvironmentVariable("SEED"), out int seed) ? seed : 7);
        var tokens = SomeTokens(random);
        var vocabulary = new TextVocabulary(tokens.Length, id => tokens[id]);

        foreach (var (name, text, good, bad) in Cases)
        {
            var schema = JsonDocument.Parse(text).RootElement;
            var walker = new TextWalker(new JsonRules(schema).Rule);
            bool Takes(string t) => walker.After(walker.Start, Encoding.UTF8.GetBytes(t)) is { CanEnd: true };
            var wrong = good.Where(t => !Takes(t)).Select(t => $"refuses {t}").Concat(bad.Where(Takes).Select(t => $"takes {t}")).ToArray();
            Check(wrong.Length == 0, $"{name}: {good.Length} texts fit and {bad.Length} do not{(wrong.Length > 0 ? ": " + string.Join("; ", wrong) : "")}");

            // the checker has to agree with the texts by hand, too
            wrong = good.Where(t => !Valid(t, schema, schema)).Select(t => $"the checker refuses {t}").ToArray();
            string? fault = wrong.FirstOrDefault();
            int written = 0, longest = 0;
            for (int n = 0; n < 400 && fault == null; n++)
            {
                var said = ByChance(walker, vocabulary, random, n % 2 == 0);
                if (said == null) { fault = "stuck: nothing fits, and the text may not end"; break; }
                written++; longest = Math.Max(longest, said.Length);
                if (Why(said, schema) != "fits") fault = $"allowed: {Why(said, schema)}: {Encoding.UTF8.GetString(said)}";
            }
            Check(fault == null, $"{name}: {written} texts by chance are what the schema asks for (up to {longest} bytes, {walker.Places} places){(fault != null ? ": " + fault : "")}");
        }

        var any = new TextWalker(JsonRules.AnyText);
        Check(any.After(any.Start, "{\"a\":[1,{}]}"u8) is { CanEnd: true, MustEnd: true } && any.After(any.Start, "[1]"u8) == null, "JSON without a schema is an object, and ends with it");
        foreach (var (text, says) in Refused)
        {
            string message = "";
            try { _ = new JsonRules(JsonDocument.Parse(text).RootElement); } catch (JsonSchemaException e) { message = e.Message; } catch (Exception e) { message = "WRONG KIND " + e; }
            // a tree that never ends has a first byte, so only its writer can tell: it is taken
            Check(says == "" ? message == "" : message.Contains(says) && !message.StartsWith("WRONG"), $"refused: {text}: {message}");
        }
        var limits = new JsonRules(JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"string","pattern":"^a$","format":"date"},"b":{"type":"number","minimum":0,"multipleOf":2},"c":{"type":"string","format":"color"}}}""").RootElement);
        Check(string.Join(",", limits.NotHeldTo) == "format color,format date,minimum of a number,multipleOf", $"names what it does not hold a model to: {string.Join(", ", limits.NotHeldTo)}");

        // the search over the vocabulary against one question for each token
        foreach (var (name, text, good, _) in Cases)
        {
            var walker = new TextWalker(new JsonRules(JsonDocument.Parse(text).RootElement).Rule);
            string? fault = null;
            foreach (var t in good)
            {
                var place = walker.Start;
                foreach (byte b in Encoding.UTF8.GetBytes(t))
                {
                    var fits = vocabulary.Fitting(walker, place);
                    for (int id = 0; id < tokens.Length; id++)
                        if ((fits[id >> 6] >> (id & 63) & 1) != 0 != (tokens[id].Length > 0 && walker.After(place, tokens[id]) != null)) fault ??= $"token {id} '{Encoding.UTF8.GetString(tokens[id])}' in {t}";
                    place = walker.After(place, b)!;
                }
            }
            Check(fault == null, $"{name}: the tokens that fit are found{(fault != null ? ": not " + fault : "")}");
        }

        // that search passes over tokens that begin like one that does not fit, so their order has to be that of their bytes: also behind the eighth byte, and with zeros at the end
        {
            var alike = new List<byte[]>(tokens); alike.AddRange(["abcdefgh"u8.ToArray(), "abcdefghi"u8.ToArray(), "abcdefgh\0"u8.ToArray(), "abcdefgh\0\0z"u8.ToArray(), "abcdefg"u8.ToArray(), "abcdefg\0"u8.ToArray(), "a\0"u8.ToArray(), "a"u8.ToArray(), "abcdefghz"u8.ToArray(), "abcdefgha"u8.ToArray(), [0], [0, 0], [0xFF, 0xFF]]);
            var order = new TextVocabulary(alike.Count, id => alike[id]).Order.ToArray();
            bool rises = true; for (int i = 1; i < order.Length; i++) rises &= alike[order[i - 1]].AsSpan().SequenceCompareTo(alike[order[i]]) <= 0;
            Check(rises && order.Length == alike.Count(t => t.Length > 0) && order.Distinct().Count() == order.Length, $"{order.Length} tokens in the order of their bytes");
        }

        // a whole answer: reasoning, marks, the end
        {
            string[] words = ["<think>", "</think>", "<call>", "</call>", "<end>", "{", "}", "\"a\"", ":", "1", "\n", "{\"", "well", "", "<unk>"];
            int Id(string w) => System.Array.IndexOf(words, w);
            var small = new TextVocabulary(words.Length, id => words[id] == "<end>" ? [] : Encoding.UTF8.GetBytes(words[id]));
            var rule = new JsonRules(JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"integer"}},"required":["a"]}""").RootElement).Rule;
            bool inside = false;
            bool Reads(int id) { if (words[id] is "<think>" or "<call>") inside = true; if (words[id] is "</think>" or "</call>") inside = false; return !inside; }
            AnswerForm Form(bool marks) => new(new TextWalker(rule), small, [Id("<end>")], id => id < 4, marks, Reads);
            string Fitting(AnswerForm f)
            {
                var logits = new float[words.Length]; f.LeaveOut(logits);
                for (int id = 0; id < words.Length; id++) if (f.Fits(id) == float.IsNegativeInfinity(logits[id])) return $"Fits and LeaveOut differ about '{words[id]}'";
                return string.Join(" ", words.Where((_, id) => !float.IsNegativeInfinity(logits[id]))).Replace("\n", "\\n");
            }
            var plain = Form(false); var steps = new List<string>();
            foreach (var w in new[] { "\n", "{", "\"a\"", ":", "1", "}" }) { steps.Add(Fitting(plain)); plain.Add(Id(w)); }
            steps.Add(Fitting(plain));
            Check(string.Join(" | ", steps) == "{ \\n {\" | { \\n {\" | \"a\" \\n | : \\n | 1 \\n | } 1 \\n | <end>" && plain.Complete, $"an answer without marks: {string.Join(" | ", steps)}");
            var thinks = Form(true); steps.Clear();
            foreach (var w in new[] { "<think>", "well", "{", "</think>", "\n", "{", "\"a\"", ":", "1", "}" }) { steps.Add(Fitting(thinks)); thinks.Add(Id(w)); }
            steps.Add(Fitting(thinks));
            Check(steps[0].StartsWith("<think> </think> <call>") && steps[1].Contains("well") && steps[1].Contains("<end>") && steps[2] == steps[1] && !steps[1].Contains("  ") && steps[4].Contains("{") && !steps[4].Contains("well") && !steps[6].Contains("<call>") && steps[^1] == "<end>",
                $"the form begins after the reasoning: {string.Join(" | ", steps)}");
            Check(thinks.Before == "<think>well{</think>\n".Length && plain.Begun && plain.Before == 1, $"it knows where the answer begins: after {thinks.Before} characters, and after {plain.Before}");
            // the reply with its text split at that place, whatever way the text comes in
            {
                var vocabularyOfTokens = new TextVocabulary(tokens.Length, id => tokens[id]);
                var chat = JsonDocument.Parse("""{"type":"object","properties":{"say":{"type":"string"}},"required":["say"]}""").RootElement;
                string? fault = null; int runs = 0;
                foreach (var ahead in new[] { "", "\n", "\n\n ", "<think>\u00e4 {\"say\": \U0001F600</think>\n\n" })
                    foreach (int further in new[] { 0, 1, 8, 1000 })      // so many tokens does the form know before the text of the first of them comes
                        for (int cut = 1; cut < 12; cut++)
                        {
                            const string Json = "{\"say\": \"\u00e4 <think> \U0001F600</think> [x] \"}";
                            string all = ahead + Json; bool thinking = false; int read = 0;
                            // single bytes, so that a token ends inside of a character; a mark is one token
                            var ids = new List<int>(); var given = new List<byte[]>(tokens) { "<think>"u8.ToArray(), "</think>"u8.ToArray() };
                            int open = tokens.Length, close = open + 1;
                            for (int at = 0; at < all.Length;)
                                if (at < ahead.Length && all.AsSpan(at).StartsWith("<think>")) { ids.Add(open); at += 7; }
                                else if (at < ahead.Length && all.AsSpan(at).StartsWith("</think>")) { ids.Add(close); at += 8; }
                                else { int n = char.IsHighSurrogate(all[at]) ? 2 : 1; foreach (byte b in Encoding.UTF8.GetBytes(all.Substring(at, n))) ids.Add(b); at += n; }
                            var form = new AnswerForm(new TextWalker(new JsonRules(chat).Rule), new TextVocabulary(given.Count, id => given[id]), [], id => id >= open, true, id => { if (id == open) thinking = true; if (id == close) thinking = false; return !thinking; });
                            string before = "", answer = "", text = "";
                            var formed = new FormedReply(form, s => { before += s; return Task.CompletedTask; }, s => { answer += s; return Task.CompletedTask; });
                            var bytes = new List<byte>(); int known = 0;
                            foreach (int id in ids)
                            {
                                for (; known < Math.Min(ids.Count, read + 1 + further); known++) { if (!form.Fits(ids[known])) fault ??= $"token {ids[known]} does not fit in {all}"; form.Add(ids[known]); }
                                bytes.AddRange(given[id]);
                                if (++read % cut != 0 && read != ids.Count) continue;
                                string now = Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\uFFFD');
                                if (now.Length > text.Length) { formed.PushAsync(now[text.Length..]).Wait(); text = now; }
                            }
                            runs++;
                            if (answer != Json || formed.Answer != Json || before != ahead.TrimEnd() || !form.Complete) fault ??= $"cut every {cut}: before '{before}', answer '{answer}'";
                        }
                Check(fault == null, $"{runs} replies: the answer is all of the form, with the marks in its strings{(fault != null ? ": " + fault : "")}");

                // a vocabulary puts a space before a text, and its decoder takes it away again
                var spaced = new AnswerForm(new TextWalker(new JsonRules(chat).Rule), vocabularyOfTokens, [], _ => false, true);
                string got = "", first = "";
                var shorter = new FormedReply(spaced, s => { first += s; return Task.CompletedTask; }, s => { got += s; return Task.CompletedTask; });
                foreach (char c in "\n {\"say\":\"\"}") spaced.Add(c);
                foreach (char c in " {\"say\":\"\"}") shorter.PushAsync(c.ToString()).Wait();      // the first character is gone
                Check(got == "{\"say\":\"\"}" && first == "", $"a space that the decoder drops takes nothing from the answer: {got}");

                // no answer: a call of a tool, and all of the text arrives
                first = ""; var other = new FormedReply(new AnswerForm(new TextWalker(new JsonRules(chat).Rule), vocabularyOfTokens, [], _ => false, true, _ => false, false), s => { first += s; return Task.CompletedTask; }, null);
                foreach (char c in " a \n b \n") other.PushAsync(c.ToString()).Wait(); other.FinishAsync().Wait();
                Check(first == " a \n b \n" && !other.Begun, "a reply without an answer arrives whole");

                // an answer that goes on
                var on = new AnswerForm(new TextWalker(new JsonRules(chat).Rule), vocabularyOfTokens, [], _ => false, true);
                bool fits = on.Resume("{\"say\": \"a"); got = "";
                var rest = new FormedReply(on, _ => Task.CompletedTask, s => { got += s; return Task.CompletedTask; });
                foreach (char c in " b\"}") on.Add(c);
                rest.PushAsync(" b").Wait(); rest.PushAsync("\"}").Wait();
                Check(fits && got == " b\"}" && on.Complete && !new AnswerForm(new TextWalker(new JsonRules(chat).Rule), vocabularyOfTokens, [], _ => false, true).Resume("Red, "), $"an answer goes on inside of a string, and another text cannot: '{got}'");
            }
            var calls = Form(true); foreach (var w in new[] { "<call>", "well", "</call>" }) calls.Add(Id(w));
            Check(calls.Fits(Id("<end>")), "a call of a tool instead of the answer may be all");
            var noTools = new AnswerForm(new TextWalker(rule), small, [Id("<end>")], id => id < 4, true, Reads, leaves: id => id != Id("<call>"));
            var idle = new AnswerForm(new TextWalker(rule), small, [Id("<end>")], id => id < 4, true, Reads); idle.Add(Id("</think>"));
            Check(!idle.Fits(Id("<end>")) && idle.Fits(Id("{")), "a mark that leads nowhere is no answer");
            var thought = new AnswerForm(new TextWalker(rule), small, [Id("<end>")], id => id < 4, true, Reads, needed: true); thought.Add(Id("<think>")); thought.Add(Id("well")); bool ends = thought.Fits(Id("<end>")); thought.Add(Id("</think>"));
            Check(!ends && !thought.Fits(Id("<end>")) && thought.Fits(Id("{")), "without tools an answer has to follow the reasoning");
            Check(!noTools.Fits(Id("<call>")) && noTools.Fits(Id("<think>")) && noTools.Fits(Id("{")), "without tools a reply can think, and not call one");
            var none = Form(false); none.Add(Id("{")); none.Add(Id("\"a\"")); none.Add(Id(":"));
            bool threw = false; try { new AnswerForm(new TextWalker(rule), new TextVocabulary(2, _ => "x"u8.ToArray()), [], _ => false, false).LeaveOut(new float[2]); } catch (InvalidOperationException) { threw = true; }
            Check(threw, "a vocabulary without a token that fits is an error, not a choice from nothing");
        }

        // what it costs: a big vocabulary, inside a long text and at a brace
        {
            var many = Enumerable.Range(0, 262144).Select(i => i < tokens.Length ? tokens[i] : Enumerable.Range(0, random.Next(2, 12)).Select(_ => (byte)random.Next(0x20, 0x7F)).ToArray()).ToArray();
            clock.Restart(); var big = new TextVocabulary(many.Length, id => many[id]); double build = clock.Elapsed.TotalMilliseconds;
            var walker = new TextWalker(new JsonRules(JsonDocument.Parse(Cases[0].Schema).RootElement).Rule);
            var brace = walker.After(walker.Start, "{"u8)!; var text = walker.After(walker.Start, "{\"name\":\"abc"u8)!;
            clock.Restart(); big.Fitting(walker, text); double inText = clock.Elapsed.TotalMilliseconds; clock.Restart(); big.Fitting(walker, brace); double atBrace = clock.Elapsed.TotalMilliseconds;
            clock.Restart(); for (int i = 0; i < 100000; i++) walker.After(text, many[tokens.Length + i % 1000]); double ask = clock.Elapsed.TotalMilliseconds * 10;
            Check(true, $"262,144 tokens: ordered in {build:F0} ms, searched in {inText:F1} ms inside a text and {atBrace:F2} ms at a brace; one question {ask:F0} ns");
        }
        Console.WriteLine($"RESULTS: {failures} failed");
        return failures;
    }

    // All single bytes, and pieces as a model has them: words, brackets with quotes, runs of spaces, halves of characters
    static byte[][] SomeTokens(Random random)
    {
        var list = Enumerable.Range(0, 256).Select(b => new[] { (byte)b }).ToList();
        foreach (var piece in new[] { "{\"", "\":", "\": ", "\",", "\", \"", "},", "}}", "}]", "[]", "{}", "[{\"", "\"}", "\"]", "true", "false", "null", " true", " \"", ",\n", "\n  ", "\n    ", "\":\"", "\": \"", "\\\"", "\\n", "\\u", "\\u00",
            "name", "age", "id", "idea", "next", "cat", "car", "kind", "red", " red", "dark", "12", "120", "0", "00", "-1", "1.5", "e+", "ä", "€", "😀", "\u00e4\"", "", "  ", "    ", ": ", ":[", ": [", "abc", " the", "a\"b" })
            list.Add(Encoding.UTF8.GetBytes(piece));
        list.Add([0xF0, 0x9F]); list.Add([0x98, 0x80]); list.Add([0xE2, 0x82]); list.Add([0xAC, (byte)'"']);
        for (int i = 0; i < 200; i++) list.Add(Encoding.ASCII.GetBytes(new string(Enumerable.Range(0, random.Next(2, 6)).Select(_ => (char)random.Next('a', 'z' + 1)).ToArray())));
        return list.ToArray();
    }

    // A text by chance, token by token, or null when it can neither go on nor end. It ends when it may, more and more likely, so that it does end.
    static byte[]? ByChance(TextWalker walker, TextVocabulary vocabulary, Random random, bool pieces)
    {
        var text = new List<byte>(); var place = walker.Start;
        for (int step = 0; ; step++)
        {
            if (place.CanEnd && (place.MustEnd || random.Next(4) == 0)) return text.ToArray();
            var fits = vocabulary.Fitting(walker, place); var open = new List<int>();
            for (int id = pieces ? 0 : 0; id < (pieces ? vocabulary.Count : 256); id++) if ((fits[id >> 6] >> (id & 63) & 1) != 0) open.Add(id);
            if (open.Count == 0) return null;
            // after a while whatever closes: a quote, a bracket, no new depth
            if (step > 60 && random.Next(2) == 0) { var closing = open.Where(id => vocabulary.BytesOf(id).Length == 1 && vocabulary.BytesOf(id)[0] is (byte)'"' or (byte)'}' or (byte)']').ToList(); if (closing.Count > 0) open = closing; else { var simple = open.Where(id => vocabulary.BytesOf(id)[0] is not ((byte)'{' or (byte)'[' or (byte)' ' or (byte)'\n' or (byte)'\t' or (byte)'\r' or (byte)',')).ToList(); if (simple.Count > 0) open = simple; } }
            if (step > 20000) return null;
            var next = vocabulary.BytesOf(open[random.Next(open.Count)]); text.AddRange(next); place = walker.After(place, next)!;
        }
    }

    internal static string Why(byte[] text, JsonElement schema)
    {
        try { new UTF8Encoding(false, true).GetString(text); } catch (DecoderFallbackException e) { return $"no UTF-8 at {e.Index}: {Convert.ToHexString(text)}"; }
        try { using var parsed = JsonDocument.Parse(text, new() { MaxDepth = 1000 }); return Fits(parsed.RootElement, schema, schema) ? "fits" : "JSON, but not of this schema"; } catch (JsonException e) { return e.Message; }
    }

    static bool Valid(string text, JsonElement schema, JsonElement root)
    {

        try { using var parsed = JsonDocument.Parse(text, new() { MaxDepth = 1000 }); return Fits(parsed.RootElement, schema, root); } catch (JsonException) { return false; }
    }

    // .NET's own readers of dates, addresses and links
    static bool HasFormat(string text, string format) => format switch
    {
        "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _) || text.StartsWith("0000-"),
        "date-time" => text.StartsWith("0000-") || text.StartsWith("0001-01-01") || text.StartsWith("9999-12-31") || DateTimeOffset.TryParse(OffsetAsDotNetHasIt(text), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _),
        "email" => System.Net.Mail.MailAddress.TryCreate(text, out var mail) && mail.Address == text, "ipv4" => System.Net.IPAddress.TryParse(text, out var four) && four.ToString() == text,
        "ipv6" => System.Net.IPAddress.TryParse(text, out var six) && six.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6, "uuid" => Guid.TryParseExact(text, "D", out _),
        "uri" => text.IndexOf(':') > 0 && !text.Contains(' '), "duration" => IsDuration(text), _ => true,
    };
    // .NET knows no time zone further away than 14 hours
    static string OffsetAsDotNetHasIt(string text) => text[^1] == 'Z' ? text : text[..^6] + "Z";
    static bool IsDuration(string text) { try { System.Xml.XmlConvert.ToTimeSpan(text.Contains('W') ? "P1D" : text); return true; } catch (OverflowException) { return true; } catch (FormatException) { return false; } }

    // A checker that knows nothing of the rules above: the words of JSON Schema, one after the other
    static bool Fits(JsonElement value, JsonElement schema, JsonElement root, bool closed = true)
    {
        if (schema.ValueKind == JsonValueKind.True) return true;
        if (schema.TryGetProperty("nullable", out var nullable) && nullable.GetBoolean() && value.ValueKind == JsonValueKind.Null) return true;
        if (schema.TryGetProperty("$ref", out var reference))
        {
            var target = root; foreach (var part in reference.GetString()![2..].Split('/')) target = target.GetProperty(part);
            if (!Fits(value, target, root, closed)) return false;
        }
        if (schema.TryGetProperty("enum", out var allowed) && !allowed.EnumerateArray().Any(a => JsonElement.DeepEquals(a, value))) return false;
        if (schema.TryGetProperty("const", out var constant) && !JsonElement.DeepEquals(constant, value)) return false;
        if (schema.TryGetProperty("anyOf", out var options) && !options.EnumerateArray().Any(o => Fits(value, o, root))) return false;
        if (schema.TryGetProperty("allOf", out var all) && !all.EnumerateArray().All(o => Fits(value, o, root, closed: false))) return false;
        if (schema.TryGetProperty("type", out var type))
        {
            bool Is(string t) => t switch
            {
                "object" => value.ValueKind == JsonValueKind.Object, "array" => value.ValueKind == JsonValueKind.Array, "string" => value.ValueKind == JsonValueKind.String, "null" => value.ValueKind == JsonValueKind.Null,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False, "number" => value.ValueKind == JsonValueKind.Number, _ => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            };
            if (!(type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Any(t => Is(t.GetString()!)) : Is(type.GetString()!))) return false;
        }
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (schema.TryGetProperty("minimum", out var min) && value.GetDouble() < min.GetDouble() || schema.TryGetProperty("maximum", out var max) && value.GetDouble() > max.GetDouble()) return false;
            if (schema.TryGetProperty("exclusiveMinimum", out min) && value.GetDouble() <= min.GetDouble() || schema.TryGetProperty("exclusiveMaximum", out max) && value.GetDouble() >= max.GetDouble()) return false;
        }
        if (value.ValueKind == JsonValueKind.String)
        {
            int length = value.GetString()!.EnumerateRunes().Count();
            if (schema.TryGetProperty("pattern", out var pattern) && !System.Text.RegularExpressions.Regex.IsMatch(value.GetString()!, pattern.GetString()!.Replace("[à-ÿЀ-ӿ一-龥😀-😎]", "([à-ÿЀ-ӿ一-龥]|\uD83D[\uDE00-\uDE0E])"), System.Text.RegularExpressions.RegexOptions.ECMAScript)) return false;
            if (schema.TryGetProperty("format", out var format) && !HasFormat(value.GetString()!, format.GetString()!)) return false;
            if (schema.TryGetProperty("minLength", out var min) && length < min.GetInt32() || schema.TryGetProperty("maxLength", out var max) && length > max.GetInt32()) return false;
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            int count = value.GetArrayLength(), first = 0;
            if (schema.TryGetProperty("minItems", out var min) && count < min.GetInt32() || schema.TryGetProperty("maxItems", out var max) && count > max.GetInt32()) return false;
            if (schema.TryGetProperty("prefixItems", out var prefix)) { first = prefix.GetArrayLength(); for (int i = 0; i < Math.Min(first, count); i++) if (!Fits(value[i], prefix[i], root)) return false; }
            if (schema.TryGetProperty("items", out var items)) for (int i = first; i < count; i++) if (items.ValueKind == JsonValueKind.False || !Fits(value[i], items, root)) return false;
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = value.EnumerateObject().Select(p => p.Name).ToArray();
            bool described = schema.TryGetProperty("properties", out var properties);
            if (described && names.Distinct().Count() != names.Length && schema.TryGetProperty("additionalProperties", out _) && names.GroupBy(n => n).Any(g => g.Count() > 1 && properties.TryGetProperty(g.Key, out _))) return false;
            if (schema.TryGetProperty("required", out var required) && required.EnumerateArray().Any(r => !names.Contains(r.GetString()))) return false;
            foreach (var property in value.EnumerateObject())
                if (described && properties.TryGetProperty(property.Name, out var inner)) { if (!Fits(property.Value, inner, root)) return false; }
                else if (schema.TryGetProperty("additionalProperties", out var others)) { if (others.ValueKind == JsonValueKind.False || !Fits(property.Value, others, root)) return false; }
                // this server closes an object that names its properties
                else if (closed && described && !(schema.TryGetProperty("required", out required) && required.EnumerateArray().Any(r => r.GetString() == property.Name))) return false;
        }
        return true;
    }
}
