# EasySsf.Transmitter

A minimal SSF transmitter. It is a **proof of concept and not published**: it is built and tested
with this repository, has no NuGet package, and may change or go without notice. Its purpose is to
use the types of `EasySsf.Core` from the producing side before 1.0 fixes them, and to be something
the receiver can be tested against without Keycloak. It follows the transmitter of
[easyssf for Java](https://github.com/easyssf/easyssf/tree/main/easyssf-transmitter), which is a
proof of concept on the same terms, in a first version: everything is in memory.

What it does:

- publishes the transmitter metadata (SSF 1.0, section 7), for an issuer with and without a path,
  and its JWK Set;
- lets a receiver create, read, update, replace and delete its stream, read and set its status, add
  and remove subjects, and ask for a verification event (section 8.1), with requests read strictly
  (`SsfStreamRequest.Parse`);
- knows receivers by a fixed bearer token or by a JWT access token (RFC 9068), with read or manage
  access (`ssf.read`, `ssf.manage`);
- signs one SET per event and stream (RFC 8417, `typ: secevent+jwt`) and delivers it through an
  outbox, **polled** (RFC 8936) or **pushed** (RFC 8935);
- takes events of any type the transmitter supports from the application:
  `PublishAsync(ISsfEvent, SsfSubject)`.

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

`SsfTransmitterEndpoints.HandleAsync` takes a request (method, URL, `Authorization`, body) and
returns status, headers and body; whatever serves HTTP hands it every request below the issuer and
the one for `/.well-known/ssf-configuration`, or asks `Handles(url)`. There is no ASP.NET Core
integration yet; `SsfTransmitterHttpMessageHandler` serves a transmitter to an `HttpClient` in the
same process, which is how the tests run the receiver of this repository against it
(`SsfTransmitterReceiverTests`).

| Endpoint, below the issuer | |
|---|---|
| `/.well-known/ssf-configuration` (before the path of the issuer, SSF 1.0, section 7.2) | transmitter metadata, public |
| `/jwks` | JWK Set, public |
| `/streams` | stream configuration: `POST`, `GET`, `PATCH`, `PUT`, `DELETE` |
| `/status` | stream status: `GET`, `POST` |
| `/subjects:add`, `/subjects:remove` | subjects of a stream |
| `/verify` | verification request |
| `/poll/{stream_id}` | poll delivery |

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
- bound in another way: refused, as it cannot be checked here.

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
  again after `SsfOutboxSettings.Backoff` (1 s, 5 s, 30 s, 2 min, 10 min, 1 h, 6 h, 24 h), a
  receiver that answers `Retry-After` is waited for, and after the last attempt the SET is given up
  and kept for `DeadLetterRetention`. A SET the receiver refuses with an error (400, RFC 8935,
  section 2.3) is not sent again.
- **Poll.** A poll request is read to its end before anything is acknowledged. What it
  acknowledges is delivered, what it reports an error for is not handed out again, and it is
  answered at once: a request is not held (no long polling).
- **Idempotency.** An event published under an `IdempotencyKey` is the same SET with the same
  `jti` for a stream however often it is published, and is not signed again. A `Txn` correlates the
  SETs of one occurrence.

### Stream status

A paused stream holds its events until it is enabled again; a disabled stream gets none and keeps
none (SSF 1.0, section 8.1.2). The events about the stream itself, the stream updated event the
application's `SetStreamStatusAsync` sends (section 8.1.5), go out whatever the status is.

A stream counts how often it was disabled, its **generation**, and a SET is queued with the
generation of the stream its publisher read. A SET of an earlier generation is of before the stream
was disabled and is dropped whenever it turns up, at push and at poll: a publisher that read its
stream before it was disabled cannot deliver into the stream that was enabled again. A poll that
drops such SETs reads again, five times at most, and builds its answer from the last read only.

### Publishing in a transaction of the application

Inside a `TransactionScope` the SETs are queued with the transaction: `InMemorySsfOutboxStore`
enlists in it, so that nobody sees a SET before the commit and a rollback takes it away. The look at
the streams and the push follow the commit; should they fail, the next look through the outbox
puts right what waits against the streams as they are.

### Where the transmitter calls out

- It pushes over `https` only (RFC 8935, section 5.1). `InsecurePushEndpointPatterns` names the
  `http` URLs it pushes to for development: a URL, a URL with `*` at its end, or `http://*`. This
  is asked when a stream is created or changed and again before every push, and is not concluded
  from the issuer or from a loopback address.
- The metadata and the keys of an authorization server are read over `https` only, unless
  `SsfJwtAccessTokenOptions.InsecureUrlPatterns` allows a URL. An issuer without a host, or with a
  query or a fragment, is refused before any URL is made of it (RFC 8414, section 2), and metadata
  of another issuer is not taken (section 3.3).

## Limits

Compared with the transmitter of easyssf for Java, this first version leaves out: a database store
for streams and the outbox (the interfaces `ISsfStreamStore` and `ISsfOutboxStore` are there),
several nodes, several transmitters behind one set of endpoints, the legacy SSE profile, long
polling, a
registration of receivers with what each may have, inactivity timeouts, rotation of the signing key
beyond `SsfSetSigner.Retiring`, metrics, tracing, and an integration with ASP.NET Core. It has not
been run against the transmitter plans of the OpenID conformance suite: the conformance harness of
this repository has the receiver plans only.
