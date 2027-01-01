# Settings of the transmitter

Every setting of `EasySsf.Transmitter.Hosting`, below `EasySsf:Transmitter`, with its default,
grouped by what it is for. The [README of `EasySsf.Transmitter`](../src/EasySsf.Transmitter/README.md)
explains the features behind them, and [transmitter.md](transmitter.md) is the tour. The
transmitter is not released yet, so these may still change.

A transmitter needs its issuer and at least one receiver. Without a signing key it generates one
at startup, which is for development only:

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

An empty default means the setting is not set unless you set it. A key is written in Pascal case
with colons, `EasySsf:Transmitter:Outbox:Interval`, and as an environment variable with two
underscores, `EasySsf__Transmitter__Outbox__Interval`. Options a transmitter cannot be made of
stop the start.

## The transmitter

What it is and what it offers; this is what its metadata is made of.

| Setting | Default | |
|---|---|---|
| `Enabled` | `true` | Off, no endpoint is mapped and nothing is delivered. |
| `Issuer` | | The issuer: `https`, with a host, without query, fragment or user information; `http` on a loopback address only. Its path is where the endpoints are. Required. |
| `EventsSupported` | CAEP, RISC, SCIM | The event types the transmitter can send: aliases, URIs, or the name of an event family for all its event types. |
| `DeliveryMethods` | `Push`, `Poll` | The delivery methods it offers. |
| `Profiles` | `Ssf10` | The versions of the protocol it speaks. With `SseCaep` next to `Ssf10` it publishes the metadata of the legacy profile as well, and the receivers with that `Profile` get streams and SETs in the shape of the drafts, see [Receivers of the drafts](../src/EasySsf.Transmitter/README.md#receivers-of-the-drafts). |
| `AuthorizationSchemes` | `urn:ietf:rfc:6750` | The `spec_urn`s of the `authorization_schemes` in the metadata (SSF 1.0, section 7.1.1): how a receiver gets authorized. `urn:ietf:rfc:6749` for a transmitter whose receivers are OAuth 2.0 clients, which the CAEP Interoperability Profile 1.0 asks for (section 2.3.7). It is what the metadata says and changes nothing about who is let in. |
| `DefaultSubjects` | `ALL` | Whether a new stream has all subjects or none (`NONE`). |
| `SubjectManagementEnabled` | `true` | Whether receivers add subjects to their streams and remove them. `false`: the transmitter has no Add Subject and no Remove Subject Endpoint (404) and its metadata names none, which SSF 1.0, section 7.1 allows. With `DefaultSubjects` `NONE` a stream then gets the events of the subjects the application registers for it itself only, which is warned of at the start. |

## Receivers

What the transmitter knows of each receiver: its fixed token or its client, and what it may have. See [What a receiver may have](../src/EasySsf.Transmitter/README.md#what-a-receiver-may-have).

| Setting | Default | |
|---|---|---|
| `Receivers:<name>:AccessToken` | | The fixed bearer token of a receiver. |
| `Receivers:<name>:Access` | `Manage` | What the receiver may do with its fixed token: `Manage` or `Read`. |
| `Receivers:<name>:ClientId` | | The client the receiver is at the authorization server of `OAuth2`. |
| `Receivers:<name>:Description` | | What the receiver is, for whoever operates the transmitter. |
| `Receivers:<name>:Audience` | the name | The `aud` of the streams and SETs of the receiver. |
| `Receivers:<name>:Events` | all | The event types the receiver may get, out of `EventsSupported`; the name of an event family for all of its. |
| `Receivers:<name>:DeliveryMethods` | all | The delivery methods the receiver may ask for, out of `DeliveryMethods`. |
| `Receivers:<name>:PushEndpointPatterns` | any | Where the SETs of the receiver may be pushed: a URL with a path, or such a URL without a query and with `*` at its end, under which the query of the endpoint is whatever the receiver chose. Scheme, host and port are always the ones of the pattern. |
| `Receivers:<name>:MinVerificationInterval` | | In place of `MinVerificationInterval` for this receiver; zero for no limit. |
| `Receivers:<name>:DefaultStreamStatus` | `Enabled` | The status of a stream of the receiver when it was created: `Enabled`, `Paused` or `Disabled`. |
| `Receivers:<name>:InactivityTimeout` | | In place of `InactivityTimeout` for this receiver; zero for a stream that does not expire. |
| `Receivers:<name>:VerifyStreamAfterCreation` | | In place of `VerifyStreamAfterCreation` for this receiver. |
| `Receivers:<name>:TracePropagation` | `false` | Whether the pushes to the receiver carry the trace context of the transmitter (`traceparent`), see [Tracing](../src/EasySsf.Transmitter/README.md#tracing). |
| `Receivers:<name>:Profile` | `Ssf10` | The version of the protocol the receiver speaks: `Ssf10`, or `SseCaep` for a receiver of the drafts, which the transmitter has to speak as well (`Profiles`). |
| `Receivers:<name>:VerificationRegardlessOfStatus` | `false` | Whether a stream of the receiver gets a verification event while it is paused or disabled as well, see [Stream status](../src/EasySsf.Transmitter/README.md#stream-status). |

## Access tokens of receivers

For receivers that are clients of an authorization server. See [What a receiver may do](../src/EasySsf.Transmitter/README.md#what-a-receiver-may-do).

| Setting | Default | |
|---|---|---|
| `OAuth2:Issuer` | | The authorization server whose access tokens receivers call with. |
| `OAuth2:Audience` | the issuer of the transmitter | What tokens for this transmitter are issued for (`aud`). |
| `OAuth2:JwkSetUri` | from the metadata | Where the keys of the authorization server are. |
| `OAuth2:IntrospectionEndpoint` | | With it, tokens are asked about (RFC 7662) and not verified here; needs `OAuth2:ClientId` and `OAuth2:ClientSecret`. |
| `OAuth2:IntrospectionCacheDuration` | `00:00:00` | How long an answer is kept; zero asks about every request. |
| `OAuth2:InsecureUrls` | | The `http` URLs of the authorization server that may be called, for development. |
| `OAuth2:UnknownClientsAreReceivers` | `false` | Whether a client no receiver names is a receiver under its client id. |
| `OAuth2:ClientCredentialsOnly` | `true` | Whether only tokens a client got for itself are accepted. |
| `OAuth2:Dpop` | `true` | Whether tokens bound to a key are accepted with their proof. The proofs that were used are remembered in memory unless an `ISsfDpopProofStore` is registered. |

## Streams and verification

What a receiver may ask of its stream, and what becomes of a stream nobody uses.

| Setting | Default | |
|---|---|---|
| `MaxStreamsPerReceiver` | `1` | A further stream is refused with 409. |
| `MaxPollEvents` | `100` | The most SETs a poll hands out. |
| `MinVerificationInterval` | `00:01:00` | Between two verification requests for a stream. |
| `VerifyStreamAfterCreation` | `false` | Whether a stream gets a verification event when it was created, without its receiver asking for one. |
| `VerifyStreamAfterCreationDelay` | `00:00:01.500` | How long that event waits before it is pushed: the receiver first has to read the answer that tells it the stream. |
| `InactivityTimeout` | | After how long without a poll or a call of the stream management API by its receiver a stream expires (`inactivity_timeout`), a second at least; streams do not expire unless set, see [Streams whose receiver went quiet](../src/EasySsf.Transmitter/README.md#streams-whose-receiver-went-quiet). |
| `InactivityAction` | `Pause` | What becomes of such a stream: `Pause`, `Disable` or `Delete`. |

## Where it pushes

See [Where the transmitter calls out](../src/EasySsf.Transmitter/README.md#where-the-transmitter-calls-out). The patterns a receiver may be pushed to are `Receivers:<name>:PushEndpointPatterns`.

| Setting | Default | |
|---|---|---|
| `InsecurePushEndpointUrls` | | The `http` URLs the transmitter pushes to, for development: a URL with a path, such a URL with `*` at its end, or `http://*` for any, see [Where the transmitter calls out](../src/EasySsf.Transmitter/README.md#where-the-transmitter-calls-out). |

## Signing

The key SETs are signed with.

| Setting | Default | |
|---|---|---|
| `Signing:Key` | | The private key in PEM format, RSA or elliptic curve: a file, or the text. Without one a key is made at startup and lost at shutdown, with a warning. A key on the curve P-256 signs with `ES256`, which a receiver of this library and of easyssf for Java rejects unless it is [told to accept it](../README.md#accepting-es256): prefer RSA, P-384 or P-521. |
| `Signing:KeyPassword` | | The password of an encrypted key. |
| `Signing:KeyId` | `ssf-1` | The `kid` of the key. |

## Endpoints

| Setting | Default | |
|---|---|---|
| `Endpoints:Cors:Enabled` | `true` | Whether the metadata and the JWK Set may be read from a page of another origin, see [A page of another origin](../src/EasySsf.Transmitter/README.md#a-page-of-another-origin). The endpoints a receiver authenticates for never permit it. |

## Outbox and delivery

See [Delivery](../src/EasySsf.Transmitter/README.md#delivery).

| Setting | Default | |
|---|---|---|
| `Outbox:Interval` | `00:00:05` | How often the outbox is looked through. |
| `Outbox:PushTimeout` | `00:00:10` | How long one push may take. |
| `Outbox:DeliveryConcurrency` | `1` | To how many streams SETs are pushed at the same time. The SETs of one stream go out one after another whatever this is. |
| `Outbox:TickBudget` | | How long one look through the outbox may push before it leaves the rest to the next; no limit unless set. |
| `Outbox:PendingMaxAge` | `3.00:00:00` | How long a SET may wait for its receiver, pushed or polled, before it is given up; zero for as long as it takes. |
| `Outbox:DeliveredRetention` | `01:00:00` | How long a delivered SET is kept. |
| `Outbox:DeadLetterRetention` | `7.00:00:00` | How long a SET that was given up is kept. |

## Metrics

See [Metrics and health](../src/EasySsf.Transmitter/README.md#metrics-and-health). Tracing has no setting of the transmitter: it is on for whoever listens to the `ActivitySource` `EasySsf.Transmitter`, and a receiver is told of a trace only with `Receivers:<name>:TracePropagation`.

| Setting | Default | |
|---|---|---|
| `Metrics:Enabled` | `true` | Record `easyssf.transmitter.*` with `System.Diagnostics.Metrics`. |

## Database

The stores of `EasySsf.Transmitter.Data` have no settings of their own: an application registers
them as services before `AddSsfTransmitter()`, and applies the schema with
`DbSsfTransmitterSchema.MigrateAsync` or its migration tool. See
[On a database](../src/EasySsf.Transmitter/README.md#on-a-database).

## Event types

An event type of the application is supported when `EventsSupported` names it, by its URI, by an
alias, or by the name of its family, which stands for all event types the family named. Aliases
and families of event types are kept once for an application, for a receiver in it as well, and
are read from `EasySsf:EventAliases` and `EasySsf:EventFamilies`, next to `EasySsf:Transmitter`.
See [the settings of the receiver](receiver-settings.md#event-types) and
[Event types of your own](../README.md#event-types-of-your-own).
