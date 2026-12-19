using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Bridge.Rest;
using Wire;
using Wire.Http;

namespace Bridge.XRoad;

/// <summary>
/// X-Road (X-tee in Estonia) through the member's own security server, which signs, encrypts and logs the exchange: the connector's
/// <see cref="ConnectorDefinition.Endpoint"/> is that security server, and <see cref="ConnectorSettings.XRoadClient"/> the member
/// or subsystem it calls as. SOAP services get an X-Road 4.0 envelope; REST services the <c>/r1/</c> address and the
/// <c>X-Road-Client</c> header. A SOAP fault or an <c>X-Road-Error</c> comes back as <c>Success = false</c>. The reserved
/// argument <c>_userId</c> (the person the call is made for) goes in the user id header.
/// </summary>
internal sealed class XRoadConnector(IWireHttpClient http, AuthHeaderBuilder auth, RestConnector rest) : IConnectorProtocol
{
    internal const string UserIdArg = "_userId";
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Xrd = "http://x-road.eu/xsd/xroad.xsd";
    private static readonly XNamespace Id = "http://x-road.eu/xsd/identifiers";

    public ConnectorProtocol Protocol => ConnectorProtocol.XRoad;

    public Task<ConnectorResult> ExecuteAsync(ConnectorDefinition c, ConnectorOperation op, JsonObject args, CancellationToken ct = default)
    {
        var binding = op.XRoad ?? throw new ConnectorException($"Operation '{op.Name}' has no X-Road binding.");
        var client = c.Settings?.XRoadClient ?? throw new ConnectorException($"Connector '{c.Name}' needs Settings.XRoadClient (the member it calls as).");
        var arguments = new JsonObject(args.Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone())));
        var userId = Take(arguments, UserIdArg);
        var messageId = Guid.NewGuid().ToString();
        return binding.Style == XRoadMessageStyle.Rest
            ? ExecuteRestAsync(c, op, binding, client, arguments, messageId, userId, ct)
            : ExecuteSoapAsync(c, binding, client, arguments, messageId, userId, ct);
    }

    public Task<ConnectorSchema> DiscoverAsync(ConnectorDefinition c, SchemaSource? source = null, CancellationToken ct = default) =>
        throw new ConnectorException("X-Road services are described by their providers (WSDL or OpenAPI); define the operations directly.");

    private async Task<ConnectorResult> ExecuteRestAsync(ConnectorDefinition c, ConnectorOperation op, XRoadBinding binding, XRoadMemberId client,
        JsonObject arguments, string messageId, string? userId, CancellationToken ct)
    {
        var service = binding.Service;
        var headers = new Dictionary<string, string>(c.Headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase)
        {
            ["X-Road-Client"] = client.ToString(),
            ["X-Road-Id"] = messageId,
        };
        if (userId is not null)
        {
            headers["X-Road-UserId"] = userId;
        }

        var address = $"{c.Endpoint.TrimEnd('/')}/r1/{Escape(service.Instance)}/{Escape(service.MemberClass)}/{Escape(service.MemberCode)}/{Escape(service.Subsystem)}/{Escape(service.ServiceCode)}";
        var viaRest = c with { Protocol = ConnectorProtocol.Rest, Endpoint = address, Headers = headers };
        var result = await rest.ExecuteAsync(viaRest, op with { Rest = new RestBinding(binding.Method, binding.Path ?? string.Empty, FileArg: binding.FileArg) }, arguments, ct)
            .ConfigureAwait(false);
        return result.Headers?.FirstOrDefault(h => string.Equals(h.Key, "X-Road-Error", StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } error
            ? result with { Success = false, Error = $"X-Road: {error}" }
            : result;
    }

    private async Task<ConnectorResult> ExecuteSoapAsync(ConnectorDefinition c, XRoadBinding binding, XRoadMemberId client, JsonObject arguments,
        string messageId, string? userId, CancellationToken ct)
    {
        var envelope = Envelope(binding, client, arguments, messageId, userId);
        var headers = await auth.BuildAsync(c, ct).ConfigureAwait(false);
        using var response = await http.SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, new Uri(c.Endpoint))
            {
                Content = new StringContent(envelope, Encoding.UTF8, "text/xml"),
            };
            request.Headers.TryAddWithoutValidation("SOAPAction", "\"\"");
            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            return request;
        }, new WireCallOptions { PolicyName = c.PolicyName }, ct).ConfigureAwait(false);

        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var responseHeaders = response.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
        XElement? body;
        try
        {
            body = Load(text).Root?.Element(Soap + "Body");
        }
        catch (XmlException)
        {
            return new ConnectorResult(false, (int)response.StatusCode, JsonValue.Create(text), $"HTTP {(int)response.StatusCode}: not a SOAP answer", responseHeaders);
        }

        if (body?.Element(Soap + "Fault") is { } fault)
        {
            var code = fault.Element("faultcode")?.Value;
            var reason = fault.Element("faultstring")?.Value;
            return new ConnectorResult(false, (int)response.StatusCode, Convert(fault), $"SOAP fault {code}: {reason}", responseHeaders);
        }

        var answer = body?.Elements().FirstOrDefault();
        return new ConnectorResult(response.IsSuccessStatusCode && answer is not null, (int)response.StatusCode,
            answer is null ? null : Convert(answer), answer is null ? $"HTTP {(int)response.StatusCode}: no SOAP body" : null, responseHeaders);
    }

    /// <summary>The X-Road 4.0 SOAP envelope for one call.</summary>
    internal static string Envelope(XRoadBinding binding, XRoadMemberId client, JsonObject arguments, string messageId, string? userId)
    {
        var service = binding.Service;
        XNamespace ns = binding.RequestNamespace ?? string.Empty;
        var request = new XElement(ns + (binding.RequestElement ?? service.ServiceCode));
        if (binding.BodyArg is { } bodyArg && Take(arguments, bodyArg) is { } xml)
        {
            request.Add(Load(xml).Root);
        }

        foreach (var (name, value) in arguments)
        {
            AddValue(request, ns + name, value);
        }

        var clientElement = new XElement(Xrd + "client", new XAttribute(Id + "objectType", client.Subsystem is null ? "MEMBER" : "SUBSYSTEM"),
            new XElement(Id + "xRoadInstance", client.Instance),
            new XElement(Id + "memberClass", client.MemberClass),
            new XElement(Id + "memberCode", client.MemberCode));
        if (client.Subsystem is not null)
        {
            clientElement.Add(new XElement(Id + "subsystemCode", client.Subsystem));
        }

        var serviceElement = new XElement(Xrd + "service", new XAttribute(Id + "objectType", "SERVICE"),
            new XElement(Id + "xRoadInstance", service.Instance),
            new XElement(Id + "memberClass", service.MemberClass),
            new XElement(Id + "memberCode", service.MemberCode),
            new XElement(Id + "subsystemCode", service.Subsystem),
            new XElement(Id + "serviceCode", service.ServiceCode));
        if (service.ServiceVersion is not null)
        {
            serviceElement.Add(new XElement(Id + "serviceVersion", service.ServiceVersion));
        }

        var header = new XElement(Soap + "Header", clientElement, serviceElement, new XElement(Xrd + "id", messageId));
        if (userId is not null)
        {
            header.Add(new XElement(Xrd + "userId", userId));
        }

        header.Add(new XElement(Xrd + "protocolVersion", "4.0"));
        var envelope = new XElement(Soap + "Envelope",
            new XAttribute(XNamespace.Xmlns + "soapenv", Soap),
            new XAttribute(XNamespace.Xmlns + "xrd", Xrd),
            new XAttribute(XNamespace.Xmlns + "id", Id),
            header,
            new XElement(Soap + "Body", request));
        return new XDocument(new XDeclaration("1.0", "utf-8", null), envelope).ToString(SaveOptions.DisableFormatting);
    }

    private static void AddValue(XElement parent, XName name, JsonNode? value)
    {
        switch (value)
        {
            case JsonArray array:
                foreach (var item in array)
                {
                    AddValue(parent, name, item);
                }

                break;
            case JsonObject obj:
                var element = new XElement(name);
                foreach (var (childName, child) in obj)
                {
                    AddValue(element, name.Namespace + childName, child);
                }

                parent.Add(element);
                break;
            case JsonValue scalar:
                parent.Add(new XElement(name, Text(scalar)));
                break;
            default:
                parent.Add(new XElement(name));
                break;
        }
    }

    private static string Text(JsonValue value) => value.GetValueKind() switch
    {
        JsonValueKind.String => value.GetValue<string>(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => value.ToJsonString(),   // numbers as JSON writes them (invariant)
    };

    private static string? Take(JsonObject arguments, string name)
    {
        if (!arguments.TryGetPropertyValue(name, out var value))
        {
            return null;
        }

        arguments.Remove(name);
        return value is JsonValue v && v.TryGetValue<string>(out var text) ? text : value?.ToJsonString();
    }

    private static XDocument Load(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        return XDocument.Load(reader);
    }

    private static JsonNode? Convert(XElement element) => XmlJson.Parse(element.ToString(SaveOptions.DisableFormatting));

    private static string Escape(string segment) => Uri.EscapeDataString(segment);
}
