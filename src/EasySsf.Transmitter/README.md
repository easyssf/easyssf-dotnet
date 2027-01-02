# EasySsf.Transmitter

An SSF transmitter. It is a **proof of concept and not published**: it is built and tested with
this repository, has no NuGet package, and its API changes without notice. Its purpose is to use
the types of `EasySsf.Core` from the producing side before 1.0 fixes them, and to be something the
receiver can be tested against without Keycloak. It follows the transmitter of
[easyssf for Java](https://github.com/easyssf/easyssf/tree/main/easyssf-transmitter), which is
planned for release 0.11.0 of that library. [doc/transmitter.md](../../doc/transmitter.md) is the
tour, and this README is the reference. By default everything is in memory;
[`EasySsf.Transmitter.Data`](../EasySsf.Transmitter.Data) keeps it in a database,
[`EasySsf.Transmitter.Hosting`](../EasySsf.Transmitter.Hosting) makes it part of any .NET host and
[`EasySsf.Transmitter.AspNetCore`](../EasySsf.Transmitter.AspNetCore) serves it from an ASP.NET Core
application.

What it does:

- publishes the transmitter metadata (SSF 1.0, section 7), for an issuer with and without a path,
  and its JWK Set;
- lets a receiver create, read, update, replace and delete its stream, read and set its status, add
  and remove subjects, and ask for a verification event (section 8.1), with requests read strictly
  (`SsfStreamRequest.Parse`);
- knows receivers by a fixed bearer token, by a JWT access token (RFC 9068) or by asking the
  authorization server about a token (RFC 7662), with read or manage access (`ssf.read`,
  `ssf.manage`), and accepts a token that is bound to a certificate or a key from its holder only;
- knows what each receiver may have, where it is registered: its audience, the events and
  delivery methods it may ask for, and where it may be pushed to;
- signs one SET per event and stream (RFC 8417, `typ: secevent+jwt`) and delivers it through an
  outbox, **polled** (RFC 8936) or **pushed** (RFC 8935);
- takes events of any type the transmitter supports from the application:
  `PublishAsync(ISsfEvent, SsfSubject)`;
- keeps its streams, their subjects, its receivers and its outbox in a database, records metrics,
  traces an event from its publication to its push, says whether it is healthy, and shows whoever
  operates it its streams and its outbox.

## Using it

```csharp
SsfTransmitterSettings settings = new("https://idp.example")
{
    EventsSupported = ["CaepSessionRevoked", "CaepCredentialChange"],
};
await using SsfTransmitter transmitter = new(settings, SsfSetSigner.Generate(),
    new SsfTransmitterParts { Pusher = new HttpSsfSetPusher(httpClient) });
SsfTransmitterEndpoints endpoints = new(transmitter,
    new FixedTokenSsfReceiverAuthenticator("receiver", accessToken));
transmitter.Start();

// when a session ends
await transmitter.PublishAsync(
    SsfCaepEvent.Of(SsfEventTypes.CaepSessionRevoked, null)!,
    SsfSubject.ForIssSub("https://idp.example", userId),
    new SsfPublication(IdempotencyKey: "logout-" + sessionId));
```

`SsfTransmitterEndpoints.HandleAsync` takes a request (method, URL, `Authorization`, `DPoP`, client
certificate, body) and returns status, headers and body; whatever serves HTTP hands it every
request below the issuer and the one for `/.well-known/ssf-configuration`, or asks
`HandlesAsync(url)`; `SsfTransmitterEndpoints.MayHandle(path)` says whether a path has the shape of
an endpoint at all, without looking anything up.
`SsfTransmitterHttpMessageHandler` serves a transmitter to an `HttpClient` in the same process,
which is how the tests run the receiver of this repository against it
(`SsfTransmitterReceiverTests`).

### Endpoints at paths of its own

The transmitter itself knows nothing of HTTP paths. Where its endpoints are is said by an
`ISsfTransmitterMetadataProvider`, which makes the metadata it publishes and names the poll
endpoint a receiver finds in the `delivery` of its stream. By default that is
`DefaultSsfTransmitterMetadataProvider`, with the paths `SsfTransmitterEndpoints` serves
(`SsfTransmitterEndpointPaths`: `/jwks`, `/streams`, `/status`, `/subjects/add`,
`/subjects/remove`, `/verify`, `/poll/{stream_id}`). An application that serves the endpoints
itself, and calls the transmitter for each (`CreateStreamAsync`, `PollAsync`, ...), replaces it:

```csharp
new SsfTransmitter(settings, signer, new SsfTransmitterParts { MetadataProvider = new PathsOfThisApplication() });
```

The provider has to go with what serves the endpoints: `SsfTransmitterEndpoints`,
`MapSsfTransmitter()` and `UseSsfTransmitters()` serve the default paths whatever the metadata
says. Metadata of another issuer than the one of the settings is refused, as a receiver holds the
issuer of the metadata against the one it asked for (SSF 1.0, section 7.2.3).

### Several transmitters, one per tenant

A transmitter is one issuer. An application with tenants has a transmitter for each, with its own
metadata, signing key and supported events, reached under a host or a path of its own (SSF 1.0,
section 7.2):

```csharp
SsfTransmitters transmitters = new();
foreach (SsfTransmitterSettings tenant in settingsOfTheTenants)
{
    await transmitters.RegisterAsync(new SsfTransmitter(tenant, SignerOf(tenant), PartsOf(tenant)));
}
SsfTransmitterEndpoints endpoints = new(transmitters, authenticator);

await (await transmitters.ResolveAsync(IssuerOf(tenant)))!.PublishAsync(sessionRevoked, subject);
```

- A request goes to the transmitter whose issuer its URL is below, so `SsfEndpointRequest` takes
  the URL as the receiver called it, with scheme and host. The issuer is read off the URL, not
  searched for: the host in lower case, the port only if it is not the one of the scheme, and the
  path as it is in the URL. A request that is below no issuer, or to a path that is no endpoint,
  is answered with 404 before anybody is asked who is calling.
- `SsfTransmitters` is the one object to find and to register transmitters. It holds them in
  memory, under the issuer as the settings have it, unless it is given the application's own
  `ISsfTransmitterResolver` and `ISsfTransmitterRegistrar`. For many tenants, or tenants that come
  and go, the application supplies a resolver that finds the transmitter with an issuer when it
  is asked for, from a database for example. The endpoints ask once or twice for every request,
  so a resolver that looks something up keeps what it found.
- **Every transmitter has stores of its own.** A store of this library is made for one issuer:
  the stores on a database share their tables, every row has its issuer
  (`new DbSsfStreamStore(db, issuer)`), and a store in memory holds the streams of one
  transmitter. Two transmitters that are given the same store object in memory see each other's
  streams. With a store per transmitter an event published for one tenant does not reach the
  streams of another, and a receiver of one tenant cannot read a stream of another by its
  identifier.
- `ISsfReceiverAuthenticator` is asked with the issuer that is called
  (`SsfAuthenticationRequest.Issuer`): a token for one tenant is not a token for another, and a
  receiver name is unique for one transmitter only. The authenticators of this library do not
  look at the issuer, so each tenant gets its own, wrapped in
  `SsfReceiverAuthenticators.ForIssuer(issuer, authenticator)`, and `AnyOf` puts them together.
- Transmitters are registered and unregistered while the application runs. `UnregisterAsync`
  hands the transmitter back to be disposed; its streams and what waits for them stay in the
  stores until the application deletes them (`StreamAdministration.DeleteStreamAsync`).

**In a host**, the configuration describes one transmitter, and `AddSsfTransmitter()` registers
an `SsfTransmitters` with it, in which the application registers and unregisters further ones while
it runs. An application that keeps its tenants elsewhere registers an `ISsfTransmitterResolver`,
which takes the place of `SsfTransmitters` and is asked with the issuer of every request, so it
keeps what it found. In an ASP.NET Core application `UseSsfTransmitters()` answers for all of them:

```csharp
builder.Services.AddSingleton(SsfReceiverAuthenticators.ForIssuer("https://idp.example/tenants/globex", receiversOfGlobex));
builder.Services.AddSsfTransmitter(builder.Configuration.GetSection("EasySsf:Transmitter"));   // acme

var app = builder.Build();
app.UseForwardedHeaders();   // behind a reverse proxy: the tenant is told by the host and the path
app.UseSsfTransmitters();    // before UseCors, UseAuthentication and UseAuthorization

SsfTransmitter globex = new(settingsOfGlobex, signerOfGlobex, partsOfGlobex);
await app.Services.GetRequiredService<SsfTransmitters>().RegisterAsync(globex);
globex.Start();
```

- No route is added per tenant: a request is one for a transmitter when its URL is below the
  issuer of one that is known at that moment, and every other request goes on to the application.
  `MapSsfTransmitter()` stays what an application with the one transmitter of the configuration
  uses; it takes a request for one to that issuer whatever host it came to, where
  `UseSsfTransmitters()` goes by the scheme and the host of the request.
- The receivers of the configuration, and the clients of its authorization server, are the
  receivers of the transmitter of the configuration only. For every other tenant the application
  registers an `ISsfReceiverAuthenticator`, which is asked with the issuer that is called; where
  it has none, nobody is a receiver of that tenant, as a receiver of one tenant must not become a
  receiver of all.
- The host starts, stops and checks the health of the transmitter of the configuration. A
  transmitter the application made is the application's to start (`Start()`), to stop and to
  dispose, and the operator endpoints of `MapSsfTransmitterOutbox()` show the outbox of the
  transmitter of the configuration.

### In a host

Two packages, not published either, make an application a transmitter from its configuration, as
the receiver has them:

| | |
|---|---|
| [`EasySsf.Transmitter.Hosting`](../EasySsf.Transmitter.Hosting) | For any .NET host, a worker as well: the options bound from `EasySsf:Transmitter`, `AddSsfTransmitter()`, the background service that delivers, the metrics and the health check. No web stack. |
| [`EasySsf.Transmitter.AspNetCore`](../EasySsf.Transmitter.AspNetCore) | On top of it, for an ASP.NET Core application: `MapSsfTransmitter()` for the endpoints, `MapSsfTransmitterOutbox()` for whoever operates the transmitter, and `AddSsfTransmitterSecretProtection()`. |

A worker that only publishes and pushes needs the first: `AddSsfTransmitter()` gives it an
`SsfTransmitter` to publish with and delivers from the outbox in the background. The endpoints are
a service of it as well, `SsfTransmitterEndpoints`, for whatever serves HTTP if it is not ASP.NET
Core. In an ASP.NET Core application:

```csharp
builder.Services.AddSsfTransmitter(builder.Configuration.GetSection("EasySsf:Transmitter"));
// ...
app.MapSsfTransmitter();

// wherever something happens
await transmitter.PublishAsync(SsfCaepEvent.Of("CaepSessionRevoked", null)!, SsfSubject.ForIssSub(issuer, userId));
```

```json
{
  "EasySsf": {
    "Transmitter": {
      "Issuer": "https://idp.example/tenants/acme",
      "EventsSupported": [ "CaepSessionRevoked", "CaepCredentialChange" ],
      "Signing": { "Key": "/run/secrets/ssf-signing-key.pem", "KeyId": "ssf-2026" },
      "Receivers": {
        "reporting": { "AccessToken": "...", "Access": "Read" },
        "shop": { "ClientId": "shop-backend" }
      },
      "OAuth2": { "Issuer": "https://login.example/realms/acme" }
    }
  }
}
```

Every setting below `EasySsf:Transmitter`, with its default, is in
[doc/transmitter-settings.md](../../doc/transmitter-settings.md): the transmitter and what it
offers, its receivers, the access tokens they call with, streams, the signing key, the outbox,
and the metrics.

An event type of the application is supported when `EventsSupported` names it, by its URI, by
an alias, or by the name of its family, which stands for all event types the family named
(`EasySsf:EventFamilies:<name>:EventTypes`). Aliases and families of event types are kept once
for an application, for a receiver in it as well, and are read from `EasySsf:EventAliases` and
`EasySsf:EventFamilies`, next to `EasySsf:Transmitter`, see the [README of the repository](../../README.md#event-types-of-your-own).

Options a transmitter cannot be made of stop the start. What the application registers before
`AddSsfTransmitter()` takes the place of the defaults: an `ISsfSetSigner`, an `ISsfStreamStore`, an
`ISsfOutboxStore`, an `ISsfSetPusher`, an `ISsfSubjectMapper`, an `ISsfEventMapper`; every
`ISsfReceiverAuthenticator` of the application is asked before the receivers of the options. The
named `HttpClient`s `EasySsf.Transmitter.Push` and `EasySsf.Transmitter.OAuth2` are the ones to
configure for certificates and proxies. `MapSsfTransmitter()` returns a builder for conventions,
a rate limit for instance; the endpoints are open to anonymous requests as far as ASP.NET Core is
concerned, as the transmitter asks who is calling itself. A request is taken for one to the issuer
whatever host it came to, so that the application can stand behind a reverse proxy; for a token
bound to a client certificate the certificate of the connection is used, which behind a proxy that
ends TLS needs the certificate forwarding of ASP.NET Core.

| Endpoint, below the issuer | |
|---|---|
| `/.well-known/ssf-configuration` (before the path of the issuer, SSF 1.0, section 7.2) | transmitter metadata, public |
| `/jwks` | JWK Set, public |
| `/streams` | stream configuration: `POST`, `GET`, `PATCH`, `PUT`, `DELETE` |
| `/status` | stream status: `GET`, `POST` |
| `/subjects/add`, `/subjects/remove` | subjects of a stream, unless the transmitter has them switched off; without the colon the examples of the specification have, which some HTTP clients and proxies send percent-encoded. A receiver has the endpoints from the metadata |
| `/verify` | verification request |
| `/poll/{stream_id}` | poll delivery |

## A page of another origin

The metadata and the JWK Set are public documents, and a page of another origin may read them:
they are answered with `Access-Control-Allow-Origin: *`, and a preflight request for them is
answered (CORS). OpenID Connect Discovery recommends that, and so does the draft of SSF 1.1
(section 7.2), so that a client in a browser can find a transmitter and verify a SET.
`SsfTransmitterEndpoints.CorsEnabled = false`, or `Endpoints:Cors:Enabled`, turns it off. The
other endpoints need a token and never permit a request of another origin. Whatever serves HTTP
passes the headers `Origin`, `Access-Control-Request-Method` and `Access-Control-Request-Headers`
on with the request (`SsfEndpointRequest.Headers`), as `MapSsfTransmitter()` does, and a framework
that answers preflight requests itself can ask `PermitsCrossOriginAsync(url)`.

**An application with a CORS policy for all its endpoints** (`app.UseCors("policy")`, or a default
policy) has that policy for the endpoints of the transmitter too, as for every endpoint: an origin
it permits could then call the endpoints that need a token from a page. Keep it from them:

```csharp
app.UseCors();
app.MapSsfTransmitter().IsolateFromApplicationCors();
```

The endpoints a receiver authenticates for then permit no other origin, and the metadata and the
JWK Set any, without credentials, whatever the application permits elsewhere. It is for an
application that has the CORS middleware only, as ASP.NET Core refuses a request to an endpoint
with CORS metadata when the middleware did not run; without the call, the transmitter warns once
when it sees such a request.

## What a receiver may do

An `ISsfReceiverAuthenticator` says who is calling and with what access (CAEP Interoperability
Profile 1.0, section 2.7): `Read` (`ssf.read`) for reading the configuration and the status of its
streams and for polling them, `Manage` (`ssf.manage`) for everything. A request that needs more is
answered with 403 and `insufficient_scope` (RFC 6750, section 3.1), credentials nobody knows with
401, and a stream of another receiver with 404.

- `FixedTokenSsfReceiverAuthenticator` knows one receiver by a bearer token.
- `JwtAccessTokenSsfReceiverAuthenticator` verifies JWT access tokens of an authorization server
  (RFC 9068): typed `at+jwt`, signed with a key of its JWK Set, issued for this transmitter
  (`aud`), with an `exp`, which is required.
- `IntrospectionSsfReceiverAuthenticator` asks the authorization server about a token (RFC 7662):
  for opaque tokens, and for tokens whose revocation has to be seen at once. An answer is kept
  only where `CacheDuration` says so. A JWT of another issuer is not sent to this authorization
  server.
- `SsfReceiverAuthenticators.AnyOf` puts several together.

What holds for every access token is in their base, `AccessTokenSsfReceiverAuthenticator`: the
scopes decide the access, only a token the client got for itself is accepted unless
`ClientCredentialsOnly` is switched off, and the client (`client_id`, or `azp`) says which receiver
it is; a client that `Receivers` does not name is refused unless `UnknownClientsAreReceivers` is
set. A token that is bound to its holder is accepted from that holder only:

- bound to a client certificate (RFC 8705, `cnf` with `x5t#S256`): compared with the certificate of
  the request, which whatever serves HTTP hands over (`SsfEndpointRequest.ClientCertificate`);
- bound to a key (DPoP, RFC 9449, `cnf` with `jkt`): presented with the `DPoP` scheme and one proof
  for this request (`htm`, `htu`), this token (`ath`) and this moment, signed with that key. An
  `SsfDpopProofVerifier` has to be given (`DpopProofVerifier`); it takes a proof once, and its
  `ISsfDpopProofStore` is in memory, so several nodes need one they share;
- bound in another way: refused, as it cannot be checked here. That is a token whose `cnf` names
  another confirmation method (`jwk`, `jwe`, `kid`, `jku`, `osc`), or none of the two. What else
  `cnf` holds is left aside, the `kc-jkt-type` Keycloak adds next to `jkt` for instance.

## What a receiver may have

What the transmitter knows of a receiver apart from its streams is an `SsfReceiverRegistration`,
kept by an `ISsfReceiverRegistrationStore` (`SsfTransmitterParts.Registrations`,
`transmitter.Registrations`). A receiver need not be registered: one that is not gets what the
transmitter offers to everybody. A registration is the transmitter's: the receiver cannot read or
change it, and sees it only in what its stream configuration says the stream can deliver.

| | A registered receiver |
|---|---|
| `Audience` | has this `aud` on its streams and SETs, in place of its name |
| `Events` | is offered these event types only (`events_supported`), and gets no other, also on a stream that named one before it was taken away |
| `DeliveryMethods` | may ask for these only |
| `PushEndpointPatterns` | is pushed to a URL that fits one of them only: the receiver chooses the URL and the transmitter calls it, so a receiver whose credentials are in the wrong hands cannot have its events sent anywhere. Within what the transmitter pushes to at all |
| `Access` | does no more than this, whatever its credentials allow |
| `MinVerificationInterval` | may ask for a verification this often; zero for no limit |
| `DefaultStreamStatus` | has its stream start paused, which keeps what is published until the stream is enabled, or disabled, which does not |
| `InactivityTimeout` | has its stream expire after this long without activity, in place of what the transmitter says; zero for never |
| `VerifyStreamAfterCreation` | gets a verification event for a stream it just created, or gets none, in place of what the transmitter says |
| `VerificationRegardlessOfStatus` | gets a verification event for a paused and a disabled stream too, see [Stream status](#stream-status) |
| `TracePropagation` | gets the trace context of the transmitter with its pushes and can continue the trace of an event; not by default, as it tells the receiver the trace identifiers of the transmitter, see [Tracing](#tracing) |
| `Profile` | speaks SSF 1.0 (`Ssf10`), or the drafts before it (`SseCaep`), see [Receivers of the drafts](#receivers-of-the-drafts) |
| `ClientId` | is known by the access tokens of this client, see `SsfAccessTokenOptions.Registrations` |
| `Description`, `Attributes` | for whoever operates the transmitter; the transmitter does not look at them |

```csharp
await transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("tenant-b")
{
    ClientId = "client-of-tenant-b",
    Events = ["CaepSessionRevoked"],
    PushEndpointPatterns = ["https://ssf.tenant-b.example/*"],
});
```

In an ASP.NET Core application the receivers under `Receivers` are registered with what the
configuration says of them when the application starts, and others can be registered while it
runs; with `DbSsfReceiverRegistrationStore` all nodes know them, and so does the application after
a restart. Removing a registration leaves the streams of the receiver, which is a receiver as
every one that is not registered from then on.

## Receivers of the drafts

Some receivers were built against the drafts that were published as the Shared Signals and Events
Framework (SSE) and never moved on; Apple Business Manager and Apple School Manager are such
receivers. A transmitter speaks to them next to its receivers of SSF 1.0 if it is told to, and
if the receiver is registered as one of them:

```csharp
SsfTransmitterSettings settings = new("https://idp.example")
{
    Profiles = [SsfProfile.Ssf10, SsfProfile.SseCaep],
};
await transmitter.Registrations.SaveAsync(new SsfReceiverRegistration("apple") { Profile = SsfProfile.SseCaep });
```

| | For a receiver of the legacy profile (`SsfProfile.SseCaep`) |
|---|---|
| Metadata | at `/.well-known/sse-configuration`, before the path of the issuer: the metadata of SSF 1.0 without `spec_version`, `status_endpoint`, `authorization_schemes` and `default_subjects`, and with the delivery methods as the drafts named them. A public document like the other one. |
| Stream | the delivery method may be named as the drafts did (`https://schemas.openid.net/secevent/risc/delivery-method/push`, `.../poll`), and the stream configuration answers with the name the receiver used. |
| SET | no `sub_id` and no `txn`, which the drafts did not have; the subject is in the event, as its `subject`: the members of a complex subject side by side, a simple subject as the `user`. |

A receiver of SSF 1.0 notices nothing of it: its SETs are the ones of SSF 1.0, and a request that
names a delivery method as the drafts did is refused with 400. So is one of a receiver that is
registered with the legacy profile at a transmitter that does not speak it, and its SETs are the
ones of SSF 1.0 there: a registration is kept in a store and may outlive a change of the settings,
and a SET without `sub_id` is nothing a transmitter of SSF 1.0 sends.

## Which streams an event is for

A stream gets the events of every subject, or of none, as `DefaultSubjects` says (SSF 1.0, section
7.1), and its receiver changes that subject by subject (section 8.1.3): with `ALL` it removes the
subjects to leave out, with `NONE` it adds the ones to follow. These registrations are kept by an
`ISsfStreamSubjectStore` (`SsfTransmitterParts.SubjectStore`), which is asked from the subject:
one look-up for an event, however many streams and registrations there are.

A transmitter that delivers the events of all subjects and has no use for the two endpoints
leaves them out with `SubjectManagementEnabled = false`: its metadata names neither, which the
specification allows as both are optional, and a request to them is answered with 404, whoever
asks. Subjects that were registered before stay in effect, and the application still adds and
removes them itself (`transmitter.AddSubjectAsync`, `RemoveSubjectAsync`): with `NONE` it is then
the only one that says whose events a stream gets.

A registration counts for an event if it is about the subject of the event, about one member of a
complex subject by itself, or about a complex subject made of some of its members, so a stream
that follows a user gets the event about a session of that user (`SsfSubjects.Matching`). What
else stands for a subject is the application's to say, with an `ISsfSubjectMatcher`
(`SsfTransmitterParts.SubjectMatcher`, or a service of that type): a group for its members, a
tenant for its users. `SsfSubjectMatchers.UriOrigin` lets a trust domain stand for its workloads,
`wimse://trust.example.com` for `wimse://trust.example.com/workload/payment`. A matcher names
subjects and never compares, so a rule costs a look-up key and nothing for every stream.

### A filter of the application

SSF 1.0 leaves to the transmitter which subjects are "appropriate for the stream" (section 7.1),
and only the application knows: whether the receiver of a stream may learn about this user,
whether the subject belongs to the customer the receiver serves. An `ISsfStreamEventFilter` says
so, for every stream that would otherwise get an event:

```csharp
public sealed class OwnCustomersOnly(ICustomers customers) : ISsfStreamEventFilter
{
    public async ValueTask<bool> AcceptsAsync(SsfEventStream stream, string eventType, SsfSubject subject, CancellationToken cancellationToken = default) =>
        await customers.ServesAsync(stream.Receiver, subject, cancellationToken);
}

builder.Services.AddSingleton<ISsfStreamEventFilter, OwnCustomersOnly>();   // or SsfTransmitterParts.EventFilter
```

A stream the filter refuses does not get the event, whatever its receiver registered, and the
metric of the suppressed events counts it under the reason `filter`. It is asked after the status
of the stream, the event types and the subjects, and not for an event about the stream itself,
a verification for instance. A filter that throws fails the publication, before any stream got
the event: an event is not delivered where nobody could say whether it may be.

## Subjects as a receiver knows them

An application publishes an event about a subject as it knows it itself. By default every receiver
gets that subject as it is; `SsfTransmitterParts.SubjectMapper` says otherwise: pairwise
identifiers, where every receiver has an identifier of its own for a user, another format for a
receiver that asks for one, or nothing at all for a receiver that is not to hear about the subject,
which gets no SET then. It works in both directions: `ToReceiver` gives the `sub_id` of a SET, and
`FromReceiver` takes a subject a receiver adds or removes back to the one the application
publishes; a subject that is none of the receiver's is answered with 404.

`SsfTransmitterParts.EventMapper` says what the payload of an event is for a receiver: a member
that names a subject too is mapped with `context.ToReceiver(...)`, so that it comes out as the
identifier the receiver finds in `sub_id`, and a member one receiver gets and another does not is
taken out. Mappers are chained with `AndThen`. Both get an `SsfEventMappingContext` with the
stream, the receiver and the OAuth 2.0 client it was when it created the stream (`ClientId`), which
is what an identity provider computes a pairwise `sub` from. The events about a stream itself are
not mapped.

```csharp
new SsfTransmitterParts
{
    SubjectMapper = SsfMappers.Subjects((context, subject) =>
        SsfSubjectIdentifiers.IssSub(issuer, PairwiseSub(context.ClientId, subject.Subject))),
}
```

## Delivery

A SET is signed when its event is published and goes into the outbox. From there:

- **Push.** A look through the outbox (`Start()` does one every five seconds and whenever something
  was queued, `DeliverDueAsync()` does one now) pushes what is due. A push that fails is tried
  again after `SsfOutboxSettings.Backoff` (1 s, 5 s, 30 s, 2 min, 10 min, 1 h, 6 h, 24 h: nine
  attempts within about 31 hours, one more than there are delays, so that the last is waited too), a
  receiver that answers `Retry-After` is waited for, and after the last attempt the SET is given up
  and kept for `DeadLetterRetention`. A SET the receiver refuses with an error (400, RFC 8935,
  section 2.3) is not sent again.
- **One look through the outbox** pushes up to `BatchSize` SETs that are due. It takes of every
  stream its oldest SET that is due, the oldest of them first, and the next SET of a stream once
  the one before it was pushed: the SETs of one stream go out one after another, in the order
  they were queued unless a push failed. After a push to a stream failed, the look takes nothing
  more of that stream: a receiver that is down is tried once in a look, not once for every SET,
  and nothing goes out before what was queued first. But a SET that waits for its next attempt
  holds up nobody: what was queued after it and is due goes out with a later look, before it. With `DeliveryConcurrency` above one, several streams are
  pushed to at the same time, so that a receiver that is slow does not hold up the others. A look
  that used up its `TickBudget` takes no more and hands back what it did not get to; the first SET
  is pushed whatever the budget. A SET that waits to be pushed for a stream that is polled by now,
  queued in a transaction that committed after the stream was changed, is not given up: the look
  hands it over to the poll with whatever else waits for that stream, under the lock streams are
  changed under and for the stream as it is then. If that fails, the SET is looked at again with
  the next look, and no attempt is counted. A push that is under way when its stream becomes a
  polled one is finished first: if the receiver takes the SET it is delivered and not offered to
  the poll as well, and if the push fails the look reads the stream once more and hands the SET
  over, without an attempt counted, so that the last attempt of a push does not give up a SET
  that is to be fetched. A SET the receiver refused is given up all the same: the receiver has
  seen it. A stream that is paused while a push is under way leaves that push to finish as well: a
  SET the receiver takes is delivered and not pushed again when the stream is enabled, and one
  whose push fails is held with the next look and tried again when the stream is enabled, or
  given up if that was its last attempt: the push was made while the stream was enabled, and it
  counts.
- **A SET nobody takes** is given up after `PendingMaxAge`, three days, pushed or polled: without
  that the outbox of a stream whose receiver never comes back grows for good. It is kept as a
  dead letter like any other, and can be tried again, see
  [Operating the outbox](#operating-the-outbox).
- **Poll.** A poll request is read to its end before anything is acknowledged. What it
  acknowledges is delivered, what it reports an error for is not handed out again, and it is
  answered at once: a request is not held (no long polling).
- **Idempotency.** An event published under an `IdempotencyKey` is the same SET with the same
  `jti` for a stream however often it is published, and is not signed again. A `Txn` correlates the
  SETs of one occurrence; a publication without one gets one of the transmitter, the same for all
  its streams, and an event about a stream, a verification for instance, is a transaction of its
  own (SSF 1.0, section 4.1.9).

### A poll service of the application

What stands behind the poll endpoint is an `ISsfPollService`. The one of the transmitter
(`transmitter.DefaultPollService`) asks whether the stream is the receiver's and polled, settles
what is acknowledged and reported, and hands out what waits, at once: also a request with
`returnImmediately: false`, as long polling is optional (RFC 8936, section 2.2). An application
that wants more makes a service of its own from it, which `transmitter.PollAsync` and the
endpoints call:

```csharp
public sealed class LongPolling(ISsfPollService ofTheTransmitter) : ISsfPollService
{
    public async Task<JsonObject> PollAsync(string receiver, string streamId, JsonElement request, CancellationToken cancellationToken = default)
    {
        JsonObject answer = await ofTheTransmitter.PollAsync(receiver, streamId, request, cancellationToken);
        // hold the request while nothing waits, then ask again without what was acknowledged
        return answer;
    }
}

new SsfTransmitterParts { PollService = ofTheTransmitter => new LongPolling(ofTheTransmitter) };
// with the hosting package:
builder.Services.AddSingleton<Func<ISsfPollService, ISsfPollService>>(ofTheTransmitter => new LongPolling(ofTheTransmitter));
```

A service that answers through the one of the transmitter cannot hand out what that one would
not: the stream of another receiver, or one that is pushed. One that holds requests holds a
connection for each, and ends when the receiver goes away (the cancellation token).

### Stream status

A paused stream holds its events until it is enabled again; a disabled stream gets none and keeps
none (SSF 1.0, section 8.1.2). The events about the stream itself, the stream updated event the
transmitter sends when the application changes the status (section 8.1.5, see
[Operating the streams](#operating-the-streams)), go out whatever the status is.

A stream counts how often it was disabled, its **generation**, and a SET is queued with the
generation of the stream its publisher read. A SET of an earlier generation is of before the stream
was disabled and is dropped whenever it turns up, at push and at poll: a publisher that read its
stream before it was disabled cannot deliver into the stream that was enabled again. A poll that
drops such SETs reads again, five times at most, and builds its answer from the last read only.

A verification event is an event as every other by default: a paused stream keeps it for when it is
enabled, and a disabled one gets none. Section 8.1.2 has such a stream transmit nothing and exempts
no event, which is how the conformance suite of the OpenID Foundation reads it. Section 8.1.4 lets
a transmitter send a verification event at any time, and Keycloak answers a receiver that asks
whether its paused or disabled stream delivers: a receiver that is registered with
`VerificationRegardlessOfStatus` gets its verification events whatever the status of its stream is.
It is something a transmitter and a receiver agree on, which is why it is said for a receiver and
not for all of them.

A stream can get a verification event right after it was created, without a `state` as nobody
asked for it (section 8.1.4.1): `VerifyStreamAfterCreation`, for all receivers or for one. It is
pushed `VerifyStreamAfterCreationDelay` later, a second and a half, when the receiver has the
answer that tells it the stream; a stream that is polled has it with its first poll. A stream that
starts disabled gets none.

An application that does something of its own when a receiver asks for a verification event is
told of it by an `ISsfVerificationListener` (`SsfTransmitterParts.VerificationListener`, or a
service of that type), after the event was queued. What the listener throws is logged by its type
and does not fail the request of the receiver.

### Streams whose receiver went quiet

With an `InactivityTimeout`, of the transmitter or of the registration of a receiver, a stream
whose receiver was not seen for that long is paused, the default, disabled or deleted
(`InactivityAction`; SSF 1.0, section 8.1.1 leaves the choice to the transmitter). The receiver
reads the timeout as `inactivity_timeout` in its stream configuration. Activity is a poll of the
stream and any call of the stream management API that names it, or that reads all streams of the
receiver. A push that the receiver accepts is none: it says that something answers at the endpoint,
not that the receiver still wants the stream, and a receiver of a stream that is pushed keeps it by
reading its configuration or its status now and then.

- A paused stream keeps what is published until its receiver enables it again, a disabled one keeps
  nothing; both are told with a stream updated event that says why (`No activity of the receiver
  for 600 seconds`). A stream its receiver paused, or one that is disabled already, is not paused
  for being quiet.
- A deleted stream is gone with what waited for it, and its receiver is not told: its next request
  for the stream is answered with 404, and it may create another.
- When a receiver was seen is kept with the stream (`SsfEventStream.LastActivityAt`, the column
  `LAST_ACTIVITY_AT`), to the second, and written a tenth of the timeout after it was written last
  at the earliest: a receiver that polls every second does not make the store write every second.
  A transmitter without a timeout writes nothing for it.
- A transmitter that was started looks for quiet streams every tenth of the shortest timeout, a
  second at least and a minute at most. On several nodes each of them looks; a stream that has
  its status already is left alone and no second event is sent.
  `transmitter.StreamAdministration.ExpireInactiveStreamsAsync()` looks once, for an application
  that decides itself when.

### Operating the streams

`transmitter.StreamAdministration` is what the application itself does with the streams, as
opposed to what a receiver does with its own: it is not behind the endpoints and asks for no
receiver. Who may call it is for what calls it to decide.

| | |
|---|---|
| `GetStreamsAsync()`, `FindStreamAsync(id)` | All streams, of every receiver, and one of them. |
| `UpdateStatusAsync(id, state, reason)` | Pauses, disables or enables a stream and tells its receiver with a stream updated event (SSF 1.0, section 8.1.5), the one event a paused or disabled stream still gets. A stream that has the status already is left as it is and nothing is sent. The receiver may change the status back (section 8.1.2.2). |
| `DeleteStreamAsync(id)` | Deletes a stream with what waits for it and what its receiver registered. The receiver is not told: its next request for the stream is answered with 404. |
| `SendVerificationAsync(id)` | Sends a verification event the receiver did not ask for, to see that the stream delivers (section 8.1.4.1). Without a `state`, and not held against how often the receiver may ask; a disabled stream gets none, unless its receiver is registered with `VerificationRegardlessOfStatus`. |
| `ExpireInactiveStreamsAsync()` | Pauses, disables or deletes the streams whose receiver was not seen for its inactivity timeout, see [Streams whose receiver went quiet](#streams-whose-receiver-went-quiet); a transmitter that was started does this itself. |

A stream is shown with what stands for the header of its pushes, which is the header itself unless
the transmitter has a secret store: `SsfEventStream.ToString()` leaves it out, and so should
whatever shows streams to people.

### Publishing in a transaction of the application

Inside a `TransactionScope` the SETs are queued with the transaction: `InMemorySsfOutboxStore`
enlists in it, so that nobody sees a SET before the commit and a rollback takes it away. The look at
the streams and the push follow the commit; should they fail, the next look through the outbox
puts right what waits against the streams as they are.

### Authorizing a push

SSF knows one way to authorize a push: the `Authorization` header the receiver names for its
stream (SSF 1.0, section 6.1.1), which is what the pusher sends by default. RFC 8935, section 3
leaves the rest to the two sides, and a receiver may want more: an access token the transmitter
gets for itself, a proof of possession with a nonce it hands out (DPoP, RFC 9449). An
`ISsfPushAuthorizer` is handed the whole exchange:

```csharp
public sealed class WithAccessToken(ITokens tokens) : ISsfPushAuthorizer
{
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, SsfPushContext context, HttpClient client, CancellationToken cancellationToken = default)
    {
        request.Headers.Authorization = new("Bearer", await tokens.ForAsync(context.Receiver, cancellationToken));
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }
}

builder.Services.AddSingleton<ISsfPushAuthorizer, WithAccessToken>();   // or new HttpSsfSetPusher(http, timeout, authorizer)
```

The request comes without any authorization. The `SsfPushContext` has the issuer, the receiver
with what is registered of it, the stream, and the header the receiver named, which is a secret
and left out of `ToString()`. The answer the authorizer returns is what the push is judged by. An
authorizer may send again when the first answer asks for something, a nonce for instance; a
request is sent once in .NET, so what is sent again is `SsfPushAuthorizers.CopyOf(request)`, made
before the first is sent. What an authorizer throws is a push that failed and is tried again,
kept by its type only. It runs within the time a push may take (`Outbox:PushTimeout`).

A pusher of the application that is no `HttpSsfSetPusher` is told the stream as well, if it
implements `PushAsync(SsfPushContext, Uri, string, CancellationToken)`.

### Where the transmitter calls out

- It pushes over `https` only (RFC 8935, section 5.1). `InsecurePushEndpointPatterns` names the
  `http` URLs it pushes to for development. This is asked when a stream is created or changed and
  again before every push, and is not concluded from the issuer or from a loopback address.
- **A pattern** (`SsfUrlPatterns`), here, for the push endpoints of a registered receiver and for
  the `http` URLs of an authorization server, is one of three: a URL with scheme, host and path,
  which a URL has to be exactly; such a URL followed by `*`, which a URL has to begin with; or a
  scheme followed by `://*` for every URL of that scheme, which says nothing about where and is
  for development. Scheme, host and port are always the ones of a pattern: there is no wildcard
  for a part of a host, and `https://receiver.example*` is no pattern, as it would fit
  `https://receiver.example.attacker.example`. What is no pattern is refused where it is set.
- **No URL with user information.** A push endpoint with a name or a password before its host
  is refused when a stream names it, and is never pushed to: a push is authorized with the
  `authorization_header` of the stream (SSF 1.0, section 6.1.1). The same holds for the issuer
  of the transmitter, the issuer of an authorization server, and its metadata, JWK Set and
  introspection URLs. A stream that was kept with such an endpoint before is read as one that
  names none.
- **What is kept and logged of a failure.** With an entry of the outbox the transmitter keeps the
  error code of a receiver that refused the SET, if it is one that is known
  (`SsfDeliveryProtocol.KnownErrorCode`, `invalid_request` otherwise), never its description. What
  a pusher, a secret store or an HTTP handler of the application throws is named by its type and
  not by its words, which may name where the transmitter pushes to.
- **A URL that names another place than it looks like fits no pattern**: one with user
  information or a fragment, and one whose path has `.` or `..` as a segment, also at its end, a
  dot that is percent-encoded, or a backslash, as it is or percent-encoded, which some servers
  take for a slash. The URL is looked at as it was written, not as .NET normalizes it.
- The metadata and the keys of an authorization server are read over `https` only, unless
  `SsfJwtAccessTokenOptions.InsecureUrlPatterns` allows a URL. An issuer without a host, or with a
  query or a fragment, is refused before any URL is made of it (RFC 8414, section 2), and metadata
  of another issuer is not taken (section 3.3).

## Who may operate the transmitter

What a receiver may do with its stream is decided by its `ISsfReceiverAuthenticator`. What the
application operates the transmitter with, `StreamAdministration` and `OutboxAdministration`, asks
an `ISsfTransmitterAuthorizer` before it does or returns anything:

```csharp
public sealed class OperatorPolicies(IHttpContextAccessor http, IAuthorizationService authorization) : ISsfTransmitterAuthorizer
{
    public async ValueTask AuthorizeAsync(SsfTransmitterOperation operation, SsfAuthorizationContext context, CancellationToken cancellationToken = default)
    {
        // context: the issuer, and the receiver and the stream where the operation is about one,
        // also for an entry of the outbox, by the stream it is of
        ClaimsPrincipal user = http.HttpContext?.User ?? throw new SsfAccessDeniedException("Nobody is calling");
        if (!(await authorization.AuthorizeAsync(user, context, operation.Value())).Succeeded)   // a policy named stream:delete
        {
            throw new SsfAccessDeniedException("Not allowed: " + operation.Value());
        }
    }
}

builder.Services.AddSingleton<ISsfTransmitterAuthorizer, OperatorPolicies>();
```

| Operation | `Value()` | Asked for |
|---|---|---|
| `StreamRead` | `stream:read` | `GetStreamsAsync`, `FindStreamAsync` |
| `StreamStatus` | `stream:status` | `UpdateStatusAsync` |
| `StreamDelete` | `stream:delete` | `DeleteStreamAsync` |
| `StreamVerify` | `stream:verify` | `SendVerificationAsync` |
| `StreamExpire` | `stream:expire` | `ExpireInactiveStreamsAsync`, when the application calls it |
| `OutboxRead` | `outbox:read` | `CountsAsync`, `EntriesAsync`, `DeadLettersAsync`, `EntryAsync` |
| `OutboxRetry` | `outbox:retry` | `RetryAsync` |
| `OutboxDelete` | `outbox:delete` | `DeleteAsync` |

The authorizer is not handed the caller: a framework knows who calls, and an authorizer for it
reads the caller from where the framework keeps it. By default everything is allowed. It is asked
before the answer, so that whoever may not look does not learn whether a stream or an entry is
there. The endpoints of `MapSsfTransmitterOutbox()` answer a caller it refuses with 403, on top of
the authorization of ASP.NET Core they require, and say nothing of why.

Not asked: what a receiver does through the endpoints, publishing an event, and what the
transmitter does by itself, such as the check for receivers that went quiet. Code of the
application that runs without a caller, a scheduled job for instance, says so:

```csharp
await SsfTransmitterAuthorizers.AsSystemAsync(() => transmitter.StreamAdministration.DeleteStreamAsync(streamId));
```

That holds for what the action does and for what it awaits or starts, and ends when it has
returned. The stores are not behind the authorizer: whoever has the `ISsfStreamStore` or the
`ISsfOutboxStore` reaches everything.

## Metrics and health

`MeterSsfTransmitterMetrics` records what a transmitter does with `System.Diagnostics.Metrics`, on
the meter `EasySsf.Transmitter`, under the names of the Java library's Micrometer metrics. Every
instrument has the tag `transmitter`, the issuer.

| Instrument | Counts | Tags |
|---|---|---|
| `easyssf.transmitter.events` | SETs made for a stream | `receiver`, `delivery` (`push`, `poll`), `event` |
| `easyssf.transmitter.events.suppressed` | events a stream did not get | `receiver`, `reason` (`stream_disabled`, `event_not_requested`, `subject`, `duplicate`) |
| `easyssf.transmitter.push` (histogram, seconds) | push requests and how long receivers took | `receiver`, `outcome` (`delivered`, `refused`, `retry`, `orphaned`) |
| `easyssf.transmitter.dead.letters` | SETs that were given up | `receiver`, `delivery`, `cause` (`attempts`, `refused`, `reported`) |
| `easyssf.transmitter.poll.requests`, `.poll.served`, `.poll.acknowledged`, `.poll.rejected` | poll requests, and the SETs they fetched, acknowledged and reported an error for | `receiver` |
| `easyssf.transmitter.verifications` | verification events, and requests for one that were refused | `receiver`, `outcome` (`requested`, `refused`) |
| `easyssf.transmitter.outbox.entries` (gauge) | entries of the outbox right now | `delivery`, `status` (`pending`, `held`, `delivered`, `dead_letter`) |

A receiver is a tag, so the number of series grows with the number of receivers. The gauge asks
the outbox, a query on a database (`ISsfOutboxStore.CountAsync`): it is asked in the background and
the answer kept for ten seconds, so a reading may be that old. Without metrics a transmitter
records nothing (`SsfTransmitterParts.Metrics`); `AddSsfTransmitter()` records unless
`Metrics:Enabled` is switched off, and an `ISsfTransmitterMetrics` of the application takes the
place of the recorder.

The health of a transmitter is whether its outbox can be read: without it nothing is queued or
delivered. `SsfOutboxHealth` looks one entry up by its key and keeps the answer for ten seconds,
for a health endpoint that is asked every second.

```csharp
builder.Services.AddHealthChecks().AddSsfTransmitter();   // the check "easyssf-transmitter"
app.MapHealthChecks("/health");
```

The check names the issuer and the kind of the failure; what a database said goes to the log. How
many SETs wait or were given up is not health, as an instance that is restarted for it delivers
them no better: that is what `outbox.entries` and `dead.letters` are for.

## Tracing

An event leaves the task that publishes it: its SETs wait in the outbox and are pushed later,
perhaps by another node. The transmitter traces it all the same, with the activities of
`System.Diagnostics` on the source `EasySsf.Transmitter` (`SsfTransmitterTracing.ActivitySourceName`)
and no package of a tracer:

| Activity | When | |
|---|---|---|
| `easyssf.transmitter.publish` | around `PublishAsync`: finding the streams, signing and queueing | |
| `easyssf.transmitter.enqueue` | around the queueing of each SET, in the task that publishes | of kind producer; its `outcome` is `queued`, `duplicate` for a SET the stream had already, or `suppressed` for one its receiver is not to get |
| `easyssf.transmitter.deliver` | around each push, in the task that pushes | of kind consumer, with the `enqueue` of the SET as its parent; its `outcome` is `delivered`, `retry`, `refused` or `dead` |
| `easyssf.transmitter.send` | around the request of a push that carries the trace context | of kind client, see below |

They have the names of the observations of the Java library and its tags: `event` (the alias of
the event type), `issuer`, and, but for `publish`, `receiver`, `stream` and `jti`. A push that
failed has the status `Error` and no description: why is in the outbox, and what a receiver
answered is not for a trace to keep.

The transmitter keeps the context of `enqueue` with the SET, as W3C Trace Context writes it
(`{"trace":{"traceparent":"..."}}` in `EASYSSF_OUTBOX.METADATA`, where the Java library keeps it),
so a push that is tried again an hour later on another node belongs to the trace of its
publication. Nothing is traced, and nothing kept with a SET, unless something listens to the
source, as OpenTelemetry does:

```csharp
builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddSource(SsfTransmitterTracing.ActivitySourceName));
```

**A receiver is told nothing of a trace unless its registration says `TracePropagation`.** An
`HttpClient` puts the context of the current activity on every request (`traceparent`), which
would tell every receiver the trace identifiers of the transmitter, and of the application if the
push happens inside an activity of its own. So the pusher is called without a current activity,
whatever is traced. For a receiver that is registered with `TracePropagation`, one of the same
organisation, it is called inside `easyssf.transmitter.send`, the request carries `traceparent`
and `tracestate`, and what the receiver does with the SET shows in the trace of its publication.
A pusher of the application finds that activity as `Activity.Current`.

Not traced: a poll request, the requests of stream management, and a SET that is fetched by poll
after it was queued.

## Operating the outbox

`transmitter.OutboxAdministration` is the outbox as whoever operates the transmitter sees it: how
many SETs are pushed and fetched in which status (`CountsAsync`), the SETs that were given up,
oldest first, each with the error of its last attempt (`DeadLettersAsync`), one entry
(`EntryAsync`), and what to do about one: `RetryAsync` queues an entry anew that was given up or
delivered, with all its attempts, and `DeleteAsync` removes it for good. A SET that is tried again
is the SET that was signed, with the `jti` a receiver may know already. An entry is a signed SET
and may hold personal data: `SsfOutboxEntry.ToString()` leaves the SET out.

An entry that was given up says why (`SsfOutboxEntry.DeadLetterCause`): the last attempt failed
(`AttemptsExhausted`), its receiver refused the push (`Handler`), it waited longer than
`PendingMaxAge`, or its receiver reported an error when it fetched it (`ReceiverError`). The cause
is kept with the entry, under the names the Java library keeps it, and is gone once the entry is
queued anew.

### A listener

An `ISsfOutboxListener` is told what becomes of the entries of the outbox, the SETs and the
entries of the application, each with its `Kind`, for metrics of the application or an alarm about
what was given up:

```csharp
public sealed class DeadLetterAlarm(IAlerts alerts) : ISsfOutboxListener
{
    public void OnDeadLetter(SsfOutboxEntry entry, SsfOutboxDeadLetterCause cause, string? reason) =>
        alerts.Raise($"SET {entry.Jti} of stream {entry.StreamId} was given up: {cause}");
}

builder.Services.AddSingleton<ISsfOutboxListener, DeadLetterAlarm>();   // before or after AddSsfTransmitter()
```

| | is called when |
|---|---|
| `OnTickStart(kind)`, `OnTickEnd(summary)` | a look through the outbox for the entries of a kind begins and ends; the `SsfOutboxTickSummary` has the kind, how many entries the look was handed, delivered, will try again, put off, gave up, let go of and gave up for their age, how long it took and whether it ended with an error |
| `OnDelivered` | a push was taken, the receiver acknowledged the SET with a poll, or a handler of the application delivered its entry |
| `OnRetryScheduled` | a delivery failed and the entry is tried again, with when |
| `OnDeferred` | an entry was put off without an attempt being counted |
| `OnDeadLetter` | an entry was given up, with the cause |

One look of the transmitter is a look for each kind: the SETs that are pushed
(`SsfOutboxKinds.Push`), those that wait for a poll (`Poll`), of which the look delivers none and
gives up what waited too long, and each kind of the application.

Every method does nothing by default. A method about an entry is called after the transition was
stored, with the entry as it is then, and by the node that stored it: a node whose claim ended
while it pushed tells nothing of that SET. What a listener throws is logged by its type and
changes nothing. A listener is called on the path of a delivery or of a poll and returns quickly.
The hosting package hands the transmitter every `ISsfOutboxListener` that is registered; without
it, `SsfTransmitterParts.OutboxListener` takes one, and `SsfOutboxListeners.Composite` makes one
of several.

### Entries of the application

The outbox is one for entries of any kind. A kind names who delivers an entry: the transmitter has
two for its SETs, and an application that has something else to get to a destination reliably, a
webhook of its own for instance, keeps it in the same outbox under a kind of its own and delivers
it with a handler:

```csharp
public sealed class OrderWebhooks(HttpClient http) : ISsfOutboxDeliveryHandler
{
    public string Kind => "orders-webhook";

    public async ValueTask<SsfOutboxResult> DeliverAsync(SsfOutboxEntry entry, CancellationToken cancellationToken = default)
    {
        using HttpResponseMessage response = await http.PostAsync(EndpointOf(entry.Owner), new StringContent(entry.Payload), cancellationToken);
        return response.IsSuccessStatusCode ? SsfOutboxResult.Delivered
            : (int)response.StatusCode == 410 ? SsfOutboxResult.DeadLetter("410")
            : SsfOutboxResult.Retry(((int)response.StatusCode).ToString(), response.Headers.RetryAfter?.Delta);
    }
}

builder.Services.AddSingleton<ISsfOutboxDeliveryHandler, OrderWebhooks>();

// where the order is stored, in the same transaction if there is one
await transmitter.Outbox.AddAsync(SsfOutboxEntry.Of("orders-webhook", owner: shopId, correlationId: orderId,
    type: "order.created", payload: json, now: DateTimeOffset.UtcNow));
transmitter.WakeUp();
```

- **An entry** has an owner, the destination, whose entries are delivered in the order they were
  queued, unless a delivery failed and waits for its next attempt while later ones go out, and by
  one node at a time; a correlation identifier, under which its owner has one entry,
  whatever the kind; a type, a payload and, if the application wants, metadata. Delivery is at
  least once, so a destination knows an entry it got before by that identifier.
- **The result** of a handler says what becomes of the entry:

  | `SsfOutboxResult` | the entry |
  |---|---|
  | `Delivered` | is delivered |
  | `Retry(message, retryAfter)` | is tried again after the next step of the backoff, or when the destination said to come back if that is later, and given up after the last attempt; what a handler throws counts as this, with the type of what was thrown as the message |
  | `Defer(delay, reason)` | is looked at again later, and no attempt is counted |
  | `DeadLetter(message)` | is given up at once: the destination will not take it |
  | `Orphaned(message)` | is given up without an attempt: the destination is gone |
  | `Released` | is left as the handler left it, which removed it or changed it itself |

  After a `Retry` or a `Defer` nothing more of that owner goes out in the look. The message is
  kept with the entry and shown to whoever operates the transmitter: no secrets in it, and nothing
  a destination answered as it is.
- **A drainer** delivers the entries of one kind (`SsfOutboxDrainer`). The transmitter has one for
  every handler and runs it with every look of its own (`transmitter.OutboxDrainers`); a handler
  registered as an `SsfOutboxHandlerRegistration` has settings of its own, the batch, the backoff,
  how long an entry may wait and how long a settled one is kept, and one registered as it is has
  those of the transmitter. Without the hosting package the handlers go into
  `SsfTransmitterParts.OutboxHandlers`. An application can also make a drainer itself, for an
  outbox and a kind, and call `TickAsync` when it wants.
- **The SETs and the entries of the application are each their own.** A kind of the application
  is none of `SsfOutboxKinds`, and a handler for one of those is refused. It is kept in
  lower case, whatever way it is written (`SsfOutboxKinds.Of`): `APP-MAIL` and `app-mail` are one
  kind in memory and in every database, where a database that compares without regard to case,
  as MySQL, MariaDB and SQL Server do by default, would otherwise hand a look for `MAIL` the
  entries of `Mail` and another database would not. A database may overlook accents and trailing
  spaces as well, so a kind is letters of ASCII, digits, `.`, `_` and `-`, 64 at most, and neither
  store takes or hands out another. What is asked about the
  SETs of a stream, a poll, a stream that is paused, disabled or deleted, passes over the entries
  of the application, also where an owner has the name of a stream: a receiver is never handed
  the payload of an application and cannot acknowledge it. `OutboxAdministration` and the
  endpoints for operators count and list SETs; one entry of the application is found by its owner
  and its correlation identifier (`EntryAsync`, `RetryAsync`, `DeleteAsync`).

In an ASP.NET Core application the same is there over HTTP, where the application maps it:

```csharp
app.MapSsfTransmitterOutbox().RequireAuthorization("SsfOperator");   // at /ssf-outbox
```

| | |
|---|---|
| `GET /ssf-outbox` | the counts by delivery and status, and up to 100 SETs that were given up |
| `GET /ssf-outbox/{streamId}/{jti}` | one entry, with `dead_letter_cause` if it was given up |
| `POST /ssf-outbox/{streamId}/{jti}/retry` | queues it anew; 409 if it still waits |
| `DELETE /ssf-outbox/{streamId}/{jti}` | removes it |

These endpoints **require authorization**, the default policy of the application unless it names
another: who reaches them reads what was sent to whom and sends SETs again. An application without
authorization answers them with an error, not to everybody; the token of a receiver is no
credential for them. An entry is shown without its SET.

## On a database

[`EasySsf.Transmitter.Data`](../EasySsf.Transmitter.Data), not published either, has the stores on
ADO.NET, in plain SQL over the `ISsfDbOperations` of `EasySsf.Core`: with them a
transmitter survives a restart, several nodes share its streams and deliver from one outbox, and an
event is queued in the transaction of what caused it.

```csharp
ISsfDbOperations db = new DataSourceSsfDbOperations(dataSource);
await DbSsfTransmitterSchema.MigrateAsync(db);      // creates or updates the tables, or run the scripts with a migration tool

SsfTransmitter transmitter = new(settings, signer, new SsfTransmitterParts
{
    StreamStore = new DbSsfStreamStore(db, settings.Issuer),
    SubjectStore = new DbSsfStreamSubjectStore(db, settings.Issuer),
    Registrations = new DbSsfReceiverRegistrationStore(db, settings.Issuer),
    OutboxStore = new DbSsfOutboxStore(db, settings.Issuer),
    Lock = new DbSsfTransmitterLock(db),
    Pusher = new HttpSsfSetPusher(httpClient),
});
```

In an ASP.NET Core application the stores and the lock are registered as `ISsfStreamStore`,
`ISsfStreamSubjectStore`, `ISsfReceiverRegistrationStore`, `ISsfOutboxStore`, `ISsfTransmitterLock`
and `ISsfSecretStore` before `AddSsfTransmitter()`.

| Store | Table | Holds |
|---|---|---|
| `DbSsfOutboxStore` | `EASYSSF_OUTBOX` | The SETs that wait for delivery and what became of them |
| `DbSsfStreamStore` | `EASYSSF_STREAM` | The streams: request and configuration as JSON, status, receiver, times, generation |
| `DbSsfStreamSubjectStore` | `EASYSSF_STREAM_SUBJECT` | A row for every subject a stream follows or leaves out, found by the hash of the subject |
| `DbSsfReceiverRegistrationStore` | `EASYSSF_RECEIVER` | What the transmitter knows of a receiver, as JSON, found by its name or its client |
| `DbSsfTransmitterLock` | `EASYSSF_LOCK` | Which node changes the streams of a transmitter right now |

The tables are those of `easyssf-transmitter-jdbc` of the Java library, from the same scripts, in
[`EasySsf.Transmitter.Data/schema/`](../EasySsf.Transmitter.Data/schema): `schema.sql` for a
database that is new, with `schema-oracle.sql` and `schema-sqlserver.sql` for the two whose types
have other names, and numbered migrations in `schema/migration/` (`V1__baseline`,
`V2__stream_generation`, `V3__outbox_settled_index`, `V4__outbox_issuer_index`) that `DbSsfTransmitterSchema.MigrateAsync` applies and notes in
`EASYSSF_SCHEMA_VERSION` as the component `transmitter`, next to the versions of a receiver in the
same database. `MismatchAsync` says whether the tables are where the release needs them without
changing anything. The rows are not promised to be read by the Java transmitter: what is kept as
JSON in them is this library's.
Everything that is looked up is looked up by a column ending in `_KEY`, a SHA-256, so identifiers
are compared exactly under every collation. Tested on SQLite, PostgreSQL, MySQL and MariaDB.

- **The SQL is the installation's to change.** Every statement the stores run is a member of
  `SsfTransmitterDbStatements`, with the statement of the library as its default: an installation
  that needs a hint for the optimizer, another way to lock, or a table with columns of its own
  overrides the member and gives the statements to the stores. The parameters are bound by
  position, as the member documents them, and a statement that changes rows keeps the conditions
  of its `WHERE`, by which the stores tell whether they won against another node.

  ```csharp
  sealed class AcmeStatements(SsfDbDialect dialect) : SsfTransmitterDbStatements(dialect, "ACME_")
  {
      public override string OutboxSelectDue => base.OutboxSelectDue.Replace("SELECT ", "SELECT /*+ INDEX(...) */ ");
  }

  SsfTransmitterDbStatements statements = new AcmeStatements(SsfDbDialect.Of(await db.DatabaseProductNameAsync()));
  new DbSsfOutboxStore(db, settings.Issuer, statements);   // and DbSsfStreamStore, DbSsfTransmitterLock
  ```

  What differs between databases is the `SsfDbDialect`, two statements. The insert that does
  nothing for a row that is there: a plain `INSERT` whose refusal the stores take for "there
  already" (`SsfDbDialect.Standard`: MySQL, MariaDB, SQLite), and `ON CONFLICT DO NOTHING` on
  PostgreSQL (`SsfDbDialect.PostgreSql`), which gives up the whole transaction of the caller on a
  statement it refuses. And the claim of due SETs that passes over the rows another node is
  taking (`FOR UPDATE SKIP LOCKED`), which PostgreSQL has; the others claim in two steps, a query
  and an update for each row, which is as safe and slower. Without statements a store asks the
  database what it is and takes the dialect for it. `SsfDbDialect.SqlServer` claims with the hints of a
  queue (`UPDLOCK, READPAST`), and says the isolation level it needs: a connection from the pool
  may still have the SERIALIZABLE of a `TransactionScope` of the application, which `READPAST` is
  refused under. Oracle Database claims in two steps.
- **SQL Server and Oracle Database.** The stores are tested on SQL Server 2022 and Oracle
  Database 23ai Free, by hand, see the [README of the repository](../../README.md): running the
  databases takes accepting a license. A `DataSourceSsfDbOperations` for Oracle needs
  `ParameterPrefix = ":"`.
- **While a transaction that queued a SET is open**, the SET is a row other statements may have
  to wait for. What waits depends on the database, and it goes on when the transaction ends:

  | Database | A look through the outbox, a poll, the counts, a list | Changing the status of a stream |
  |---|---|---|
  | PostgreSQL | do not wait | does not wait |
  | MySQL, MariaDB | do not wait | waits |
  | SQL Server | do not wait | waits |

  With its default isolation SQL Server has a statement wait for every row another transaction
  wrote and has not committed, so one open transaction that queued a SET would stop the delivery
  of all streams. The statements that look through the outbox pass over locked rows there
  (`WITH (READCOMMITTEDLOCK, READPAST)`, `SsfDbDialect.PassingOverLockedRows`); a row another
  statement of the stores is changing at that instant is passed over too, and is found with the
  next look. `SsfDbDialect.SqlServerWith(false)` is the dialect without the hints, for a database
  with `READ_COMMITTED_SNAPSHOT` on, which Azure SQL has, where nothing waits in the first place
  and the hints do no harm. What waited too long is found by a query and given up entry by
  entry: an update that looks for it would wait on MySQL and MariaDB as well. Changing the status
  of a stream holds, releases or drops what waits for it with a statement that goes through the
  entries of the stream, and that one waits. Keep the transaction that publishes short: a
  statement that waits longer than the database allows fails, and a request that changes a
  stream is answered with an error. Measured on PostgreSQL, MySQL, MariaDB and SQL Server; not on
  Oracle Database, which the Java library found not to wait.
- **A large outbox.** Every index of the outbox begins with the kind of its entries, pushed or
  polled, so the statements a look through the outbox runs name the kind, each kind by itself
  where a list of them has a database read the whole table. `OutboxQueryPlanTests` loads an outbox
  as a busy transmitter has it, 200000 entries for 400 streams by default, most of them delivered
  and kept for a while, asks PostgreSQL, MySQL and MariaDB how they run these statements, and
  fails if one of them reads the whole table. No build runs it:

  ```sh
  EASYSSF_DATABASE_PERFORMANCE_TESTS=true dotnet test tests/EasySsf.Transmitter.Data.Tests \
    --filter "FullyQualifiedName~OutboxQueryPlanTests"     # needs Docker, about two minutes
  ```

  It writes the plans and how long each statement took to `outbox-query-plans-<database>.txt`
  next to the test assembly. Run it when a statement of the outbox or one of its indexes changes.
  It is how three things were found: that PostgreSQL used no index for a look-up by a key, as
  its .NET provider sends a string as `text` and a `CHAR(64)` column that is compared with
  `text` is compared as text (`SsfDbDialect.KeyParameter` says the type now); that MariaDB read
  every entry to find the streams something waits for; and that it did so to give up what waited
  too long. A fourth was the count for the metrics, which read every entry of a kind as no index
  had the issuer, and took seconds on MySQL with 200000 entries: schema version 4 has an index
  on `(KIND, ISSUER_KEY, STATUS, NEXT_ATTEMPT_AT)`, and the count takes some twenty milliseconds
  there. On MySQL and MariaDB the test also looks at how many rows a statement is expected to
  read, as they say `ref` or `range` for an index they read half of.
- **A database that is compatible with another**, PostgreSQL or MySQL for instance, and that
  the stores do not know by the provider of its connections gets the statements and the scripts
  of that one: give the stores `db.WithDatabase(SsfDbDatabase.PostgreSql)`.
- **Several transmitters** share the tables: every row has its issuer, and a store is made for one.
- **Several nodes.** `DbSsfOutboxStore.DueAsync` hands a SET to one node at a time: a node claims
  the rows it was handed for `ClaimLease`, five minutes, and writes back what became of them. It
  hands out the oldest SET of a stream that is due, and none of a stream of which a SET is with a
  node (`OutboxSelectHeads`), so a stream is with one node at a time and its SETs keep their
  order whichever node pushes them. The nodes need no lock for that and look through the outbox at
  the same time, each for streams of its own. The price is one claim for each SET: a look is
  handed no more SETs than it can start to push at once (`DeliveryConcurrency`), so that none
  waits in a look while its claim runs out. Two nodes can still take different SETs of one stream
  at the same moment, when one that was put off becomes due between their reads; a node looks
  again once its claim is stored and gives back what it took of a stream another node holds a SET
  of, so that at most one of them pushes, and the stream waits for the next look if both yield. A
  node that dies with a claim leaves the SET, and with it the stream, to the others once the lease
  is over, so a SET may be pushed twice; a receiver knows it by its `jti`. A node whose push took longer than its lease
  finds the SET another node's: an entry carries the claim it was handed out under
  (`SsfOutboxEntry.ClaimToken`), `UpdateAsync` writes it back only while that claim is the one the
  row has and answers `false` otherwise, so the late node does not turn a SET that was delivered
  since into one that waits again. Two nodes that look through the outbox at the
  same moment can run into a deadlock where a database locks the rows a statement reads (seen on
  MySQL): the store runs a statement the database ended for it again, five times at most, and
  not in a transaction of the application, which the deadlock ended. The streams of a transmitter are changed by
  one node at a time, under `DbSsfTransmitterLock`: how many streams a receiver has is checked
  against streams nobody else is changing, and a change of a stream and of what waits for it in
  the outbox is one step for every node. A node waits `StreamLockTimeout`, ten seconds, for the
  lock and answers 503 with `Retry-After` otherwise; a node that dies with the lock leaves it to
  the others after `StreamLockLease`, thirty seconds. The clocks of the nodes have to agree within
  a fraction of that. The lock is not given an `ISsfDbOperations` that is bound to a transaction of
  the application, which would keep it until its commit.
- **A transactional outbox.** With a provider that enlists its connections in a
  `TransactionScope` (Npgsql, MySqlConnector), an event published inside the scope is queued with
  the transaction of the application: no other connection sees the SET before the commit, a
  rollback takes it away, and it is pushed right after the commit. Microsoft.Data.Sqlite does not
  enlist. An application with a transaction of its own kind gives the store an `ISsfDbOperations`
  that is bound to it and calls `transmitter.WakeUp()` once it has committed.
- **The header of a push** a receiver asked for is a credential the transmitter has to send again
  and again, so no hash of it will do. It is kept by an `ISsfSecretStore`
  (`SsfTransmitterParts.SecretStore`): the stream is stored with what the store returns for the
  header, a reference, and the header is asked for right before a push, and for nothing else. A
  receiver that reads its stream is shown neither. By default the header is its own reference,
  `SsfSecretStores.Plain`: it is kept with the request of its stream as it was sent
  (`EASYSSF_STREAM.REQUEST`), and who can read the table can read that secret. In an ASP.NET Core
  application

  ```csharp
  builder.Services.AddSsfTransmitterSecretProtection()      // before AddSsfTransmitter()
      .PersistKeysToFileSystem(new DirectoryInfo("/var/lib/ssf/keys"));
  ```

  keeps it encrypted with [ASP.NET Core Data Protection](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/introduction)
  (`DataProtectionSsfSecretStore`), for the issuer, the receiver and the stream it was sent for:
  what is copied to the row of another stream is not that stream's header. The key ring has to
  outlive the streams and be the same on every node, so persist it (`PersistKeysTo...`) and
  protect it (`ProtectKeysWith...`); the keys of an application that persists none are gone with
  its restart. A header whose key is gone cannot be had again: its pushes fail and are tried again
  until they are given up, and the receiver has to name the header anew. A store of your own, for
  a vault, is an `ISsfSecretStore` registered before `AddSsfTransmitter()`. What a store throws
  when a header is put away refuses the request of the receiver with 503; when the header cannot
  be had, the push is tried again later and never sent without it. A stream that was created with
  one store cannot be pushed to with another: changing the store means the receivers name their
  headers again.

## Limits

Compared with the transmitter of easyssf for Java, this version leaves out:

- tenants in the configuration: the settings describe one transmitter, further ones are made by
  the application, which starts and stops them, and the health check and the operator endpoints
  are those of the transmitter of the configuration;
- stores that several transmitters share as one object: a store is made for one issuer here;
- of the machinery of the outbox: the claim of a batch under a lock, by which the nodes take turns
  (here every claim is one of the oldest entry of each owner, which is what `outbox.parallel` is
  there); settings of their own for the SETs that are pushed and those that wait for a poll, which
  share `Outbox` here; the two halves of a delivery (`prepare` and `execute`), which are one call
  of a handler here; a store that takes the issuer and an identifier of the entry with every
  call, where this one is made for an issuer and knows an entry by its owner and its correlation
  identifier; and the counts and lists of the entries of the application for whoever operates
  the transmitter;
- parts an application replaces there: the delivery of SETs as a whole (`SsfSetDelivery` there,
  for a log such as Kafka in place of the outbox), and the threads. The poll service can be
  replaced here, and long polling is then the application's to write;
- rotation of the signing key beyond `SsfSetSigner.Retiring`, and an interface for a tracer of
  its own (`SsfTransmitterObservations` there): the activities of .NET are what a tracer listens
  to here;
- the stores on Oracle Database and SQL Server as part of a build: they are run by hand.

It is run against the transmitter plans of the OpenID conformance suite, default and CAEP
Interoperability Profile, polled and pushed, see
[the transmitter under test](../../tests/EasySsf.Conformance.Transmitter/README.md). The module that
asks for a second stream ends as skipped, as a receiver has one stream.
