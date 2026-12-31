# The receiver

A receiver gets security events from a transmitter, such as an identity provider, and acts on
them: it ends a session, rejects a token, disables a user. This page explains what the receiver
of easyssf-dotnet does and how you use it. If SSF is new to you, read the
[concepts](overview.md) first. The details are in the [README of the project](../README.md).

| Package | Use it when |
|---|---|
| `EasySsf.Receiver` | you wire the receiver into a framework yourself |
| `EasySsf.Receiver.Hosting` | your application is a .NET host, a worker for instance: configuration, start and stop, health |
| `EasySsf.Receiver.AspNetCore` | your application is an ASP.NET Core application: the push endpoint, and the hooks for JwtBearer and cookie authentication |
| `EasySsf.Receiver.Data` | several instances share state, or state has to survive a restart |
| `EasySsf.Testing` | you test your receiver |

## What happens to an event

A transmitter sends each event as a Security Event Token (SET, RFC 8417), a signed JWT. The
receiver takes it through five steps:

1. **Delivery.** The transmitter pushes the SET to an endpoint of your application (RFC 8935), or
   your application polls the transmitter for it (RFC 8936).
2. **Verification.** The receiver checks the signature against the JWK Set of the transmitter,
   and `typ`, `iss`, `aud`, `jti`, `iat` and `events`. It finds the JWK Set through the metadata at
   `.well-known/ssf-configuration`.
3. **Policies.** If you configured any, the SET has to pass them too, for instance a maximum age.
4. **De-duplication.** A SET the receiver has handled before is skipped, by its issuer and `jti`.
5. **Handlers.** Every `ISsfEventHandler` gets the verified events.

![Components of the receiver: push handler and poller, the processor with verifier, dedup store and event handlers, and the stream registrar with the token provider](img/ssf-receiver-components.svg)

*Figure 3: Components of the receiver.*

A SET that fails a check is answered with the error code of RFC 8935, section 2.4
(`invalid_request`, `invalid_key`, `invalid_issuer`, `invalid_audience`), and no handler sees it.

## A first receiver with ASP.NET Core

Add the two packages, name the transmitter, and write a handler:

```xml
<PackageReference Include="EasySsf.Receiver.Hosting" Version="0.9.0" />
<PackageReference Include="EasySsf.Receiver.AspNetCore" Version="0.9.0" />
```

```json
{
  "EasySsf": {
    "Receiver": {
      "TransmitterIssuer": "https://idp.example/realms/demo",
      "ExpectedAudience": "https://my-app.example",
      "Push": { "ExpectedAuthHeader": "Bearer ..." }
    }
  }
}
```

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.AddSsfReceiver().AddEventHandler("CaepSessionRevoked", (context, cancellationToken) =>
{
    SsfSubject subject = context.SubjectFor("CaepSessionRevoked");
    // end what you hold for subject.SessionId or subject.Subject
    return Task.CompletedTask;
});

var app = builder.Build();
app.MapSsfPush();
app.Run();
```

The application now accepts SETs at `/ssf/push`. Create a stream at the transmitter that points
there and sends the `Authorization` header you configured, or let the application
[register the stream itself](#the-stream). The application starts even if the transmitter cannot
be reached: it fetches metadata and keys when the first SET arrives.

Keep the header out of `appsettings.json`: it is a secret, and belongs where your application
keeps its secrets (user secrets, an environment variable, a vault).

Without the hosting package you create the same parts yourself, see
[Receiving pushed SETs](../README.md#receiving-pushed-sets) and
[Polling and stream management](../README.md#polling-and-stream-management).

## Reactions you do not have to write

Two reactions are common enough that the library has them:

- **Resource server.** `AddSsfTokenRevocation()` makes a JwtBearer scheme reject access tokens
  once their session or user was revoked by a CAEP `session-revoked` event.
- **Cookie sessions.** `AddSsfSessionRevocation()` makes a cookie scheme sign such a principal out
  on its next request. An application that keeps sessions on the server registers an
  `ISsfSessionTerminator`, and the receiver ends the sessions when the event arrives.

Each of the two calls is for one authentication scheme. The application warns at its start about
a JwtBearer scheme that was not given the check.

Which event does what is configuration. `EasySsf:Receiver:EventActions:<event>` maps an event
type to an action: `TerminateSession`, `LogoutUser`, `RequireAuthentication`, `Log`, `Ignore`, or
the name of an `ISsfEventAction` service of your application. A key that is no event type stops
the application at startup, so a typo does not go unnoticed. See
[Reacting to revocations](../README.md#reacting-to-revocations).

## Writing handlers

A handler is called for every verified SET. You can work with it at three levels:

- **The SET as it is.** `eventContext.HasEvent(...)`, `SubjectFor(...)` and `EventFor(...)` give
  you the subject and the payload as JSON. Aliases such as `CaepSessionRevoked` and the full event
  type URIs both work.
- **Typed events.** `SsfEventHandler.ForEvents<SsfCaepEvent>(...)` hands you the events of one
  family with an accessor for each claim.
- **A method per event.** Derive from `SsfCaepEventHandler`, `SsfRiscEventHandler` or
  `SsfScimEventHandler` and override `OnSessionRevokedAsync`, `OnAccountDisabledAsync`,
  `OnCreateAsync` and so on.

One rule applies to all of them: **a SET is handled at least once, not exactly once.** If a
handler throws, the SET is not acknowledged and the transmitter delivers it again, and then all
handlers run again. Write handlers so that a second run does no harm, and use
`eventContext.IdempotencyKey` as the key for side effects outside the receiver, such as a
database row or an email.

[Typed handlers](../README.md#typed-handlers) has the examples, and
[Event types of your own](../README.md#event-types-of-your-own) says how to register event types
and families the library does not know.

## Push or poll

| | Push | Poll |
|---|---|---|
| Who connects | the transmitter calls your application | your application calls the transmitter |
| You need | an endpoint the transmitter can reach | an access token for the transmitter |
| Latency | as fast as the transmitter sends | the poll interval, or long polling |

Push is the default. With `EasySsf:Receiver:DeliveryMethod` set to `Poll` the `SsfPoller` fetches
the SETs instead. It acknowledges what it handled with the next request and reports what it
refused, so the transmitter does not deliver those again. A worker without a web stack can be a
polling receiver with `EasySsf.Receiver.Hosting` alone. See
[Receiving pushed SETs](../README.md#receiving-pushed-sets) and
[Polling and stream management](../README.md#polling-and-stream-management).

## The stream

A stream is the agreement between a transmitter and a receiver: which events, delivered how, to
where. Someone has to create it.

- **At the transmitter**, in its administration console or by its administrator. This is the
  default (`Stream:Management` is `Transmitter`). If you configure `Stream:Id`, the application
  looks the stream up at startup to learn its audience and poll endpoint.
- **By the application** (`Stream:Management` is `Receiver`). At startup it looks for its stream,
  creates it if there is none and updates it if what you configured changed. `SsfStreamClient`
  offers the same operations to your code, including adding and removing subjects and asking for
  a verification event.

Managing a stream and polling need an access token for the transmitter. The receiver gets one
with the client credentials grant, authenticating with a secret, `private_key_jwt`, a client
assertion of the platform, or mutual TLS. See
[Getting started](../README.md#getting-started) and
[Authenticating at the token endpoint](../README.md#authenticating-at-the-token-endpoint).

## Strict by default

The receiver sits in the authentication path of your application, so it refuses what the
specifications forbid and tolerates deviations only when you ask for it.

- **Subject format.** SSF 1.0 requires the top-level `sub_id`. For a transmitter that follows an
  earlier draft, set `SetValidation:SubjectCompatibility` to `Legacy`.
- **Age.** `SetValidation:MaxAge` refuses a SET that was issued too long ago, and
  `SetValidation:EventMaxAge:<event>` sets a limit for one event type or one family. Without them
  a SET of any age is accepted.
- **Algorithms.** SETs signed with `ES256` are refused unless you list the algorithm, see
  [Accepting ES256](../README.md#accepting-es256).
- **Where the receiver calls.** The issuer and the endpoints of the metadata have to be `https`,
  except on loopback addresses. A development setup can relax that explicitly.
- **Who is responsible for a subject.** The built-in reactions only act on sessions and tokens of
  the issuers the transmitter is responsible for, see
  [Issuers a transmitter is responsible for](../README.md#issuers-a-transmitter-is-responsible-for).
- **What a message tells.** A log line, an exception or a detail of the health check names no URL
  of the transmitter, which may hold a token, and quotes no text of somebody else: what an HTTP
  handler, a store or a handler of your application throws is named by its type.

## State, and running several instances

The receiver remembers three things: which SETs it has handled, which sessions and subjects were
revoked, and which acknowledgements a polling receiver still owes its transmitter. By default
that is in memory, so it is lost on restart and not shared.

With `EasySsf.Receiver.Data` and `AddDatabaseStores()` that state is in the database of your
application instead, and all instances share it. The stores are plain SQL and run on PostgreSQL,
MySQL, MariaDB, Oracle Database, SQL Server and SQLite, on the same tables as easyssf for Java.
The schema has numbered versions; you can let the receiver apply them or run the scripts with your
migration tool. Every statement is a member of `SsfReceiverDbStatements`, which an installation
overrides where its database wants another one. See
[Sharing state between instances](../README.md#sharing-state-between-instances) and
[Sizing](../README.md#sizing).

## More than one transmitter

An application can receive from several transmitters, for instance the identity providers of its
tenants. Each has its own issuer, keys, stream and, if you want, its own push endpoint
(`EasySsf:Receiver:Transmitters:<name>`). A SET is accepted only by the transmitter it was issued
by, and an event acts only on the sessions and tokens that transmitter is responsible for. See
[An endpoint per transmitter](../README.md#an-endpoint-per-transmitter).

## Operating it

- **Metrics** with `System.Diagnostics.Metrics`, under the names of the Java library: SETs by
  outcome (handled, duplicate, invalid, failed, ...), events by type, the duration of polls, and
  the acknowledgements that wait for the next poll.
- **Health**: the check `easyssf`, added with `AddHealthChecks().AddSsfReceiver()`. It says whether
  the transmitter was reached, whether the stream is registered and whether the last poll
  succeeded, without calling the transmitter for it.
- **Logging**: through `ILogger`. An event mapped to `Log` is logged with its alias and its
  subject.

See [Metrics](../README.md#metrics) and [Health](../README.md#health), and the
[settings of the receiver](receiver-settings.md) for every setting with its default.

## Testing your receiver

`EasySsf.Testing` has `TestTransmitter`, a transmitter that runs inside your test. It signs SETs,
serves metadata and keys, hands out access tokens and emulates the stream management and poll
endpoints, all through an `HttpMessageHandler`, without a socket. You point your receiver at it,
sign a SET and check what your application did. See
[Testing your receiver](../README.md#testing-your-receiver).

## Where to go next

- The [examples](../examples-receiver): a resource server and an OIDC client against Keycloak,
  and SCIM provisioning.
- [Conformance](../README.md#conformance): the receiver plans of the OpenID conformance suite.
- The [transmitter](transmitter.md), if your application also sends events.
