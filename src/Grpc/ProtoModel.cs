namespace Bridge.Grpc;

internal sealed record ProtoRpc(string Service, string Method, string RequestType, string ResponseType, bool Streaming);

/// <summary>Everything discovery produces before it is shaped into a <see cref="ConnectorSchema"/>.</summary>
internal sealed record ProtoSchema(Dictionary<string, TypeSchema> Types, List<ProtoRpc> Rpcs)
{
    public ConnectorSchema ToConnectorSchema()
    {
        var ops = new List<OperationSchema>();
        foreach (var rpc in Rpcs.Where(r => !r.Streaming)) // streaming RPCs are discovered but not executable via Bridge v0.1
        {
            var shortService = rpc.Service[(rpc.Service.LastIndexOf('.') + 1)..];
            var name = $"{shortService}.{rpc.Method}";
            var inputs = Types.TryGetValue(rpc.RequestType, out var req) ? req.Fields : [];
            ops.Add(new OperationSchema(name, null, inputs, rpc.ResponseType,
                new ConnectorOperation(name, Grpc: new GrpcBinding(rpc.Service, rpc.Method, rpc.RequestType, rpc.ResponseType))));
        }
        return new ConnectorSchema(ConnectorProtocol.Grpc, ops, Types);
    }

    public static readonly HashSet<string> Scalars =
    [
        "double", "float", "int32", "int64", "uint32", "uint64", "sint32", "sint64",
        "fixed32", "fixed64", "sfixed32", "sfixed64", "bool", "string", "bytes",
    ];

    public static string Primitive(string native) => native switch
    {
        "string" => "string", "bytes" => "bytes", "bool" => "boolean", "double" or "float" => "number", _ => "integer",
    };
}
