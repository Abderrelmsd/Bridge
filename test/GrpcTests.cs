using System.Text.Json.Nodes;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Bridge.Grpc;

namespace Bridge.Tests;

public class GrpcTests
{
    internal const string Proto = """
        syntax = "proto3";
        package demo.v1;
        import "google/protobuf/timestamp.proto";
        // a comment
        enum Color { COLOR_UNSPECIFIED = 0; RED = 1; BLUE = 2; }
        message Address { string city = 1; }
        message Person {
          int32 id = 1;
          string name = 2;
          repeated int32 scores = 4;
          Color color = 5;
          Address address = 6;
          map<string, int64> tags = 7;
          bytes blob = 8;
          int64 big = 9;
          oneof contact { string email = 10; string phone = 11; }
          message Nested { bool ok = 1; }
          Nested nested = 12;
          google.protobuf.Timestamp born = 13;
          repeated string aliases = 14;
          double score = 15;
        }
        message GetRequest { int32 id = 1; }
        service PeopleService {
          rpc Get(GetRequest) returns (Person);
          rpc Watch(GetRequest) returns (stream Person) { option deprecated = true; }
        }
        """;

    private static ConnectorSchema Schema() => ProtoParser.Parse(Proto).ToConnectorSchema();

    [Fact]
    public void Parser_extracts_types_fields_enums_maps_nested_and_services()
    {
        var s = ProtoParser.Parse(Proto);
        var person = s.Types["demo.v1.Person"];

        Assert.Equal(["id", "name", "scores", "color", "address", "tags", "blob", "big", "email", "phone", "nested", "born", "aliases", "score"], person.Fields.Select(f => f.Name));
        Assert.Equal(("demo.v1.Color", "enum"), (person.Fields[3].Type, person.Fields[3].NativeType));
        Assert.Equal(("demo.v1.Address", "message"), (person.Fields[4].Type, person.Fields[4].NativeType));
        Assert.True(person.Fields[2].Repeated);
        Assert.Equal(("demo.v1.Person.TagsEntry", "map"), (person.Fields[5].Type, person.Fields[5].NativeType));
        Assert.True(s.Types["demo.v1.Person.TagsEntry"].IsMapEntry);
        Assert.Equal("demo.v1.Person.Nested", person.Fields[10].Type);
        Assert.StartsWith("unresolved:", person.Fields[11].NativeType); // imported well-known type
        Assert.Equal(2, s.Types["demo.v1.Color"].EnumNumbers!["BLUE"]);

        Assert.Equal(["Get", "Watch"], s.Rpcs.Select(r => r.Method));
        Assert.True(s.Rpcs[1].Streaming);
    }

    [Fact]
    public void Only_unary_rpcs_become_operations()
    {
        var op = Assert.Single(Schema().Operations);
        Assert.Equal("PeopleService.Get", op.Name);
        Assert.Equal("demo.v1.Person", op.Output);
        Assert.Equal("id", op.Inputs.Single().Name);
        Assert.Equal(new GrpcBinding("demo.v1.PeopleService", "Get", "demo.v1.GetRequest", "demo.v1.Person"), op.Binding.Grpc);
    }

    [Fact]
    public void Codec_matches_known_protobuf_encodings()
    {
        var types = Schema().Types;
        // From the protobuf encoding guide: field 1 varint 150 => 08 96 01; string field 2 "testing" => 12 07 74 65 73 74 69 6e 67
        var bytes = ProtoWireCodec.Encode(new JsonObject { ["id"] = 150, ["name"] = "testing" }, "demo.v1.Person", types);
        Assert.Equal("089601120774657374696e67", Convert.ToHexStringLower(bytes));

        // Packed repeated field 4 = [3, 270, 86942] => 22 06 03 8E 02 9E A7 05 (decode must accept packed)
        var packed = Convert.FromHexString("2206038E029EA705");
        var decoded = ProtoWireCodec.Decode(packed, "demo.v1.Person", types);
        Assert.Equal([3, 270, 86942], decoded["scores"]!.AsArray().Select(n => n!.GetValue<int>()));
    }

    [Fact]
    public void Codec_roundtrips_all_supported_shapes()
    {
        var types = Schema().Types;
        var input = new JsonObject
        {
            ["id"] = 7, ["name"] = "Ada", ["scores"] = new JsonArray(1, 2, 3), ["color"] = "BLUE",
            ["address"] = new JsonObject { ["city"] = "Paris" },
            ["tags"] = new JsonObject { ["a"] = "1", ["b"] = "9007199254740993" },
            ["blob"] = Convert.ToBase64String([1, 2, 3]), ["big"] = "-9223372036854775808",
            ["phone"] = "555", ["nested"] = new JsonObject { ["ok"] = true },
            ["aliases"] = new JsonArray("x", "y"), ["score"] = 1.5,
        };
        var back = ProtoWireCodec.Decode(ProtoWireCodec.Encode(input, "demo.v1.Person", types), "demo.v1.Person", types);

        Assert.Equal(7, back["id"]!.GetValue<int>());
        Assert.Equal("BLUE", back["color"]!.GetValue<string>());
        Assert.Equal("Paris", back["address"]!["city"]!.GetValue<string>());
        Assert.Equal("9007199254740993", back["tags"]!["b"]!.GetValue<string>());
        Assert.Equal("-9223372036854775808", back["big"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String([1, 2, 3]), back["blob"]!.GetValue<string>());
        Assert.Equal("555", back["phone"]!.GetValue<string>());
        Assert.True(back["nested"]!["ok"]!.GetValue<bool>());
        Assert.Equal(["x", "y"], back["aliases"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(1.5, back["score"]!.GetValue<double>());
    }

    [Fact]
    public void Codec_accepts_camel_case_names_skips_unknown_fields_and_rejects_bad_enums()
    {
        var types = ProtoParser.Parse("syntax=\"proto3\"; message M { string first_name = 1; }").Types;
        var bytes = ProtoWireCodec.Encode(new JsonObject { ["firstName"] = "x" }, "M", types);
        Assert.Equal("x", ProtoWireCodec.Decode(bytes, "M", types)["first_name"]!.GetValue<string>());

        var extra = bytes.Concat(new byte[] { 0x18, 0x05 }).ToArray(); // unknown field 3
        Assert.Equal("x", ProtoWireCodec.Decode(extra, "M", types)["first_name"]!.GetValue<string>());

        var enumTypes = Schema().Types;
        Assert.Throws<ConnectorException>(() => ProtoWireCodec.Encode(new JsonObject { ["color"] = "GREEN" }, "demo.v1.Person", enumTypes));
    }

    [Fact]
    public async Task Execute_encodes_request_invokes_wire_and_decodes_response_with_auth_metadata()
    {
        var schema = Schema();
        var types = schema.Types;
        var grpc = new FakeGrpc((_, _, req) =>
        {
            var id = ProtoWireCodec.Decode(req, "demo.v1.GetRequest", types)["id"]!.GetValue<int>();
            return ProtoWireCodec.Encode(new JsonObject { ["id"] = id, ["name"] = "Person" + id }, "demo.v1.Person", types);
        });
        using var sp = Host.Build(new Handler(), grpc, (_, _) => Task.FromResult("tok"));
        var c = new ConnectorDefinition("g", "t1", "People", ConnectorProtocol.Grpc, "https://people.test:443", schema.ToOperations(),
            new ConnectorAuth(ConnectorAuthType.Bearer, "k"), Schema: schema);

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "PeopleService.Get", new JsonObject { ["id"] = 9 });

        Assert.True(r.Success);
        Assert.Equal("Person9", r.Data!["name"]!.GetValue<string>());
        var call = grpc.Calls.Single();
        Assert.Equal("/demo.v1.PeopleService/Get", call.Path);
        Assert.Equal("Bearer tok", call.Headers!.GetValue("authorization"));
    }

    [Fact]
    public async Task Execute_without_schema_fails_and_discovery_from_uploaded_proto_works()
    {
        using var sp = Host.Build(new Handler(), new FakeGrpc((_, _, _) => []));
        var rt = sp.GetRequiredService<IConnectorRuntime>();
        var c = new ConnectorDefinition("g", "t1", "People", ConnectorProtocol.Grpc, "https://x", [new ConnectorOperation("o", Grpc: new GrpcBinding("s", "m", "a", "b"))]);
        await Assert.ThrowsAsync<ConnectorException>(() => rt.ExecuteAsync(c, "o"));

        var schema = await rt.DiscoverAsync(c, new SchemaSource(Content: Proto));
        Assert.Single(schema.Operations);
    }

    [Fact]
    public void Descriptor_conversion_matches_the_proto_parser()
    {
        // Same shapes as the .proto above (subset), built the way server reflection delivers them.
        var file = new FileDescriptorProto { Name = "demo.proto", Package = "demo.v1", Syntax = "proto3" };
        file.EnumType.Add(new EnumDescriptorProto { Name = "Color", Value = { new EnumValueDescriptorProto { Name = "COLOR_UNSPECIFIED", Number = 0 }, new EnumValueDescriptorProto { Name = "RED", Number = 1 }, new EnumValueDescriptorProto { Name = "BLUE", Number = 2 } } });
        var person = new DescriptorProto { Name = "Person" };
        person.Field.Add(new FieldDescriptorProto { Name = "id", Number = 1, Type = FieldDescriptorProto.Types.Type.Int32, Label = FieldDescriptorProto.Types.Label.Optional });
        person.Field.Add(new FieldDescriptorProto { Name = "scores", Number = 4, Type = FieldDescriptorProto.Types.Type.Int32, Label = FieldDescriptorProto.Types.Label.Repeated });
        person.Field.Add(new FieldDescriptorProto { Name = "color", Number = 5, Type = FieldDescriptorProto.Types.Type.Enum, TypeName = ".demo.v1.Color", Label = FieldDescriptorProto.Types.Label.Optional });
        person.Field.Add(new FieldDescriptorProto { Name = "tags", Number = 7, Type = FieldDescriptorProto.Types.Type.Message, TypeName = ".demo.v1.Person.TagsEntry", Label = FieldDescriptorProto.Types.Label.Repeated });
        var entry = new DescriptorProto { Name = "TagsEntry", Options = new MessageOptions { MapEntry = true } };
        entry.Field.Add(new FieldDescriptorProto { Name = "key", Number = 1, Type = FieldDescriptorProto.Types.Type.String, Label = FieldDescriptorProto.Types.Label.Optional });
        entry.Field.Add(new FieldDescriptorProto { Name = "value", Number = 2, Type = FieldDescriptorProto.Types.Type.Int64, Label = FieldDescriptorProto.Types.Label.Optional });
        person.NestedType.Add(entry);
        file.MessageType.Add(person);
        file.MessageType.Add(new DescriptorProto { Name = "GetRequest", Field = { new FieldDescriptorProto { Name = "id", Number = 1, Type = FieldDescriptorProto.Types.Type.Int32, Label = FieldDescriptorProto.Types.Label.Optional } } });
        file.Service.Add(new ServiceDescriptorProto { Name = "PeopleService", Method = { new MethodDescriptorProto { Name = "Get", InputType = ".demo.v1.GetRequest", OutputType = ".demo.v1.Person" } } });

        var fromReflection = DescriptorConverter.Convert([file]);
        var fromProto = ProtoParser.Parse("""
            syntax = "proto3"; package demo.v1;
            enum Color { COLOR_UNSPECIFIED = 0; RED = 1; BLUE = 2; }
            message Person { int32 id = 1; repeated int32 scores = 4; Color color = 5; map<string,int64> tags = 7; }
            message GetRequest { int32 id = 1; }
            service PeopleService { rpc Get(GetRequest) returns (Person); }
            """);

        Assert.Equal(fromProto.Types["demo.v1.Person"].Fields, fromReflection.Types["demo.v1.Person"].Fields);
        Assert.Equal(fromProto.Types["demo.v1.Person.TagsEntry"].Fields, fromReflection.Types["demo.v1.Person.TagsEntry"].Fields);
        Assert.Equal(fromProto.Types["demo.v1.Color"].EnumNumbers, fromReflection.Types["demo.v1.Color"].EnumNumbers);
        Assert.Equal(fromProto.Rpcs, fromReflection.Rpcs);
        Assert.Equal(fromProto.ToConnectorSchema().Operations[0].Binding, fromReflection.ToConnectorSchema().Operations[0].Binding);
    }
}
