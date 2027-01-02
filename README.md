# easyssf-dotnet

Building blocks for the
[OpenID Shared Signals Framework (SSF)](https://openid.net/specs/openid-sharedsignals-framework-1_0.html)
in .NET, with CAEP, RISC and SCIM Events, for both sides of it:

- A **receiver** gets security events from a transmitter, such as an identity provider, and acts
  on them. It comes as a library without framework dependencies, a hosting package for any .NET
  host, an ASP.NET Core integration and database stores, all released on
  [NuGet.org](https://www.nuget.org/profiles/easyssf).
- A **transmitter** sends security events to its receivers. It comes as a library, a hosting
  package, an ASP.NET Core integration and database stores. It lives in this repository and is
  **not released yet**: it is an experimental proof of concept, and its API changes without
  notice.

As a receiver you don't have to write SET verification, metadata discovery, push and poll
delivery, stream management, replay protection or the state that several instances of an
application share. You write a handler that reacts to a security event:

```csharp
builder.AddSsfReceiver().AddEventHandler("CaepSessionRevoked", (context, cancellationToken) =>
{
    SsfSubject subject = context.SubjectFor("CaepSessionRevoked");
    // end what you hold for subject.SessionId or subject.Subject
    return Task.CompletedTask;
});
app.MapSsfPush();
```

The common reactions come ready-made: `AddSsfTokenRevocation()` rejects the access tokens of a
revoked session or user in a JwtBearer scheme, and `AddSsfSessionRevocation()` does the same for
cookie sessions, see [Reacting to revocations](#reacting-to-revocations).

As a transmitter you publish an event where it happens, and easyssf-dotnet signs it, finds the
streams it is for and delivers it:

```csharp
await transmitter.PublishAsync(
    SsfCaepEvent.Of(SsfEventTypes.CaepSessionRevoked, null)!,
    SsfSubject.ForIssSub("https://idp.example", userId));
```

**The receiver is tested against the OpenID Foundation's conformance suite**: it passes the SSF 1.0
and CAEP Interoperability Profile receiver test plans with push and poll delivery, and the test
harness that runs the suite ships with the repository, see [Conformance](#conformance). The
experimental transmitter runs against the transmitter test plans of both, with push and poll
delivery; there the suite plays the receiver.

easyssf-dotnet is a port of [easyssf for Java](https://github.com/easyssf/easyssf), which is the
reference for protocol behaviour; the two share their test suites, their database tables and their
Keycloak setup.

Where to go from here:

| | Receiver | Transmitter |
|---|---|---|
| The concepts, if SSF is new to you | [doc/overview.md](doc/overview.md) | [doc/overview.md](doc/overview.md) |
| A tour: what it does and how to use it | [doc/receiver.md](doc/receiver.md) | [doc/transmitter.md](doc/transmitter.md) |
| Every setting with its default | [doc/receiver-settings.md](doc/receiver-settings.md) | [doc/transmitter-settings.md](doc/transmitter-settings.md) |
| First steps | [Getting started](#getting-started) | [A first transmitter](doc/transmitter.md#a-first-transmitter-with-aspnet-core) |
| In this README | [Reacting to revocations](#reacting-to-revocations), [Sharing state between instances](#sharing-state-between-instances), [Verifying a SET](#verifying-a-set), [Receiving pushed SETs](#receiving-pushed-sets), [Polling and stream management](#polling-and-stream-management), [Typed handlers](#typed-handlers), [Testing your receiver](#testing-your-receiver) | |
| Reference | this README | [`EasySsf.Transmitter`](src/EasySsf.Transmitter/README.md), [its examples](examples-transmitter/README.md) |

| | |
|---|---|
| **Status** | The receiver is experimental and has every feature of the Java library. It has been on [NuGet.org](https://www.nuget.org/profiles/easyssf) since `0.9.0`; below 1.0 a minor version may break the API. The transmitter is not published |
| **.NET** | 10, the current LTS; older runtimes leave support in November 2026 and are not targeted |
| **Package prefix** | `EasySsf` |
| **License** | Apache-2.0 |

## Projects

Shared by both sides, and for tests:

| Project | | Depends on |
|---|---|---|
| `EasySsf.Core` | The data structures of SSF: SETs, subjects, event types, the typed CAEP, RISC and SCIM events, stream configuration, transmitter metadata, as immutable records over `System.Text.Json` elements. Trim- and AOT-safe, no reflection-based serialization. | nothing |
| `EasySsf.Testing` | Test support: a transmitter that signs SETs, serves its JWK Set and metadata, hands out access tokens and emulates the stream management and poll endpoints, all through an `HttpMessageHandler`, see [Testing your receiver](#testing-your-receiver). | `EasySsf.Core` |

The receiver:

| Project | | Depends on |
|---|---|---|
| `EasySsf.Receiver` | The receiver, independent of any framework: SET verification, de-duplication, event handlers, push handling, polling, stream management, CAEP, RISC and SCIM handlers, token revocation and session termination, metrics. | `EasySsf.Core`, `Microsoft.IdentityModel.JsonWebTokens`, `Microsoft.Extensions.Logging.Abstractions` |
| `EasySsf.Receiver.Hosting` | The receiver for any `Microsoft.Extensions.Hosting` application: `SsfReceiverOptions` bound from `EasySsf:Receiver`, `AddSsfReceiver()`, the `SsfTransmitterFactory` that builds the parts from the options, validation on start, the hosted service that registers streams and polls, and a health check. | `EasySsf.Receiver`, `Microsoft.Extensions.Hosting.Abstractions`, `.Http`, `.Options.ConfigurationExtensions`, `.Diagnostics.HealthChecks` |
| `EasySsf.Receiver.AspNetCore` | `MapSsfPush()`, the endpoint the transmitter pushes SETs to, and the revocation hooks for JwtBearer (`AddSsfTokenRevocation()`) and cookie authentication (`AddSsfSessionRevocation()`). | `EasySsf.Receiver.Hosting`, ASP.NET Core, `Microsoft.AspNetCore.Authentication.JwtBearer` |
| `EasySsf.Receiver.Data` | The database stores of the receiver on ADO.NET, in plain SQL on the tables of the Java library: processed SETs, revocations and the acknowledgements a poller owes, shared by all instances of an application; `AddDatabaseStores()` for the host, `DbSsfSchema` with the SQL for a migration tool, a cleanup of expired rows. | `EasySsf.Receiver.Hosting`, `System.Data.Common` |
| [`examples-receiver/`](examples-receiver) | A resource server and an OIDC client that receive events from a Keycloak transmitter, with a Docker Compose setup for Keycloak, and a SCIM provisioning example with a demo transmitter of its own, see [Examples](#examples). Not published. | |

The transmitter. These projects are in no release and not on NuGet.org:

| Project | | Depends on |
|---|---|---|
| [`EasySsf.Transmitter`](src/EasySsf.Transmitter) | The transmitter, independent of any framework: metadata, stream management, signing, and poll and push delivery through an outbox. It keeps everything in memory unless it is given other stores. A proof of concept that uses the core from the producing side, and that the receiver is tested against. See its [README](src/EasySsf.Transmitter/README.md). | `EasySsf.Core`, `Microsoft.Extensions.Logging.Abstractions` |
| `EasySsf.Transmitter.Hosting` | The transmitter for any `Microsoft.Extensions.Hosting` application, a worker as well: options bound from `EasySsf:Transmitter`, `AddSsfTransmitter()`, the background service that delivers, metrics and a health check. No web stack. | `EasySsf.Transmitter` |
| `EasySsf.Transmitter.AspNetCore` | `MapSsfTransmitter()`, the endpoints of the transmitter, and `MapSsfTransmitterOutbox()` for whoever operates it. | `EasySsf.Transmitter.Hosting`, ASP.NET Core |
| `EasySsf.Transmitter.Data` | The stores of the transmitter on ADO.NET, in plain SQL on the tables of the Java library: the outbox, streams, their subjects and the receiver registrations. | `EasySsf.Transmitter` |
| [`examples-transmitter/`](examples-transmitter) | An application that is a transmitter, one that is a receiver and a transmitter at once, and a transmitter for the events of the OpenID WISE profile. | |

The OpenID conformance suite:

| Project | | Depends on |
|---|---|---|
| `EasySsf.Testing.Conformance` | Runs the OpenID conformance suite's SSF receiver test plans against a receiver under test, in any framework: the suite started with Testcontainers, the scenarios the receiver plays, the plans and the expected outcome of every module, see [Conformance](#conformance). Built with the solution, not published. | `EasySsf.Receiver`, Testcontainers |
| [`tests/EasySsf.Conformance.Receiver`](tests/EasySsf.Conformance.Receiver) | The receiver under test for the suite, an ASP.NET Core application, and the four plan tests for it. | |

## What the receiver does today

- **Verifies a SET** (RFC 8417): signature against the transmitter's JWK Set, `typ`, `iss`, `aud`,
  `jti`, `iat`, `events` and the top-level `sub_id` SSF 1.0 requires. Rejections carry the error
  codes of RFC 8935 (`invalid_request`, `invalid_key`, `invalid_issuer`, `invalid_audience`), so
  a push endpoint can answer with them. A transmitter whose keys cannot be fetched is reported
  separately, as a temporary condition.
- **Caches the JWK Set** and fetches it again when a SET names a key it does not know, rate
  limited so that bogus SETs cannot make the receiver flood the transmitter.
- Accepts only asymmetric signature algorithms (by default RSA with PKCS #1 v1.5 or PSS padding,
  `ES384` and `ES512`) and RSA keys of at least 2048 bits, both configurable.
- Resolves **subjects** (RFC 9493): simple identifiers of every format, complex subjects with
  `user`, `session`, `device`, `tenant` and other members, aliases, the `scim` format of SCIM
  Events, and the conventions of early SSF drafts and of Keycloak behind explicit modes.
- Knows the **event types** of SSF, CAEP, RISC and SCIM Events (RFC 9967) by URI and by alias
  (`CaepSessionRevoked`), and lets you register aliases for vendor specific types.
- **Receives pushed SETs** (RFC 8935): checks the transmitter's `Authorization` header in constant
  time, verifies, **skips SETs it has already processed** (`jti` de-duplication with a lease, so
  that a SET another instance is handling is left alone and one abandoned by a crash is taken
  over), hands verified events to your `ISsfEventHandler`s, and answers `202`, `400` with an RFC
  8935 error document, `401`, `413`, `500` or `503` as the case requires.
- Rejects a SET whose subject has a member the transmitter declared **critical** and the
  application does not interpret, as SSF requires.
- Records **metrics** with `System.Diagnostics.Metrics` under the Java library's names
  (`easyssf.receiver.sets`, `.events`, `.poll`).
- **Discovers the transmitter** from its `.well-known/ssf-configuration` (SSF 1.0, section 7), at
  the location the specification defines and at the one OpenID providers tend to use, and holds
  the transmitter's issuer and endpoints to `https` unless a loopback address or an explicit
  insecure policy says otherwise.
- **Manages its stream** at the transmitter: looks a stream up by identifier, or reuses, updates
  or creates the stream the receiver wants, in the background with retries, and offers an
  `SsfStreamClient` for the stream management API (streams, status, subjects, verification).
- **Polls** the transmitter (RFC 8936) with short or long polling, acknowledges handled SETs and
  reports invalid ones on the next request, keeps acknowledgements in an `ISsfPollAckStore` until
  a request carried them, backs off on `Retry-After`, and authenticates with the client
  credentials grant, renewing the token ahead of its expiry and on a 401. An answer that is not a
  poll response (RFC 8936, section 2.3) fails the poll instead of passing for "no SETs". If a
  store fails on one SET, the other SETs of that response are still handled.
- **Authenticates at the token endpoint** with a client secret, with a JWT it signs
  (`private_key_jwt`), with a JWT of its platform such as the service account token of a Kubernetes
  pod, or with its TLS client certificate, see
  [Authenticating at the token endpoint](#authenticating-at-the-token-endpoint).
- **Revokes access tokens and cookie sessions**: a `session-revoked` event records the session, or
  the user and the time, in an `ISsfTokenRevocationStore`; a JwtBearer scheme then rejects tokens
  with that `sid`, or that `sub` issued up to the event, and a cookie scheme signs such a principal
  out on its next request. An `ISsfSessionTerminator` of the application ends server-side
  sessions when the event arrives, see [Reacting to revocations](#reacting-to-revocations).
- **Typed events**: `SsfCaepEvent` (CAEP 1.0, the common claims of section 2 and the
  event-specific ones of section 3), `SsfRiscEvent` (RISC 1.0) and `SsfScimEvent` with
  `SsfScimSubject` (SCIM Events, RFC 9967), each read from a SET with `In(eventToken)`, and the
  handler base classes that dispatch them, see [Typed handlers](#typed-handlers).

## What the transmitter does

Not released, see [doc/transmitter.md](doc/transmitter.md) for the tour and the
[README of `EasySsf.Transmitter`](src/EasySsf.Transmitter/README.md) for the reference.

- Publishes the transmitter metadata (SSF 1.0, section 7) and its JWK Set.
- Lets a receiver manage its stream (section 8.1): create, read, update, replace and delete it,
  read and set its status, add and remove subjects, and ask for a verification event.
- Knows its receivers by a fixed token or by the access tokens of an authorization server, as JWTs
  or by token introspection, with read or manage access.
- Takes events of any type from the application, signs one SET per event and stream, and delivers
  it through an outbox, pushed (RFC 8935) or polled (RFC 8936), with retries.
- Keeps streams, subjects, receivers and the outbox in a database, records metrics, traces an
  event from its publication to its push, and shows whoever operates it its streams and its
  outbox.

## Getting started

This section is about the receiver. For the transmitter, see
[A first transmitter](doc/transmitter.md#a-first-transmitter-with-aspnet-core).

Reference `EasySsf.Receiver.Hosting` and, for push delivery, `EasySsf.Receiver.AspNetCore`:

```xml
<PackageReference Include="EasySsf.Receiver.Hosting" Version="0.9.0" />
<PackageReference Include="EasySsf.Receiver.AspNetCore" Version="0.9.0" />
```

Configure the transmitter, register the receiver and your handlers, and map the push endpoint:

```json
{
  "EasySsf": {
    "Receiver": {
      "TransmitterIssuer": "https://idp.example/realms/demo",
      "ExpectedAudience": "https://my-app.example",
      "Push": { "ExpectedAuthHeader": "Bearer s3cr3t" }
    }
  }
}
```

```csharp
using EasySsf.Receiver.AspNetCore;
using EasySsf.Receiver.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.AddSsfReceiver()                       // binds EasySsf:Receiver, validates on start
    .AddEventHandler<SessionRevokedHandler>()  // any ISsfEventHandler, SsfCaepEventHandler, ...
    .AddEventHandler("CaepCredentialChange", (context, ct) => credentials.ChangedAsync(context.Subject, ct));
builder.Services.AddHealthChecks().AddSsfReceiver();

var app = builder.Build();
app.MapSsfPush();                              // POST /ssf/push, anonymous: the SET authenticates itself
app.MapHealthChecks("/healthz");
app.Run();
```

The transmitter's metadata is discovered from its issuer on first use, so the application starts
even while the transmitter is down. To poll instead of being pushed to, and to let the receiver
register its own stream:

```json
{
  "EasySsf": {
    "Receiver": {
      "TransmitterIssuer": "https://idp.example/realms/demo",
      "DeliveryMethod": "Poll",
      "Stream": { "Management": "Receiver", "EventsRequested": ["CaepSessionRevoked", "CaepCredentialChange"] },
      "Poll": { "LongPolling": true },
      "OAuth2": {
        "TokenUri": "https://idp.example/realms/demo/protocol/openid-connect/token",
        "ClientId": "my-app", "ClientSecret": "..."
      }
    }
  }
}
```

The hosted service registers the stream and starts polling when the host starts, and acknowledges
what it owes the transmitter when the host stops. The audience of the stream is learned from the
registration, so `ExpectedAudience` is not needed.

- **Several instances** register under the same credentials and reuse the one stream, as the
  registrar finds it on startup. Several instances that start at the same time against a transmitter
  with no stream yet may each create one, unless the transmitter allows a single stream per receiver
  (Keycloak does). Every event is then delivered once per stream, each time with a `jti` of its own,
  so the dedup store cannot recognize them as the same event. Start one instance first, or let the
  transmitter manage the stream.
- **`Stream:DeleteOnShutdown` is for a single instance**: the stream is shared, so the first instance
  to stop deletes it for the others, and the next one to start creates a new stream with a new
  audience.

#### Authenticating at the token endpoint

`OAuth2:ClientAuthenticationMethod` says how the receiver authenticates at the token endpoint,
where it gets the access token for stream management and polling. `OAuth2:TokenUri` has to be
`https`, or `http` on a loopback address, unless `AllowInsecureHttp` is set, because the secret or
assertion is sent there.

| Method | The receiver sends | Settings |
|---|---|---|
| `Basic`, the default | `client_secret_basic` (RFC 6749, section 2.3.1): client id and secret, form-urlencoded, with HTTP basic authentication | `OAuth2:ClientId`, `OAuth2:ClientSecret` |
| `Post` | `client_secret_post`: client id and secret in the request body | `OAuth2:ClientId`, `OAuth2:ClientSecret` |
| `PrivateKeyJwt` | `private_key_jwt` (OpenID Connect Core 1.0, section 9; RFC 7523): a JWT signed with the private key of the receiver, new for every token request and valid for a minute, with the client id as `iss` and `sub` and the token endpoint as `aud` | `OAuth2:ClientId`, `OAuth2:PrivateKeyJwt:PrivateKey` (an RSA or EC key in PEM format, the path of the file or the content), and where needed `PrivateKeyPassword`, `KeyId`, `Algorithm`, `Audience` |
| `ClientAssertion` | a JWT the receiver is given instead of one it signs (RFC 7523, section 2.2), such as the projected service account token of a Kubernetes pod or the federated token of an Azure workload identity; read for every token request | `OAuth2:ClientAssertion:File`, or an `ISsfClientAssertionProvider` registered as a service; `OAuth2:ClientId` is optional |
| `TlsClientAuth` | `tls_client_auth` or `self_signed_tls_client_auth` (RFC 8705, section 2): `client_id` in the request, the certificate in the TLS handshake | `OAuth2:ClientId`, and the certificate on the HTTP clients of the receiver, see below |

```json
"OAuth2": {
  "TokenUri": "https://idp.example/realms/demo/protocol/openid-connect/token",
  "ClientId": "my-app",
  "ClientAuthenticationMethod": "PrivateKeyJwt",
  "PrivateKeyJwt": { "PrivateKey": "/etc/ssf/receiver.key", "KeyId": "receiver-2026" }
}
```

A key on the curve P-256 signs with `ES256`. The receiver logs a warning for that, because
draft-jones-jose-update-alg-recommendations deprecates algorithms on 256-bit curves; prefer an RSA
key of 3072 bits or more, or the curve P-384. For `TlsClientAuth` the certificate belongs to the
HTTP clients, which also call the transmitter, so that access tokens bound to the certificate
(RFC 8705, section 3) work at the stream management and poll endpoints, see below.

Some authorization servers know a client by a certificate and find it by its thumbprint, as
Microsoft Entra ID does for its certificate credentials. For those, give `PrivateKeyJwt` the
certificate: either `OAuth2:PrivateKeyJwt:Certificate` next to the `PrivateKey`, in PEM format, or
`OAuth2:PrivateKeyJwt:CertificateStore:Thumbprint` for a certificate with its key in the
certificate store of the operating system, whose key need not be exportable. The JWT then carries
the SHA-256 thumbprint of the certificate as `x5t#S256` (RFC 7515, section 4.1.8), `typ` and `nbf`,
and an RSA key signs with `PS256` unless `Algorithm` says otherwise:

```json
"OAuth2": {
  "TokenUri": "https://login.microsoftonline.com/<tenant>/oauth2/v2.0/token",
  "ClientId": "<application id>",
  "Scopes": [ "api://<transmitter>/.default" ],
  "ClientAuthenticationMethod": "PrivateKeyJwt",
  "PrivateKeyJwt": { "CertificateStore": { "Thumbprint": "5f 3a ..." } }
}
```

The certificate store is `CurrentUser\My` unless `CertificateStore:StoreLocation` (`LocalMachine`)
and `CertificateStore:StoreName` say otherwise: the certificate store of Windows, the keychain on
macOS, the store of .NET in the home directory on Linux. A workload on Azure without a certificate
uses `ClientAssertion` instead, with the federated token file of its workload identity or an
`ISsfClientAssertionProvider` that asks the managed identity.

The client certificate of `TlsClientAuth` goes on the handlers of the two HTTP clients:

```csharp
foreach (string name in new[] { SsfReceiverDefaults.HttpClientName, SsfReceiverDefaults.PollHttpClientName })
{
    builder.Services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        SslOptions = { ClientCertificates = [X509Certificate2.CreateFromPemFile("receiver.crt", "receiver.key")] },
    });
}
```

Several transmitters go under `EasySsf:Receiver:Transmitters:<name>`, each with the same settings;
the one at `EasySsf:Receiver` is named `default`. SETs are verified by the transmitter that issued
them, and each transmitter authenticates at the push endpoint with its own header. The events of a
transmitter only take effect on the sessions and tokens of the issuers it is responsible for, see
[Issuers a transmitter is responsible for](#issuers-a-transmitter-is-responsible-for). A customizer
replaces or adds parts of any transmitter before it is built:

```csharp
builder.AddSsfReceiver().AddTransmitterCustomizer(transmitter =>
{
    if (transmitter.Name == "okta")
    {
        transmitter.TokenProvider = new MyTokenProvider();
    }
});
```

#### An endpoint per transmitter

By default all transmitters push to one endpoint, `/ssf/push`, and the `iss` of a SET says which
transmitter it is from. With `Push:Endpoints` set to `PerTransmitter`, `MapSsfPush()` gives every transmitter
that delivers by push an endpoint of its own at the endpoint path followed by its name:
`/ssf/push/default` for the one at `EasySsf:Receiver`, `/ssf/push/<name>` for the others. `Both`
keeps the shared endpoint as well.

```json
{
  "EasySsf": {
    "Receiver": {
      "Push": { "Endpoints": "PerTransmitter" },
      "Transmitters": {
        "acme": {
          "TransmitterIssuer": "https://login.acme.example",
          "Push": { "ExpectedAuthHeader": "Bearer acme-secret", "DeliveryEndpointUrl": "https://my-app.example/ssf/push/acme" }
        }
      }
    }
  }
}
```

- The endpoint of a transmitter checks the `ExpectedAuthHeader` of that transmitter before it reads
  the body. The shared endpoint of a receiver with several transmitters cannot: the expected header
  depends on the issuer of the SET, so the body, up to 256 KiB, is read first. With one transmitter
  the shared endpoint checks the header first as well.
- A valid SET of another transmitter of the receiver is rejected with `invalid_issuer`: it came to
  the wrong endpoint.
- A request to a name that belongs to no transmitter delivering by push is answered with `404`.
- A stream the receiver manages has to name the endpoint of its transmitter in
  `Push:DeliveryEndpointUrl`; with `PerTransmitter` a URL that does not end with the path of the
  transmitter is logged with a warning on startup.

Anything you add to the result of `MapSsfPush()`, a rate limiter for instance, applies to all
push endpoints.

Your own `ISsfJtiDedupStore`, `ISsfPollAckStore` or `ISsfReceiverMetrics` registered before
`AddSsfReceiver()` replace the in-memory store, the in-memory acknowledgements and the
`System.Diagnostics.Metrics` meter.

### Reacting to revocations

The receiver records what `session-revoked` events (and the `Revocation:UserEventTypes` you add,
typically `CaepCredentialChange`) revoke, scoped to the issuer of the tokens. Two lines hook that
into the authentication of the application:

```csharp
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options => ...);
builder.Services.AddSsfTokenRevocation();      // rejects access tokens of revoked sessions and users

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    // within Revocation:Ttl, 24 hours by default: the 14 days a cookie lives by default fail the start
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    // a cookie that is renewed as it is used has no bound
    options.SlidingExpiration = false;
});
builder.Services.AddSsfSessionRevocation();    // signs revoked cookie sessions out on their next request
```

| Event | Subject of the event | Effect |
|---|---|---|
| `session-revoked` | names a session (`complex` subject with a `session` member) | access tokens with that `sid`, and cookies of that session, are rejected |
| `session-revoked` | names only a user (`iss_sub`) | access tokens and cookies of that `sub` issued up to the time of the event are rejected |
| a `Revocation:UserEventTypes` event, e.g. `credential-change` | names a user, with or without a session | as above, for the user |
| a `Revocation:UserEventTypes` event | names only a session | as `session-revoked` for that session, as the subject tells no user |

The check reads `iss`, `sub`, `sid` and `iat` from the principal, by their JWT names or the claim
types ASP.NET Core maps them to; a cookie is compared by the time it was issued.

The revocations live in the `ISsfTokenRevocationStore`, in memory for `Revocation:Ttl`, 24 hours by
default. An expired revocation is no longer answered, and it is removed from memory at most once a
minute. The TTL must cover the longest token or cookie lifetime: a revocation that is forgotten
before the token expires makes the token usable again. `AddSsfSessionRevocation()` therefore fails
the start when the cookie's `ExpireTimeSpan` exceeds the TTL, and warns about sliding expiration,
which has no bound. The [database stores](#sharing-state-between-instances) share the revocations
between instances.

An application that keeps sessions server-side registers an `ISsfSessionTerminator` instead or in
addition. The receiver then ends the sessions of the event's subject when the event arrives, and
`SsfSubjectClaimsMatcher` decides which sessions belong to the subject.

Each of the two calls is for one scheme, the default one or the one it names
(`AddSsfTokenRevocation("partner")`). A JwtBearer scheme that was not given the check accepts the
access tokens of a revoked session or user until they expire. The application warns at its start
about such a scheme. The warning only looks at whether `UseSsfTokenRevocation()` was called for
the options of the scheme. It does not see a check you added another way, nor that the events of
the options were replaced after the call, which removes the check.

#### Issuers a transmitter is responsible for

The signature of a SET proves who sent it, not that the sender is responsible for the subject. A
transmitter is therefore responsible for its own issuer, the `iss` of its SETs, and for the issuers
listed in `SubjectIssuers`, nothing else. That matters as soon as a receiver has more than one
transmitter, for instance one identity provider per tenant of an application: one tenant's
transmitter cannot revoke the tokens or end the sessions of another tenant's users, whatever
subject its event names.

- **Access tokens and cookies**: a revocation applies to the tokens of one issuer: the `iss` of the
  event's `iss_sub` identifier, for a session the issuer of the user it belongs to, else the
  transmitter. It is matched against the `iss` of the principal. An event that names an issuer the
  transmitter is not responsible for is ignored with a warning.
- **Server-side sessions**: an event that names another issuer is ignored as well, and the
  `ISsfSessionTerminator` is given the issuers for the subjects that name none (an email address, a
  session identifier). Implement `TerminateSessionsAsync(subject, issuers, cancellationToken)` and
  pass the issuers to `SsfSubjectClaimsMatcher.Matches(..., issuers: issuers)`, which then only
  matches claims whose `iss` is one of them. A terminator that implements only
  `TerminateSessionsAsync(subject, cancellationToken)` keeps working and is protected against
  subjects that name another issuer, but matches subjects without issuer across issuers.

If the transmitter is not the issuer of the tokens, an SSF service next to the identity provider
for instance, name the issuers it is responsible for besides its own and have the transmitter name
the issuer in its events (an `iss_sub` identifier, or a session together with its user). **Its
events are ignored otherwise.**

```json
{
  "EasySsf": {
    "Receiver": {
      "TransmitterIssuer": "https://ssf.acme.example",
      "SubjectIssuers": [ "https://login.acme.example" ]
    }
  }
}
```

An identifier that names no issuer revokes no access tokens of such a transmitter: the revocation
is recorded at the issuer of the transmitter, which none of the tokens carries. Your own handlers
find the issuers in `eventContext.SubjectIssuers`, the one of the SET first.

### Sharing state between instances

A SET is pushed to one instance of an application, and a revocation it records in memory is
unknown to the others. `EasySsf.Receiver.Data` keeps that state in the database of the
application instead, in three tables that are the same as those of the Java library:

```xml
<PackageReference Include="EasySsf.Receiver.Data" Version="0.9.0" />
```

| Table | Store | Content |
|---|---|---|
| `EASYSSF_PROCESSED_SET` | `DbSsfJtiDedupStore` | the SETs that were processed or are being processed (`STATE`), forgotten after `Dedup:Retention` (7 days) |
| `EASYSSF_REVOCATION` | `DbSsfTokenRevocationStore` | revoked sessions and subjects, per issuer, removed after `Revocation:Ttl` |
| `EASYSSF_POLL_ACK` | `DbSsfPollAckStore` | acknowledgements and error reports a polling receiver owes its transmitter until a poll request carried them, forgotten after `Data:AckRetention` (7 days) |
| `EASYSSF_SCHEMA_VERSION` | `DbSsfMigrator` | which numbered migrations of the schema ran, where the receiver applies them itself; the rows of the receiver are those of the component `receiver` |

```csharp
builder.Services.AddNpgsqlDataSource(connectionString);   // registers a DbDataSource
builder.AddSsfReceiver().AddDatabaseStores();
// or, for a provider without a DbDataSource:
builder.AddSsfReceiver().AddDatabaseStores(() => new SqliteConnection(connectionString));
```

- **Tables**: the schema has numbered versions. On SQLite the receiver creates the tables on
  startup, applies the migrations a database has not seen, each once, and notes them in
  `EASYSSF_SCHEMA_VERSION`. When several instances start together, one does the work and the
  others wait. `Data:InitializeSchema=Always` does the same on any other database. Otherwise
  create the tables with your migration tool:

  - [`migration/`](src/EasySsf.Receiver.Data/migration) has the numbered scripts, named for Flyway
    and plain SQL for anything else. `V1__baseline.sql` is the schema of 0.9.0 and every later
    number is one change, with a variant such as `V2__exact_identifiers.mysql.sql` where the SQL
    of a database differs (also `DbSsfSchema.MigrationScript`).
  - [`schema.sql`](src/EasySsf.Receiver.Data/schema.sql) (`DbSsfSchema.SchemaSql`) is the current
    schema for a fresh installation.
  - The scripts named by a release (`V0_1_0__...` to `V0_4_0__...`) lead from the first release to
    the baseline.

  If a table or a column is missing, or the version table says the tables are behind this
  release, the host fails to start and says what to run, rather than failing on the first event. A
  migration that failed stays noted as started: look at what it left, then remove its row from the
  version table.

  The stores use plain SQL (`VARCHAR`, `BIGINT`, timestamps as milliseconds since the epoch; a
  result limit is applied by reading no further) and are tested on SQLite, PostgreSQL, MySQL and
  MariaDB. They have tables for Oracle Database and Microsoft SQL Server as well, see below.

  Every statement the stores run is a member of `SsfReceiverDbStatements`. An installation that
  needs a different statement, for a hint to the optimizer or a table with columns of its own,
  overrides the member and registers its statements as a service before `AddDatabaseStores()`, or
  gives them to the stores it creates itself. A statement has to keep its parameters in their
  order and the conditions of its `WHERE`: the stores rely on them to recognize a second delivery
  and the more recent of two revocations.
- **Oracle Database and Microsoft SQL Server** have types of their own: migration 1 has a variant
  for each (`V1__baseline.oracle.sql`, `V1__baseline.sqlserver.sql`), and
  [`schema-oracle.sql`](src/EasySsf.Receiver.Data/schema-oracle.sql) and
  [`schema-sqlserver.sql`](src/EasySsf.Receiver.Data/schema-sqlserver.sql) are the schemas for an
  installation that creates its tables by hand (`DbSsfSchema.OracleSchemaSql`,
  `SqlServerSchemaSql`), as in easyssf for Java, whose tables they are. A
  `DataSourceSsfDbOperations` for Oracle needs `ParameterPrefix = ":"`. SQL Server compares text
  without its trailing spaces in every collation, so on it the stores keep an identifier with `|`
  behind it, which they add and take off, and the columns have a binary collation: whoever reads
  or writes these tables by other means has to do the same. The stores are tested on both, Oracle
  Database 23ai Free and SQL Server 2022, with all the tests the other databases have. No build
  and no CI job runs those tests, because running the databases means accepting a license, and
  that is up to whoever runs them.

  ```sh
  # with a database somebody started, see the README of easyssf-transmitter-jdbc of easyssf for Java
  EASYSSF_EXTERNAL_DATABASE_TESTS=true \
  EASYSSF_TEST_SQLSERVER='Server=localhost,14330;User Id=sa;Password=...;Encrypt=True;TrustServerCertificate=True' \
  EASYSSF_TEST_ORACLE='User Id=system;Password=...;Data Source=localhost:15210/FREEPDB1' \
  dotnet test tests/EasySsf.Receiver.Data.Tests
  ```

  `EASYSSF_EXTERNAL_DATABASE_TESTS=true` builds the tests with the two drivers, which no other
  build resolves. The other two variables say where each database is; the user has to be allowed
  to create databases, or on Oracle users. Each test creates its own and drops it afterwards. On
  every database, a store checks how its table compares identifiers when the host starts, and
  refuses to start on a table that treats two different identifiers as the same.
- **Identifiers are compared exactly**: the issuer and `jti` of a SET, the id of a session and a
  subject are case-sensitive (RFC 7519, section 4.1.7). The default collations of MySQL and MariaDB
  treat `order-A` and `order-a` as the same, so the second SET would be acknowledged without
  running its handlers, and a revocation would apply to another session. On those two, run
  [`schema-mysql.sql`](src/EasySsf.Receiver.Data/schema-mysql.sql) or
  [`schema-mariadb.sql`](src/EasySsf.Receiver.Data/schema-mariadb.sql) after `schema.sql`
  (`DbSsfSchema.MySqlSchemaSql`, `MariaDbSchemaSql`, and `ExactIdentifierStatements` for another
  table prefix); migration 2 is the same statements, which rebuild the tables. Every store checks
  its table when the host starts, with a row it inserts and removes again. The host does not start
  on a table that treats two identifiers as one or does not keep all of Unicode. A table that
  exists is never rebuilt on the side; the message names the statements to run.

  A session id, a subject or an issuer of a revocation that a column cannot keep (longer than 255
  characters, with U+0000, or not Unicode) is kept as its SHA-256, and `KIND` says so
  (`SESSION/ID`, `SESSION/ISS`, `SESSION/ISS+ID`, the same for `SUBJECT`).

  The issuer of a transmitter, and the name or poll endpoint a poller keeps its acknowledgements
  under, may have 255 characters at most. The stores for processed SETs and for acknowledgements
  keep it as it is and refuse a longer one with a message that says so without quoting it. An
  application whose transmitter has a longer issuer does not start with these stores, and the
  error names the setting (`...:TransmitterIssuer`). Only a store that is used is asked: the one
  for processed SETs unless `Dedup:Enabled` is off, and the one for acknowledgements for a
  transmitter that is polled. A store of your own takes part by implementing
  `RequireStorableIssuerAsync` of `ISsfJtiDedupStore` or `ISsfPollAckStore`, which accepts
  everything by default.
- **Several instances**: a SET is claimed before its handlers run and marked processed afterwards.
  An instance that receives a SET another one is handling leaves it for the transmitter's redelivery,
  neither handling nor acknowledging it, so a handler failure on the first instance is not masked by
  an acknowledgement of the second. The claim is renewed every third of `Dedup:Lease` (60 seconds)
  while the handlers run; a claim that was not renewed for the lease counts as abandoned by a crashed
  instance and the SET is handled again. So the guarantee is at-least-once processing with
  concurrent deliveries suppressed, not exactly-once: keep handlers idempotent and key their side
  effects by `eventContext.IdempotencyKey`.
- **Opting out**: `Data:Enabled=false` keeps the state in memory although the stores were added. An
  `ISsfJtiDedupStore`, `ISsfTokenRevocationStore` or `ISsfPollAckStore` the application registered
  itself is kept in any case.
- **Cleanup**: expired rows are deleted when a store is written to (at most once a minute) and every
  `Data:CleanupInterval` (15 minutes) by `DbSsfStoreCleanup` in the background; `00:00:00` turns the
  periodic cleanup off. The stores offer `PurgeExpiredAsync()` to do it from your own scheduler.
- **Cost**: checking an access token or cookie is one query on the primary key of
  `EASYSSF_REVOCATION`.
- Without a host, build the stores yourself: `ISsfDbOperations` runs their SQL, over a
  `DbDataSource` or a connection factory (`DataSourceSsfDbOperations`, with hooks for the
  parameter prefix and the error detection of an unusual provider) or over your own data access,
  and `PrepareTableAsync(create)` checks or creates a store's table.

### Sizing

This section lists what limits a receiver under load and which settings change those limits. The
numbers are orders of magnitude, from one core of a laptop with the in-memory stores and a handler
that does nothing; they vary with the machine, and your handlers and the network to the transmitter
add to them.

#### Throughput

The receiver needs on the order of 100 µs to verify a SET (`RS256`, a 2048-bit key), check it for a
duplicate and call the handlers, which is roughly 10,000 SETs per second on one thread. With the
stores in the database, every SET also costs the statements of the duplicate check, and those of a
revocation if it is one, so the database sets the pace.

- The receiver handles the SETs of a poll one after the other, and it handles a pushed SET before it
  answers the push with `202`. A slow handler therefore delays the delivery: the transmitter waits
  for the answer, and a poll does not fetch the next SETs until the handler returns. If a handler
  has slow work to do, a call to another system for instance, let it pass the work on and return.
- A push carries one SET, so the transmitter decides how many arrive at a time. Kestrel handles the
  requests in parallel.
- A poll fetches `Poll:MaxEvents` (100) SETs per request and makes at most 100 requests in a row,
  which is 10,000 SETs with the defaults. Then it waits `Poll:Interval` (30 seconds) or, with long
  polling, asks again at once. If the transmitter holds more SETs than that for long, raise
  `Poll:MaxEvents` if the transmitter accepts a larger value, shorten the interval or use long
  polling.
- The receiver acknowledges SETs with its next request, at most 1000 per request.

#### Memory without a database

- **Processed SETs**: the receiver remembers the last `Dedup:Capacity` (10,000) `jti` values. When
  more SETs arrive before the oldest ones are delivered again, it forgets the oldest, and a SET the
  transmitter delivers again after that is handled a second time. Handlers have to be idempotent
  anyway. Set the capacity to the number of SETs you expect within the time the transmitter retries,
  or keep the state in the database, which remembers SETs for `Dedup:Retention` (7 days).
- **Revocations**: one entry per revoked session and per revoked user, kept for `Revocation:Ttl`
  (24 hours). That is about as many entries as `session-revoked` events arrive in a day. Expired
  entries are removed at most once a minute.
- **Pending acknowledgements**: the SETs that were handled since the last request. There are only a
  few of them unless the transmitter cannot be reached.

#### Cost per request of your application

- **Access tokens** (`AddSsfTokenRevocation()`) and **cookies** (`AddSsfSessionRevocation()`): every
  request with a token or a cookie asks the revocation store once. In memory that is a lookup or
  two in a dictionary. With the store in the database it is one `SELECT` on the primary key of the
  table, for the session and the user together, and it runs for every request. Give the connection
  pool and the database the capacity for it, or provide your own `ISsfTokenRevocationStore` with a
  cache in front if you can accept the delay of the cache.
- **Server-side sessions**: nothing per request. What an event costs is up to your
  `ISsfSessionTerminator`: look sessions up by `sid` or `sub` where the subject names one, rather
  than comparing every session with `SsfSubjectClaimsMatcher`.

#### Several instances

A pushed SET reaches one instance, and a polled SET reaches the instance that polled. The
revocations and processed SETs an instance keeps in memory are known to that instance only. If you
run more than one instance, keep the state in the database, see
[Sharing state between instances](#sharing-state-between-instances); cookies are stateless, so a
revocation in the database ends a cookie session on every instance.

### Configuration

Every setting of `EasySsf:Receiver`, with its default, is in
[doc/receiver-settings.md](doc/receiver-settings.md), grouped by what it is for: the transmitter,
the push endpoint, polling, the stream, the access token for the transmitter, the validation of
SETs, de-duplication, the database, revocation, sessions and event actions, event types, metrics.
The settings of a transmitter, from `TransmitterIssuer` to `SetValidation`, repeat under
`Transmitters:<name>`.

### Health

`services.AddHealthChecks().AddSsfReceiver()` adds the check `easyssf`. It reports from what the
receiver already knows and never calls the transmitter:

- `Healthy` once the transmitter was reached (its metadata retrieved for push, the last poll
  succeeded for poll) and its stream, if looked up or managed, is registered.
- `Unhealthy` when the last poll failed, was not answered with a poll response or fetched a SET
  that could not be processed (`pollError` in the data), or the stream cannot be used.
- `Degraded` while there was no contact yet, which is how the application starts.

The data of the result lists transmitter, delivery, metadata, stream, registration state, last
polls and pending acknowledgements, under the transmitter's name when there are several.

### Metrics

The meter `EasySsf.Receiver` records, under the names of the Java library:

| Instrument | Type | Tags |
|---|---|---|
| `easyssf.receiver.sets` | counter | `transmitter` (the name of the transmitter, `default` for the one at `EasySsf:Receiver`), `delivery` (`push`, `poll`), `outcome` (`handled`, `duplicate`, `invalid`, `unauthenticated`, `unavailable`, `failed`, `in_progress`). A rejected SET counts with the `transmitter` tag `unknown` unless its `iss` is a transmitter of the receiver: the issuer of a SET that did not verify is whatever its sender wrote. |
| `easyssf.receiver.events` | counter | `transmitter`, `delivery`, `event` (for example `CaepSessionRevoked`) |
| `easyssf.receiver.poll` | histogram, seconds | `transmitter`, `outcome` (`success`, `failure`) |
| `easyssf.receiver.poll.pending-acks` | gauge | `transmitter`; acknowledgements and error reports waiting for the next poll request |

## Verifying a SET

Without a framework, `EasySsf.Receiver` is the package to reference (it brings `EasySsf.Core`):

```xml
<PackageReference Include="EasySsf.Receiver" Version="0.9.0" />
```

```csharp
using EasySsf.Core.Event;
using EasySsf.Receiver.Set;

SsfSetVerifierOptions options = new();
options.ExpectedAudiences.Add("https://my-app.example");

ISsfSetVerifier verifier = new JwtSsfSetVerifier(
    issuer: "https://idp.example/realms/demo",
    jwkSetUri: new Uri("https://idp.example/realms/demo/protocol/openid-connect/certs"),
    httpClient: new HttpClient { MaxResponseContentBufferSize = 4 * 1024 * 1024 },
    options);

try
{
    SsfEventToken set = await verifier.VerifyAsync(encodedSet, cancellationToken);
    SsfSubject subject = SsfSubject.From(set.SubjectId);
    if (set.Events.ContainsKey(SsfEventTypes.CaepSessionRevoked))
    {
        // end what you hold for subject.SessionId or subject.Subject
    }
}
catch (SsfSetVerificationException ex)
{
    // ex.ErrorCode is invalid_request, invalid_key, invalid_issuer or invalid_audience (RFC 8935, section 2.4)
}
catch (SsfTransmitterUnavailableException)
{
    // the JWK Set could not be fetched: answer 503, the transmitter will deliver the SET again
}
```

The JWK Set location can also be supplied lazily, as a `Func<CancellationToken, ValueTask<Uri>>`,
so that it is discovered from the transmitter's metadata on first use. `SsfSetVerifierOptions`
holds the accepted algorithms, the minimum RSA key size, the clock skew, the subject compatibility
mode (`Strict` for SSF 1.0, `Legacy` for transmitters that put the subject into the event payload)
and the `TimeProvider`.

By default a SET may be signed with `RS256`, `RS384`, `RS512`, `PS256`, `PS384`, `PS512`, `ES384`
or `ES512` (`SsfSetVerifierOptions.DefaultAcceptedAlgorithms`), an ECDSA algorithm only with a key
on its curve. A `jti` longer than 255 characters (`SsfSetVerifierOptions.MaxJtiLength`), which the
database stores could not keep, is `invalid_request`; the poller reports it to the transmitter
from memory, so that it is not delivered again. The same goes for a SET with text that is not
Unicode, an escaped surrogate without its pair for instance, which `System.Text.Json` would only
notice where the string is read.

While the JWK Set cannot be fetched, a SET is never rejected for its key but left for a
redelivery. After two failed fetches in a row the next one waits for `JwkSetRetryInterval`, 5
seconds, so that an outage does not turn every SET into a request to the transmitter.

For several transmitters, `IssuerRoutingSsfSetVerifier` picks the verifier by the `iss` claim. A
verifier of your own that wraps one of the two should pass `KnowsIssuer` on: the `SsfSetProcessor`
asks it before the issuer of a rejected SET becomes a metric tag, and counts the SET as `unknown`
otherwise.

### Accepting ES256

A SET that is signed with `ES256`, the algorithm of a key on the curve P-256, is rejected unless
the receiver is told to accept it, as in the Java library: `ES256` is not among the default
algorithms, because draft-jones-jose-update-alg-recommendations deprecates the algorithms on
256-bit elliptic curves. The rejection reads `The SET is signed with the algorithm ES256, which is
not accepted`: a transmitter that pushes gets it as the description of the error, a receiver that
polls logs it with a warning and reports it with its next poll.

If the transmitter can sign with another key, RSA with 3072 bits or more or a key on P-384 or
P-521, that is the better way. If it cannot, list the algorithms the receiver accepts. The list
replaces the default, so it has to name everything that is accepted, not only `ES256`:

```json
{
  "EasySsf": {
    "Receiver": {
      "SetValidation": {
        "AcceptedAlgorithms": [ "RS256", "PS256", "ES256", "ES384", "ES512" ]
      }
    }
  }
}
```

As environment variables that is `EasySsf__Receiver__SetValidation__AcceptedAlgorithms__0=RS256`,
`...__1=PS256` and so on, and for one of several transmitters the setting goes under
`EasySsf:Receiver:Transmitters:<name>:SetValidation`. Without the hosting package:

```csharp
SsfSetVerifierOptions options = new();
options.AcceptedAlgorithms.Add("ES256");   // in addition to the default algorithms
```

The receiver logs a warning for the transmitter when it starts, as a reminder that the algorithm
is on its way out; the SETs are verified as any other, with a key on the curve of the algorithm.
The same holds on the other side: a client assertion the receiver signs with a P-256 key
(`OAuth2:PrivateKeyJwt`) is signed with `ES256` and warned about.

## Receiving pushed SETs

`SsfPushHandler` does everything but the HTTP: give it the `Authorization` header and the body of
the request the transmitter posted, and send back the status and body it returns.

```csharp
using EasySsf.Receiver.Event;
using EasySsf.Receiver.Push;
using EasySsf.Receiver.Set;

ISsfEventHandler handler = SsfEventHandler.For("CaepSessionRevoked", (context, cancellationToken) =>
{
    SsfSubject subject = context.SubjectFor("CaepSessionRevoked");
    return sessions.EndAsync(subject.SessionId, subject.Subject, context.IdempotencyKey, cancellationToken);
});
SsfSetProcessor processor = new(verifier, new InMemorySsfJtiDedupStore(capacity: 10_000), [handler]);
SsfPushHandler pushHandler = new(processor, expectedAuthorizationHeader: "Bearer " + pushSecret);

// in the endpoint the transmitter posts to, for example a minimal API:
app.MapPost("/ssf/push", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    // before the body is read: only the transmitter makes the endpoint read a SET
    SsfPushResponse? response = pushHandler.Authenticate(request.Headers.Authorization);
    if (response is null)
    {
        using MemoryStream body = new();
        await request.Body.CopyToAsync(body, cancellationToken);
        response = await pushHandler.HandleAsync(request.Headers.Authorization, body.ToArray(), cancellationToken);
    }
    return response.Body is null ? Results.StatusCode(response.Status)
        : Results.Text(response.Body, SsfPushResponse.ContentType, statusCode: response.Status);
});
```

`Authenticate` is optional, because `HandleAsync` checks the header as well. A SET larger than
`SsfPushHandler.MaxSetSize`, 256 KiB, is answered with `413`, so an endpoint need not read more
than one byte beyond that. A receiver with several transmitters may give each an endpoint of its own,
at a path with its name for instance, and call `Authenticate(transmitterIssuer, authorizationHeader)`
and `HandleAsync(transmitterIssuer, authorizationHeader, body)`: the header of that transmitter is
checked before the body is read, and a SET of another transmitter is rejected with
`invalid_issuer`. `MapSsfPush()` of `EasySsf.Receiver.AspNetCore` offers both kinds of endpoint.

Handlers are called for every SET and must be idempotent: a SET is handled at least once, not
exactly once. Throwing from a handler makes the push handler answer `500`, so the transmitter
delivers the SET again; the other handlers still run. `SsfEventHandler.Of` handles every SET,
`SsfEventHandler.For` only those with a given event; `context.EventFor` gives the payload as a
`JsonElement`, `context.EventTimestamp` the `event_timestamp` or the issue time. For a
`processor.ProcessAsync` call of your own, the outcome tells whether the SET was handled or a
duplicate, and `SsfSetProcessorOptions` takes the metrics, the critical subject members a
transmitter declares and the stream verification hook.

## Polling and stream management

For a receiver that polls, `SsfTransmitterBuilder` assembles the parts for one transmitter and
`SsfTransmitter.Start()` runs them in the background: the registrar registers the stream, the
poller fetches as soon as the stream is known. An `HttpClient` with a long enough timeout serves
them all; bound its `MaxResponseContentBufferSize` as well (the hosting integration sets 4 MiB),
as it buffers up to 2 GiB of whatever the transmitter sends by default.

```csharp
using EasySsf.Core.Stream;
using EasySsf.Receiver.Poll;
using EasySsf.Receiver.Set;
using EasySsf.Receiver.Stream;
using EasySsf.Receiver.Transmitter;

HttpClient http = new() { Timeout = TimeSpan.FromMinutes(2), MaxResponseContentBufferSize = 4 * 1024 * 1024 };
string issuer = "https://idp.example/realms/demo";
SsfTransmitterMetadataResolver metadata = new(issuer, null, http);
ClientCredentialsSsfTransmitterTokenProvider tokens = new(http,
    new Uri("https://idp.example/realms/demo/protocol/openid-connect/token"), clientId, clientSecret);
SsfReceiverStream receiverStream = new();
SsfStreamClient streamClient = new(http, tokens, metadata);
SsfStreamRegistrar registrar = SsfStreamRegistrar.ForManagedStream(streamClient, receiverStream,
    SsfStreamRequest.Poll(["CaepSessionRevoked", "CaepCredentialChange"], "my-app"));

SsfSetVerifierOptions verifierOptions = new() { ExpectedAudiencesProvider = () => receiverStream.Audience };
JwtSsfSetVerifier verifier = new(issuer, async ct => (await metadata.ResolveAsync(ct)).JwksUri!, http, verifierOptions);
SsfSetProcessor processor = new(verifier, new InMemorySsfJtiDedupStore(10_000), [handler],
    new SsfSetProcessorOptions { CriticalSubjectMembers = _ => metadata.ResolvedMetadata?.CriticalSubjectMembers });
SsfPoller poller = new(http, tokens, () => receiverStream.Configuration?.DeliveryEndpointUrl, processor,
    new SsfPollerOptions { Transmitter = issuer, LongPollingHold = TimeSpan.FromSeconds(30) });

SsfTransmitter transmitter = new SsfTransmitterBuilder(SsfTransmitter.DefaultName, issuer)
{
    MetadataResolver = metadata, Verifier = verifier, TokenProvider = tokens, StreamClient = streamClient,
    ReceiverStream = receiverStream, StreamRegistrar = registrar, Poller = poller,
}.Build();
transmitter.Start();
// ... on shutdown:
await transmitter.StopAsync();
```

The token provider above authenticates with a client secret. Without one, the receiver authenticates
with a JWT it signs (`private_key_jwt`), with a JWT of its platform, or with the TLS client
certificate of its `HttpClient`, which then has to be the client of the stream client and the
poller as well:

```csharp
using RSA key = RSA.Create();
key.ImportFromPem(File.ReadAllText("/etc/ssf/receiver.key"));
ClientCredentialsSsfTransmitterTokenProvider signed =
    ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(http, tokenUri, clientId, key, keyId: "receiver-2026");
ClientCredentialsSsfTransmitterTokenProvider federated = ClientCredentialsSsfTransmitterTokenProvider.WithClientAssertion(
    http, tokenUri, clientId: null, new FileSsfClientAssertionProvider("/var/run/secrets/tokens/receiver"));
ClientCredentialsSsfTransmitterTokenProvider mutualTls =
    ClientCredentialsSsfTransmitterTokenProvider.WithTlsClientAuthentication(httpWithClientCertificate, tokenUri, clientId);
// for Microsoft Entra ID: the JWT names the certificate of the key by its thumbprint (x5t#S256)
ClientCredentialsSsfTransmitterTokenProvider certificateCredential =
    ClientCredentialsSsfTransmitterTokenProvider.WithCertificateCredential(http, tokenUri, clientId, certificateWithPrivateKey);
```

`SsfClientCredentialsOptions` holds the scopes, the algorithm and audience of a signed assertion and
the expiry handling. A `401` from the transmitter is answered with a second request only when the
token provider returns another token after `Invalidate()`.

A poll response has to be what RFC 8936, section 2.3 defines: a JSON object with a `sets` member
that is a JSON object, empty if there are no SETs. Anything else fails the poll like a failed request, and
the acknowledgements the request carried stay pending; `SsfPollerOptions.AllowEmptyResponse` takes
an empty body or a missing `sets` for "no SETs" where a transmitter answers that way. A SET that
cannot be processed for a reason nobody expected, a store that throws for instance, does not fail
the poll: it is logged, left unacknowledged and shown by `SsfPoller.LastPollError`.
`StopAsync()` sends all pending acknowledgements, batch after batch, for
`SsfPollerOptions.FlushTimeout` at most (5 seconds), which is also the longest a request waits for
its response. It stops every part of a transmitter, even if stopping an earlier part failed.

`SsfStreamVerification` validates the verification events of the stream and waits for the answer
to a verification request for `PendingStateLifetime`, 5 minutes, and for at most 100 requests at a
time: with several instances the answer may be pushed to a different instance than the one that
asked, and that instance would otherwise reject every later verification event as `invalid_state`. An
answered state is accepted again for that time, as the SET that answered it is delivered again when
a handler failed on it. The message of an `SsfStreamException` for a call the transmitter refused
carries the error code and description of an error document (`err`, `error`, `description`,
`error_description`), never the response body as it is, which may echo the `Authorization` header
of the push endpoint.

The poller sends the access token only to a poll endpoint that passes `SsfPollerOptions.UriPolicy`,
`https` or `http` on loopback addresses, whether the endpoint was configured or taken from the
stream; set it to `SsfTransmitterUriPolicy.Insecure` for a transmitter without TLS in a test setup.

For push delivery, register with `SsfStreamRequest.Push(endpointUrl, authorizationHeader,
events, description)` and leave the poller out; `transmitter.PushAuthorizationHeader` is what
the `SsfPushHandler` then expects. Several transmitters go into an `SsfTransmitters`, whose
`Verifier` routes SETs by issuer and whose `PushAuthorizationHeader` looks the header up per
transmitter. A transmitter that is not the issuer of the tokens is told which issuers it is
responsible for with `SsfTransmitterBuilder.SubjectIssuers`, and the processor learns them through
`SsfSetProcessorOptions.SubjectIssuers = transmitters.SubjectIssuers`: without it a transmitter is
responsible for its own issuer only. `SsfTransmitterFactory` in the hosting package builds all of
this from an `SsfTransmitterOptions`, which is what `AddSsfReceiver()` does for every configured
transmitter.

## Typed handlers

For CAEP, RISC and SCIM Events, derive from the handler of the family and override the methods for
the events the application acts on. Each method gets the typed event and the context of the SET;
the subject is `eventContext.Subject` for CAEP and RISC, `scimEvent.Subject` for SCIM.

```csharp
using EasySsf.Core.Caep;
using EasySsf.Core.Scim;
using EasySsf.Receiver.Caep;
using EasySsf.Receiver.Scim;

class StepUpHandler(IStepUp stepUp) : SsfCaepEventHandler
{
    protected override Task OnAssuranceLevelChangeAsync(SsfCaepEvent caepEvent, SsfEventContext eventContext,
            CancellationToken cancellationToken)
    {
        return (caepEvent.ChangeDirection == "decrease")
            ? stepUp.RequireAsync(eventContext.Subject.Subject, caepEvent.CurrentLevel, cancellationToken)
            : Task.CompletedTask;
    }
}

class ProvisioningHandler(IUsers users) : SsfScimEventHandler
{
    protected override Task OnCreateAsync(SsfScimEvent scimEvent, SsfEventContext eventContext,
            CancellationToken cancellationToken)
    {
        return (scimEvent.IsFull && scimEvent.Subject?.ResourceType == "Users")
            ? users.CreateAsync(scimEvent.Subject.Id, scimEvent.Data, cancellationToken)
            : Task.CompletedTask;
    }

    protected override Task OnDeactivateAsync(SsfScimEvent scimEvent, SsfEventContext eventContext,
            CancellationToken cancellationToken)
    {
        return users.DisableAsync(scimEvent.Subject?.Id, cancellationToken);
    }
}
```

An event type in the CAEP or RISC namespace that this version does not know arrives as
`SsfCaepEventKind.Other` or `SsfRiscEventKind.Other` in `OnOtherCaepEventAsync` and
`OnOtherRiscEventAsync`, with the common claims typed and the rest in `Payload`. The enums grow as
the specifications do, so do not switch over them exhaustively. `SsfScimOperation` folds the
`notice` and `full` variants of a provisioning event into one operation; `IsFull` and `IsNotice`
tell which arrived.

**Event types and aliases.** Event types are identified by their URIs; the aliases are a convenience
of easyssf, the family and the event name in PascalCase: `CaepSessionRevoked` is
`https://schemas.openid.net/secevent/caep/event-type/session-revoked`, `RiscAccountDisabled` and
`ScimProvCreateFull` likewise. Both forms are accepted wherever an event type is named; use the URIs
where you persist event types, and `SsfEventTypes.Resolve` and `SsfEventTypes.AliasOf` to go from one
to the other. Vendor specific event types get aliases of your own, which then work in
`EventsRequested`, `eventContext.HasEvent` and your handlers like the built-in ones; an alias cannot
redefine a built-in or an earlier one:

```csharp
SsfEventTypes.RegisterAlias("AcmeLogin", "https://events.acme.example/login");
```

```json
{ "EasySsf": { "EventAliases": { "AcmeLogin": "https://events.acme.example/login" } } }
```

The hosting package registers the configured aliases on startup.

### Event types of your own

Aliases and families of event types are kept once for an application, for its receiver and for a
transmitter in it alike, so they are settings of their own, next to `EasySsf:Receiver`:

| Setting, below `EasySsf` | |
|---|---|
| `EventAliases:<alias>` | An alias for an event type URI, usable wherever an event type is named. It adds to the built-in aliases and cannot redefine one. |
| `EventFamilies:<name>` | A family of event types by the name it is referred to with: what the URIs of its event types start with, ending in `/` or `:`. A family that is named here can be named where `Caep` or `Risc` can: for the age of its SETs (`SetValidation:EventMaxAge`), and for all its event types where event types are listed. |
| `EventFamilies:<name>:Namespace` | The same, for a family that names its event types as well. |
| `EventFamilies:<name>:EventTypes` | The event types of the family, each by what follows the namespace in its URI, `workload-disabled` for instance. Each gets an alias, the name of the family and its own in Pascal case (`WiseWorkloadDisabled`), so no URI is written twice. |

```json
{
  "EasySsf": {
    "EventFamilies": {
      "wise": {
        "Namespace": "https://schemas.openid.net/secevent/wise/event-type/",
        "EventTypes": [ "credential-revoked", "workload-disabled" ]
      }
    },
    "Receiver": {
      "Stream": { "EventsRequested": [ "wise", "CaepSessionRevoked" ] },
      "EventActions": { "WiseWorkloadDisabled": "log" },
      "SetValidation": { "EventMaxAge": { "wise": "00:05:00" } }
    }
  }
}
```

**The name of a family stands for all its event types where several are listed**: the event types
a stream asks for (`Stream:EventsRequested`, `SsfStreamRequest.CreateBuilder().EventsRequested("wise")`)
and, on a transmitter, the ones it supports and a receiver may get. `SsfEventTypes.ResolveAll` does
that; `caep` is every CAEP event type the library has a constant for, and a family of the
application the ones it named. A family without any named event types is refused there, because
it would be a list of nothing. What a peer sends is always event types and is not read that way.

The families of the specifications that are final are constants, `SsfEventFamily.Ssf`, `Caep`,
`Risc` and `Scim`. Any other is registered: the event types of an application, or of a profile
that is still a draft and whose namespace may change, which is why the Workload Identity Shared
Events profile (OpenID WISE) is the example here and has no constant. In code that is
`SsfEventFamily.Register("wise", "https://schemas.openid.net/secevent/wise/event-type/").RegisterEventTypes("credential-revoked", "workload-disabled")`,
or an `SsfSettings` with them, applied before anything resolves an event type. An event of such a
type has no model: `SsfGenericEvent.CreateBuilder("WiseWorkloadDisabled")` builds one member by
member, with `EventTimestamp`, `InitiatingEntity`, `ReasonAdmin` and `ReasonUser` for the members
CAEP 1.0, section 2 has for all its events and other profiles take over.

A name is either a family or an alias, whatever its case, never both: where a configuration names
one of the two, the name has to tell which. A family cannot be registered under the name or the
namespace of another. If one namespace begins with another, an event type belongs to the family
with the longer one. Anything the library refuses stops the start, with a message that names the
setting. The hosting package reads these settings from the configuration of the host
(`IConfiguration`); an application that hands `AddSsfReceiver()` a section and has no host
registers them in code.

## Testing your receiver

`EasySsf.Testing` contains `TestTransmitter`, a transmitter that signs SETs and serves its JWK
Set and metadata to an `HttpClient` in-process, without a socket. The tests of easyssf-dotnet use
it.

```xml
<PackageReference Include="EasySsf.Testing" Version="0.9.0" />
```

```csharp
using EasySsf.Testing;
using static EasySsf.Core.Event.SsfSubjectIdentifiers;

using TestTransmitter transmitter = new();
using HttpClient http = transmitter.CreateHttpClient();
JwtSsfSetVerifier verifier = new(transmitter.Issuer, new Uri(transmitter.JwksUri), http);

JsonObject claims = transmitter.SetClaims("CaepSessionRevoked",
    Complex(IssSub(transmitter.Issuer, "alice"), Opaque("session-1")));
claims["aud"] = "https://my-app.example";
string encodedSet = transmitter.SignSet(claims);
// hand encodedSet to the receiver under test
```

The claims are a `JsonObject`, so a test removes or changes what it wants rejected
(`claims.Remove("jti")`). The subject helpers are the static methods of `SsfSubjectIdentifiers`.
What else the test transmitter offers:

- **Signing and keys**: `TestTransmitter.Sign` signs with any key, algorithm and `typ`, and
  `TestTransmitter.Unsigned` produces an unsecured JWT. `TestSigningKey.Generate(1024, "weak")`
  makes a key the receiver has to refuse, and `TestSigningKey.GenerateEc("P-384", "ec")` a key for
  a transmitter that signs with `ES384`; publish it with `transmitter.PublishJwks(key)`.
- **Polling**: `transmitter.QueueSet(encodedSet)` makes the SET available at the poll endpoint,
  and `transmitter.Available = false` simulates an outage. `transmitter.AcknowledgedSets` and
  `transmitter.ReportedErrors` show what the receiver acknowledged.
- **Streams**: `transmitter.Streams` has the streams the receiver registered, and
  `transmitter.PushAuthorizationHeader(streamId)` the `Authorization` header it set for a stream,
  which the stream configurations the transmitter returns do not contain.
- **Client authentication**: `transmitter.RequirePrivateKeyJwt(key)` makes the token endpoint
  verify the assertion of `private_key_jwt` (signature, `iss`, `sub`, `aud`, `exp`, a `jti` it has
  not seen). `RequireClientAssertion(issuer, subject, key)` does the same for an assertion the
  platform issued for the client, which `SignClientAssertion` makes. `ClientAuthenticationFailures`
  tells why a client was refused, and `LastClientAssertion` is the assertion of the most recent
  token request.
- **TLS and certificates**: `TestTlsIdentity.Create("receiver")` makes a key with a self-signed
  certificate for `localhost` and `127.0.0.1`, for tests over TLS and with certificate
  credentials, and `TestSigningKey.FromCertificate` gives the transmitter the key of a
  certificate.
- **Several transmitters**: a test gives each its own host with
  `TestTransmitter.WithMetadata(location, "okta.example")`.

## Examples

[`examples-receiver/`](examples-receiver) holds three applications and a Keycloak setup: a resource server
(JwtBearer) that rejects the access tokens of a session Keycloak revoked, an OIDC client whose
cookie is rejected once the Keycloak session ended or the password changed, and a SCIM provisioning
example that mirrors `Users` from SCIM Events (RFC 9967) delivered by an in-process transmitter.
The [README of the examples](examples-receiver/README.md) walks through running them; the two Keycloak
applications contain no SSF code apart from configuration.

[`examples-transmitter/`](examples-transmitter) holds three applications for the experimental
transmitter, which need neither Docker nor Keycloak: one that is a transmitter and nothing else,
one that is a receiver and a transmitter at once and passes on what it hears, and a transmitter
for the events of the OpenID WISE profile, which is a draft. Its
[README](examples-transmitter/README.md) walks through them with `curl`.

## Conformance

The receiver is tested against the OpenID conformance suite's SSF and CAEP receiver test plans,
with push and poll delivery. [`tests/EasySsf.Conformance.Receiver`](tests/EasySsf.Conformance.Receiver)
is the receiver under test, a small ASP.NET Core application that plays the stream operations a
test module expects; `tests/EasySsf.Conformance.Tests` runs the four plans against it, with the
suite started in Docker by Testcontainers. The plan tests are skipped unless asked for, as a plan
takes minutes:

```sh
EASYSSF_CONFORMANCE_TESTS=true dotnet test tests/EasySsf.Conformance.Tests
```

See the [README of the receiver under test](tests/EasySsf.Conformance.Receiver/README.md) for the
plans, the suite image (`release-v5.3.5`, pinned by digest) and manual runs against a suite of
your own.

The experimental transmitter is tested against the transmitter plans of the suite, in which the
suite plays the receiver: `openid-ssf-transmitter-test-plan` and
`openid-ssf-transmitter-caep-test-plan`, each polled and pushed.
[`tests/EasySsf.Conformance.Transmitter`](tests/EasySsf.Conformance.Transmitter) is the transmitter
under test, and its [README](tests/EasySsf.Conformance.Transmitter/README.md) says what it adds for
the suite and which results a module may end with:

```sh
EASYSSF_CONFORMANCE_TESTS=true dotnet test tests/EasySsf.Conformance.Tests --filter "FullyQualifiedName~TransmitterConformanceTests"
```

## Build

```sh
dotnet build
dotnet test
dotnet format        # formatting per .editorconfig; CI fails on unformatted sources
EASYSSF_DATABASE_TESTS=true dotnet test tests/EasySsf.Receiver.Data.Tests   # also on PostgreSQL, MySQL and MariaDB, needs Docker
EASYSSF_CONFORMANCE_TESTS=true dotnet test tests/EasySsf.Conformance.Tests   # the conformance plans, needs Docker
```

You need .NET SDK 10.0.401 or a later feature band (`global.json`). The libraries target `net10.0`
only, the current LTS, and build with warnings as errors and the AOT analysers on. Conventions
for contributors and coding agents are in [AGENTS.md](AGENTS.md), the security policy in
[SECURITY.md](SECURITY.md).

## Relation to the Java library

The Java code is the reference: protocol behaviour, names and tests are carried over, so that a
reader can hold the two side by side. The .NET conventions differ where the platform does: types
keep the `Ssf` prefix and interfaces get an `I`, value objects are `sealed record`s over
`JsonElement`, everything that waits is `async` with a `CancellationToken`, the Java setters are
options types, and `TimeProvider` replaces `Clock`. Vendor names are replaced by what a type does
(`NimbusSsfSetVerifier` is `JwtSsfSetVerifier`).
