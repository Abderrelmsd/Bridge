using System.Net;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;

namespace Bridge.Tests;

public class XRoadTests
{
    private static readonly XRoadMemberId Client = new("EE", "COM", "12345678", "example");
    private static readonly XRoadServiceId Service = new("EE", "GOV", "70000349", "ariregister", "detailandmed_v2", "v1");
    private readonly Handler _h = new();

    private static ConnectorDefinition Connector(params ConnectorOperation[] ops) =>
        new("x1", "t1", "Business register", ConnectorProtocol.XRoad, "https://security-server.local", ops, Settings: new ConnectorSettings(XRoadClient: Client));

    [Fact]
    public async Task Soap_call_sends_an_xroad_envelope_and_reads_the_answer()
    {
        _h.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                <SOAP-ENV:Envelope xmlns:SOAP-ENV="http://schemas.xmlsoap.org/soap/envelope/"><SOAP-ENV:Header/>
                <SOAP-ENV:Body><prod:detailandmed_v2Response xmlns:prod="http://arireg.x-road.eu/producer/">
                <prod:response><prod:nimi>Baltic OÜ</prod:nimi></prod:response></prod:detailandmed_v2Response></SOAP-ENV:Body></SOAP-ENV:Envelope>
                """, System.Text.Encoding.UTF8, "text/xml"),
        };
        using var sp = Host.Build(_h);
        var op = new ConnectorOperation("company", XRoad: new XRoadBinding(Service, RequestNamespace: "http://arireg.x-road.eu/producer/"));

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(Connector(op), "company",
            new JsonObject { ["keha"] = new JsonObject { ["ariregistri_kood"] = 12345678 }, ["_userId"] = "EE38001010000" });

        Assert.True(r.Success);
        Assert.Equal("Baltic OÜ", r.Data!["detailandmed_v2Response"]!["response"]!["nimi"]!.GetValue<string>());
        var sent = XDocument.Parse(_h.Seen.Single().Body!);
        XNamespace id = "http://x-road.eu/xsd/identifiers", xrd = "http://x-road.eu/xsd/xroad.xsd", p = "http://arireg.x-road.eu/producer/";
        Assert.Equal("SUBSYSTEM", sent.Descendants(xrd + "client").Single().Attribute(id + "objectType")!.Value);
        Assert.Equal("example", sent.Descendants(xrd + "client").Single().Element(id + "subsystemCode")!.Value);
        Assert.Equal("detailandmed_v2", sent.Descendants(xrd + "service").Single().Element(id + "serviceCode")!.Value);
        Assert.Equal("v1", sent.Descendants(xrd + "service").Single().Element(id + "serviceVersion")!.Value);
        Assert.Equal("4.0", sent.Descendants(xrd + "protocolVersion").Single().Value);
        Assert.Equal("EE38001010000", sent.Descendants(xrd + "userId").Single().Value);
        Assert.Equal("12345678", sent.Descendants(p + "ariregistri_kood").Single().Value);
        Assert.Empty(sent.Descendants(p + "_userId"));
        Assert.Equal("https://security-server.local/", _h.Seen.Single().Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Soap_fault_is_a_failed_result()
    {
        _h.Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("""
                <SOAP-ENV:Envelope xmlns:SOAP-ENV="http://schemas.xmlsoap.org/soap/envelope/"><SOAP-ENV:Body><SOAP-ENV:Fault>
                <faultcode>Server.ServerProxy.AccessDenied</faultcode><faultstring>Request is not allowed</faultstring>
                </SOAP-ENV:Fault></SOAP-ENV:Body></SOAP-ENV:Envelope>
                """, System.Text.Encoding.UTF8, "text/xml"),
        };
        using var sp = Host.Build(_h);
        var op = new ConnectorOperation("company", XRoad: new XRoadBinding(Service));

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(Connector(op), "company", new JsonObject());

        Assert.False(r.Success);
        Assert.Contains("AccessDenied", r.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rest_call_goes_to_the_r1_address_with_the_client_header()
    {
        _h.Respond = _ => Handler.Json(HttpStatusCode.OK, """{"name":"Baltic OÜ"}""");
        using var sp = Host.Build(_h);
        var service = Service with { ServiceCode = "companies", ServiceVersion = null };
        var op = new ConnectorOperation("company", XRoad: new XRoadBinding(service, XRoadMessageStyle.Rest, Method: "GET", Path: "/companies/{code}"));

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(Connector(op), "company", new JsonObject { ["code"] = "12345678" });

        Assert.True(r.Success);
        var seen = _h.Seen.Single();
        Assert.Equal("https://security-server.local/r1/EE/GOV/70000349/ariregister/companies/companies/12345678", seen.Uri.AbsoluteUri);
        Assert.Equal("EE/COM/12345678/example", seen.Headers["X-Road-Client"]);
        Assert.True(Guid.TryParse(seen.Headers["X-Road-Id"], out _));
    }

    [Fact]
    public async Task A_rest_call_uploads_a_file_and_a_file_comes_back_whole()
    {
        byte[] zip = [0x50, 0x4B, 3, 4, 0xFF, 0xFE, 0];
        var part = "";
        _h.Respond = r =>
        {
            part = string.Join("|", ((MultipartFormDataContent)r.Content!).Select(p => $"{p.Headers.ContentDisposition!.Name}:{p.Headers.ContentDisposition.FileName}:{p.Headers.ContentType}"));
            var answer = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) };
            answer.Content.Headers.ContentType = new("application/zip");
            answer.Content.Headers.ContentDisposition = new("attachment") { FileName = "answer.zip" };
            return answer;
        };
        using var sp = Host.Build(_h);
        var op = new ConnectorOperation("submit", XRoad: new XRoadBinding(Service, XRoadMessageStyle.Rest, Path: "/submit", FileArg: "file"));
        var file = new JsonObject { ["fileName"] = "tsd.xml", ["contentType"] = "application/xml", ["content"] = Convert.ToBase64String("<a/>"u8) };

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(Connector(op), "submit", new JsonObject { ["file"] = file });

        Assert.Equal("file:tsd.xml:application/xml", part);
        Assert.Contains("<a/>", _h.Seen.Single().Body, StringComparison.Ordinal);
        Assert.Equal("answer.zip", (string?)r.Data!["fileName"]);
        Assert.Equal(zip, Convert.FromBase64String((string)r.Data["content"]!));
        await Assert.ThrowsAsync<ConnectorException>(() => sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(Connector(op), "submit", new JsonObject { ["file"] = "x" }));
    }

    [Fact]
    public async Task A_connector_without_a_client_is_refused()
    {
        using var sp = Host.Build(_h);
        var op = new ConnectorOperation("company", XRoad: new XRoadBinding(Service));
        var connector = Connector(op) with { Settings = null };

        await Assert.ThrowsAsync<ConnectorException>(() => sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(connector, "company", new JsonObject()));
        Assert.Empty(_h.Seen);
    }
}
