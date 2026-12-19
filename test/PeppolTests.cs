using System.Net;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Bridge.Peppol;
using Microsoft.Extensions.DependencyInjection;

namespace Bridge.Tests;

public class PeppolTests
{
    private const string Invoice = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2::Invoice##urn:cen.eu:en16931:2017#compliant#urn:fdc:peppol.eu:2017:poacc:billing:3.0::2.1";
    private const string Billing = "urn:fdc:peppol.eu:2017:poacc:billing:01:1.0";
    private readonly Handler _h = new();

    private static ConnectorDefinition Connector(PeppolSettings settings, params ConnectorOperation[] ops) =>
        new("p1", "t1", "Peppol", ConnectorProtocol.Peppol, "peppol:", ops, Settings: new ConnectorSettings(Peppol: settings));

    [Fact]
    public void Sml_name_is_base32_of_the_lower_cased_participant_hash()
    {
        var name = PeppolConnector.SmlName("0191:12345678", PeppolSettings.TestSml);
        var hash = name.Split('.')[0];
        Assert.Equal(52, hash.Length);
        Assert.Matches("^[A-Z2-7]+$", hash);
        Assert.EndsWith(".iso6523-actorid-upis.acc.edelivery.tech.ec.europa.eu", name, StringComparison.Ordinal);
        Assert.Equal(name, PeppolConnector.SmlName(" 0191:12345678 ".ToUpperInvariant(), PeppolSettings.TestSml));
    }

    [Theory]
    [InlineData("!^.*$!https://smp.example.eu!", "https://smp.example.eu")]
    [InlineData("!^.*$!ftp://nope!", null)]
    [InlineData("x", null)]
    public void Naptr_expression_gives_the_smp_address(string expression, string? expected)
    {
        Assert.Equal(expected, DnsSmlResolver.Address(expression));
    }

    [Fact]
    public void Lowest_order_meta_smp_record_wins()
    {
        Assert.Equal("https://b", DnsSmlResolver.Pick([(20, 1, "Meta:SMP", "!^.*$!https://a!"), (10, 1, "Meta:SMP", "!^.*$!https://b!"), (1, 1, "other", "!^.*$!https://c!")]));
    }

    [Fact]
    public async Task Lookup_reads_the_participants_documents_and_endpoints_from_its_smp()
    {
        _h.Respond = r => r.RequestUri!.AbsolutePath.Contains("/services/", StringComparison.Ordinal)
            ? Xml($"""
                <SignedServiceMetadata xmlns="http://busdox.org/serviceMetadata/publishing/1.0/"><ServiceMetadata><ServiceInformation>
                <ProcessList><Process><ProcessIdentifier scheme="cenbii-procid-ubl">{Billing}</ProcessIdentifier><ServiceEndpointList>
                <Endpoint transportProfile="peppol-transport-as4-v2_0"><EndpointURI xmlns="http://www.w3.org/2005/08/addressing">https://ap.example.eu/as4</EndpointURI></Endpoint>
                </ServiceEndpointList></Process></ProcessList></ServiceInformation></ServiceMetadata></SignedServiceMetadata>
                """)
            : Xml($"""
                <ServiceGroup xmlns="http://busdox.org/serviceMetadata/publishing/1.0/"><ServiceMetadataReferenceCollection>
                <ServiceMetadataReference href="https://smp.example.eu/iso6523-actorid-upis%3A%3A0191%3A12345678/services/{Uri.EscapeDataString("busdox-docid-qns::" + Invoice)}"/>
                </ServiceMetadataReferenceCollection></ServiceGroup>
                """);
        var sml = new FakeSml("https://smp.example.eu");
        using var sp = Host.Build(_h, sml: sml);
        var c = Connector(new PeppolSettings("0191:87654321", "EE", SmlZone: PeppolSettings.TestSml), new ConnectorOperation("lookup", Peppol: new PeppolBinding(PeppolAction.Lookup)));

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "lookup", new JsonObject { ["participant"] = "0191:12345678", ["documentTypeId"] = Invoice });

        Assert.True(r.Success);
        Assert.Equal(PeppolConnector.SmlName("0191:12345678", PeppolSettings.TestSml), sml.Names.Single());
        Assert.Equal(Invoice, r.Data!["documentTypes"]![0]!.GetValue<string>());
        Assert.True(r.Data["accepts"]!.GetValue<bool>());
        Assert.Equal("https://ap.example.eu/as4", r.Data["endpoints"]![0]!["address"]!.GetValue<string>());
        Assert.Equal(Billing, r.Data["endpoints"]![0]!["processId"]!.GetValue<string>());
        Assert.Equal("/iso6523-actorid-upis%3A%3A0191%3A12345678", _h.Seen[0].Uri.AbsolutePath);
    }

    [Fact]
    public async Task Lookup_of_an_unregistered_participant_says_so()
    {
        using var sp = Host.Build(_h, sml: new FakeSml(null));
        var c = Connector(new PeppolSettings("0191:87654321", "EE"), new ConnectorOperation("lookup", Peppol: new PeppolBinding(PeppolAction.Lookup)));

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "lookup", new JsonObject { ["participant"] = "0191:12345678" });

        Assert.False(r.Success);
        Assert.False(r.Data!["registered"]!.GetValue<bool>());
        Assert.Empty(_h.Seen);
    }

    [Fact]
    public async Task Send_wraps_the_document_in_an_sbdh_and_hands_it_to_the_access_point()
    {
        _h.Respond = _ => Handler.Json(HttpStatusCode.Accepted, """{"messageId":"ap-1"}""");
        using var sp = Host.Build(_h, sml: new FakeSml(null));
        var accessPoint = Host.Rest("https://ap-provider.test/api", ops: new ConnectorOperation("send", Rest: new RestBinding("POST", "/outbox")));
        var c = Connector(new PeppolSettings("0191:87654321", "ee", accessPoint),
            new ConnectorOperation("send", Peppol: new PeppolBinding(PeppolAction.Send, Invoice, Billing)));
        const string ubl = """<Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"><ID>INV-7</ID></Invoice>""";

        var r = await sp.GetRequiredService<IConnectorRuntime>().ExecuteAsync(c, "send", new JsonObject { ["receiver"] = "0191:12345678", ["document"] = ubl });

        Assert.True(r.Success);
        Assert.Equal("ap-1", r.Data!["accessPoint"]!["messageId"]!.GetValue<string>());
        var seen = _h.Seen.Single();
        Assert.Equal("https://ap-provider.test/api/outbox", seen.Uri.AbsoluteUri);
        var body = JsonNode.Parse(seen.Body!)!;
        Assert.Equal("0191:12345678", body["receiver"]!.GetValue<string>());
        Assert.Equal(r.Data["instanceId"]!.GetValue<string>(), body["instanceId"]!.GetValue<string>());
        var sbdh = XDocument.Parse(body["document"]!.GetValue<string>());
        XNamespace s = "http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader";
        Assert.Equal("0191:87654321", sbdh.Descendants(s + "Sender").Single().Value);
        Assert.Equal("Invoice", sbdh.Descendants(s + "Type").First().Value);
        Assert.Contains(sbdh.Descendants(s + "Scope"), e => e.Element(s + "Type")!.Value == "COUNTRY_C1" && e.Element(s + "InstanceIdentifier")!.Value == "EE");
        Assert.Contains(sbdh.Descendants(s + "Scope"), e => e.Element(s + "Type")!.Value == "DOCUMENTID" && e.Element(s + "InstanceIdentifier")!.Value == Invoice);
        Assert.Equal("INV-7", sbdh.Descendants(XName.Get("ID", "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2")).Single().Value);
    }

    private static HttpResponseMessage Xml(string xml) => new(HttpStatusCode.OK) { Content = new StringContent(xml, System.Text.Encoding.UTF8, "application/xml") };
}
