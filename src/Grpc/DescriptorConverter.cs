using Google.Protobuf.Reflection;

namespace Bridge.Grpc;

/// <summary>Converts <see cref="FileDescriptorProto"/>s (from server reflection) into the same <see cref="ProtoSchema"/> the .proto parser yields.</summary>
internal static class DescriptorConverter
{
    public static ProtoSchema Convert(IEnumerable<FileDescriptorProto> files)
    {
        var types = new Dictionary<string, TypeSchema>();
        var rpcs = new List<ProtoRpc>();
        var seen = new HashSet<string>();

        foreach (var file in files.Where(f => seen.Add(f.Name)))
        {
            var pkg = file.Package;
            string Full(string scope, string name) => scope.Length == 0 ? name : $"{scope}.{name}";

            void AddEnum(string scope, EnumDescriptorProto e)
            {
                var full = Full(scope, e.Name);
                types[full] = new TypeSchema(full, [], [.. e.Value.Select(v => v.Name)], e.Value.ToDictionary(v => v.Name, v => v.Number));
            }

            void AddMessage(string scope, DescriptorProto m)
            {
                var full = Full(scope, m.Name);
                var fields = m.Field.Select(f => ToField(f, m)).ToList();
                types[full] = new TypeSchema(full, fields, IsMapEntry: m.Options?.MapEntry == true);
                foreach (var e in m.EnumType) AddEnum(full, e);
                foreach (var n in m.NestedType) AddMessage(full, n);
            }

            foreach (var m in file.MessageType) AddMessage(pkg, m);
            foreach (var e in file.EnumType) AddEnum(pkg, e);
            foreach (var s in file.Service)
                foreach (var r in s.Method)
                    rpcs.Add(new ProtoRpc(Full(pkg, s.Name), r.Name, r.InputType.TrimStart('.'), r.OutputType.TrimStart('.'), r.ClientStreaming || r.ServerStreaming));
        }
        return new ProtoSchema(types, rpcs);
    }

    private static FieldSchema ToField(FieldDescriptorProto f, DescriptorProto owner)
    {
        var repeated = f.Label == FieldDescriptorProto.Types.Label.Repeated;
        var typeName = f.TypeName.TrimStart('.');
        switch (f.Type)
        {
            case FieldDescriptorProto.Types.Type.Message:
                var isMap = repeated && typeName.EndsWith("Entry", StringComparison.Ordinal) && owner.NestedType.Any(n => n.Options?.MapEntry == true && typeName.EndsWith("." + n.Name, StringComparison.Ordinal));
                return new FieldSchema(f.Name, typeName, false, repeated, Number: f.Number, NativeType: isMap ? "map" : "message");
            case FieldDescriptorProto.Types.Type.Enum:
                return new FieldSchema(f.Name, typeName, false, repeated, Number: f.Number, NativeType: "enum");
            default:
                var native = f.Type.ToString().ToLowerInvariant();
                return new FieldSchema(f.Name, ProtoSchema.Primitive(native), false, repeated, Number: f.Number, NativeType: native);
        }
    }
}
