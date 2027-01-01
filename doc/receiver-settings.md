# Settings of the receiver

Every setting of `EasySsf.Receiver.Hosting`, below `EasySsf:Receiver`, with its default, grouped by
what it is for. The [README of the project](../README.md) explains the features behind them, and
[receiver.md](receiver.md) is the tour.

Most applications set only a few. A receiver that is pushed to needs the issuer of its transmitter,
the audience it expects and the header the transmitter authenticates with:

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

An empty default means the setting is not set unless you set it. Three things hold for all of
them:

- **Names.** A key is written in Pascal case with colons, `EasySsf:Receiver:Poll:Interval`, and
  as an environment variable with two underscores, `EasySsf__Receiver__Poll__Interval`.
- **Several transmitters.** The settings of a transmitter, from `TransmitterIssuer` to
  `SetValidation`, repeat under `Transmitters:<name>`.
- **Lists.** `EventsRequested`, `AcceptedAlgorithms`, `UnderstoodSubjectMembers` and `Scopes`
  start empty and mean their default while empty, because configuration binding adds to a list
  rather than replacing it.

## The transmitter

Who sends the events, and how they are delivered.

| Setting | Default | |
|---|---|---|
| `Enabled` | `true` | Switches the receiver off entirely when `false`. |
| `TransmitterIssuer` | | Issuer of the transmitter, must match `iss` of every SET. An `https` URL without query, fragment or user information; `http` only on loopback addresses or with `AllowInsecureHttp`. Required unless transmitters are configured by name. |
| `TransmitterMetadataUrl` | derived | By default `<host>/.well-known/ssf-configuration<issuer-path>` (SSF 1.0, section 7.2), falling back to `<issuer>/.well-known/ssf-configuration`. |
| `TransmitterJwksUrl` | from metadata | Skips metadata discovery for the keys when set. |
| `AllowInsecureHttp` | `false` | Accepts `http` for the transmitter issuer, the endpoints it publishes and the poll endpoint on any host, with a warning on startup. For development only. |
| `ExpectedAudience` | | Every SET must contain it in `aud`. Without it, the audience of the stream the receiver registers or looks up, and SETs that arrive before the stream is known are left for redelivery (503). Without either the receiver refuses to start, unless `SetValidation:AllowAnyAudience` is set. |
| `SubjectIssuers` | | Issuers the transmitter is responsible for besides its own: its events only take effect on the sessions and access tokens of users of these issuers, see [Issuers a transmitter is responsible for](../README.md#issuers-a-transmitter-is-responsible-for). To set when the transmitter is not the identity provider that issues the tokens. |
| `DeliveryMethod` | `Push` | `Push` or `Poll`. |
| `UnderstoodSubjectMembers` | `user, session, device, application, tenant, org_unit, group` | The members of a complex subject the application interprets; a SET with a member the transmitter declared critical that is not listed is rejected. |

## Push endpoint

For `DeliveryMethod` `Push`, the default. See [Receiving pushed SETs](../README.md#receiving-pushed-sets).

| Setting | Default | |
|---|---|---|
| `Push:EndpointPath` | `/ssf/push` | Where `MapSsfPush()` maps the endpoint; a pattern given to `MapSsfPush` wins. Read from `EasySsf:Receiver:Push` only. |
| `Push:Endpoints` | `Shared` | Which push endpoints `MapSsfPush()` maps: `Shared`, one for all transmitters at the endpoint path; `PerTransmitter`, one for each transmitter that delivers by push at the endpoint path followed by its name (`/ssf/push/default`, `/ssf/push/<name>`); or `Both`. See [An endpoint per transmitter](../README.md#an-endpoint-per-transmitter). Read from `EasySsf:Receiver:Push` only. |
| `Push:ExpectedAuthHeader` | | Exact `Authorization` header value the transmitter must send. With a stream managed by the receiver the header is sent to the transmitter on every start, unless the transmitter returns that very header in the stream configuration, so that a changed header reaches an existing stream: expect one `PATCH` of the stream per start. |
| `Push:DeliveryEndpointUrl` | | How the transmitter reaches the push endpoint, for a stream managed by the receiver. |

## Polling

For `DeliveryMethod` `Poll`. See [Polling and stream management](../README.md#polling-and-stream-management).

| Setting | Default | |
|---|---|---|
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

## The stream

Whether the application creates its stream, and what it asks for.

| Setting | Default | |
|---|---|---|
| `Stream:Management` | `Transmitter` | `Receiver` makes the application create or update its stream on startup. |
| `Stream:Id` | | Stream created at the transmitter, looked up on startup. |
| `Stream:EventsRequested` | `CaepSessionRevoked`, `CaepCredentialChange` | For a stream managed by the receiver: aliases, URIs, or the name of an event family for all its event types (`Caep`, or one of `EasySsf:EventFamilies`). |
| `Stream:Description` | | For a stream managed by the receiver. |
| `Stream:DeleteOnShutdown` | `false` | For a stream managed by the receiver. Single instance only: the stream is shared, see [Getting started](../README.md#getting-started). |

## Access token for the transmitter

For stream management and polling. See [Authenticating at the token endpoint](../README.md#authenticating-at-the-token-endpoint).

| Setting | Default | |
|---|---|---|
| `TransmitterAccessToken` | | Static access token for stream management and polling. |
| `OAuth2:TokenUri` | | Token endpoint for the client credentials grant. `https`, or `http` on a loopback address or with `AllowInsecureHttp`. |
| `OAuth2:ClientId` / `ClientSecret` | | The secret for the methods `Basic` and `Post` only; the client id is optional with `ClientAssertion`. |
| `OAuth2:Scopes` | | |
| `OAuth2:ClientAuthenticationMethod` | `Basic` | `Basic`, `Post`, `PrivateKeyJwt`, `ClientAssertion` or `TlsClientAuth`, see [Authenticating at the token endpoint](../README.md#authenticating-at-the-token-endpoint). |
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

## HTTP client

The calls to the transmitter.

| Setting | Default | |
|---|---|---|
| `Http:Timeout` | `00:00:05` | Timeout for calls to the transmitter; a long poll waits its hold time plus a margin regardless. |
| `Http:UserAgent` | | `User-Agent` header for calls to the transmitter. |
| `Http:MaxResponseSize` | `4194304` (4 MiB) | Largest response body accepted from the transmitter, in bytes (metadata, JWK Set, token, stream configuration, poll response); a larger one fails the call as if the transmitter were unavailable. |

## Validation of SETs

What a SET has to be like beyond its signature. See [Verifying a SET](../README.md#verifying-a-set).

| Setting | Default | |
|---|---|---|
| `SetValidation:AcceptedAlgorithms` | `RS256, RS384, RS512, PS256, PS384, PS512, ES384, ES512` | JWS algorithms accepted for SETs. Neither SSF 1.0 nor the CAEP Interoperability Profile prescribes one. `ES256`, on a 256-bit elliptic curve, has to be listed and is logged with a warning, as draft-jones-jose-update-alg-recommendations deprecates such algorithms, see [Accepting ES256](../README.md#accepting-es256). List `RS256` alone for the behaviour before 0.9.0. |
| `SetValidation:MinRsaKeySize` | `2048` | `0` disables the check. Set `3072` where the transmitter signs with such a key. |
| `SetValidation:RequireTypeHeader` | `true` | Requires `typ: secevent+jwt`. |
| `SetValidation:SubjectCompatibility` | `Strict` | Requires the top-level `sub_id` claim of SSF 1.0. `Legacy` accepts SETs of transmitters following earlier drafts, which put the subject into the event. |
| `SetValidation:ClockSkew` | `00:01:00` | Tolerance for `iat` in the future. |
| `SetValidation:MaxAge` | | How long ago a SET may have been issued (`iat`). Not set, a SET may have any age: RFC 8417 does not limit it and a transmitter delivers a SET again with the `iat` it had, so a limit has to be longer than the transmitter keeps trying. No clock skew is added. A SET that is too old is refused with `invalid_request`. |
| `SetValidation:EventMaxAge:<name>` | | The same for the events of a family (`Caep`, `Risc`, `Scim`, `Ssf` or a name of `EasySsf:EventFamilies`) or of one event type (`CaepSessionRevoked`), in any case. An event type comes before its family, that before `MaxAge`; of several events in a SET the shortest limit holds. A name that is neither fails the start. A configuration key cannot hold a URI: give the event type an alias with `EasySsf:EventAliases`, or its family a name with `EasySsf:EventFamilies`, or say it in code, where what URIs start with (a name ending in `/` or `:`, and beginning with a scheme, `https:` or `urn:` for instance) can be given a limit as well. |
| `SetValidation:AllowAnyAudience` | `false` | Accepts SETs with any `aud` when no audience is configured or known from a stream. For a transmitter that sends no `aud` only; with it the receiver also accepts SETs the transmitter issued for other receivers. |

## De-duplication

How a SET that was handled before is known.

| Setting | Default | |
|---|---|---|
| `Dedup:Enabled` | `true` | |
| `Dedup:Capacity` | `10000` | Size of the in-memory `jti` store. |
| `Dedup:Lease` | `00:01:00` | How long a SET counts as being handled by the instance that claimed it without renewing the claim, which it does every third of this time while its handlers run. |
| `Dedup:Retention` | `7.00:00:00` | How long the database store remembers a processed SET. |

## Database

With `EasySsf.Receiver.Data`. See [Sharing state between instances](../README.md#sharing-state-between-instances).

| Setting | Default | |
|---|---|---|
| `Data:Enabled` | `true` | Keep the state in the database once `AddDatabaseStores()` was called. |
| `Data:InitializeSchema` | `Embedded` | When to create the tables and apply the numbered migrations of their schema: `Embedded` (SQLite), `Always` or `Never`. With `Never` a version table that says the tables are behind this release fails the start. |
| `Data:TablePrefix` | `EASYSSF_` | Prefix of the table names. |
| `Data:Database` | the one the provider of the connections names | The database to take the one of the application for, where it is compatible with another and known under a name of its own, or under none: `PostgreSql`, `MySql`, `MariaDb`, `Oracle`, `SqlServer` or `Sqlite`, in any case. The tables and statements are the ones of that database. |
| `Data:CleanupInterval` | `00:15:00` | How often expired rows are purged; `00:00:00` turns it off. |
| `Data:AckRetention` | `7.00:00:00` | How long the database store keeps a poll acknowledgement no request managed to deliver. |
| `Data:AckDeleteBatchSize` | `100` | How many delivered acknowledgements one `DELETE` of the database store removes at once. |

## Access tokens and cookies

What `AddSsfTokenRevocation()` and `AddSsfSessionRevocation()` go by. See [Reacting to revocations](../README.md#reacting-to-revocations).

| Setting | Default | |
|---|---|---|
| `Revocation:Enabled` | `true` | Record revocations and reject tokens of revoked sessions and users. |
| `Revocation:SessionEventTypes` | `CaepSessionRevoked` | Events that revoke the session they name, or the user if they name none. An event that is about the user, such as `CaepCredentialChange` or `RiscAccountDisabled`, belongs into `UserEventTypes`: listed here it only revokes the tokens of one session when its subject names a session next to the user. |
| `Revocation:UserEventTypes` | | Events that revoke the user they name, session or not; `CaepCredentialChange` for cookie sessions. If the subject names only a session, that session is revoked. |
| `Revocation:Ttl` | `1.00:00:00` | How long a revocation is remembered; at least the longest access token or cookie lifetime, or a revoked token is accepted again once the revocation is forgotten. `AddSsfSessionRevocation()` refuses to start when the cookie's `ExpireTimeSpan` is longer. |

## Sessions and event actions

What an event does, and the server-side sessions of an application with an `ISsfSessionTerminator`.

| Setting | Default | |
|---|---|---|
| `EventActions:<event>` | `CaepSessionRevoked: TerminateSession`, `CaepCredentialChange: LogoutUser` | What an event does, by event type (alias, in any case, or an alias from `EventAliases` for a URI). To the server-side sessions of an application with an `ISsfSessionTerminator`: `TerminateSession` ends the session the event names, or all sessions of its user if it names none; `LogoutUser` ends all sessions of the user, and the session the event names by itself; `RequireAuthentication` makes the user log in again and keeps the session (`ISsfSessionTerminator.RequireAuthenticationAsync`, which ends the session unless the terminator implements it). In any application, a resource server as well: `Log` logs the event with its subject and does nothing else itself (`SsfLoggingEventAction`, of which a subclass registered as an `ISsfEventAction` says what is logged of a subject), `Ignore` does nothing, which also takes a default away, and any other name is that of an `ISsfEventAction` service of the application. Entries add to the defaults; a key that is no event type, or an action nobody has, fails the start. An action for sessions is not applied in an application that has none (no `ISsfSessionTerminator`, or `SessionTermination:Enabled` off), and a warning says so at the start; the two defaults are not warned of. Other handlers see the event whatever it is mapped to: the token revocation store acts on a session revoked event that is mapped to `Log`. The token revocation store has its own lists, `Revocation:SessionEventTypes` and `Revocation:UserEventTypes`. |
| `SessionTermination:Enabled` | `true` | End server-side sessions through the registered `ISsfSessionTerminator`. |
| `SessionTermination:SessionEventTypes` | | Deprecated, removed in 0.11.0: use `EventActions`. Events that terminate the session (or user sessions) of their subject; if set, it replaces the events mapped to `TerminateSession`, but does not take `LogoutUser` away from an event. |
| `SessionTermination:UserEventTypes` | | Deprecated, removed in 0.11.0: use `EventActions`. Events that terminate all sessions of their subject's user; if set, it replaces the events mapped to `LogoutUser`. |
| `SessionTermination:ScimAttributeClaims:<attribute>` | `externalId: sub`, `id: sub`, `userName: preferred_username` | Attributes of the `scim` subject of a SCIM Event and the claim of the logged-in user each is compared with. |

## Metrics

See [Metrics](../README.md#metrics).

| Setting | Default | |
|---|---|---|
| `Metrics:Enabled` | `true` | Record `easyssf.receiver.*` meters with `System.Diagnostics.Metrics`. |

## Event types

Aliases and families of event types are kept once for an application, for its receiver and for a
transmitter in it alike, so they are settings below `EasySsf`, next to `EasySsf:Receiver`. See
[Event types of your own](../README.md#event-types-of-your-own).

| Setting, below `EasySsf` | |
|---|---|
| `EventAliases:<alias>` | An alias for an event type URI, usable wherever an event type is named. It adds to the built-in aliases and cannot redefine one. |
| `EventFamilies:<name>` | A family of event types by the name it is referred to with: what the URIs of its event types start with, ending in `/` or `:`. A family that is named here can be named where `Caep` or `Risc` can: for the age of its SETs (`SetValidation:EventMaxAge`), and for all its event types where event types are listed. |
| `EventFamilies:<name>:Namespace` | The same, for a family that names its event types as well. |
| `EventFamilies:<name>:EventTypes` | The event types of the family, each by what follows the namespace in its URI, `workload-disabled` for instance. Each gets an alias, the name of the family and its own in Pascal case (`WiseWorkloadDisabled`), so no URI is written twice. |

| Setting, below `EasySsf:Receiver` | Default | |
|---|---|---|
| `EventAliases:<alias>` | | Deprecated, removed in 0.11.0: use `EasySsf:EventAliases`, which is for the receiver and the transmitter of an application alike, see [Event types of your own](../README.md#event-types-of-your-own). |
