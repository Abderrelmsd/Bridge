using System.Text.Json.Nodes;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Reflection.V1Alpha;
using Wire;
using Wire.Grpc;

namespace Bridge.Grpc;

/// <summary>
/// gRPC over Wire without generated stubs: JSON arguments are encoded to protobuf using the connector's <see cref="ConnectorDefinition.Schema"/>
/// (from an uploaded .proto or server reflection). Unary RPCs only.
/// </summary>
internal sealed class GrpcConnector(IWireGrpcClient grpc, AuthHeaderBuilder auth) : IConnectorProtocol
{
    private static readonly Marshaller<byte[]> Raw = Marshallers.Create(b => b, b => b);

    public ConnectorProtocol Protocol => ConnectorProtocol.Grpc;

    public async Task<ConnectorResult> ExecuteAsync(ConnectorDefinition c, ConnectorOperation op, JsonObject args, CancellationToken ct = default)
    {
        var b = op.Grpc ?? throw new ConnectorException($"Operation '{op.Name}' has no gRPC binding.");
        var types = c.Schema?.Types ?? throw new ConnectorException($"Connector '{c.Name}' has no schema; run discovery (uploaded .proto or reflection) and save it on the definition.");
        var req = b.RequestType ?? throw new ConnectorException("gRPC binding is missing RequestType.");
        var res = b.ResponseType ?? throw new ConnectorException("gRPC binding is missing ResponseType.");

        var payload = ProtoWireCodec.Encode(args, req, types);
        var headers = new Metadata();
        foreach (var (k, v) in await auth.BuildAsync(c, ct).ConfigureAwait(false)) headers.Add(k.ToLowerInvariant(), v);
        var method = new Method<byte[], byte[]>(MethodType.Unary, b.Service, b.Method, Raw, Raw);

        try
        {
            var bytes = await grpc.InvokeAsync(c.Endpoint,
                (invoker, token) => invoker.AsyncUnaryCall(method, null, new CallOptions(headers, cancellationToken: token), payload).ResponseAsync,
                new WireCallOptions { PolicyName = c.PolicyName }, ct).ConfigureAwait(false);
            return new ConnectorResult(true, (int)StatusCode.OK, ProtoWireCodec.Decode(bytes, res, types));
        }
        catch (RpcException ex) when (ex.StatusCode is not (StatusCode.Unavailable or StatusCode.DeadlineExceeded))
        {
            return new ConnectorResult(false, (int)ex.StatusCode, null, $"{ex.StatusCode}: {ex.Status.Detail}");
        }
    }

    public async Task<ConnectorSchema> DiscoverAsync(ConnectorDefinition c, SchemaSource? source = null, CancellationToken ct = default)
    {
        if (source?.Content is { } proto) return ProtoParser.Parse(proto).ToConnectorSchema();

        var headers = new Metadata();
        foreach (var (k, v) in await auth.BuildAsync(c, ct).ConfigureAwait(false)) headers.Add(k.ToLowerInvariant(), v);

        var files = await grpc.InvokeAsync(c.Endpoint, async (invoker, token) =>
        {
            var client = new ServerReflection.ServerReflectionClient(invoker);
            using var call = client.ServerReflectionInfo(new CallOptions(headers, cancellationToken: token));
            var descriptors = new List<FileDescriptorProto>();

            await call.RequestStream.WriteAsync(new ServerReflectionRequest { ListServices = "*" }).ConfigureAwait(false);
            if (!await call.ResponseStream.MoveNext(token).ConfigureAwait(false)) return descriptors;
            var services = call.ResponseStream.Current.ListServicesResponse.Service.Select(s => s.Name)
                .Where(n => !n.StartsWith("grpc.reflection.", StringComparison.Ordinal) && !n.StartsWith("grpc.health.", StringComparison.Ordinal)).ToList();

            foreach (var svc in services)
            {
                await call.RequestStream.WriteAsync(new ServerReflectionRequest { FileContainingSymbol = svc }).ConfigureAwait(false);
                if (!await call.ResponseStream.MoveNext(token).ConfigureAwait(false)) break;
                foreach (var bytes in call.ResponseStream.Current.FileDescriptorResponse?.FileDescriptorProto ?? [])
                    descriptors.Add(FileDescriptorProto.Parser.ParseFrom(bytes));
            }
            await call.RequestStream.CompleteAsync().ConfigureAwait(false);
            return descriptors;
        }, new WireCallOptions { PolicyName = c.PolicyName }, ct).ConfigureAwait(false);

        return DescriptorConverter.Convert(files).ToConnectorSchema();
    }
}
