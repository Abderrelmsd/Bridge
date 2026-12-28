# Bridge

Customer-defined connectors to external systems, built on Wire. A connector is data, not code: you describe a system (protocol, endpoint, authentication, operations), store it per tenant, and Bridge executes its operations and can discover the remote schema for you.

Use it when your customers connect their own systems (an ERP, a CRM, a custom API) and you cannot write an integration for each one in advance.

## Install

```bash
dotnet add package Abderrelmsd.Bridge
```

## Quick start

```csharp
services.AddWire(); services.AddBridge();
services.AddBridgeSecretResolver<KeepSecretResolver>();   // resolves ConnectorAuth.SecretRef, e.g. through Keep

// 1. discover the remote API (here from an OpenAPI document)
var schema = await runtime.DiscoverAsync(connector, new SchemaSource(Content: openApiJson));

// 2. save the discovered operations on the connector
var saved = connector with { Operations = schema.ToOperations(), Schema = schema };

// 3. call an operation
var result = await runtime.ExecuteAsync(saved, "getUser", new JsonObject { ["id"] = 42 });
```

## The connector definition

`ConnectorDefinition` is a plain record: id, tenant, name, protocol (`Rest`, `GraphQl`, `Grpc`), endpoint, operations, optional auth, headers, a Wire policy name and the discovered schema. Each `ConnectorOperation` carries the binding for its protocol (`RestBinding`, `GraphQlBinding` or `GrpcBinding`).

**Credentials are never stored in the definition.** `ConnectorAuth` (None, ApiKey, Bearer, Basic, SshKey, SignedJwt) holds only a `SecretRef`, which `IConnectorSecretResolver` turns into the real value at call time. In products that resolver is backed by Keep, but Bridge itself does not depend on Keep.

`SignedJwt` is for services that identify an application by its key: the secret is an RSA private key (PEM), `ConnectorAuth.Jwt` gives the key id, issuer and audience, and every call carries a fresh token signed with RS256 (10 minutes by default).

## Protocols

| Protocol | Executing | Discovery |
|---|---|---|
| `Rest` | Arguments are routed to path placeholders, then the query string, then the JSON body. Wire retries idempotent methods | OpenAPI 3 or Swagger 2 in **JSON**, from pasted content or a URL |
| `GraphQl` | A document plus variables. GraphQL `errors` come back as `Success = false` | Introspection, live or from a pasted result. Runnable documents are generated with depth-1 scalar selections |
| `Grpc` | Unary calls, with JSON translated to and from protobuf using the discovered schema. No generated stubs | Server reflection (v1alpha) or an uploaded `.proto` |
| `XRoad` | X-Road / X-tee through the member's own security server (the endpoint), calling as `Settings.XRoadClient`. SOAP: an X-Road 4.0 envelope, arguments as the request element; REST: `/r1/{service}` with `X-Road-Client`. SOAP faults and `X-Road-Error` come back as `Success = false`; `_userId` goes in the user id header | None (define operations from the provider's WSDL or OpenAPI) |
| `Sftp` | Upload, download, list, delete and move on `sftp://host:port`, with a password (`Basic`) or private key (`SshKey`) from the secret resolver. The host key must match `Settings.SshHostKeySha256` | None |
| `Peppol` | `Lookup`: SML (DNS U-NAPTR) to the participant's SMP, then the documents it receives and their endpoints. `Send`: wraps a UBL document in its SBDH and hands it to `Settings.Peppol.AccessPoint`, itself a connector (an access-point provider's API) | None |

**File uploads.** `FileArg` (REST, and X-Road REST) sends one argument as `multipart/form-data`: an object with `fileName`, `contentType`
and `content` (base64). The other arguments become form fields. An answer that is a file (ZIP, PDF, octet stream) comes back as the same kind of object.

REST argument routing: `{placeholders}` in the path are filled first, then `QueryParams` (or, for GET, DELETE and HEAD, all remaining arguments) go to the query string, and the rest goes into the JSON body (`BodyArg`, or the remainder).

## XML responses

A REST response that is XML (by its content type, or because it starts with `<`) comes back as JSON, like any other result: elements
become objects keyed by local name (namespaces dropped), repeated elements arrays, attributes `@name`, and a leaf's text its value
(`#text` beside attributes). DTDs are refused. Requests accept JSON first, then XML.

## Results and errors

Remote application errors are **results**: an HTTP 4xx/5xx after retries, GraphQL `errors`, or a non-transient gRPC status all return `ConnectorResult` with `Success = false`. Transport failures such as timeouts, open circuits and an unavailable server are **exceptions**, so you can tell "the system said no" from "we could not reach it".

## Schemas

`ConnectorSchema` is protocol-neutral: operations with typed inputs, named types, enums and a ready-to-run binding. Discovery output can be saved straight onto a definition. Weave uses it to compare schemas.

## Storage

Definitions are stored through `IConnectorStore` (tenant-scoped). The in-memory store is the default, so definitions are lost on restart until you provide a durable one.

## Limitations

- Peppol sends through an access point; Bridge is not one. Sending over AS4 directly needs a Peppol access-point certificate (OpenPeppol membership and testing), so that part stays with the access-point provider. SMP answers are read without checking their XML signature.
- X-Road message signing, encryption, TLS to other members and the message log are the security server's job; Bridge talks to the member's own security server only. SOAP attachments (MTOM) are not supported.
- SFTP transfers go through memory, so they suit documents and statements, not very large files.

- REST discovery reads JSON OpenAPI documents only; YAML is not supported.
- gRPC has its own descriptor-driven JSON/protobuf codec, since Google.Protobuf has no dynamic messages. Only unary calls run; streaming methods are ignored. Well-known types (Timestamp, Struct, Any) and imports are not resolved, and those fields are skipped.
- The gRPC reflection path is verified by descriptor-conversion tests but has not been run against a live reflection server.

## Depends on

Wire.
