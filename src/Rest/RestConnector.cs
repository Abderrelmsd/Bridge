using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Wire;
using Wire.Http;

namespace Bridge.Rest;

/// <summary>
/// REST over Wire. Rules: <c>{placeholders}</c> in the path come from arguments; <c>QueryParams</c> (or, for GET/HEAD/DELETE,
/// every remaining argument) go in the query string; for POST/PUT/PATCH the <c>BodyArg</c> argument (or all remaining
/// arguments as an object) is the JSON body. Idempotent methods are retried by Wire; POST is not.
/// </summary>
internal sealed partial class RestConnector(IWireHttpClient http, AuthHeaderBuilder auth) : IConnectorProtocol
{
    public ConnectorProtocol Protocol => ConnectorProtocol.Rest;

    public async Task<ConnectorResult> ExecuteAsync(ConnectorDefinition c, ConnectorOperation op, JsonObject args, CancellationToken ct = default)
    {
        var b = op.Rest ?? throw new ConnectorException($"Operation '{op.Name}' has no REST binding.");
        var method = new HttpMethod(b.Method.ToUpperInvariant());
        var remaining = new JsonObject(args.Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone())));

        var path = PlaceholderRegex().Replace(b.Path, m =>
        {
            var name = m.Groups[1].Value;
            if (!remaining.TryGetPropertyValue(name, out var v) || v is null) throw new ConnectorException($"Missing path argument '{name}' for operation '{op.Name}'.");
            remaining.Remove(name);
            return Uri.EscapeDataString(Scalar(v));
        });

        var query = new List<KeyValuePair<string, string>>();
        var bodyless = method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Delete;
        foreach (var name in (b.QueryParams ?? (bodyless ? [.. remaining.Select(kv => kv.Key)] : [])).ToList())
        {
            if (!remaining.TryGetPropertyValue(name, out var v) || v is null) continue;
            remaining.Remove(name);
            foreach (var s in v is JsonArray arr ? arr.Where(x => x is not null).Select(x => Scalar(x!)) : [Scalar(v)])
                query.Add(new(name, s));
        }

        JsonNode? body = null;
        var file = b.FileArg is null ? null : Upload.Take(b.FileArg, remaining, op.Name);
        if (!bodyless && file is null)
        {
            if (b.BodyArg is not null) { remaining.TryGetPropertyValue(b.BodyArg, out body); remaining.Remove(b.BodyArg); body = body?.DeepClone(); }
            else if (remaining.Count > 0) body = remaining;
        }

        var url = new StringBuilder(c.Endpoint.TrimEnd('/')).Append('/').Append(path.TrimStart('/'));
        if (query.Count > 0)
            url.Append('?').Append(string.Join('&', query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}")));
        var uri = new Uri(url.ToString());
        var headers = await auth.BuildAsync(c, ct).ConfigureAwait(false);

        using var response = await http.SendAsync(() =>
        {
            var req = new HttpRequestMessage(method, uri);
            foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
            req.Headers.Accept.ParseAdd("application/json");
            req.Headers.Accept.ParseAdd("application/xml;q=0.9");
            if (file is not null) req.Content = file.ToContent();
            else if (body is not null) req.Content = JsonContent.Create(body);
            return req;
        }, new WireCallOptions { PolicyName = c.PolicyName }, ct).ConfigureAwait(false);

        JsonNode? data = null;
        string text = "";
        if (response.Content.Headers.ContentType?.MediaType is "application/zip" or "application/octet-stream" or "application/pdf")
        {
            // A file would be damaged as text: it comes back in the shape FileArg takes.
            data = new JsonObject
            {
                ["fileName"] = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"'),
                ["contentType"] = response.Content.Headers.ContentType.MediaType,
                ["content"] = Convert.ToBase64String(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false)),
            };
        }
        else text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (text.Length > 0)
        {
            if (XmlJson.LooksLikeXml(response.Content.Headers.ContentType?.MediaType, text))
            {
                try { data = XmlJson.Parse(text); } catch (System.Xml.XmlException) { data = JsonValue.Create(text); }
            }
            else
            {
                try { data = JsonNode.Parse(text); } catch (JsonException) { data = JsonValue.Create(text); }
            }
        }
        var ok = response.IsSuccessStatusCode;
        return new ConnectorResult(ok, (int)response.StatusCode, data, ok ? null : $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
            response.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value)));
    }

    public async Task<ConnectorSchema> DiscoverAsync(ConnectorDefinition c, SchemaSource? source = null, CancellationToken ct = default)
    {
        var content = source?.Content;
        if (content is null)
        {
            var url = source?.Url ?? throw new ConnectorException("REST discovery needs an OpenAPI document: pass SchemaSource.Content or SchemaSource.Url.");
            var headers = await auth.BuildAsync(c, ct).ConfigureAwait(false);
            using var res = await http.SendAsync(() =>
            {
                var r = new HttpRequestMessage(HttpMethod.Get, url);
                foreach (var (k, v) in headers) r.Headers.TryAddWithoutValidation(k, v);
                return r;
            }, new WireCallOptions { PolicyName = c.PolicyName }, ct).ConfigureAwait(false);
            res.EnsureSuccessStatusCode();
            content = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        return OpenApiImporter.Import(content);
    }

    private static string Scalar(JsonNode v) => v is JsonValue jv
        ? (jv.TryGetValue<string>(out var s) ? s : jv.TryGetValue<bool>(out var b) ? (b ? "true" : "false") : Convert.ToString(jv.GetValue<object>() is JsonElement e ? e.ToString() : jv.GetValue<object>(), CultureInfo.InvariantCulture) ?? "")
        : v.ToJsonString();

    /// <summary>One file and its form fields; a new content per attempt, since a sent content is disposed.</summary>
    private sealed record Upload(string Part, string FileName, string ContentType, byte[] Content, List<KeyValuePair<string, string>> Fields)
    {
        public static Upload Take(string arg, JsonObject arguments, string operation)
        {
            if (!arguments.TryGetPropertyValue(arg, out var node) || node is not JsonObject file
                || (string?)file["fileName"] is not { Length: > 0 } name || (string?)file["contentType"] is not { Length: > 0 } type || (string?)file["content"] is not { } content)
                throw new ConnectorException($"Operation '{operation}' needs the file '{arg}' with fileName, contentType and content (base64).");
            arguments.Remove(arg);
            byte[] bytes;
            try { bytes = Convert.FromBase64String(content); }
            catch (FormatException e) { throw new ConnectorException($"The file '{arg}' of operation '{operation}' is not base64.", e); }
            return new Upload(arg, name, type, bytes, [.. arguments.Where(a => a.Value is not null).Select(a => KeyValuePair.Create(a.Key, Scalar(a.Value!)))]);
        }

        public MultipartFormDataContent ToContent()
        {
            var form = new MultipartFormDataContent();
            foreach (var (name, value) in Fields) form.Add(new StringContent(value), name);
            var part = new ByteArrayContent(Content);
            part.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(ContentType);
            form.Add(part, Part, FileName);
            return form;
        }
    }

    [GeneratedRegex(@"\{([^}/]+)\}")]
    private static partial Regex PlaceholderRegex();
}
