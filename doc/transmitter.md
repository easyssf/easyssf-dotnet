# The transmitter

A transmitter tells receivers what happened to the users, sessions and devices it knows: a
session was revoked, a credential changed, an account was disabled. This page explains what the
transmitter of easyssf-dotnet does and how you use it. If SSF is new to you, read the
[concepts](overview.md) first. The reference is the
[README of `EasySsf.Transmitter`](../src/EasySsf.Transmitter/README.md).

> **Not released yet.** The transmitter is experimental and a proof of concept in this repository.
> It is not on NuGet.org, and its API changes without notice. It follows the transmitter of
> [easyssf for Java](https://github.com/easyssf/easyssf), which is planned for release 0.11.0 of
> that library. To try it, reference the projects of this repository.

| Project | Use it when |
|---|---|
| `EasySsf.Transmitter` | you wire the transmitter into a framework yourself |
| `EasySsf.Transmitter.Hosting` | your application is a .NET host, a worker for instance: configuration, delivery in the background, health |
| `EasySsf.Transmitter.AspNetCore` | your application is an ASP.NET Core application: the endpoints |
| `EasySsf.Transmitter.Data` | streams and undelivered events have to survive a restart, or several nodes share them |

## What it does

- Publishes the transmitter metadata (SSF 1.0, section 7) and its JWK Set.
- Lets a receiver manage its stream (section 8.1): create, read, update, replace and delete it,
  read and set its status, add and remove subjects, and ask for a verification event.
- Takes events from your application, of any type: CAEP, RISC, SCIM Events, and your own.
- Signs one Security Event Token (SET, RFC 8417) per event and stream.
- Delivers it by push (RFC 8935) or lets the receiver poll for it (RFC 8936), with retries.

`EasySsf.Transmitter` brings no web framework. An integration serves its endpoints;
`EasySsf.Transmitter.AspNetCore` is one.

![Components of the transmitter: publish, signer, outbox, delivery and poll, and the endpoints with authenticator and stream stores](img/ssf-transmitter-components.svg)

*Figure 2: Components of the transmitter.*

## A first transmitter with ASP.NET Core

Reference the project, give the transmitter an issuer, and name a receiver:

```json
{
  "EasySsf": {
    "Transmitter": {
      "Issuer": "https://idp.example",
      "EventsSupported": [ "CaepSessionRevoked", "CaepCredentialChange" ],
      "Signing": { "Key": "/run/secrets/ssf-signing-key.pem" },
      "Receivers": {
        "acme": { "AccessToken": "...", "Audience": "https://acme.example" }
      }
    }
  }
}
```

```csharp
builder.Services.AddSsfTransmitter(builder.Configuration.GetSection("EasySsf:Transmitter"));

var app = builder.Build();
app.MapSsfTransmitter();
```

Then publish an event where it happens in your application:

```csharp
class Sessions(SsfTransmitter transmitter)
{
    public async Task RevokeAsync(string userId, CancellationToken cancellationToken)
    {
        await transmitter.PublishAsync(
            SsfCaepEvent.Of(SsfEventTypes.CaepSessionRevoked, null)!,
            SsfSubject.ForIssSub("https://idp.example", userId),
            cancellationToken: cancellationToken);
    }
}
```

The receiver `acme` can now read `https://idp.example/.well-known/ssf-configuration`, create its
stream with its token, and it gets the events, pushed or polled. Without a signing key in the
configuration the transmitter generates one at startup, which is fine for a first try and not for
more: the key is gone with the process.

Without the hosting package you build the same thing with `SsfTransmitterSettings`,
`SsfTransmitter` and `SsfTransmitterEndpoints`, see
[Using it](../src/EasySsf.Transmitter/README.md#using-it).

## The endpoints

The endpoints are below the issuer, and the metadata says where they are, so a receiver needs
only the issuer.

| Endpoint | |
|---|---|
| `/.well-known/ssf-configuration` | transmitter metadata, public |
| `/.well-known/sse-configuration` | the metadata of the legacy profile, public, if the transmitter speaks it |
| `/jwks` | JWK Set, public |
| `/streams` | stream configuration |
| `/status` | stream status |
| `/subjects/add`, `/subjects/remove` | subjects of a stream |
| `/verify` | verification request |
| `/poll/{stream_id}` | poll delivery |

A page of another origin may read the two public documents (CORS), so that a client in a browser
can find a transmitter and verify a SET. Everything else needs a token and permits no request of
another origin. In ASP.NET Core a CORS policy your application has for all its endpoints reaches
these as well: `MapSsfTransmitter().IsolateFromApplicationCors()` keeps it from them. See
[A page of another origin](../src/EasySsf.Transmitter/README.md#a-page-of-another-origin).

## Who the receivers are

A transmitter has to know who is calling before it hands out events. There are two ways:

- **A fixed token per receiver**, as in the example above. Simple, and enough for a few receivers
  you configure by hand.
- **OAuth 2.0 access tokens.** The receivers are clients of an authorization server and call with
  its tokens, as JWTs (RFC 9068) or checked by token introspection (RFC 7662). Tokens bound to a
  client certificate (RFC 8705) or a key (DPoP, RFC 9449) are accepted only from their holder.

A receiver has read access (`ssf.read`: read its stream and poll) or manage access (`ssf.manage`:
everything). See
[What a receiver may do](../src/EasySsf.Transmitter/README.md#what-a-receiver-may-do).

What the transmitter knows about a receiver beyond its credentials is its registration: which
events it may get, its audience, where it may be pushed to, and whether it speaks SSF 1.0 or the
drafts before it. A receiver of the drafts, Apple Business Manager for instance, gets the
metadata, the stream and the SETs in their shape, see
[Receivers of the drafts](../src/EasySsf.Transmitter/README.md#receivers-of-the-drafts). See
[What a receiver may have](../src/EasySsf.Transmitter/README.md#what-a-receiver-may-have).

## Publishing events

`PublishAsync(ssfEvent, subject)` is the one call your application makes. The transmitter finds
the streams the event is for, signs a SET for each, and hands it to the delivery.

- **Which streams get an event.** A stream gets an event if it asked for the event type and
  follows the subject. With `DefaultSubjects` `ALL` a stream follows every subject its receiver
  did not remove; with `NONE` only the ones its receiver added.
- **Publishing twice.** An `SsfPublication` with an `IdempotencyKey` gives the same event the same
  `jti` every time, so code that runs twice does not send two SETs.
- **Events that belong together.** An `SsfPublication` with a `Txn` lets several events share it,
  for instance a workload that is disabled and its credential that is revoked with it.
- **Your own event types.** Register an event family with its event types and build the event
  with `SsfGenericEvent.CreateBuilder(...)`. The
  [WISE example](../examples-transmitter/README.md#workload-identity-events) does that for a
  profile that is still a draft.
- **Per receiver.** A subject mapper and an event mapper can give each receiver identifiers and a
  payload of its own. A subject mapper that returns nothing for a receiver keeps a subject from
  it.

See [Which streams an event is for](../src/EasySsf.Transmitter/README.md#which-streams-an-event-is-for)
and [Subjects as a receiver knows them](../src/EasySsf.Transmitter/README.md#subjects-as-a-receiver-knows-them).

## How a SET is delivered

A signed SET is written into an outbox, and delivery works from there. That is what makes delivery
survive a failed push or a restart.

| Status | Means |
|---|---|
| `Pending` | waits to be pushed, or to be fetched with the next poll |
| `Held` | its stream is paused; it becomes pending when the stream is enabled again |
| `Delivered` | the receiver accepted the push, or acknowledged the SET in a poll request |
| `Dead` | given up: the receiver refused it, every attempt failed, or it waited too long |

For a pushed stream the transmitter looks through the outbox when a SET is published and every
five seconds, and sends one SET per request, in the order the SETs were queued unless a push
failed (see below). A push that fails is tried again after 1 s, 5 s, 30 s, 2 min, 10 min, 1 h, 6 h and 24 h, and the SET is given up
after the ninth attempt. A receiver that answers with `Retry-After` is left alone until then. A
receiver that refuses a SET with 400 does not get it again.

Three things are worth knowing before you rely on it:

- **Delivery is at least once.** A node that dies between a push and recording it pushes the SET
  again later. Receivers ignore a `jti` they have seen.
- **Order is not guaranteed after a failure.** A SET that failed waits for its backoff while later
  SETs of the stream go out.
- **A paused stream holds its SETs, a disabled stream drops them.** That is what SSF 1.0 asks
  for (section 8.1.2). The stream updated event that tells the receiver of the status goes out
  whatever the status is.

See [Delivery](../src/EasySsf.Transmitter/README.md#delivery) and
[Limits](../src/EasySsf.Transmitter/README.md#limits).

## Where the transmitter pushes

A receiver chooses the URL its SETs are pushed to, and the transmitter calls it. That makes the
transmitter something a receiver can aim at other hosts, so it is restricted:

- Only `https` URLs are accepted. Pushing without TLS has to be named explicitly, for development
  (`InsecurePushEndpointUrls`).
- A receiver's registration can list the URL patterns it may use (`PushEndpointPatterns`).
- A URL that names another place than it looks like fits no pattern: one with user information,
  a fragment, or a dot segment in its path.

See [Where the transmitter calls out](../src/EasySsf.Transmitter/README.md#where-the-transmitter-calls-out).

## Keeping state in a database

By default everything is in memory: streams and undelivered SETs are gone with the process. With
`EasySsf.Transmitter.Data` streams, their subjects, the receiver registrations and the outbox are
tables in your database, the same tables as those of easyssf for Java.

- **Restart and several nodes.** All nodes share the streams and deliver from one outbox. A node
  claims the oldest SET of a stream for a while, and no node is handed another SET of that stream
  meanwhile, so the SETs of a stream keep their order whichever node pushes them. A node whose
  claim ended does not overwrite what the next one made of a SET.
- **Events tied to your transaction.** If you publish inside a `TransactionScope`, the event is
  queued if and only if your change is stored, and it is pushed right after the commit:

  ```csharp
  using TransactionScope scope = new(TransactionScopeAsyncFlowOption.Enabled);
  await users.DisableAsync(userId, cancellationToken);
  await transmitter.PublishAsync(SsfRiscEvent.Of(SsfEventTypes.RiscAccountDisabled, null)!, SubjectOf(userId),
      cancellationToken: cancellationToken);
  scope.Complete();
  ```

- **Databases.** SQLite, PostgreSQL, MySQL, MariaDB, Oracle Database and SQL Server have a schema
  script. The first four are tested with the database tests of the project, the other two by hand.
  The schema has numbered versions, which the transmitter applies or you run with your migration
  tool.

See [On a database](../src/EasySsf.Transmitter/README.md#on-a-database), which also says what
waits for an open transaction on which database.

## Operating it

- **Streams.** Your application can list the streams of all receivers, change their status,
  delete them and send a verification event (`transmitter.StreamAdministration`). A receiver whose
  status you change is told with a stream updated event.
- **Receivers that went quiet.** With an inactivity timeout the transmitter pauses, disables or
  deletes a stream whose receiver stayed away too long.
- **The outbox.** Counts, the dead letters with their last error and the cause they were given
  up for, retry and delete (`transmitter.OutboxAdministration`). `MapSsfTransmitterOutbox()` maps
  endpoints for it, and an `ISsfOutboxListener` of the application is told what becomes of the
  entries. An `ISsfTransmitterAuthorizer` says who may operate the streams and the outbox, see
  [Who may operate the transmitter](../src/EasySsf.Transmitter/README.md#who-may-operate-the-transmitter).
  An application can keep entries of a kind of its own in the same outbox and deliver
  them with an `ISsfOutboxDeliveryHandler`, see
  [Entries of the application](../src/EasySsf.Transmitter/README.md#entries-of-the-application).
- **Metrics** with `System.Diagnostics.Metrics`: SETs made per stream, events a stream did not get
  and why, pushes and their duration, polls, dead letters, and a gauge of the outbox. A rising
  number of pending entries or any dead letter is what to put an alarm on.
- **Tracing.** An event is followed from its publication to its push with the activities of .NET
  (`ActivitySource` `EasySsf.Transmitter`). A receiver is told nothing of a trace unless its
  registration says so.
- **Health.** `AddHealthChecks().AddSsfTransmitter()` adds a check that says whether the outbox
  can be read.

See [Operating the streams](../src/EasySsf.Transmitter/README.md#operating-the-streams),
[Operating the outbox](../src/EasySsf.Transmitter/README.md#operating-the-outbox),
[Metrics and health](../src/EasySsf.Transmitter/README.md#metrics-and-health),
[Tracing](../src/EasySsf.Transmitter/README.md#tracing) and the
[settings of the transmitter](transmitter-settings.md).

## What it does not do

- The configuration describes one transmitter. Further ones, one per tenant, are made and
  registered by the application and answered for by `UseSsfTransmitters()`, see
  [Several transmitters, one per tenant](../src/EasySsf.Transmitter/README.md#several-transmitters-one-per-tenant).
- A receiver has one stream unless `MaxStreamsPerReceiver` says more.
- Poll requests are answered at once. The transmitter does not hold a request until there is
  something to fetch; a
  [poll service of your application](../src/EasySsf.Transmitter/README.md#a-poll-service-of-the-application)
  can.
- Whether a receiver may learn of a subject is not decided by the library. With `ALL` every
  stream gets the events of every subject unless a
  [filter of your application](../src/EasySsf.Transmitter/README.md#a-filter-of-the-application)
  or your subject mapper says otherwise.
- The event is not checked against its subject. Your application has to publish a subject that
  fits the event type.

[Limits](../src/EasySsf.Transmitter/README.md#limits) has the full list.

## Where to go next

- The [examples](../examples-transmitter): a plain transmitter, an application that is receiver
  and transmitter at once, and the WISE profile.
- The [conformance tests](../tests/EasySsf.Conformance.Transmitter/README.md): the transmitter
  plans of the OpenID conformance suite.
- The [receiver](receiver.md), for the other side.
