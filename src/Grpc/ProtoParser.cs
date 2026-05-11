using System.Text;

namespace Bridge.Grpc;

/// <summary>
/// Minimal .proto (proto2/proto3) parser: packages, messages (nested, oneof, map), enums and unary/streaming rpcs.
/// Imports are ignored, so types from other files (e.g. google.protobuf.Timestamp) are left as opaque <c>object</c> fields.
/// </summary>
internal sealed class ProtoParser
{
    private sealed record RawField(string Name, string Type, int Number, bool Repeated, bool Optional, string? MapKey, string? MapValue);
    private sealed class RawMessage(string name) { public string Name { get; } = name; public List<RawField> Fields { get; } = []; public List<RawMessage> Nested { get; } = []; public List<RawEnum> Enums { get; } = []; }
    private sealed class RawEnum(string name) { public string Name { get; } = name; public List<(string Name, int Number)> Values { get; } = []; }
    private sealed record RawRpc(string Method, string In, string Out, bool Streaming);
    private sealed class RawService(string name) { public string Name { get; } = name; public List<RawRpc> Rpcs { get; } = []; }

    private readonly List<string> _t;
    private int _i;
    private string _package = "";
    private readonly List<RawMessage> _messages = [];
    private readonly List<RawEnum> _enums = [];
    private readonly List<RawService> _services = [];

    private ProtoParser(List<string> tokens) => _t = tokens;

    public static ProtoSchema Parse(string proto)
    {
        var p = new ProtoParser(Tokenize(proto));
        p.ParseFile();
        return p.Build();
    }

    // ---- tokenizer -----------------------------------------------------------------------------------------

    private static List<string> Tokenize(string s)
    {
        var tokens = new List<string>();
        for (var i = 0; i < s.Length;)
        {
            var c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? s.Length : end + 2; continue;
            }
            if (c is '"' or '\'')
            {
                var sb = new StringBuilder("\"");
                i++;
                while (i < s.Length && s[i] != c) { if (s[i] == '\\') i++; if (i < s.Length) sb.Append(s[i]); i++; }
                i++; tokens.Add(sb.ToString()); continue;
            }
            if (char.IsLetter(c) || c is '_' or '.')
            {
                var st = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] is '_' or '.')) i++;
                tokens.Add(s[st..i]); continue;
            }
            if (char.IsDigit(c) || (c == '-' && i + 1 < s.Length && char.IsDigit(s[i + 1])))
            {
                var st = i; i++;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '.')) i++;
                tokens.Add(s[st..i]); continue;
            }
            tokens.Add(c.ToString()); i++;
        }
        return tokens;
    }

    // ---- parsing -------------------------------------------------------------------------------------------

    private string Peek => _i < _t.Count ? _t[_i] : "";
    private string Next() => _i < _t.Count ? _t[_i++] : throw new ConnectorException("Unexpected end of .proto input.");
    private void Expect(string tok) { var n = Next(); if (n != tok) throw new ConnectorException($"Expected '{tok}' but found '{n}' in .proto."); }
    private bool Accept(string tok) { if (Peek == tok) { _i++; return true; } return false; }

    private void ParseFile()
    {
        while (_i < _t.Count)
        {
            switch (Next())
            {
                case "syntax": SkipStatement(); break;
                case "package": _package = Next(); Expect(";"); break;
                case "import": case "option": SkipStatement(); break;
                case "message": _messages.Add(ParseMessage()); break;
                case "enum": _enums.Add(ParseEnum()); break;
                case "service": _services.Add(ParseService()); break;
                case ";": break;
                default: SkipStatement(); break;
            }
        }
    }

    private void SkipStatement()
    {
        var depth = 0;
        while (_i < _t.Count)
        {
            var t = Next();
            if (t == "{") depth++;
            else if (t == "}") { depth--; if (depth <= 0) return; }
            else if (t == ";" && depth == 0) return;
        }
    }

    private RawMessage ParseMessage()
    {
        var m = new RawMessage(Next());
        Expect("{");
        while (!Accept("}"))
        {
            var t = Next();
            switch (t)
            {
                case "message": m.Nested.Add(ParseMessage()); break;
                case "enum": m.Enums.Add(ParseEnum()); break;
                case "option": case "reserved": case "extensions": case "extend": SkipStatement(); break;
                case "oneof":
                    Next(); Expect("{");
                    while (!Accept("}"))
                    {
                        if (Peek == "option") { Next(); SkipStatement(); continue; }
                        m.Fields.Add(ParseField(Next(), optional: true));
                    }
                    break;
                case ";": break;
                default: m.Fields.Add(ParseField(t, optional: false)); break;
            }
        }
        return m;
    }

    private RawField ParseField(string first, bool optional)
    {
        var repeated = false;
        var type = first;
        if (first is "repeated" or "optional" or "required") { repeated = first == "repeated"; optional |= first == "optional"; type = Next(); }

        string? key = null, value = null;
        if (type == "map")
        {
            Expect("<"); key = Next(); Expect(","); value = Next(); Expect(">");
            type = "map"; repeated = true;
        }
        var name = Next();
        Expect("=");
        var number = ParseNumber(Next());
        if (Peek == "[") { while (Next() != "]") { } }
        Expect(";");
        return new RawField(name, type, number, repeated, optional, key, value);
    }

    private static int ParseNumber(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt32(s[2..], 16) : int.Parse(s);

    private RawEnum ParseEnum()
    {
        var e = new RawEnum(Next());
        Expect("{");
        while (!Accept("}"))
        {
            var t = Next();
            if (t is "option" or "reserved") { SkipStatement(); continue; }
            if (t == ";") continue;
            Expect("=");
            e.Values.Add((t, ParseNumber(Next())));
            if (Peek == "[") { while (Next() != "]") { } }
            Expect(";");
        }
        return e;
    }

    private RawService ParseService()
    {
        var s = new RawService(Next());
        Expect("{");
        while (!Accept("}"))
        {
            var t = Next();
            if (t == "rpc")
            {
                var name = Next();
                Expect("("); var cs = Accept("stream"); var input = Next(); Expect(")");
                Expect("returns");
                Expect("("); var ss = Accept("stream"); var output = Next(); Expect(")");
                if (Accept("{")) { var depth = 1; while (depth > 0) { var x = Next(); if (x == "{") depth++; else if (x == "}") depth--; } }
                else Expect(";");
                s.Rpcs.Add(new RawRpc(name, input, output, cs || ss));
            }
            else if (t == "option") SkipStatement();
        }
        return s;
    }

    // ---- shaping -------------------------------------------------------------------------------------------

    private ProtoSchema Build()
    {
        string Full(string scope, string name) => scope.Length == 0 ? name : $"{scope}.{name}";
        var known = new HashSet<string>();
        void Collect(string scope, RawMessage m)
        {
            var full = Full(scope, m.Name); known.Add(full);
            foreach (var e in m.Enums) known.Add(Full(full, e.Name));
            foreach (var n in m.Nested) Collect(full, n);
        }
        foreach (var m in _messages) Collect(_package, m);
        foreach (var e in _enums) known.Add(Full(_package, e.Name));

        string? Resolve(string scope, string t)
        {
            if (t.StartsWith('.')) return known.Contains(t[1..]) ? t[1..] : null;
            for (var s = scope; ; s = s.Contains('.') ? s[..s.LastIndexOf('.')] : "")
            {
                var cand = Full(s, t);
                if (known.Contains(cand)) return cand;
                if (s.Length == 0) return null;
            }
        }

        var types = new Dictionary<string, TypeSchema>();
        FieldSchema Field(string scope, RawField f, HashSet<string> enums)
        {
            if (f.Type == "map") throw new InvalidOperationException();
            if (ProtoSchema.Scalars.Contains(f.Type)) return new FieldSchema(f.Name, ProtoSchema.Primitive(f.Type), false, f.Repeated, Number: f.Number, NativeType: f.Type);
            var r = Resolve(scope, f.Type);
            if (r is null) return new FieldSchema(f.Name, "object", false, f.Repeated, Number: f.Number, NativeType: "unresolved:" + f.Type);
            return new FieldSchema(f.Name, r, false, f.Repeated, Number: f.Number, NativeType: enums.Contains(r) ? "enum" : "message");
        }

        var enumNames = new HashSet<string>();
        void CollectEnums(string scope, RawMessage m)
        {
            var full = Full(scope, m.Name);
            foreach (var e in m.Enums) enumNames.Add(Full(full, e.Name));
            foreach (var n in m.Nested) CollectEnums(full, n);
        }
        foreach (var m in _messages) CollectEnums(_package, m);
        foreach (var e in _enums) enumNames.Add(Full(_package, e.Name));

        void AddEnum(string scope, RawEnum e)
            => types[Full(scope, e.Name)] = new TypeSchema(Full(scope, e.Name), [], [.. e.Values.Select(v => v.Name)], e.Values.ToDictionary(v => v.Name, v => v.Number));

        void AddMessage(string scope, RawMessage m)
        {
            var full = Full(scope, m.Name);
            var fields = new List<FieldSchema>();
            foreach (var f in m.Fields)
            {
                if (f.Type == "map")
                {
                    var entryName = $"{full}.{char.ToUpperInvariant(f.Name[0])}{f.Name[1..]}Entry";
                    var key = Field(full, new RawField("key", f.MapKey!, 1, false, false, null, null), enumNames);
                    var val = Field(full, new RawField("value", f.MapValue!, 2, false, false, null, null), enumNames);
                    types[entryName] = new TypeSchema(entryName, [key, val], IsMapEntry: true);
                    fields.Add(new FieldSchema(f.Name, entryName, false, true, Number: f.Number, NativeType: "map"));
                }
                else fields.Add(Field(full, f, enumNames));
            }
            types[full] = new TypeSchema(full, fields);
            foreach (var e in m.Enums) AddEnum(full, e);
            foreach (var n in m.Nested) AddMessage(full, n);
        }
        foreach (var m in _messages) AddMessage(_package, m);
        foreach (var e in _enums) AddEnum(_package, e);

        var rpcs = new List<ProtoRpc>();
        foreach (var s in _services)
            foreach (var r in s.Rpcs)
                rpcs.Add(new ProtoRpc(Full(_package, s.Name), r.Method, Resolve(_package, r.In) ?? r.In, Resolve(_package, r.Out) ?? r.Out, r.Streaming));
        return new ProtoSchema(types, rpcs);
    }
}
