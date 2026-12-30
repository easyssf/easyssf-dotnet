# easyssf-dotnet

**The easiest way to make a .NET application an SSF receiver.** easyssf-dotnet receives the
security events of the
[OpenID Shared Signals Framework (SSF)](https://openid.net/specs/openid-sharedsignals-framework-1_0.html)
with CAEP, RISC and SCIM Events, and turns them into what an application needs: rejected access
tokens, ended sessions, mirrored users, or a handler of your own. SET verification, metadata
discovery, PUSH and POLL delivery, stream management, replay protection and the state that several
instances of an application share are the library's job; reacting to an event is a handler:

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
revoked session or user in a JwtBearer scheme, `AddSsfSessionRevocation()` does the same for cookie
sessions, see [Reacting to revocations](#reacting-to-revocations). With the hosting package the
transmitter is configuration, see [Getting started](#getting-started); without a framework a few
lines wire the parts together, see [Receiving pushed SETs](#receiving-pushed-sets).

**Tested against the OpenID Foundation's conformance suite**: the receiver passes the SSF 1.0 and
CAEP Interoperability Profile receiver test plans with push and poll delivery, and the test harness
that runs the suite ships with the repository, see [Conformance](#conformance). It is a port of
[easyssf for Java](https://github.com/easyssf/easyssf), which is the reference for protocol
behaviour; the two share their test suites, their database tables and their Keycloak setup.

| | |
|---|---|
| **Status** | Experimental, feature complete relative to the Java library; on [NuGet.org](https://www.nuget.org/profiles/easyssf) since `0.9.0`, and below 1.0 a minor version may break the API |
| **.NET** | 10, the current LTS; older runtimes leave support in November 2026 and are not targeted |
| **Scope** | Receiver only; a transmitter is not planned, `EasySsf.Core` is written so that one could share it |
| **Package prefix** | `EasySsf` |
| **License** | Apache-2.0 |

## Projects

| Project | | Depends on |
|---|---|---|
| `EasySsf.Core` | The data structures of SSF: SETs, subjects, event types, the typed CAEP, RISC and SCIM events, stream configuration, transmitter metadata, as immutable records over `System.Text.Json` elements. Trim- and AOT-safe, no reflection-based serialization. | nothing |
| `EasySsf.Receiver` | The receiver, independent of any framework: SET verification, de-duplication, event handlers, push handling, polling, stream management, CAEP, RISC and SCIM handlers, token revocation and session termination, metrics. | `EasySsf.Core`, `Microsoft.IdentityModel.JsonWebTokens`, `Microsoft.Extensions.Logging.Abstractions` |
| `EasySsf.Receiver.Hosting` | The receiver for any `Microsoft.Extensions.Hosting` application: `SsfReceiverOptions` bound from `EasySsf:Receiver`, `AddSsfReceiver()`, the `SsfTransmitterFactory` that builds the parts from the options, validation on start, the hosted service that registers streams and polls, and a health check. | `EasySsf.Receiver`, `Microsoft.Extensions.Hosting.Abstractions`, `.Http`, `.Options.ConfigurationExtensions`, `.Diagnostics.HealthChecks` |
| `EasySsf.Receiver.AspNetCore` | `MapSsfPush()`, the endpoint the transmitter pushes SETs to, and the revocation hooks for JwtBearer (`AddSsfTokenRevocation()`) and cookie authentication (`AddSsfSessionRevocation()`). | `EasySsf.Receiver.Hosting`, ASP.NET Core, `Microsoft.AspNetCore.Authentication.JwtBearer` |
| `EasySsf.Receiver.Data` | The database stores of the receiver on ADO.NET, in plain SQL on the tables of the Java library: processed SETs, revocations and the acknowledgements a poller owes, shared by all instances of an application; `AddDatabaseStores()` for the host, `DbSsfSchema` with the SQL for a migration tool, a cleanup of expired rows. | `EasySsf.Receiver.Hosting`, `System.Data.Common` |
| `EasySsf.Testing.Conformance` | Runs the OpenID conformance suite's SSF receiver test plans against a receiver under test, in any framework: the suite started with Testcontainers, the scenarios the receiver plays, the plans and the expected outcome of every module, see [Conformance](#conformance). Built with the solution, not published. | `EasySsf.Receiver`, Testcontainers |
| [`EasySsf.Transmitter`](src/EasySsf.Transmitter) | Experimental and not published: a minimal transmitter in memory, a proof of concept that uses the core from the producing side and that the receiver is tested against. See its [README](src/EasySsf.Transmitter/README.md). |
| [`examples-receiver/`](examples-receiver) | A resource server and an OIDC client that receive events from a Keycloak transmitter, with a Docker Compose setup for Keycloak, and a SCIM provisioning example with a demo transmitter of its own, see [Examples](#examples). Not published. | |
| [`examples-transmitter/`](examples-transmitter) | An application that is a transmitter, and one that is a receiver and a transmitter at once, for the experimental transmitter | not published |
| `EasySsf.Testing` | Test support: a transmitter that signs SETs, serves its JWK Set and metadata, hands out access tokens and emulates the stream management and poll endpoints, all through an `HttpMessageHandler`, see [Testing your receiver](#testing-your-receiver). | `EasySsf.Core` |

## What it does today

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
  poll response (RFC 8936, section 2.3) fails the poll instead of passing for "no SETs", and a SET
  a store fails on does not keep the SETs that came with it from being handled.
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

## Getting started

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
  (Keycloak does); every event is then delivered once per stream, with a `jti` of its own, which the
  dedup store cannot tell apart. Start one instance first, or let the transmitter manage the stream.
- **`Stream:DeleteOnShutdown` is for a single instance**: the stream is shared, so the first instance
  to stop deletes it for the others, and the next one to start creates a new stream with a new
  audience.

#### Authenticating at the token endpoint

`OAuth2:ClientAuthenticationMethod` says how the receiver authenticates where it obtains the access
token for stream management and polling. `OAuth2:TokenUri` has to be `https`, or `http` on a
loopback address, unless `AllowInsecureHttp` is set: the secret or assertion goes there.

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

A key of the curve P-256 signs with `ES256`, which is logged with a warning, as
draft-jones-jose-update-alg-recommendations deprecates algorithms on 256-bit curves; prefer an RSA
key of 3072 bits or more or the curve P-384. For `TlsClientAuth` the certificate belongs to the
HTTP clients, which also call the transmitter, so that access tokens bound to the certificate
(RFC 8705, section 3) work at the stream management and poll endpoints, see below.

An authorization server that knows the client by a certificate and finds it by its thumbprint, as
Microsoft Entra ID does for its certificate credentials, gets the certificate with `PrivateKeyJwt`:
either `OAuth2:PrivateKeyJwt:Certificate` next to the `PrivateKey`, in PEM format, or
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

By default all transmitters push to one endpoint, `/ssf/push`, and the `iss` of a SET tells its
transmitter. With `Push:Endpoints` set to `PerTransmitter`, `MapSsfPush()` gives every transmitter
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
- A name that is not the one of a transmitter that delivers by push is answered with `404`.
- A stream the receiver manages has to name the endpoint of its transmitter in
  `Push:DeliveryEndpointUrl`; with `PerTransmitter` a URL that does not end with the path of the
  transmitter is logged with a warning on startup.

What is added to the result of `MapSsfPush()`, a rate limiter for instance, applies to all push
endpoints.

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

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
builder.Services.AddSsfSessionRevocation();    // signs revoked cookie sessions out on their next request
```

| Event | Subject of the event | Effect |
|---|---|---|
| `session-revoked` | names a session (`complex` subject with a `session` member) | access tokens with that `sid`, and cookies of that session, are rejected |
| `session-revoked` | names only a user (`iss_sub`) | access tokens and cookies of that `sub` issued up to the time of the event are rejected |
| a `Revocation:UserEventTypes` event, e.g. `credential-change` | names a user, with or without a session | as above, for the user |
| a `Revocation:UserEventTypes` event | names only a session | as `session-revoked` for that session, as the subject tells no user |

The check reads `iss`, `sub`, `sid` and `iat` from the principal, by their JWT names or the claim
types ASP.NET Core maps them to; a cookie is compared by the time it was issued. The revocations
live in the `ISsfTokenRevocationStore`, in memory for `Revocation:Ttl` (24 hours by default; an
expired revocation is no longer answered, and removed from memory at most once a minute), which
must cover the longest token or cookie lifetime: a revocation that is forgotten before the token
expires makes the token usable again. `AddSsfSessionRevocation()` therefore fails the start when the
cookie's `ExpireTimeSpan` exceeds the TTL, and warns about sliding expiration, which has no bound.
The [database stores](#sharing-state-between-instances) share the revocations between instances. An
application that keeps sessions server-side registers an `ISsfSessionTerminator` instead or in
addition; the receiver then ends the sessions of the event's subject when the event arrives, with
`SsfSubjectClaimsMatcher` deciding which sessions belong to the subject.

Each of the two calls is for one scheme, the default one or the one it names
(`AddSsfTokenRevocation("partner")`). A JwtBearer scheme that was not given the check accepts the
access tokens of a revoked session or user until they expire. The application warns at its start
about such a scheme. The warning goes by whether `UseSsfTokenRevocation()` was called for the
options of the scheme: it does not see a check you made another way, and not that the events of
the options were replaced after the call, which takes the check away.

#### Issuers a transmitter is responsible for

The signature of a SET proves who sent it, not that the sender is responsible for the subject. A
transmitter is therefore responsible for its own issuer, the `iss` of its SETs, and for the issuers
listed in `SubjectIssuers`, nothing else. That matters as soon as a receiver has more than one
transmitter, the identity providers of the tenants of an application for instance: the one of a
tenant cannot revoke the tokens or end the sessions of the users of another, whatever subject its
event names.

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

- **Tables**: the schema has numbered versions. In SQLite the receiver creates the tables on
  startup and applies the migrations a database has not seen, each once, and notes them in
  `EASYSSF_SCHEMA_VERSION`; of several instances that start together one does the work and the
  others wait. `Data:InitializeSchema=Always` does the same on any other database. Otherwise
  create the tables with your migration tool:
  [`migration/`](src/EasySsf.Receiver.Data/migration) has the numbered scripts, named for Flyway
  and plain SQL for anything else (`V1__baseline.sql` is the schema of 0.9.0, every later number
  one change, with a variant such as `V2__exact_identifiers.mysql.sql` where the SQL of a database
  differs; also `DbSsfSchema.MigrationScript`), and
  [`schema.sql`](src/EasySsf.Receiver.Data/schema.sql) (`DbSsfSchema.SchemaSql`) is the current
  schema for a fresh installation. The scripts named by a release (`V0_1_0__...` to `V0_4_0__...`)
  lead from the first release to the baseline. If a table or a column is missing, or the version
  table says the tables are behind this release, the host fails to start with what to run, rather
  than on the first event. A migration that failed stays noted as started: look at what it left,
  then remove its row from the version table. The stores use plain SQL (`VARCHAR`, `BIGINT`,
  timestamps as milliseconds since the epoch; a result limit is applied by reading no further) and
  are tested on SQLite, PostgreSQL, MySQL and MariaDB. They have tables for Oracle Database and
  Microsoft SQL Server as well, see below. Every statement the stores run is a member of
  `SsfReceiverDbStatements`: an installation that needs another one, for a hint to the optimizer
  or a table with columns of its own, overrides the member and registers its statements as a
  service before `AddDatabaseStores()`, or gives them to the stores it makes itself. A statement
  keeps its parameters in their order and the conditions of its `WHERE`, which the stores tell a
  second delivery and the more recent of two revocations by.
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
  Database 23ai Free and SQL Server 2022, with all the tests the other databases have, but by no
  build and no CI job: running the databases takes accepting a license, which is for whoever
  runs them to do.

  ```sh
  # with a database somebody started, see the README of easyssf-transmitter-jdbc of easyssf for Java
  EASYSSF_EXTERNAL_DATABASE_TESTS=true \
  EASYSSF_TEST_SQLSERVER='Server=localhost,14330;User Id=sa;Password=...;Encrypt=True;TrustServerCertificate=True' \
  EASYSSF_TEST_ORACLE='User Id=system;Password=...;Data Source=localhost:15210/FREEPDB1' \
  dotnet test tests/EasySsf.Receiver.Data.Tests
  ```

  `EASYSSF_EXTERNAL_DATABASE_TESTS=true` builds the tests with the two drivers, which no other
  build resolves, and the other two variables say where a database is, as a user that may create
  databases, on Oracle users. Each test creates one of its own and drops it. Whatever the database,
  a store checks how its table compares identifiers when the host starts, and does not start on
  one that takes two for one.
- **Identifiers are compared exactly**: the issuer and `jti` of a SET, the id of a session and a
  subject are case-sensitive (RFC 7519, section 4.1.7). The default collations of MySQL and MariaDB
  take `order-A` and `order-a` for the same, so that the second SET would be acknowledged without
  its handlers, and a revocation would apply to another session. On them run
  [`schema-mysql.sql`](src/EasySsf.Receiver.Data/schema-mysql.sql) or
  [`schema-mariadb.sql`](src/EasySsf.Receiver.Data/schema-mariadb.sql) after `schema.sql`
  (`DbSsfSchema.MySqlSchemaSql`, `MariaDbSchemaSql`, and `ExactIdentifierStatements` for another
  table prefix); migration 2 is the same statements, which rebuild the tables. Every store checks
  its table when the host starts, with a row it inserts and removes again, and the host does not
  start on a table that takes two identifiers for one or does not keep all of Unicode; a table
  that exists is never rebuilt on the side, the message names the statements. A session id, a
  subject or an issuer of a revocation that a column cannot keep (longer than 255 characters, with
  U+0000, or not Unicode) is kept as its SHA-256, and `KIND` says so (`SESSION/ID`, `SESSION/ISS`,
  `SESSION/ISS+ID`, the same for `SUBJECT`). The issuer of a transmitter, and the name or poll
  endpoint a poller keeps its acknowledgements under, has 255 characters at most: the stores for
  processed SETs and for acknowledgements keep it as it is and refuse a longer one with a message
  that says so, without quoting it. An application whose transmitter has a longer issuer does not
  start with these stores, and the error names the setting (`...:TransmitterIssuer`); only a store
  that is used is asked, the one for processed SETs unless `Dedup:Enabled` is off and the one for
  acknowledgements for a transmitter that is polled. A store of your own takes part by
  implementing `RequireStorableIssuerAsync` of `ISsfJtiDedupStore` or `ISsfPollAckStore`, which
  accepts everything by default.
- **Several instances**: a SET is claimed before its handlers run and marked processed afterwards.
  An instance that receives a SET another one is handling leaves it for the transmitter's redelivery,
  neither handling nor acknowledging it, so a handler failure on the first instance is not masked by
  an acknowledgement of the second. The claim is renewed every third of `Dedup:Lease` (60 seconds)
  while the handlers run; a claim that was not renewed for the lease counts as abandoned by a crashed
  instance and the SET is handled again. The guarantee is therefore at-least-once processing with
  concurrent deliveries suppressed, not exactly once: handlers stay idempotent and key their side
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
  table, for the session and the user together, and it runs for every request. Give the connection pool and the database the capacity for it, or
  provide your own `ISsfTokenRevocationStore` with a cache in front if you can accept the delay of
  the cache.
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

Every setting of `EasySsf:Receiver`, with its default. The settings of a transmitter, from
`TransmitterIssuer` to `SetValidation`, repeat under `Transmitters:<name>`. Lists
(`EventsRequested`, `AcceptedAlgorithms`, `UnderstoodSubjectMembers`, `Scopes`) start empty and
mean their default while empty, because configuration binding adds to a list rather than replacing
it.

| Setting | Default | |
|---|---|---|
| `Enabled` | `true` | Switches the receiver off entirely when `false`. |
| `TransmitterIssuer` | | Issuer of the transmitter, must match `iss` of every SET. An `https` URL without query or fragment; `http` only on loopback addresses or with `AllowInsecureHttp`. Required unless transmitters are configured by name. |
| `TransmitterMetadataUrl` | derived | By default `<host>/.well-known/ssf-configuration<issuer-path>` (SSF 1.0, section 7.2), falling back to `<issuer>/.well-known/ssf-configuration`. |
| `TransmitterJwksUrl` | from metadata | Skips metadata discovery for the keys when set. |
| `AllowInsecureHttp` | `false` | Accepts `http` for the transmitter issuer, the endpoints it publishes and the poll endpoint on any host, with a warning on startup. For development only. |
| `ExpectedAudience` | | Every SET must contain it in `aud`. Without it, the audience of the stream the receiver registers or looks up, and SETs that arrive before the stream is known are left for redelivery (503). Without either the receiver refuses to start, unless `SetValidation:AllowAnyAudience` is set. |
| `SubjectIssuers` | | Issuers the transmitter is responsible for besides its own: its events only take effect on the sessions and access tokens of users of these issuers, see [Issuers a transmitter is responsible for](#issuers-a-transmitter-is-responsible-for). To set when the transmitter is not the identity provider that issues the tokens. |
| `DeliveryMethod` | `Push` | `Push` or `Poll`. |
| `UnderstoodSubjectMembers` | `user, session, device, application, tenant, org_unit, group` | The members of a complex subject the application interprets; a SET with a member the transmitter declared critical that is not listed is rejected. |
| `EventAliases:<alias>` | | Deprecated, removed in 0.11.0: use `EasySsf:EventAliases`, which is for the receiver and the transmitter of an application alike, see [Event types of your own](#event-types-of-your-own). |
| `EventActions:<event>` | `CaepSessionRevoked: TerminateSession`, `CaepCredentialChange: LogoutUser` | What an event does, by event type (alias, in any case, or an alias from `EventAliases` for a URI). To the server-side sessions of an application with an `ISsfSessionTerminator`: `TerminateSession` ends the session the event names, or all sessions of its user if it names none; `LogoutUser` ends all sessions of the user, and the session the event names by itself; `RequireAuthentication` makes the user log in again and keeps the session (`ISsfSessionTerminator.RequireAuthenticationAsync`, which ends the session unless the terminator implements it). In any application, a resource server as well: `Log` logs the event with its subject and does nothing else itself (`SsfLoggingEventAction`, of which a subclass registered as an `ISsfEventAction` says what is logged of a subject), `Ignore` does nothing, which also takes a default away, and any other name is that of an `ISsfEventAction` service of the application. Entries add to the defaults; a key that is no event type, or an action nobody has, fails the start. An action for sessions is not applied in an application that has none (no `ISsfSessionTerminator`, or `SessionTermination:Enabled` off), and a warning says so at the start; the two defaults are not warned of. Other handlers see the event whatever it is mapped to: the token revocation store acts on a session revoked event that is mapped to `Log`. The token revocation store has its own lists, `Revocation:SessionEventTypes` and `Revocation:UserEventTypes`. |
| `Http:Timeout` | `00:00:05` | Timeout for calls to the transmitter; a long poll waits its hold time plus a margin regardless. |
| `Http:UserAgent` | | `User-Agent` header for calls to the transmitter. |
| `Http:MaxResponseSize` | `4194304` (4 MiB) | Largest response body accepted from the transmitter, in bytes (metadata, JWK Set, token, stream configuration, poll response); a larger one fails the call as if the transmitter were unavailable. |
| `TransmitterAccessToken` | | Static access token for stream management and polling. |
| `OAuth2:TokenUri` | | Token endpoint for the client credentials grant. `https`, or `http` on a loopback address or with `AllowInsecureHttp`. |
| `OAuth2:ClientId` / `ClientSecret` | | The secret for the methods `Basic` and `Post` only; the client id is optional with `ClientAssertion`. |
| `OAuth2:Scopes` | | |
| `OAuth2:ClientAuthenticationMethod` | `Basic` | `Basic`, `Post`, `PrivateKeyJwt`, `ClientAssertion` or `TlsClientAuth`, see [Authenticating at the token endpoint](#authenticating-at-the-token-endpoint). |
| `OAuth2:PrivateKeyJwt:PrivateKey` | | With `PrivateKeyJwt`: the RSA or EC private key in PEM format (PKCS #8, PKCS #1 or SEC 1), the path of the file or the PEM content itself. Not needed with `CertificateStore:Thumbprint`. |
| `OAuth2:PrivateKeyJwt:Certificate` | | The certificate of the private key in PEM format, a path or the content, for an authorization server that finds the client by the thumbprint of its certificate (Microsoft Entra ID): the JWT then carries `x5t#S256`, `typ` and `nbf`. |
| `OAuth2:PrivateKeyJwt:CertificateStore:Thumbprint` | | Instead of `PrivateKey` and `Certificate`: the SHA-1 thumbprint, as the store shows it, of a certificate with its private key in the certificate store of the operating system. |
| `OAuth2:PrivateKeyJwt:CertificateStore:StoreLocation` | `CurrentUser` | `CurrentUser` or `LocalMachine`. |
| `OAuth2:PrivateKeyJwt:CertificateStore:StoreName` | `My` | The store, the personal certificates by default. |
| `OAuth2:PrivateKeyJwt:PrivateKeyPassword` | | Password of the private key, if it is encrypted. |
| `OAuth2:PrivateKeyJwt:KeyId` | | `kid` of the JWT, by which the authorization server picks the key from the JWK Set of the client. None is sent when not set. |
| `OAuth2:PrivateKeyJwt:Algorithm` | by the key | `RS256` for an RSA key, `PS256` for the RSA key of a certificate; an RSA key also takes `RS384`, `RS512`, `PS256`, `PS384` and `PS512`; `ES256`, `ES384` or `ES512` by the curve of an EC key. |
| `OAuth2:PrivateKeyJwt:Audience` | the token endpoint | `aud` of the JWT, for an authorization server that expects its issuer there. |
| `OAuth2:ClientAssertion:File` | | With `ClientAssertion`: the file that holds the JWT of the platform, read for every token request. Without it the `ISsfClientAssertionProvider` service of the application provides the JWT. |
| `OAuth2:ExpirySafetyWindow` | `00:00:30` | How long before its expiry an access token is renewed, at most a quarter of its lifetime. |
| `OAuth2:AdditionalParameters:<name>` | | Form parameters sent with the token request in addition to the grant. |
| `Stream:Management` | `Transmitter` | `Receiver` makes the application create or update its stream on startup. |
| `Stream:Id` | | Stream created at the transmitter, looked up on startup. |
| `Stream:EventsRequested` | `CaepSessionRevoked`, `CaepCredentialChange` | For a stream managed by the receiver: aliases, URIs, or the name of an event family for all its event types (`Caep`, or one of `EasySsf:EventFamilies`). |
| `Stream:Description` | | For a stream managed by the receiver. |
| `Stream:DeleteOnShutdown` | `false` | For a stream managed by the receiver. Single instance only: the stream is shared, see [Getting started](#getting-started). |
| `Poll:EndpointUrl` | from the stream | Held to the same `https` rule as the transmitter issuer, as the access token is sent to it. |
| `Poll:AutoStartup` | `true` | Otherwise the application polls by calling `SsfPoller.PollNowAsync()`. |
| `Poll:Interval` | `00:00:30` | |
| `Poll:InitialDelay` | `00:00:01` | |
| `Poll:MaxEvents` | `100` | SETs per request. |
| `Poll:LongPolling` | `false` | Keep one request outstanding that the transmitter holds until SETs are available, instead of polling every `Interval`. |
| `Poll:LongPollingHold` | `00:00:30` | How long the transmitter holds a long poll request, agreed with it; the request waits that long plus a margin. |
| `Poll:AllowEmptyResponse` | `false` | Whether a poll response with an empty body or without the `sets` member counts as a response without SETs. RFC 8936, section 2.3 requires an empty `sets` object, so such an answer fails the poll by default; the first one accepted is logged with a warning. For a transmitter that does not follow the RFC there. A `sets` that is not a JSON object fails the poll in any case. |
| `Poll:RateLimit:FallbackBackoff` | | Pause after a `429` without `Retry-After`; unset, the next poll comes at the regular interval. |
| `Poll:RateLimit:MaxBackoff` | `00:05:00` | Longest pause a `Retry-After` header or the fallback can cause. |
| `Metrics:Enabled` | `true` | Record `easyssf.receiver.*` meters with `System.Diagnostics.Metrics`. |
| `SetValidation:AcceptedAlgorithms` | `RS256, RS384, RS512, PS256, PS384, PS512, ES384, ES512` | JWS algorithms accepted for SETs. Neither SSF 1.0 nor the CAEP Interoperability Profile prescribes one. `ES256`, on a 256-bit elliptic curve, has to be listed and is logged with a warning, as draft-jones-jose-update-alg-recommendations deprecates such algorithms, see [Accepting ES256](#accepting-es256). List `RS256` alone for the behaviour before 0.9.0. |
| `SetValidation:MinRsaKeySize` | `2048` | `0` disables the check. Set `3072` where the transmitter signs with such a key. |
| `SetValidation:RequireTypeHeader` | `true` | Requires `typ: secevent+jwt`. |
| `SetValidation:SubjectCompatibility` | `Strict` | Requires the top-level `sub_id` claim of SSF 1.0. `Legacy` accepts SETs of transmitters following earlier drafts, which put the subject into the event. |
| `SetValidation:ClockSkew` | `00:01:00` | Tolerance for `iat` in the future. |
| `SetValidation:MaxAge` | | How long ago a SET may have been issued (`iat`). Not set, a SET may have any age: RFC 8417 does not limit it and a transmitter delivers a SET again with the `iat` it had, so a limit has to be longer than the transmitter keeps trying. No clock skew is added. A SET that is too old is refused with `invalid_request`. |
| `SetValidation:EventMaxAge:<name>` | | The same for the events of a family (`Caep`, `Risc`, `Scim`, `Ssf` or a name of `EasySsf:EventFamilies`) or of one event type (`CaepSessionRevoked`), in any case. An event type comes before its family, that before `MaxAge`; of several events in a SET the shortest limit holds. A name that is neither fails the start. A configuration key cannot hold a URI: give the event type an alias with `EasySsf:EventAliases`, or its family a name with `EasySsf:EventFamilies`, or say it in code, where what URIs start with (a name ending in `/` or `:`) can be given a limit as well. |
| `SetValidation:AllowAnyAudience` | `false` | Accepts SETs with any `aud` when no audience is configured or known from a stream. For a transmitter that sends no `aud` only; with it the receiver also accepts SETs the transmitter issued for other receivers. |
| `Push:EndpointPath` | `/ssf/push` | Where `MapSsfPush()` maps the endpoint; a pattern given to `MapSsfPush` wins. Read from `EasySsf:Receiver:Push` only. |
| `Push:Endpoints` | `Shared` | Which push endpoints `MapSsfPush()` maps: `Shared`, one for all transmitters at the endpoint path; `PerTransmitter`, one for each transmitter that delivers by push at the endpoint path followed by its name (`/ssf/push/default`, `/ssf/push/<name>`); or `Both`. See [An endpoint per transmitter](#an-endpoint-per-transmitter). Read from `EasySsf:Receiver:Push` only. |
| `Push:ExpectedAuthHeader` | | Exact `Authorization` header value the transmitter must send. With a stream managed by the receiver the header is sent to the transmitter on every start, unless the transmitter returns that very header in the stream configuration, so that a changed header reaches an existing stream: expect one `PATCH` of the stream per start. |
| `Push:DeliveryEndpointUrl` | | How the transmitter reaches the push endpoint, for a stream managed by the receiver. |
| `Dedup:Enabled` | `true` | |
| `Dedup:Capacity` | `10000` | Size of the in-memory `jti` store. |
| `Dedup:Lease` | `00:01:00` | How long a SET counts as being handled by the instance that claimed it without renewing the claim, which it does every third of this time while its handlers run. |
| `Dedup:Retention` | `7.00:00:00` | How long the database store remembers a processed SET. |
| `Data:Enabled` | `true` | Keep the state in the database once `AddDatabaseStores()` was called. |
| `Data:InitializeSchema` | `Embedded` | When to create the tables and apply the numbered migrations of their schema: `Embedded` (SQLite), `Always` or `Never`. With `Never` a version table that says the tables are behind this release fails the start. |
| `Data:TablePrefix` | `EASYSSF_` | Prefix of the table names. |
| `Data:Database` | the one the provider of the connections names | The database to take the one of the application for, where it is compatible with another and known under a name of its own, or under none: `PostgreSql`, `MySql`, `MariaDb`, `Oracle`, `SqlServer` or `Sqlite`, in any case. The tables and statements are the ones of that database. |
| `Data:CleanupInterval` | `00:15:00` | How often expired rows are purged; `00:00:00` turns it off. |
| `Data:AckRetention` | `7.00:00:00` | How long the database store keeps a poll acknowledgement no request managed to deliver. |
| `Data:AckDeleteBatchSize` | `100` | How many delivered acknowledgements one `DELETE` of the database store removes at once. |
| `Revocation:Enabled` | `true` | Record revocations and reject tokens of revoked sessions and users. |
| `Revocation:SessionEventTypes` | `CaepSessionRevoked` | Events that revoke the session they name, or the user if they name none. An event that is about the user, such as `CaepCredentialChange` or `RiscAccountDisabled`, belongs into `UserEventTypes`: listed here it only revokes the tokens of one session when its subject names a session next to the user. |
| `Revocation:UserEventTypes` | | Events that revoke the user they name, session or not; `CaepCredentialChange` for cookie sessions. If the subject names only a session, that session is revoked. |
| `Revocation:Ttl` | `1.00:00:00` | How long a revocation is remembered; at least the longest access token or cookie lifetime, or a revoked token is accepted again once the revocation is forgotten. `AddSsfSessionRevocation()` refuses to start when the cookie's `ExpireTimeSpan` is longer. |
| `SessionTermination:Enabled` | `true` | End server-side sessions through the registered `ISsfSessionTerminator`. |
| `SessionTermination:SessionEventTypes` | | Deprecated, removed in 0.11.0: use `EventActions`. Events that terminate the session (or user sessions) of their subject; if set, it replaces the events mapped to `TerminateSession`, but does not take `LogoutUser` away from an event. |
| `SessionTermination:UserEventTypes` | | Deprecated, removed in 0.11.0: use `EventActions`. Events that terminate all sessions of their subject's user; if set, it replaces the events mapped to `LogoutUser`. |
| `SessionTermination:ScimAttributeClaims:<attribute>` | `externalId: sub`, `id: sub`, `userName: preferred_username` | Attributes of the `scim` subject of a SCIM Event and the claim of the logged-in user each is compared with. |

### Health

`services.AddHealthChecks().AddSsfReceiver()` adds the check `easyssf`. It reports from what the
receiver already knows and never calls the transmitter: `Healthy` once the transmitter was reached
(its metadata retrieved for push, the last poll succeeded for poll) and its stream, if looked up or
managed, is registered; `Unhealthy` when the last poll failed, was not answered with a poll
response or fetched a SET that could not be processed (`pollError` in the data), or the stream
cannot be used;
`Degraded` while there was no contact yet, which is how the application starts. The data of the
result lists transmitter, delivery, metadata, stream, registration state, last polls and pending
acknowledgements, under the transmitter's name when there are several.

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
and the `TimeProvider`. By default a SET may be signed with `RS256`, `RS384`, `RS512`, `PS256`,
`PS384`, `PS512`, `ES384` or `ES512` (`SsfSetVerifierOptions.DefaultAcceptedAlgorithms`), an ECDSA
algorithm only with a key on its curve; a `jti` longer than 255 characters
(`SsfSetVerifierOptions.MaxJtiLength`), which the database stores could not keep, is
`invalid_request`, and the poller reports it to the transmitter from memory, so that it is not
delivered again; so is a SET with text that is not Unicode, an escaped surrogate without its pair
for instance, which `System.Text.Json` would only stumble over where the string is read. While the JWK Set cannot be fetched, a SET is never rejected for its key but left
for a redelivery, and after two failed fetches in a row the next one waits for
`JwkSetRetryInterval`, 5 seconds, so that an outage does not turn every SET into a request to the
transmitter. For several transmitters, `IssuerRoutingSsfSetVerifier` picks the verifier by the
`iss` claim. A verifier of your own that wraps one of the two should pass `KnowsIssuer` on: the
`SsfSetProcessor` asks it before the issuer of a rejected SET becomes a metric tag, and counts the
SET as `unknown` otherwise.

### Accepting ES256

A SET that is signed with `ES256`, the algorithm of a key on the curve P-256, is rejected unless
the receiver is told to accept it, as in the Java library: `ES256` is not among the default
algorithms, because draft-jones-jose-update-alg-recommendations deprecates the algorithms on
256-bit elliptic curves. The rejection reads `The SET is signed with the algorithm ES256, which is
not accepted`: a transmitter that pushes gets it as the description of the error, a receiver that
polls logs it with a warning and reports it with its next poll. If the transmitter can sign with another key, RSA with 3072 bits or more or a key on P-384
or P-521, that is the better way. If it cannot, list the algorithms the receiver accepts. The list
replaces the default, so it names everything that is accepted and not only `ES256`:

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

`Authenticate` is optional, `HandleAsync` checks the header as well; a SET larger than
`SsfPushHandler.MaxSetSize`, 256 KiB, is answered with `413`, so an endpoint need not read more
than one byte beyond it. A receiver with several transmitters may give each an endpoint of its own,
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

A poll response has to be one: a JSON object with a `sets` member that is a JSON object, empty if
there are no SETs (RFC 8936, section 2.3). Anything else fails the poll like a failed request, and
the acknowledgements the request carried stay pending; `SsfPollerOptions.AllowEmptyResponse` takes
an empty body or a missing `sets` for "no SETs" where a transmitter answers that way. A SET that
cannot be processed for a reason nobody expected, a store that throws for instance, does not fail
the poll: it is logged, left unacknowledged and shown by `SsfPoller.LastPollError`.
`StopAsync()` sends all pending acknowledgements, batch after batch, for
`SsfPollerOptions.FlushTimeout` at most (5 seconds), which is also the most a request waits for its
response, and stops every part of a transmitter whatever the one before did.

`SsfStreamVerification` validates the verification events of the stream and waits for the answer
to a verification request for `PendingStateLifetime`, 5 minutes, and for at most 100 requests at a
time: with several instances the answer may be pushed to another one than the instance that asked,
and that instance would otherwise reject every later verification event as `invalid_state`. An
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
responsible for its own issuer only. `SsfTransmitterFactory` in the hosting package builds all of this from an
`SsfTransmitterOptions`, which is what `AddSsfReceiver()` does for every configured transmitter.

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
application the ones it named. A family nobody named event types of is refused there, as it
would be a list of nothing. What a peer sends is event types and is not read that way.

The families of the specifications that are final are constants, `SsfEventFamily.Ssf`, `Caep`,
`Risc` and `Scim`. Any other is registered: the event types of an application, or of a profile
that is still a draft and whose namespace may change, which is why the Workload Identity Shared
Events profile (OpenID WISE) is the example here and no constant. In code that is
`SsfEventFamily.Register("wise", "https://schemas.openid.net/secevent/wise/event-type/").RegisterEventTypes("credential-revoked", "workload-disabled")`,
or an `SsfSettings` with them, applied before anything resolves an event type. An event of such a
type has no model: `SsfGenericEvent.CreateBuilder("WiseWorkloadDisabled")` builds one member by
member, with `EventTimestamp`, `InitiatingEntity`, `ReasonAdmin` and `ReasonUser` for the members
CAEP 1.0, section 2 has for all its events and other profiles take over.

A name is a family or an alias, whatever its case, and never both: where a configuration names
one of the two, the name has to tell which. A family is not registered under the name or the
namespace of another, and of two namespaces of which one begins with the other the longer one is
the family of an event type. What the library refuses fails the start with the setting that names
it. The hosting package reads these settings from the configuration of the host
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
(`claims.Remove("jti")`). `TestTransmitter.Sign` signs with any key, algorithm and `typ`,
`TestTransmitter.Unsigned` produces an unsecured JWT, `TestSigningKey.Generate(1024, "weak")`
a key the receiver has to refuse, and `TestSigningKey.GenerateEc("P-384", "ec")` a key for a
transmitter that signs with `ES384`; publish it with `transmitter.PublishJwks(key)`. The subject helpers are the static methods of
`SsfSubjectIdentifiers`. For a polling receiver, `transmitter.QueueSet(encodedSet)` makes the SET
available at the poll endpoint, `transmitter.Available = false` simulates an outage,
`transmitter.AcknowledgedSets` and `transmitter.ReportedErrors` show what the receiver
acknowledged, `transmitter.Streams` the streams it registered, and
`transmitter.PushAuthorizationHeader(streamId)` the `Authorization` header the receiver set for a
stream, which the stream configurations the transmitter returns do not contain. `transmitter.RequirePrivateKeyJwt(key)`
makes the token endpoint verify the assertion of `private_key_jwt` (signature, `iss`, `sub`, `aud`,
`exp`, a `jti` it has not seen), `RequireClientAssertion(issuer, subject, key)` one the platform
issued for the client, which `SignClientAssertion` makes, and `ClientAuthenticationFailures` tells
why a client was refused; `LastClientAssertion` is the assertion of the most recent token request.
`TestTlsIdentity.Create("receiver")` makes a key with a self-signed certificate for `localhost`
and `127.0.0.1`, for tests over TLS and with certificate credentials, and
`TestSigningKey.FromCertificate` gives the transmitter the key of a certificate. A test with several transmitters
gives each its own host with `TestTransmitter.WithMetadata(location, "okta.example")`.

## Examples

[`examples-receiver/`](examples-receiver) holds three applications and a Keycloak setup: a resource server
(JwtBearer) that rejects the access tokens of a session Keycloak revoked, an OIDC client whose
cookie is rejected once the Keycloak session ended or the password changed, and a SCIM provisioning
example that mirrors `Users` from SCIM Events (RFC 9967) delivered by an in-process transmitter.
The [README of the examples](examples-receiver/README.md) walks through running them; the two Keycloak
applications contain no SSF code apart from configuration.

[`examples-transmitter/`](examples-transmitter) holds two applications for the experimental
transmitter, which need neither Docker nor Keycloak: one that is a transmitter and nothing else,
and one that is a receiver and a transmitter at once and passes on what it hears. Its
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

## Build

```sh
dotnet build
dotnet test
dotnet format        # formatting per .editorconfig; CI fails on unformatted sources
EASYSSF_DATABASE_TESTS=true dotnet test tests/EasySsf.Receiver.Data.Tests   # also on PostgreSQL, MySQL and MariaDB, needs Docker
EASYSSF_CONFORMANCE_TESTS=true dotnet test tests/EasySsf.Conformance.Tests   # the conformance plans, needs Docker
```

.NET SDK 10.0.401 or a later feature band (`global.json`); the libraries target `net10.0` only, the
current LTS, and build with warnings as errors and the AOT analysers on. Conventions for contributors and coding agents are in
[AGENTS.md](AGENTS.md), the security policy in [SECURITY.md](SECURITY.md).

## Relation to the Java library

The Java code is the reference: protocol behaviour, names and tests are carried over, so that a
reader can hold the two side by side. The .NET conventions differ where the platform does: types
keep the `Ssf` prefix and interfaces get an `I`, value objects are `sealed record`s over
`JsonElement`, everything that waits is `async` with a `CancellationToken`, the Java setters are
options types, and `TimeProvider` replaces `Clock`. Vendor names are replaced by what a type does
(`NimbusSsfSetVerifier` is `JwtSsfSetVerifier`).
