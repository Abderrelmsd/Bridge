using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using Bridge.Rest;
using Microsoft.Extensions.DependencyInjection;
using Wire;
using Wire.Http;

namespace Bridge.Peppol;

/// <summary>
/// Peppol. <see cref="PeppolAction.Lookup"/> finds a participant: the SML (DNS, U-NAPTR) names its SMP, and the SMP says which
/// documents it receives and at which endpoints. <see cref="PeppolAction.Send"/> wraps a UBL document in its Standard Business
/// Document Header (SBDH) and hands it to the access point named in <see cref="PeppolSettings.AccessPoint"/>, itself a
/// connector (an access-point provider's API). Sending over AS4 directly is an access point's own job and needs a Peppol
/// access-point certificate, so it isn't done here. Participants are <c>scheme-less</c> ids like <c>0191:12345678</c>.
/// </summary>
internal sealed class PeppolConnector(IWireHttpClient http, ISmlResolver sml, IServiceProvider services, TimeProvider time) : IConnectorProtocol
{
    internal const string ParticipantScheme = "iso6523-actorid-upis";
    internal const string DocumentScheme = "busdox-docid-qns";
    internal const string ProcessScheme = "cenbii-procid-ubl";
    private static readonly XNamespace Sbdh = "http://www.unece.org/cefact/namespaces/StandardBusinessDocumentHeader";

    public ConnectorProtocol Protocol => ConnectorProtocol.Peppol;

    public Task<ConnectorResult> ExecuteAsync(ConnectorDefinition c, ConnectorOperation op, JsonObject args, CancellationToken ct = default)
    {
        var binding = op.Peppol ?? throw new ConnectorException($"Operation '{op.Name}' has no Peppol binding.");
        var settings = c.Settings?.Peppol ?? throw new ConnectorException($"Connector '{c.Name}' needs Settings.Peppol.");
        return binding.Action switch
        {
            PeppolAction.Lookup => LookupAsync(c, settings, Required(args, "participant", op.Name), String(args, "documentTypeId") ?? binding.DocumentTypeId, ct),
            PeppolAction.Send => SendAsync(settings, binding, args, op.Name, ct),
            _ => throw new ConnectorException($"Unknown Peppol action {binding.Action}."),
        };
    }

    public Task<ConnectorSchema> DiscoverAsync(ConnectorDefinition c, SchemaSource? source = null, CancellationToken ct = default) =>
        throw new ConnectorException("Peppol's operations are fixed (lookup, send); define them directly.");

    private async Task<ConnectorResult> LookupAsync(ConnectorDefinition c, PeppolSettings settings, string participant, string? documentTypeId, CancellationToken ct)
    {
        var smp = await sml.FindSmpAsync(SmlName(participant, settings.SmlZone), ct).ConfigureAwait(false);
        if (smp is null)
        {
            return new ConnectorResult(false, null, new JsonObject { ["participant"] = participant, ["registered"] = false }, "Not registered in Peppol.");
        }

        var participantPath = Uri.EscapeDataString($"{ParticipantScheme}::{participant}");
        var group = await GetXmlAsync(c, new Uri($"{smp.TrimEnd('/')}/{participantPath}"), ct).ConfigureAwait(false);
        if (group is null)
        {
            return new ConnectorResult(false, null, new JsonObject { ["participant"] = participant, ["registered"] = false, ["smp"] = smp }, "The SMP doesn't know the participant.");
        }

        var documentTypes = new JsonArray();
        foreach (var href in group.Descendants().Where(e => e.Name.LocalName == "ServiceMetadataReference").Select(e => (string?)e.Attribute("href")))
        {
            var marker = "/services/";
            if (href?.IndexOf(marker, StringComparison.Ordinal) is int at and >= 0)
            {
                var id = Uri.UnescapeDataString(href[(at + marker.Length)..]);
                documentTypes.Add(id.StartsWith(DocumentScheme + "::", StringComparison.Ordinal) ? id[(DocumentScheme.Length + 2)..] : id);
            }
        }

        var data = new JsonObject { ["participant"] = participant, ["registered"] = true, ["smp"] = smp, ["documentTypes"] = documentTypes };
        if (documentTypeId is not null)
        {
            var documentPath = Uri.EscapeDataString($"{DocumentScheme}::{documentTypeId}");
            var metadata = await GetXmlAsync(c, new Uri($"{smp.TrimEnd('/')}/{participantPath}/services/{documentPath}"), ct).ConfigureAwait(false);
            var endpoints = new JsonArray();
            foreach (var process in metadata?.Descendants().Where(e => e.Name.LocalName == "Process") ?? [])
            {
                var processId = process.Elements().FirstOrDefault(e => e.Name.LocalName == "ProcessIdentifier")?.Value;
                foreach (var endpoint in process.Descendants().Where(e => e.Name.LocalName == "Endpoint"))
                {
                    endpoints.Add(new JsonObject
                    {
                        ["processId"] = processId,
                        ["transportProfile"] = (string?)endpoint.Attribute("transportProfile"),
                        ["address"] = endpoint.Elements().FirstOrDefault(e => e.Name.LocalName == "EndpointURI")?.Value,
                    });
                }
            }

            data["documentTypeId"] = documentTypeId;
            data["accepts"] = endpoints.Count > 0;
            data["endpoints"] = endpoints;
        }

        return new ConnectorResult(true, null, data);
    }

    private async Task<ConnectorResult> SendAsync(PeppolSettings settings, PeppolBinding binding, JsonObject args, string operation, CancellationToken ct)
    {
        var accessPoint = settings.AccessPoint ?? throw new ConnectorException("Peppol sending needs Settings.Peppol.AccessPoint (the access point's connector).");
        var receiver = Required(args, "receiver", operation);
        var documentTypeId = String(args, "documentTypeId") ?? binding.DocumentTypeId ?? throw new ConnectorException($"Operation '{operation}' needs a documentTypeId.");
        var processId = String(args, "processId") ?? binding.ProcessId ?? throw new ConnectorException($"Operation '{operation}' needs a processId.");
        var instanceId = Guid.NewGuid().ToString();
        var sbdh = Wrap(Required(args, "document", operation), settings.SenderId, receiver, documentTypeId, processId, settings.SenderCountry, instanceId, time.GetUtcNow());

        var runtime = services.GetRequiredService<IConnectorRuntime>();
        var result = await runtime.ExecuteAsync(accessPoint, settings.AccessPointOperation, new JsonObject
        {
            ["document"] = sbdh,
            ["sender"] = settings.SenderId,
            ["receiver"] = receiver,
            ["documentTypeId"] = documentTypeId,
            ["processId"] = processId,
            ["instanceId"] = instanceId,
        }, ct).ConfigureAwait(false);
        return result with { Data = new JsonObject { ["instanceId"] = instanceId, ["accessPoint"] = result.Data?.DeepClone() } };
    }

    /// <summary>The SBDH around a UBL document, as Peppol's envelope specification asks (with the sender's country, C1).</summary>
    internal static string Wrap(string document, string sender, string receiver, string documentTypeId, string processId, string senderCountry,
        string instanceId, DateTimeOffset now)
    {
        var root = Load(document).Root ?? throw new ConnectorException("The document is empty.");
        var standard = root.Name.NamespaceName;
        var header = new XElement(Sbdh + "StandardBusinessDocumentHeader",
            new XElement(Sbdh + "HeaderVersion", "1.0"),
            new XElement(Sbdh + "Sender", new XElement(Sbdh + "Identifier", new XAttribute("Authority", ParticipantScheme), sender)),
            new XElement(Sbdh + "Receiver", new XElement(Sbdh + "Identifier", new XAttribute("Authority", ParticipantScheme), receiver)),
            new XElement(Sbdh + "DocumentIdentification",
                new XElement(Sbdh + "Standard", standard),
                new XElement(Sbdh + "TypeVersion", "2.1"),
                new XElement(Sbdh + "InstanceIdentifier", instanceId),
                new XElement(Sbdh + "Type", root.Name.LocalName),
                new XElement(Sbdh + "CreationDateAndTime", now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture))),
            new XElement(Sbdh + "BusinessScope",
                Scope("DOCUMENTID", documentTypeId, DocumentScheme),
                Scope("PROCESSID", processId, ProcessScheme),
                Scope("COUNTRY_C1", senderCountry.ToUpperInvariant(), null)));
        var envelope = new XElement(Sbdh + "StandardBusinessDocument", header, root);
        return new XDocument(new XDeclaration("1.0", "utf-8", null), envelope).ToString(SaveOptions.DisableFormatting);

        static XElement Scope(string type, string value, string? scheme)
        {
            var scope = new XElement(Sbdh + "Scope", new XElement(Sbdh + "Type", type), new XElement(Sbdh + "InstanceIdentifier", value));
            if (scheme is not null)
            {
                scope.Add(new XElement(Sbdh + "Identifier", scheme));
            }

            return scope;
        }
    }

    /// <summary>
    /// The DNS name the SML publishes a participant's SMP under: the Base32 (no padding) of the SHA-256 of the lower-cased
    /// participant id, then the scheme, then the SML zone.
    /// </summary>
    internal static string SmlName(string participant, string zone)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(participant.Trim().ToLowerInvariant()));
        return $"{Base32(hash)}.{ParticipantScheme}.{zone}";
    }

    private static string Base32(byte[] data)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var text = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                text.Append(alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            text.Append(alphabet[(buffer << (5 - bits)) & 31]);
        }

        return text.ToString();
    }

    private async Task<XDocument?> GetXmlAsync(ConnectorDefinition c, Uri address, CancellationToken ct)
    {
        using var response = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, address), new WireCallOptions { PolicyName = c.PolicyName }, ct)
            .ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return Load(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    private static XDocument Load(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        return XDocument.Load(reader);
    }

    private static string? String(JsonObject args, string name) => args[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static string Required(JsonObject args, string name, string operation) =>
        String(args, name) ?? throw new ConnectorException($"Missing argument '{name}' for operation '{operation}'.");
}
