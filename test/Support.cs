using System.Net;
using System.Text.Json.Nodes;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Wire;
using Wire.Grpc;

namespace Bridge.Tests;

internal sealed class Handler : HttpMessageHandler
{
    public List<(HttpMethod Method, Uri Uri, string? Body, Dictionary<string, string> Headers)> Seen { get; } = [];
    public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
    {
        var body = r.Content is null ? null : await r.Content.ReadAsStringAsync(ct);
        Seen.Add((r.Method, r.RequestUri!, body, r.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value))));
        return Respond(r);
    }

    public static HttpResponseMessage Json(HttpStatusCode code, string json) => new(code) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
}

internal sealed class FakeGrpc(Func<Method<byte[], byte[]>?, Metadata?, byte[], byte[]> respond) : IWireGrpcClient
{
    public List<(string Address, string Path, Metadata? Headers, byte[] Request)> Calls { get; } = [];

    private sealed class Invoker(FakeGrpc owner, string address) : CallInvoker
    {
        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            var req = (byte[])(object)request!;
            owner.Calls.Add((address, method.FullName, options.Headers, req));
            var reply = (TResponse)(object)owner._respond(null, options.Headers, req);
            return new AsyncUnaryCall<TResponse>(Task.FromResult(reply), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
        }
        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> m, string? h, CallOptions o, TRequest r) => throw new NotSupportedException();
        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> m, string? h, CallOptions o, TRequest r) => throw new NotSupportedException();
        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> m, string? h, CallOptions o) => throw new NotSupportedException();
        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> m, string? h, CallOptions o) => throw new NotSupportedException();
    }

    private readonly Func<Method<byte[], byte[]>?, Metadata?, byte[], byte[]> _respond = respond;

    public Task<T> InvokeAsync<T>(string address, Func<CallInvoker, CancellationToken, Task<T>> call, WireCallOptions? options = null, CancellationToken cancellationToken = default)
        => call(new Invoker(this, address), cancellationToken);
}

internal static class Host
{
    public static ServiceProvider Build(Handler handler, FakeGrpc? grpc = null, Func<string, string, Task<string>>? secrets = null, Peppol.ISmlResolver? sml = null)
    {
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddWire(o => o.Default = new ResiliencePolicy { MaxRetries = 0, CircuitFailureThreshold = 0 }, h => h.ConfigurePrimaryHttpMessageHandler(() => handler));
        if (grpc is not null) s.AddSingleton<IWireGrpcClient>(grpc);
        if (secrets is not null) s.AddSingleton<IConnectorSecretResolver>(new DelegateSecretResolver((t, r, _) => secrets(t, r)));
        if (sml is not null) s.AddSingleton(sml);
        s.AddBridge();
        return s.BuildServiceProvider();
    }

    public static ConnectorDefinition Rest(string endpoint = "https://api.test/v1", ConnectorAuth? auth = null, params ConnectorOperation[] ops)
        => new("c1", "t1", "Rest", ConnectorProtocol.Rest, endpoint, ops, auth);
}

internal sealed class FakeSml(string? smp) : Bridge.Peppol.ISmlResolver
{
    public List<string> Names { get; } = [];

    public Task<string?> FindSmpAsync(string smlName, CancellationToken cancellationToken = default)
    {
        Names.Add(smlName);
        return Task.FromResult(smp);
    }
}
