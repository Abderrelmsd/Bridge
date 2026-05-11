using System.Globalization;
using System.Text.Json.Nodes;
using Google.Protobuf;

namespace Bridge.Grpc;

/// <summary>
/// JSON ⇄ protobuf wire format driven by a <see cref="ConnectorSchema"/> (no generated types needed).
/// JSON follows proto3 JSON: 64-bit integers as strings, bytes as base64, enums by name, maps as objects.
/// Unsupported: well-known types (Timestamp, Struct, Any…) and groups — such fields are skipped on encode/decode.
/// </summary>
internal static class ProtoWireCodec
{
    public static byte[] Encode(JsonObject json, string typeName, IReadOnlyDictionary<string, TypeSchema> types)
    {
        using var ms = new MemoryStream();
        var o = new CodedOutputStream(ms);
        WriteMessage(o, json, Type(typeName, types), types);
        o.Flush();
        return ms.ToArray();
    }

    public static JsonObject Decode(byte[] bytes, string typeName, IReadOnlyDictionary<string, TypeSchema> types)
        => ReadMessage(new CodedInputStream(bytes), Type(typeName, types), types);

    private static TypeSchema Type(string name, IReadOnlyDictionary<string, TypeSchema> types)
        => types.TryGetValue(name, out var t) ? t : throw new ConnectorException($"Unknown message type '{name}' in the connector schema.");

    // ---- encode --------------------------------------------------------------------------------------------

    private static void WriteMessage(CodedOutputStream o, JsonObject json, TypeSchema type, IReadOnlyDictionary<string, TypeSchema> types)
    {
        foreach (var f in type.Fields)
        {
            if (f.Number is not { } num) continue;
            var node = json[f.Name] ?? json[CamelCase(f.Name)];
            if (node is null) continue;

            if (f.NativeType == "map")
            {
                var entry = Type(f.Type, types);
                foreach (var (k, v) in node.AsObject())
                {
                    var e = new JsonObject { ["key"] = JsonValue.Create(k), ["value"] = v?.DeepClone() };
                    o.WriteTag(num, WireFormat.WireType.LengthDelimited);
                    o.WriteBytes(ByteString.CopyFrom(Encode(e, entry.Name, types)));
                }
            }
            else if (f.Repeated)
            {
                foreach (var item in node.AsArray()) if (item is not null) WriteValue(o, f, num, item, types);
            }
            else WriteValue(o, f, num, node, types);
        }
    }

    private static void WriteValue(CodedOutputStream o, FieldSchema f, int n, JsonNode v, IReadOnlyDictionary<string, TypeSchema> types)
    {
        switch (f.NativeType)
        {
            case "int32": o.WriteTag(n, WireFormat.WireType.Varint); o.WriteInt32(checked((int)ToLong(v))); break;
            case "int64": o.WriteTag(n, WireFormat.WireType.Varint); o.WriteInt64(ToLong(v)); break;
            case "uint32": o.WriteTag(n, WireFormat.WireType.Varint); o.WriteUInt32(checked((uint)ToLong(v))); break;
            case "uint64": o.WriteTag(n, WireFormat.WireType.Varint); o.WriteUInt64(ulong.Parse(Str(v), CultureInfo.InvariantCulture)); break;
            case "sint32": o.WriteTag(n, WireFormat.WireType.Varint); o.WriteSInt32(checked((int)ToLong(v))); break;
            case "sint64": o.WriteTag(n, WireFormat.WireType.Varint); o.WriteSInt64(ToLong(v)); break;
            case "bool": o.WriteTag(n, WireFormat.WireType.Varint); o.WriteBool(v.GetValue<bool>()); break;
            case "fixed32": o.WriteTag(n, WireFormat.WireType.Fixed32); o.WriteFixed32(checked((uint)ToLong(v))); break;
            case "sfixed32": o.WriteTag(n, WireFormat.WireType.Fixed32); o.WriteSFixed32(checked((int)ToLong(v))); break;
            case "float": o.WriteTag(n, WireFormat.WireType.Fixed32); o.WriteFloat(float.Parse(Str(v), CultureInfo.InvariantCulture)); break;
            case "fixed64": o.WriteTag(n, WireFormat.WireType.Fixed64); o.WriteFixed64(ulong.Parse(Str(v), CultureInfo.InvariantCulture)); break;
            case "sfixed64": o.WriteTag(n, WireFormat.WireType.Fixed64); o.WriteSFixed64(ToLong(v)); break;
            case "double": o.WriteTag(n, WireFormat.WireType.Fixed64); o.WriteDouble(double.Parse(Str(v), CultureInfo.InvariantCulture)); break;
            case "string": o.WriteTag(n, WireFormat.WireType.LengthDelimited); o.WriteString(Str(v)); break;
            case "bytes": o.WriteTag(n, WireFormat.WireType.LengthDelimited); o.WriteBytes(ByteString.CopyFrom(System.Convert.FromBase64String(Str(v)))); break;
            case "enum":
                o.WriteTag(n, WireFormat.WireType.Varint);
                o.WriteEnum(EnumNumber(Type(f.Type, types), v));
                break;
            case "message":
                o.WriteTag(n, WireFormat.WireType.LengthDelimited);
                o.WriteBytes(ByteString.CopyFrom(Encode(v.AsObject(), f.Type, types)));
                break;
            default: break; // unresolved / unsupported (well-known types)
        }
    }

    private static int EnumNumber(TypeSchema e, JsonNode v)
    {
        var s = Str(v);
        if (int.TryParse(s, out var num)) return num;
        return e.EnumNumbers is not null && e.EnumNumbers.TryGetValue(s, out var n) ? n : throw new ConnectorException($"'{s}' is not a value of enum {e.Name}.");
    }

    // ---- decode --------------------------------------------------------------------------------------------

    private static JsonObject ReadMessage(CodedInputStream input, TypeSchema type, IReadOnlyDictionary<string, TypeSchema> types)
    {
        var result = new JsonObject();
        var byNumber = type.Fields.Where(f => f.Number is not null).ToDictionary(f => f.Number!.Value);

        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            var number = WireFormat.GetTagFieldNumber(tag);
            var wire = WireFormat.GetTagWireType(tag);
            if (!byNumber.TryGetValue(number, out var f) || f.NativeType is null || f.NativeType.StartsWith("unresolved"))
            {
                input.SkipLastField();
                continue;
            }

            if (f.NativeType == "map")
            {
                var entry = ReadMessage(new CodedInputStream(input.ReadBytes().ToByteArray()), Type(f.Type, types), types);
                var map = result[f.Name] as JsonObject ?? (JsonObject)(result[f.Name] = new JsonObject());
                map[entry["key"]?.ToString() ?? ""] = entry["value"]?.DeepClone();
                continue;
            }

            if (f.Repeated)
            {
                var arr = result[f.Name] as JsonArray ?? (JsonArray)(result[f.Name] = new JsonArray());
                if (wire == WireFormat.WireType.LengthDelimited && IsPackable(f.NativeType))
                {
                    var packed = new CodedInputStream(input.ReadBytes().ToByteArray());
                    while (!packed.IsAtEnd) arr.Add(ReadScalar(packed, f, types));
                }
                else arr.Add(ReadValue(input, f, types));
            }
            else result[f.Name] = ReadValue(input, f, types);
        }
        return result;
    }

    private static bool IsPackable(string native) => native is not ("string" or "bytes" or "message" or "map");

    private static JsonNode? ReadValue(CodedInputStream i, FieldSchema f, IReadOnlyDictionary<string, TypeSchema> types)
        => f.NativeType == "message"
            ? ReadMessage(new CodedInputStream(i.ReadBytes().ToByteArray()), Type(f.Type, types), types)
            : ReadScalar(i, f, types);

    private static JsonNode? ReadScalar(CodedInputStream i, FieldSchema f, IReadOnlyDictionary<string, TypeSchema> types) => f.NativeType switch
    {
        "int32" => JsonValue.Create(i.ReadInt32()),
        "sint32" => JsonValue.Create(i.ReadSInt32()),
        "sfixed32" => JsonValue.Create(i.ReadSFixed32()),
        "uint32" => JsonValue.Create(i.ReadUInt32()),
        "fixed32" => JsonValue.Create(i.ReadFixed32()),
        "int64" => JsonValue.Create(i.ReadInt64().ToString(CultureInfo.InvariantCulture)),
        "sint64" => JsonValue.Create(i.ReadSInt64().ToString(CultureInfo.InvariantCulture)),
        "sfixed64" => JsonValue.Create(i.ReadSFixed64().ToString(CultureInfo.InvariantCulture)),
        "uint64" => JsonValue.Create(i.ReadUInt64().ToString(CultureInfo.InvariantCulture)),
        "fixed64" => JsonValue.Create(i.ReadFixed64().ToString(CultureInfo.InvariantCulture)),
        "bool" => JsonValue.Create(i.ReadBool()),
        "float" => Real(i.ReadFloat()),
        "double" => Real(i.ReadDouble()),
        "string" => JsonValue.Create(i.ReadString()),
        "bytes" => JsonValue.Create(System.Convert.ToBase64String(i.ReadBytes().ToByteArray())),
        "enum" => EnumName(Type(f.Type, types), i.ReadEnum()),
        _ => throw new ConnectorException($"Unsupported protobuf field type '{f.NativeType}'."),
    };

    private static JsonNode Real(double d) => double.IsFinite(d) ? JsonValue.Create(d) : JsonValue.Create(d.ToString(CultureInfo.InvariantCulture));

    private static JsonNode EnumName(TypeSchema e, int number)
        => e.EnumNumbers?.FirstOrDefault(kv => kv.Value == number) is { Key: { } name } ? JsonValue.Create(name) : JsonValue.Create(number);

    private static long ToLong(JsonNode v) => long.Parse(Str(v), CultureInfo.InvariantCulture);
    private static string Str(JsonNode v) => v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : v.ToJsonString().Trim('"');
    private static string CamelCase(string s) => s.Contains('_') ? string.Concat(s.Split('_').Select((p, i) => i == 0 ? p : char.ToUpperInvariant(p[0]) + p[1..])) : s;
}
