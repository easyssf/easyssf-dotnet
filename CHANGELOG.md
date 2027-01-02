# Changelog

The notable changes of every release. The section of a version is the text of its
[GitHub release](https://github.com/easyssf/easyssf-dotnet/releases). The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

The version line starts at 0.6.0, not at 0.1.0: the packages follow the release line of
[easyssf for Java](https://github.com/easyssf/easyssf), of which this library is a port. The port
was written against the Java library as it stood for its 0.6.0 release and carries that state in
full: the same protocol behaviour, the same options and defaults, the same database tables, and
the lessons the port taught the Java library in return went into both at once (the audience a
receiver has to know, the revocation TTL of a day, the renewal of a dedup claim while handlers
run). The same version therefore means the same feature level on both sides, and a reader can hold
the two changelogs side by side. Versions 0.1.0 to 0.5.0 never existed in .NET. Below 1.0 a
minor version may break the API, as in the Java library; between two minor versions, `-alpha.N`
prereleases follow the Java development line (`0.7.0-alpha.N` alongside `0.7.0-SNAPSHOT`).

## [Unreleased]

### Security

- `SsfStreamConfiguration.Satisfies` compares the `authorization_header` of a push delivery in
  constant time, as the push endpoint does with the header of a request. The receiver asks it
  whether the stream a transmitter returned is the one it wants, with the header it expects.
  Found in the JavaScript port of the library.
- **MySQL and MariaDB can treat distinct event IDs as duplicates.** Their default collations match
  `order-A` and `order-a`, so the receiver acknowledged the second SET without running its
  handlers, and a revocation could apply to another session. The database stores now check how
  their table compares identifiers, and that it keeps all of Unicode, when the host starts, and
  refuse a table that does not, on any database. The stores are now tested on MySQL and MariaDB
  as well. Microsoft SQL Server ignores trailing spaces in every collation; the stores have
  tables for it now and keep identifiers there in a way that makes them count, see Added. As in
  easyssf for Java 0.10.0.

- **A revoked access token or session could be accepted when the application had its own
  authentication events.** `UseSsfTokenRevocation()` did not ask about a token once a handler of
  the application had said `context.Success()`, and neither it nor `UseSsfSessionRevocation()`
  was asked at all when the events of the scheme were a class of the application (`EventsType`),
  which the handler takes from the services in place of `options.Events`. A token is now asked
  about unless a handler refused it, `AddSsfTokenRevocation()` and `AddSsfSessionRevocation()` put
  the check around such a class, and the two options extensions throw for one, as they cannot.
  The `AddSsf...` extensions have to come after what sets `EventsType`, which they do when the
  scheme is configured with `AddJwtBearer(...)` or `AddCookie(...)`.

### Breaking changes

- **A push endpoint with user information is refused.** A push is authorized with the
  `authorization_header` of the stream (SSF 1.0, section 6.1.1), not with a password in the URL,
  which RFC 9110, section 4.2.4 deprecates and which ends up wherever the URL of a stream does.
  `SsfStreamDelivery.Push`, `WithEndpointUrl`, `SsfStreamRequest.Builder.Delivery` and
  `SsfStreamDelivery.Parse`, which a transmitter reads the request of a receiver with, refuse
  one. `SsfStreamRequest.From`, which reads leniently, takes such an endpoint for one that is not
  named, so that a stream a transmitter kept from before does not keep it from reading the
  others.
- **A name that is no event type is refused where event types are listed.**
  `SsfEventTypes.ResolveAll` took a name that is no alias, no family and no URI for an event type,
  as `Resolve` does, so a misspelled alias in `Stream:EventsRequested`, `EventsSupported` or the
  `Events` of a registration was requested of a transmitter, or published in the metadata of one,
  as an event type that is no URI (RFC 8417, section 2.2). It fails with the name now, and an
  alias is found in any case. `SsfEventTypes.RegisterAlias` takes an absolute URI only, not any
  text with a colon.
- **The access of the database stores to a database is in `EasySsf.Core`.** `ISsfDbOperations`,
  `SsfDbException`, `SsfDbDuplicateKeyException` and `DataSourceSsfDbOperations` moved from the
  package `EasySsf.Receiver.Data` and its namespace to `EasySsf.Core`, namespace
  `EasySsf.Core.Data`, where the stores of a transmitter use them without depending on the
  receiver, as in easyssf for Java. Code that implements `ISsfDbOperations` or creates a
  `DataSourceSsfDbOperations` adds `using EasySsf.Core.Data;`; nothing else about them changed.
  `DbSsfMigrator`, `DbSsfVersionedMigration`, `DbSsfScripts` and `DbSsfKeys`, which are new in
  this release, are there as well. `EasySsf.Core` still references no package: `System.Data.Common`
  is part of .NET.

- **What a receiver asks of a stream is a type of its own, `SsfStreamRequest`.** Until now
  `SsfStreamConfiguration` was both the request of a receiver and the answer of a transmitter. For
  code that manages streams:
  - `SsfStreamConfiguration.Push(...)` and `Poll(...)` are now `SsfStreamRequest.Push(...)` and
    `Poll(...)`, with the same arguments. `SsfStreamRegistrar.ForManagedStream`,
    `SsfStreamClient.CreateStreamAsync` and `ReplaceStreamAsync` take an `SsfStreamRequest`.
  - `SsfStreamClient.UpdateStreamAsync(streamId, JsonObject)` takes an `SsfStreamRequest` as well:
    `SsfStreamRequest.CreateBuilder().Description("...").Build()` in place of
    `new JsonObject { ["description"] = "..." }`.
  - `SsfStreamConfiguration.DeliveryEndpointUrl` is `null` for an `endpoint_url` that is not a URI,
    where it threw before, and `ToString()` of a stream configuration no longer prints its claims,
    which held the `Authorization` header of a push delivery.

  Code written for 0.9.0 keeps compiling for one release, with a warning: the methods above that
  take an `SsfStreamConfiguration` or a `JsonObject` are there, marked `[Obsolete]`, and send what
  they sent; the registrar sends the `delivery` member of such a configuration as it is given when
  it updates a stream.

  A member a transmitter defines for itself is said with
  `SsfStreamRequest.CreateBuilder().Property(name, value)` or `request.WithProperty(name, value)`,
  and an option of the delivery with `SsfStreamDelivery.WithProperty(name, value)`. They are sent as
  they are with a create, an update and a replace; what a peer sent is read without them.
  `SsfStreamConfiguration.Satisfies` compares them, as JSON, so the registrar updates a stream whose
  transmitter has another value, or returns none, for one that is asked for; `10` and `10.0` are one
  number. A property whose value is `null` is one that is not there, of a stream and of a delivery
  alike: SSF gives JSON `null` no meaning, and `Property(name, null)` takes a member out.

- **Existing MySQL and MariaDB installations** need a migration that rebuilds the tables of the
  receiver so that identifiers are compared exactly. With `Data:InitializeSchema=Always` the
  receiver applies it on startup as migration 2 of its schema (`V2__exact_identifiers`), which takes
  as long as the tables are large and fails on rows that are the same once compared exactly.
  Otherwise, and to choose the moment, run `schema-mysql.sql` or `schema-mariadb.sql`
  (`DbSsfSchema.MySqlSchemaSql`, `MariaDbSchemaSql`, `ExactIdentifierStatements` for another table
  prefix) before startup; a store that refuses a table names the statements for it.
- `PrepareTableAsync` of the three database stores inserts and removes a probe row to check the
  table, and throws for a table that does not compare identifiers exactly.
- **Revocations from 0.9.0 and earlier** may no longer match if the issuer or id was stored
  literally and holds U+0000 or is longer than 255 characters (SQLite does not enforce the length
  of a column). Reapply affected revocations before accepting traffic.

- **The schema of the database stores has versions.** Where the receiver may change the tables
  (`Data:InitializeSchema` `Embedded` on SQLite, or `Always`) it creates a table
  `EASYSSF_SCHEMA_VERSION` (with your table prefix), creates all three tables of the stores, also
  the one of a store the application does not use, and applies numbered migrations:
  `V1__baseline.sql` is the schema of 0.9.0. Tables of an earlier release are brought to the
  baseline first. With `Never` nothing changes, unless the version table says the tables are
  behind: then the host does not start. An installation with its own migration tool runs the
  numbered scripts from `V2` on; `V1` creates what it has. The version table is the one of easyssf
  for Java, component `receiver`, so an application of either can share it.

### Added

- Experimental transmitter: **the poll service is a part an application replaces**, as in easyssf
  for Java. An `ISsfPollService` answers the poll requests of receivers; one of the application is
  made from the one of the transmitter (`SsfTransmitterParts.PollService`, or a
  `Func<ISsfPollService, ISsfPollService>` service) and calls it for what it does not do itself,
  to hold a request until there is something to fetch (long polling, RFC 8936, section 2.2) for
  instance. `SsfTransmitter.DefaultPollService` is the one of the transmitter, which answers at
  once.
- Experimental transmitter: **where the endpoints are is a part an application replaces**, as in
  easyssf for Java. An `ISsfTransmitterMetadataProvider` (`SsfTransmitterParts.MetadataProvider`,
  or a service of that type) makes the metadata a transmitter publishes and names the poll
  endpoint of a stream, for an application that serves the endpoints itself at paths of its own;
  `DefaultSsfTransmitterMetadataProvider` and `SsfTransmitterEndpointPaths` are the paths
  `SsfTransmitterEndpoints` serves. Metadata of another issuer than the one of the settings is
  refused.
- Experimental transmitter: **an authorizer for the pushes**, as in easyssf for Java. An
  `ISsfPushAuthorizer` sends the request of a push in the way its receiver takes it for
  authorized, with a token the transmitter gets for itself or a proof with a nonce for instance,
  where the default sends the `Authorization` header the receiver named for its stream
  (`HttpSsfSetPusher`, or a service of that type with the hosting package). The transmitter tells
  a pusher which stream a push is for (`SsfPushContext`, `ISsfSetPusher.PushAsync(context, ...)`).
- Experimental transmitter: **a filter for the events of a stream**, as in easyssf for Java. An
  `ISsfStreamEventFilter` (`SsfTransmitterParts.EventFilter`, or a service of that type) decides
  whether an event about a subject is one for a stream at all, on top of what its receiver
  registered: which receiver may learn of which subject is the application's to say. A stream it
  refuses is counted under the reason `filter`, and a filter that fails fails the publication
  before any stream got the event.
- Experimental transmitter: **several transmitters in a host and in an ASP.NET Core
  application**. `AddSsfTransmitter()` registers an `SsfTransmitters` with the transmitter of the
  configuration, in which the application registers further ones while it runs, or uses the
  `ISsfTransmitterResolver` of the application; `UseSsfTransmitters()` answers the requests below
  the issuer of any transmitter that is known and hands every other request on. The receivers of
  the configuration are the receivers of its transmitter only. A transmitter is found in the
  registry whichever way its settings write the host and the port of its issuer.
- Experimental transmitter: **an authorizer for whoever operates the transmitter**, as in easyssf
  for Java. `StreamAdministration` and `OutboxAdministration` ask an `ISsfTransmitterAuthorizer`
  before they do or return anything (`SsfTransmitterParts.Authorizer`, or a service of that type
  with the hosting package), with the operation (`SsfTransmitterOperation`, `stream:delete`) and
  what it is done to (`SsfAuthorizationContext`). Everything is allowed by default, a receiver and
  the transmitter itself are not asked, and `SsfTransmitterAuthorizers.AsSystemAsync` runs code of
  the application that has no caller. The operator endpoints answer a refusal with 403.
- Experimental transmitter: **handlers for entries of the application in the outbox**, and a
  drainer for each kind, as in easyssf for Java. An `ISsfOutboxDeliveryHandler` delivers the
  entries of a kind of the application (`SsfOutboxEntry.Of`) and says with an `SsfOutboxResult`
  what becomes of each: delivered, tried again, put off, given up, orphaned, or released. An
  `SsfOutboxDrainer` looks through the outbox for one kind; the transmitter has one for the SETs
  it pushes, one for those that wait for a poll, and one for every handler
  (`SsfTransmitterParts.OutboxHandlers`, or services of the hosting package, with settings of
  their own as an `SsfOutboxHandlerRegistration`).
- Experimental transmitter: a **listener of the outbox**, as in easyssf for Java. An
  `ISsfOutboxListener` is told of a SET that was delivered, of one that is tried again and of one
  that was given up, after the transition was stored, and of what a look through the outbox did
  (`SsfOutboxTickSummary`); the hosting package hands the transmitter every listener that is
  registered. Why an entry was given up is kept with it (`SsfOutboxEntry.DeadLetterCause`, the
  column `DEAD_LETTER_CAUSE` the tables have had, under the names of the Java library).
- Experimental transmitter: **several transmitters behind one set of endpoints**, one per tenant,
  as in easyssf for Java. `SsfTransmitterEndpoints` takes an `ISsfTransmitterResolver` and sends a
  request to the transmitter whose issuer its URL is below; `SsfTransmitters` finds and registers
  transmitters while the application runs, in memory (`InMemorySsfTransmitterRegistry`) or with
  the application's own resolver and `ISsfTransmitterRegistrar`. An authenticator is told which
  transmitter is called (`SsfAuthenticationRequest.Issuer`), and
  `SsfReceiverAuthenticators.ForIssuer` makes one the authenticator of one tenant.
  `SsfTransmitterEndpoints.MayHandle` and `MetadataPath` tell the paths of the endpoints. The
  hosting and the ASP.NET Core package still set up one transmitter.
- The conformance harness runs the **transmitter plans** of the OpenID conformance suite, in which
  the suite plays the receiver: `openid-ssf-transmitter-test-plan` and
  `openid-ssf-transmitter-caep-test-plan`, each polled and pushed (`TransmitterConformancePlan`,
  `TransmitterConformancePlanRunner`). `tests/EasySsf.Conformance.Transmitter` is the experimental
  transmitter under test, started anew for every module, and four test classes run the plans
  with `EASYSSF_CONFORMANCE_TESTS`; `conformance.yml` runs them next to the receiver plans.
- Experimental transmitter: `SsfTransmitterSettings.AuthorizationSchemes`
  (`EasySsf:Transmitter:AuthorizationSchemes`) says what the metadata names as the way a receiver
  gets authorized, a bearer token by default and `urn:ietf:rfc:6749` for the CAEP
  Interoperability Profile; and an `ISsfVerificationListener` is told when a receiver asked for a
  verification event, after the event was queued.
- Experimental transmitter: the legacy profile of the drafts that were published as the Shared
  Signals and Events Framework (`SsfProfile.SseCaep`), for receivers that never moved on, Apple
  Business Manager and Apple School Manager for instance. A transmitter that speaks it
  (`SsfTransmitterSettings.Profiles`, `EasySsf:Transmitter:Profiles`) publishes the metadata of
  the drafts at `/.well-known/sse-configuration`, and a receiver that is registered with it
  (`SsfReceiverRegistration.Profile`, `Receivers:<name>:Profile`) names the delivery methods as
  the drafts did and gets SETs without `sub_id` and `txn`, with the subject in the event.
  **Changed with it:** a delivery method named as the drafts did is refused with 400 from every
  other receiver, where it was taken before, and a poll of a stream that is pushed is answered
  with 404, as the Java library answers it, where it was answered with no SETs.
- `SsfDeliveryProtocol.KnownErrorCode` tells an error code of RFC 8935, RFC 6749, RFC 6750 or of
  easyssf from whatever else the other side put where a code belongs, for a message that is
  stored or shown. `SsfDeliveryProtocol.ErrorInvalidState` is the code the receiver refuses a
  verification event with whose `state` is not the one it asked with, and
  `PollRequestMembers`, `PollResponseMembers` and `ErrorMembers` group the members of the
  delivery protocol by the message they belong to.
- `AddSsfTokenRevocation()` warns at the start of the application about a JwtBearer scheme it was
  not called for: it is for one scheme, and a second one without the check accepts the access
  tokens of a revoked session or user until they expire. It goes by whether
  `UseSsfTokenRevocation()` was called for the options of the scheme, so it does not see a check
  an application made another way, nor events that were replaced after the call. Nothing is
  warned about when `Revocation:Enabled` is `false`.
- `DbSsfSchema.ComparesIdentifiersExactlyAsync` and `RequireExactIdentifiersAsync` check a store's
  table, `ExactIdentifierStatements` supplies the MySQL and MariaDB statements for a table prefix.
  `DbSsfKeys` in `EasySsf.Core` makes the key of a row from what it is looked up by, as a SHA-256 in hex that
  compares the same under every collation, as `SsfJdbcKeys` of the Java library.
- `DbSsfMigrator`, `DbSsfVersionedMigration` and `DbSsfScripts` in `EasySsf.Core` (`EasySsf.Core.Data`) apply
  numbered schema migrations through `ISsfDbOperations` and note them in the version table: each
  once, in order, with one of several nodes that start together doing the work. On `DbSsfSchema`:
  `MigrateAsync`, `MismatchAsync`, `VersionedMigrations`, `VersionedMigrationScripts`,
  `MigrationScript` and `SchemaVersionTable`. `ISsfDbOperations.DatabaseProductNameAsync()` is a
  new default interface method that returns `null`; `DataSourceSsfDbOperations` implements it and
  has `DatabaseProductName` to set it for an unknown provider.

- `SsfDeliveryProtocol` in `EasySsf.Core` holds the names of the delivery methods as constants: the
  media type and the `typ` of a SET, the members of a poll request and response (RFC 8936), the
  members of an error and the error codes (RFC 8935, section 2.4), named `ErrorInvalidRequest`
  and so on. `SsfSetVerificationException`
  has `AuthenticationFailed` and `AccessDenied` besides the four codes it had; the constants that
  existed stay and have the same values.
- `SsfEventFamily`, a family of event types known by the namespace their URIs begin with: `Ssf`,
  `Caep`, `Risc` and `Scim` for the specifications that are final, with `Name`, `Namespace`, `Of`
  and `Named`, and on `SsfEventTypes` `FamilyOf(aliasOrUri)`, `EventTypes(family)` and
  `EventTypes()`, the event types a stream can deliver, in the order of their specifications.
  `SsfEventFamily.Register(name, namespace)` registers any other: of an application, or of a
  profile that is still a draft and whose namespace may change, the Workload Identity Shared
  Events profile (OpenID WISE) for instance, which is why that one is no constant. A registered
  family is found and named like the others, in the age a SET may have for instance. A name is a
  family or an alias of an event type, in any case, and never both, and of two namespaces of
  which one begins with the other the longer one is the family of an event type.
  A family names its event types with `RegisterEventTypes("workload-disabled", ...)`, each by what
  follows the namespace in its URI. Each gets the alias the event types of the specifications
  have, the name of the family and its own in Pascal case (`WiseWorkloadDisabled`, see `AliasOf`),
  so no URI is written twice. A name that makes no absolute URI with the namespace is refused,
  and a family of a specification answers with the alias its event type has
  (`SsfStreamVerification`). And the name of a family stands for all its event types where
  several are listed: the event types a stream asks for
  (`SsfStreamRequest.CreateBuilder().EventsRequested("wise")`,
  `EasySsf:Receiver:Stream:EventsRequested`) and, on the transmitter, the ones it supports and a
  receiver may get. `SsfEventTypes.ResolveAll` does that; `caep` is every CAEP event type the
  library has a constant for. What a peer sends is not read that way. In a configuration:
  `EasySsf:EventFamilies:<name>:Namespace` and `:EventTypes`, or the namespace alone as
  `EasySsf:EventFamilies:<name>`.
- `SsfGenericEvent.CreateBuilder(eventType)` builds an event of a type the library has no model
  of, member by member, with a method for each of the members CAEP 1.0, section 2 has for all its
  events and other profiles take over: `EventTimestamp(DateTimeOffset)`, which is written in
  seconds, `InitiatingEntity`, and `ReasonAdmin` and `ReasonUser` by language. Until now such an
  event was a JSON object an application filled.
- `SsfSettings` in `EasySsf.Core` holds what an application settles once for its receiver and its
  transmitter, the families and the aliases of its event types, and `Apply()` registers them; an
  `SsfSettingsException` names the setting and the entry that was refused. The hosting packages
  of both sides read them from `EasySsf:EventFamilies` and `EasySsf:EventAliases` and apply them
  before anything else is looked at. `EasySsf:Receiver:EventAliases` is deprecated in favour of
  `EasySsf:EventAliases`, still works, and is removed in 0.11.0.
- `SsfEventTypes.ResolveName` finds the event type a configuration names: a URI, an alias, or an
  alias in another case if exactly one alias is written that way, as an environment variable has
  it, and `null` for a name that is no event type.
- `ISsfSetPolicy` is what a receiver demands of a SET beyond what makes it a valid SET of its
  transmitter, by event type, event family or transmitter. `JwtSsfSetVerifier.AddPolicy` adds one:
  it is asked about every SET that is verified, after the ones added before, and a SET it refuses
  with an `SsfSetVerificationException` is answered like one that is not valid (RFC 8935, section
  2.4). `Policies` and `RemovePolicy` say and change which they are, `SsfSetPolicies.WithPolicies`
  puts policies around a verifier of another kind, and `SsfSetPolicies.Of` makes a policy of a
  function. A policy is asynchronous (`CheckAsync`), unlike in easyssf for Java.
- `SsfSetMaxAgePolicy` is the policy for the age of a SET (`iat`): for all events, by family, by
  what the URIs of the event types of an application start with, the longest first, and by event
  type; of several events in a SET the shortest limit holds, and no clock skew is added. Its
  builder reads the names a configuration has with `MaxAgeOf(name, maxAge)` and refuses a name
  that is no event type, family or start of URIs, so that a limit is never one for nothing; what
  URIs start with begins with a scheme, so `foo/` is refused as well, also by `MaxAgeOfNamespace`. Two
  policies with the same limits are equal. Nothing is refused by default: RFC 8417 does not limit
  the age of a SET, and a transmitter delivers one again with the `iat` it had.
- `EasySsf:Receiver:SetValidation:MaxAge` and `SetValidation:EventMaxAge:<event or family>`, also
  per transmitter, make that policy. The hosting package gives it and the `ISsfSetPolicy` services
  of the application to the verifier each transmitter has in the end, also one an
  `ISsfTransmitterCustomizer` puts in, with `SsfSetPolicies.Apply`: a `JwtSsfSetVerifier` is given
  each policy it does not have yet, any other verifier is wrapped, and no verifier loses a policy.
  A key of `EventMaxAge` that is no event type or family fails the start. Unlike a Spring
  property, a configuration key cannot hold a URI: an event type without an alias gets one with
  `EventAliases`, and a namespace is given a limit in code.
- `ISsfEvent` in `EasySsf.Core` is what the events of all families have in common: type and
  payload, with `Alias()` and `Initiator()`, the `initiating_entity` of an event as
  `SsfInitiatingEntity`; `SsfCaepEvent.InitiatingEntity` still returns the text, also one CAEP
  does not define. `SsfCaepEvent`, `SsfRiscEvent` and `SsfScimEvent` implement it, and there are
  two new ones: `SsfStreamEvent` (`EasySsf.Core.Stream`) for the verification and the stream
  updated event, and `SsfGenericEvent` for event types easyssf has no model of.
- `SsfEventContext.Events` gives the events of a SET as the types of their families, and
  `EventsOf<SsfCaepEvent>()` those of one; `SsfEventHandler.ForEvents<T>(handler)` makes a handler
  that is called for each event of a type, `SsfReceiverBuilder.AddHandlerForEvents<T>` registers
  one. The handlers of the receiver for CAEP, RISC and SCIM events read their events as before.
- `EasySsf:Receiver:EventActions` maps an event type to what it does. To the server-side sessions
  of an application with an `ISsfSessionTerminator`: `TerminateSession`, `LogoutUser` or
  `RequireAuthentication`. In any application, one that logs nobody in as well: `Log`
  (`SsfLoggingEventAction` in `EasySsf.Receiver`), `Ignore`, or the name of an action of the
  application, an `ISsfEventAction` service. An action for sessions is not applied where there
  are none; the hosting package warns of such an entry at the start, unless it is one of the two
  defaults. Other handlers see the event whatever it is mapped to.
  `SsfEventActionHandler.ResolveActionNames` reads such a map of a configuration for any
  integration: the event types by URI, the names of the actions in lower case with hyphens, an
  entry in another case before one that writes the alias as it is, and an
  `SsfUnknownEventTypeException` that names the entry for a key that is no event type. A key is read with
  `SsfEventTypes.ResolveName`, so `EASYSSF__RECEIVER__EVENTACTIONS__CAEPSESSIONREVOKED=Ignore`
  takes the default away, and a key that is no event type fails the start, as does an action
  nobody has. `RequireAuthentication` takes the login out of a session and keeps the session
  (`ISsfSessionTerminator.RequireAuthenticationAsync`, which ends the session for a terminator
  that does not implement it). It replaces the two lists `SessionTermination:SessionEventTypes`
  and `SessionTermination:UserEventTypes`, which are deprecated, still work, and are removed in
  0.11.0: a list that is set replaces the events mapped to its action, and an event type of
  `SessionEventTypes` that logs the user out keeps doing that. In `EasySsf.Receiver`,
  `ISsfEventAction` and `SsfEventActionHandler` apply an action to the events of the types it is
  mapped to, and `SsfSessionTerminationEventHandler` takes `SsfSessionTerminationEventTypes`, with
  the event types that ask for a new login and those that are only logged. Not as in easyssf for
  Java: the lists are not marked `[Obsolete]`, an empty list cannot be told from one that is not
  set, and the token revocation store keeps its own lists (`Revocation:*EventTypes`).
- `SsfStreamRequest`, `SsfStreamDelivery` and a builder for `SsfStreamConfiguration` in
  `EasySsf.Core`, for both sides of the stream management API (SSF 1.0, section 8.1.1): a receiver
  builds a request, a transmitter reads one strictly with `SsfStreamRequest.Parse`, which throws an
  `SsfStreamRequestException` that names the member it refuses, and completes it to a configuration
  with `SsfStreamConfiguration.CreateBuilder`. `SsfStreamConfiguration` gained `StreamDelivery`,
  `Request`, `MinVerificationInterval`, `InactivityTimeout`, `Satisfies(request)` and
  `MismatchOfTransmitterSupplied`; `Delivery` stays the JSON of the member. The `Authorization`
  header of a push delivery is left out of every `ToString()`.
- `SsfDeliveryMethods.PushLegacyUri`, `PollLegacyUri` and `LegacyUri()`: the names the drafts before
  SSF 1.0 had for push and poll, which Apple Business Manager still uses. `FromUri` knows them,
  and `SsfStreamDelivery.IsPush`, `IsPoll` and `DeliveryMethod` recognise them: a stream
  configuration with a legacy name was neither push nor poll before.
- `SsfStreamState`, the three values of a stream status in SSF 1.0, section 8.1.2, and on
  `SsfStreamStatus` `State`, `IsEnabled`, `IsPaused`, `IsDisabled`, `From(JsonElement)` and
  `ToJsonObject()`. `Status` stays text, so that a status that is none of the three can still be
  read; `State` is `null` for it.
- **A minimal transmitter, not published.** The project
  [`EasySsf.Transmitter`](src/EasySsf.Transmitter) is a proof of concept, as the transmitter of
  easyssf for Java is: transmitter metadata, stream management, verification, receivers known by a
  fixed token or a JWT access token (RFC 9068) with read or manage access, and poll and push
  delivery of signed SETs through an outbox, everything in memory. A stream that is disabled and
  enabled again does not deliver what was queued for it before (its generation), a SET published
  in a `TransactionScope` is queued with it and pushed after the commit, and the transmitter pushes
  and reads authorization server metadata over `https` only unless a URL is allowed for
  development. It exists to use the types of `EasySsf.Core` from the producing side before 1.0 and
  to test the receiver against something real (`SsfTransmitterReceiverTests`). It is built and
  tested with the solution and has no package; nothing published changes. Not run against the
  transmitter plans of the OpenID conformance suite.
  An `ISsfSubjectMapper` says what a subject of the application is for a receiver, which is where
  pairwise subject identifiers go, and an `ISsfEventMapper` does the same for subjects inside the
  payload of an event; both are told the client the receiver is.
  A receiver can also be known by asking its authorization server about its token (RFC 7662), and
  access tokens bound to a client certificate (RFC 8705) or to a key (DPoP, RFC 9449) are accepted
  from their holder only.
  [`EasySsf.Transmitter.Hosting`](src/EasySsf.Transmitter.Hosting), not published either, makes
  any .NET host a transmitter from the configuration section `EasySsf:Transmitter` with
  `AddSsfTransmitter()`, a worker without a web stack as well, and
  [`EasySsf.Transmitter.AspNetCore`](src/EasySsf.Transmitter.AspNetCore) serves its endpoints in an
  ASP.NET Core application with `MapSsfTransmitter()`: the split the receiver has.
  [`EasySsf.Transmitter.Data`](src/EasySsf.Transmitter.Data), not published either, keeps the
  outbox, the streams and their subjects in a database, on the tables of the Java library's
  `easyssf-transmitter-jdbc`, so that a transmitter survives a restart, runs on several nodes, and
  queues an event in the transaction of what caused it; tested on SQLite, PostgreSQL, MySQL and
  MariaDB. The streams of a transmitter are changed by one node at a time, under an
  `ISsfTransmitterLock`, a row with a lease in the database (`DbSsfTransmitterLock`). Every
  statement of these stores is a member of `SsfTransmitterDbStatements` that an installation
  overrides, and what differs between databases is an `SsfDbDialect`: on PostgreSQL a row that is
  there already is no statement the database refuses, which would give up the transaction of the
  application, and due SETs are claimed with `SKIP LOCKED`. Which stream follows or leaves out
  which subject is kept by an `ISsfStreamSubjectStore` that is asked from the subject of an event,
  one look-up however many streams there are (`DbSsfStreamSubjectStore` by the hash of the
  subject), and an `ISsfSubjectMatcher` says what else stands for a subject. What a receiver may
  have is an `SsfReceiverRegistration`, in memory or in `EASYSSF_RECEIVER`
  (`DbSsfReceiverRegistrationStore`): its audience, the events and delivery methods it may ask
  for, where it may be pushed to, the most it may do, how often it may ask for a verification and
  the status its stream starts in; `Receivers:<name>` in the configuration registers one. A
  transmitter records what it does on the meter `EasySsf.Transmitter`, under the names of the
  Java library (`easyssf.transmitter.events`, `.push`, `.dead.letters`, `.poll.*`,
  `.outbox.entries` and others), and `AddHealthChecks().AddSsfTransmitter()` says whether its
  outbox can be read. A look through the outbox pushes the SETs of one stream in the order
  they were queued and several streams at once (`Outbox:DeliveryConcurrency`), tries a receiver
  that is down once and not once for every SET, stops when its `Outbox:TickBudget` is used up,
  and gives up a SET that waited longer than `Outbox:PendingMaxAge`, three days, for its
  receiver. A push is tried once more than the backoff has delays, nine times within about 31
  hours by default, so that its last delay is waited as well. A URL pattern for push endpoints
  has scheme, host and a path, and a URL that names another place than it looks like fits none:
  one with user information, a `.` or `..` segment, also at its end, or a backslash, as it is or
  percent-encoded; a pattern with such a path, which no URL fits, is refused when it is
  configured, and so is one with a query before its `*`, as it is the path a URL has to begin
  with. A token bound to a key or a certificate is accepted with members in its `cnf` that
  are no confirmation method, as Keycloak adds one (`kc-jkt-type`), and refused if it names
  another method (RFC 7800). Schema version 3 of the transmitter tables has an index for the entries that
  were settled long enough ago to be removed, and the statements of a look through the outbox
  find their entries by an index on a large outbox, also on PostgreSQL, whose .NET provider had
  every look-up by a key read the whole table. Schema version 4 has an index on
  `(KIND, ISSUER_KEY, STATUS, NEXT_ATTEMPT_AT)` for the entries of one issuer, which the count
  behind the gauge of the outbox read every entry of a kind for. A statement of the outbox that a database ended
  to break a deadlock between two nodes is run again, as in the Java library. The endpoints to add and to remove a subject are `/subjects/add` and
  `/subjects/remove`, without the colon of the examples of the specification, which some HTTP
  clients and proxies send percent-encoded, and `SubjectManagementEnabled = false` leaves them out
  of a transmitter that delivers the events of all subjects. `transmitter.OutboxAdministration` shows whoever operates the transmitter
  what waits and what was given up, and has a SET tried again or removed;
  `MapSsfTransmitterOutbox()` maps that over HTTP, and requires authorization.
  The metadata and the JWK Set may be read from a page of another origin (CORS,
  `Endpoints:Cors:Enabled`), as OpenID Connect Discovery and the draft of SSF 1.1 recommend, and
  the endpoints a receiver authenticates for never permit one;
  `MapSsfTransmitter().IsolateFromApplicationCors()` keeps a CORS policy an application has for
  all its endpoints from them.
  `transmitter.StreamAdministration` does the same for the streams: all of them, of every
  receiver, to pause, disable, enable, delete or verify one. A stream whose receiver neither
  polled nor called the stream management API for an `InactivityTimeout`, of the transmitter or
  of its registration, is paused, disabled or deleted (`InactivityAction`) and told so with a
  stream updated event; the stream configuration names the timeout (`inactivity_timeout`), and
  when a receiver was seen is kept in `LAST_ACTIVITY_AT`, written a tenth of the timeout apart at
  most. `VerifyStreamAfterCreation` sends a new stream a verification event nobody asked for, a
  moment after its creation, and a receiver registered with `VerificationRegardlessOfStatus` gets
  its verification events for a paused or disabled stream as well. An event is traced from its
  publication to its pushes with the activities of `System.Diagnostics` on the source
  `EasySsf.Transmitter` (`easyssf.transmitter.publish`, `.enqueue`, `.deliver`, `.send`), the
  trace context kept with the SET in the outbox; a push carries nothing of a trace unless its
  receiver is registered with `TracePropagation`. The
  `Authorization` header a receiver wants on its pushes is kept by an `ISsfSecretStore`, as in the
  Java library: with the stream in clear text by default, and encrypted with ASP.NET Core Data
  Protection with `AddSsfTransmitterSecretProtection()`.
- **Examples of the transmitter** in [`examples-transmitter/`](examples-transmitter), next to those
  of the receiver: `EasySsf.Examples.Transmitter`, an application that is a transmitter and
  nothing else, with its streams and SETs in a SQLite file, a signing key that is kept and the
  header of a push encrypted, and `EasySsf.Examples.Relay`, a receiver and a transmitter in one
  application that passes on what it hears as SETs of its own. No Docker and no Keycloak.
- **An example of a transmitter for the events of a draft profile**,
  [`EasySsf.Examples.WiseTransmitter`](examples-transmitter/EasySsf.Examples.WiseTransmitter): a
  trust domain authority tells its relying parties what happens to its workloads with the 26
  event types of the OpenID WISE profile, which the library has no constants for. The
  configuration names the family and its event types, workloads and trust domains are subjects
  by their URI, and a trust domain a receiver follows stands for every workload under it.
- The README says how a receiver accepts SETs signed with `ES256`, which stays off by default as
  in the Java library ("Accepting ES256").
- **The database stores of the receiver have tables for Oracle Database and Microsoft SQL
  Server**, the ones of easyssf for Java, as the stores of the transmitter have. The baseline
  migration has a variant for each (`V1__baseline.oracle.sql`, `V1__baseline.sqlserver.sql`),
  `schema-oracle.sql` and `schema-sqlserver.sql` are the schemas for an installation that creates
  its tables by hand (`DbSsfSchema.OracleSchemaSql`, `SqlServerSchemaSql`, `SchemaLocationOf`),
  and `DbSsfSchema.CreateProcessedSetTable` and its two siblings take the name of the database.
  On SQL Server an identifier is kept with `|` behind it, which the stores add and take off: it is
  what makes two identifiers that differ in trailing spaces two. A character outside of the Basic
  Multilingual Plane counts as one on Oracle Database as well. Both are tested with all the tests
  of the stores, on a database somebody started (`EASYSSF_EXTERNAL_DATABASE_TESTS=true`, which
  alone references the two drivers, and `EASYSSF_TEST_SQLSERVER`, `EASYSSF_TEST_ORACLE`), and by
  no build and no CI job, as running the databases takes accepting a license. The stores of the
  transmitter were run on both the same way, which found that a SET published in a
  `TransactionScope` could keep the delivery from claiming on SQL Server: a connection from the
  pool still had the SERIALIZABLE of the scope, which the claim is refused under, and the claim
  says the level it needs now. And the statements that look through the outbox pass over
  locked rows on SQL Server, which otherwise waits for every SET an application queued in a
  transaction that is still open; what waited too long is found by a query and given up entry by
  entry, so that a look does not wait for such a SET on MySQL and MariaDB either. As in easyssf
  for Java.
- `SsfReceiverDbStatements` in `EasySsf.Receiver.Data` has the SQL of the stores of the receiver,
  a virtual member for every statement, as `SsfReceiverJdbcStatements` of easyssf for Java: an
  installation that needs another statement, for a hint or a table with columns of its own,
  overrides its member and gives the statements to the stores, or registers them as a service
  before `AddDatabaseStores()`. The stores have no SQL of their own any more.
- A database that is compatible with another and that the stores do not know by its provider can
  be taken for that other one. `SsfDbDatabase` in `EasySsf.Core.Data` names the databases the
  stores have tables and statements for (`Sqlite`, `PostgreSql`, `MySql`, `MariaDb`, `Oracle`,
  `SqlServer`), `SsfDbDatabases.ProductName` gives the name each is known by, and
  `ISsfDbOperations.WithDatabase(database)` returns operations that answer with that name, by
  which the stores choose. For the stores of the receiver: `EasySsf:Receiver:Data:Database`,
  `postgresql` for a database that speaks its SQL for instance. A MariaDB server behind a
  provider of MySQL needs no setting, it is told by the version it reports. As in easyssf for
  Java.
- **For code that produces what a receiver reads**, in `EasySsf.Core`:
  `SsfTransmitterMetadata.CreateBuilder(issuer)` writes the metadata of a transmitter, a method for
  each member of SSF 1.0, section 7.1 and `Claim(name, value)` for any other, and `Parse` and the
  lenient `From` read it back; `SsfSubject.ForIssSub`, `ForEmail`, `ForOpaque` and
  `ForUserAndSession` name a subject; `SsfEventTimestamps.ToSeconds` writes an `event_timestamp`.
- `SsfEventToken.Parse(JsonElement)` reads a SET from its claims: `iat` from the NumericDate, `aud`
  from a string or an array. It refuses claims without `iss`, `jti`, `iat` or an event and verifies
  nothing. `JwtSsfSetVerifier` builds its tokens with it, so the components of a token cannot
  differ from its claims.
- `SsfVersion` names the versions of the specification, `Ssf10` and the implementer's drafts, and
  `SsfTransmitterMetadata.Version` reads the `spec_version` of a transmitter as one of them: the
  first draft if it names none (SSF 1.0, section 7.1), `null` for a version easyssf does not know.
- `SsfUris.IsLoopback` in `EasySsf.Core`: the loopback check of `SsfTransmitterUriPolicy`, which
  still has it, for a transmitter as well.
- `SsfUnicode` in `EasySsf.Core` (`EasySsf.Core.Support`) tells whether text is Unicode, without a
  surrogate that has no pair, writes text as a JSON string with such surrogates as the escapes they
  came as, reads a string a `Utf8JsonReader` refuses for them, and makes text for a person fit for
  a database (`Storable`).
- `TestTransmitter.RequirePrivateKeyJwt(X509Certificate2...)` authenticates a client like an
  authorization server that finds the key of a client by its certificate: the assertion has to
  name one of the certificates in `x5t#S256` and to be signed with its key, a `kid` does not find
  a certificate.
- `TestTransmitter.SignSet(string)` signs the claims of a SET given as JSON text as they are, for a
  SET no JSON writer produces, and `TestTransmitter.Sign(key, algorithm, type, string)` does so
  with any key and algorithm.

### Changed

- Experimental transmitter: the `ISsfTransmitterAuthorizer` is told the receiver of an entry of
  the outbox as well as its stream, where the stream is there still
  (`SsfAuthorizationContext.Receiver`).
- Experimental transmitter: the delivery of the SETs runs on the drainer. An
  `ISsfOutboxListener` is told the kind of a look (`OnTickStart(kind)`, `SsfOutboxTickSummary.Kind`
  and `Deferred`) and of an entry that was put off (`OnDeferred`); one look of the transmitter is
  a look for the SETs that are pushed and one for those that wait for a poll, each with a summary.
  `SsfTransmitter.DeliverDueAsync` returns the pushes whose delivery was recorded.
- Experimental transmitter: **an entry of the outbox has a kind** (`SsfOutboxEntry.Kind`,
  `SsfOutboxKinds.Push` and `Poll` for the SETs), and an application can keep entries of a kind of
  its own in the same outbox (`SsfOutboxEntry.Of`). `ISsfOutboxStore.DueAsync` became
  `ClaimDueAsync(kind, ...)`, with `DueAsync` as an extension for the SETs that are pushed, and
  `GiveUpWaitingAsync` and `PurgeAsync` take the kind. What is asked about the SETs of a stream,
  and what changes them, passes over an entry of another kind.
- Experimental transmitter: `ISsfOutboxStore.GiveUpWaitingAsync` returns the entries it gave up,
  not their number, and `SsfTransmitterDbStatements.OutboxUpdate`, `OutboxGiveUpWaiting`,
  `OutboxSelectWaitingTooLong` and the insert have one parameter or column more for the cause. An
  installation that overrides one of them has to follow.
- Experimental transmitter: `SsfTransmitterEndpoints.Handles` and `PermitsCrossOrigin` are
  `HandlesAsync` and `PermitsCrossOriginAsync`, as finding the transmitter of a URL may look into
  a database. A request to a path below the issuer that is no endpoint is answered with 404
  before the receiver is authenticated; it was 401 without credentials.
- Documentation: [`doc/`](doc) has what a reader who is new needs first, as the Java library has
  it: the concepts of SSF with three figures (`overview.md`), a tour of the receiver and of the
  transmitter (`receiver.md`, `transmitter.md`), and every setting of the two hosting packages with
  its default, grouped by what it is for (`receiver-settings.md`, `transmitter-settings.md`). The
  tables of settings moved there from the README and from the README of `EasySsf.Transmitter`,
  which link to them, so that a setting is described in one place. The README introduces both
  sides and lists the projects of each.
- The client assertion of `private_key_jwt` has the `typ` header `JWT` and the claim `nbf`, the
  time it was issued at, also without a certificate. Both are optional in RFC 7523 and listed by
  Microsoft Entra ID. An authorization server that validates `nbf` and whose clock is behind the
  receiver's by more than it tolerates refuses the assertion as not yet valid, where it took it
  before.
- The Keycloak of the examples is 26.8.4 (was 26.8.1).
- The examples are in `examples-receiver/` (was `examples/`), so that examples of a transmitter
  can stand next to them. The projects, their ports and the name of the compose project of the
  Keycloak, `easyssf-dotnet-examples`, are unchanged.
- An event that logs the user out and names a session ends that session by itself, and then the
  sessions of the user if it names one (`SsfSessionTerminationEventHandler`): until now the session
  stayed open where the event named no user, or where the receiver did not find the user in it. An
  `ISsfSessionTerminator` is called twice for such an event. An event type of both lists ends the
  session and the sessions of the user once each.
- A SET whose `jti` holds the character U+0000 is rejected as `invalid_request` by
  `JwtSsfSetVerifier`. It is Unicode and JSON writes it as `\u0000` (RFC 8259, section 7), so this
  is a limit of the receiver like the 255 characters of a `jti`, not a rule of a specification:
  PostgreSQL keeps that character in no text column, the SET could not be recorded as processed
  and was delivered again for good.
- A SET with an event whose name in `events` is empty or blank is rejected as `invalid_request` by
  `JwtSsfSetVerifier` (RFC 8417, section 2.2: the name of an event is a URI). It was accepted
  before, and the event without a type was handed to the handlers next to the real ones.

### Fixed

- Experimental transmitter: `SsfTransmitter.StopAsync` returned while what follows a publication
  in the background, putting the queued SET right against its stream, still read and wrote the
  stores. A transmitter that was stopped or disposed is done with its stores now.
- Experimental transmitter: the stores refused a kind of the application that a database may take
  for another when an entry was queued, and took it when an entry was written back
  (`ISsfOutboxStore.UpdateAsync`), so that an entry could become one of the kind `Mail` after
  all. Both stores refuse it there as well.
- Experimental transmitter, on a database: two nodes could hold different entries of one owner,
  the SETs of one stream, at the same time, when a SET that was put off became due between their
  reads: each took another oldest SET and neither saw the claim of the other, so the SETs of the
  stream went out next to each other. A node looks again once its claim is stored and gives back
  what it took of an owner another node holds an entry of
  (`SsfTransmitterDbStatements.OutboxSelectBusyOwners`, `OutboxReleaseClaim`), as the Java library
  does.
- Experimental transmitter: a look through the outbox took every entry of its batch at once and
  delivered them one after another, so that the last ones waited in the look while their claims
  ran out. The outbox in memory then refused to record a delivery that came after the claim had
  run out, though nobody else had taken the entry, and the SET was delivered again: 126 sends for
  100 entries with four seconds a delivery. A look is handed no more entries than it can start to
  deliver (`SsfOutboxSettings.DeliveryConcurrency`), and the store in memory records what the
  look that holds an entry says as long as no other look took it, as the store on a database
  does.
- Experimental transmitter: a kind of the application in the outbox could be written in any
  case, and a database that compares without regard to case, MySQL, MariaDB or SQL Server by
  default, handed a look for `MAIL` the entries of `Mail`, and one for `set_push` the SETs. A kind
  is kept in lower case however it is written, as in easyssf for Java (`SsfOutboxKinds.Of`), and
  a kind of the SETs as the library has it, so that `APP-MAIL` and `app-mail` are one kind in
  memory and in every database. A kind of the application is letters of ASCII, digits, `.`, `_`
  and `-`, as a database may overlook accents and trailing spaces as well;
  `SsfOutboxEntry.Of`, `SsfOutboxDrainer` and both stores refuse another.
- Experimental transmitter: a stream that was paused while a SET was pushed to it held that SET
  as well, so that a push the receiver took was recorded nowhere and the SET was pushed again
  when the stream was enabled. What a look holds is left to that look: a push that went well is
  delivered, one that failed counts as any other attempt and leaves the SET to be held with the
  next look, or given up if that was its last attempt
  (`SsfTransmitterDbStatements.OutboxChangeStatus`, which has one parameter more, the time).
- Experimental transmitter: the outbox in memory handed out no claims, so a poll could hand out a
  SET whose push was under way, and a stream that became a polled one took it along.
  `InMemorySsfOutboxStore` holds an entry for the look it handed it to, as the store on a database
  does, for `ClaimLease` at most, and a poll, a pause, a change of the delivery and the age limit
  leave it to that look.
- Experimental transmitter, on a database: a look that claims the entries it found one by one
  claimed an entry another node had taken, put off after a push that failed and let go of in
  between, and pushed before the backoff or the `Retry-After` of the receiver was over.
  `SsfTransmitterDbStatements.OutboxClaim` asks whether the entry is due still and has one
  parameter more.
- Experimental transmitter: a push that failed for a stream that became a polled one while the
  push was under way was treated by the rules of a push, given up after the last attempt or put
  off for as long as the receiver asked, and the SET was never there to be fetched. The look
  reads the stream once more after a push that failed and hands the SET over, without an attempt
  counted; a SET the receiver refused is given up as before.
- Experimental transmitter, on a database: a look that claims the entries it found one by one
  claimed an entry that had gone to the poll with its stream in between, and held it as one to
  push. `SsfTransmitterDbStatements.OutboxClaim` asks for the kind and has one parameter more.
- Experimental transmitter: an `Authorization` header of a stream with a line break or another
  control character was taken for a header value by the pusher. Such a push is not sent and
  fails with "The Authorization header of the stream is no header value", as for every other
  value that is none.
- Experimental transmitter, on a database: a SET that a node was pushing when its stream became a
  polled one went to the poll with what else waited, and a poll handed it out while the push was
  under way, so a receiver that took the push could get the SET a second time.
  `SsfTransmitterDbStatements.OutboxRetarget` leaves what a node holds, `OutboxSelectPending` does
  not hand it out, and both have one parameter more, the time. A push that fails leaves the SET
  to the next look, which hands it over.
- Experimental transmitter: a verification event, and every other event about a stream, had no
  `txn`, which SSF 1.0, section 4.1.9 asks a transmitter to set; the conformance suite warns of
  it. Such an event is a transaction of its own now.
- Experimental transmitter: a SET that waited to be pushed for a stream that is polled by now was
  handed over to the poll for the stream as the look had read it, outside the lock streams are
  changed under: a stream that was pushed to again in that moment was left with a SET for a poll
  nobody makes. The hand-over happens under the lock now, for the stream as it is then. A
  hand-over that failed, a store that is away for a moment, ended the whole look; it is logged by
  the type of what was thrown, costs no attempt, and the other streams of the look go on.
- Experimental transmitter: two nodes that looked through the outbox at the same moment each took
  a batch of the SETs of a stream and pushed them next to each other, so a receiver could get the
  SETs of its stream out of order. `ISsfOutboxStore.DueAsync` hands out the oldest SET of each
  stream that is due, and none of a stream of which a SET is with a node
  (`SsfTransmitterDbStatements.OutboxSelectHeads`, `OutboxClaimHeads`), and a look takes the next
  SET of a stream once the one before it was pushed. A stream is with one node at a time. An
  implementation of `ISsfOutboxStore` has one parameter more in `DueAsync`, the streams a look has
  tried in vain; `OutboxSelectDue`, `OutboxSelectDueIds` and `OutboxClaimDue` are gone.
- Experimental transmitter: text of somebody else is not kept or logged. With an entry of the
  outbox a refused push kept whatever word the receiver had put where an error code belongs, a
  header it echoed for instance: it keeps a code that is known, and `invalid_request` otherwise,
  for a SET a poll reports as well. A pusher of the application that threw ended the whole look
  through the outbox with its message in the log; it has failed the push now, which is tried
  again, and is named by its type, in the log and with the entry. An HTTP handler that fails with
  another exception than `HttpRequestException` while a SET is pushed, or while the metadata, the
  keys or the introspection of an authorization server are read, is a call that failed.
- Experimental transmitter: user information is refused in the issuer of the transmitter, in the
  issuer of an authorization server and in the URLs of one that are called, and a push endpoint
  with user information is never pushed to. `DbSsfStreamStore` reads a stream that was kept with
  such an endpoint as one that names none, so that it does not keep the others from being read.
- Experimental transmitter: `SsfEndpointRequest` and `SsfAuthenticationRequest` are records, and
  the text of a record has all its members: the `Authorization` header, the DPoP proof and the
  body of a request were printed by whatever logged one. Their text has the method, the URL
  without its query, where a receiver may have put a token (RFC 6750, section 2.3), and which
  credentials there are. An issuer of an authorization server, a location of its metadata and a
  URL pattern that are refused are named without query, fragment and user information.
- Experimental transmitter: a node whose push took longer than its claim on the SET held could
  overwrite what the node that took the SET after it had made of it, and turn a SET that was
  delivered into one that waits and is pushed again. An entry `DueAsync` of the database outbox
  hands out carries its claim (`SsfOutboxEntry.ClaimToken`), and `ISsfOutboxStore.UpdateAsync`,
  which answers whether it wrote now, writes such an entry back only while it is pending and the
  claim is still the row's (`SsfTransmitterDbStatements.OutboxSettle`). An implementation of
  `ISsfOutboxStore` returns `ValueTask<bool>` from `UpdateAsync` now.
- Experimental transmitter: every publication read everything that waited for each stream it
  queued a SET for, to put it right against the stream as it is by then. It looks at the SET it
  queued, which is the only one that can be wrong for the stream.
- Experimental transmitter: a poll read everything that waited for its stream twice, also for a
  request that only acknowledged. It looks up the SETs the request names one by one and reads as
  many pending SETs as it answers with and one more (`ISsfOutboxStore.PendingAsync`,
  `SsfTransmitterDbStatements.OutboxSelectPending`).
- `InMemorySsfJtiDedupStore` moved everything it remembered to forget its oldest SET, for every
  SET once it was full: 200000 SETs through a store of 50000 took 25 seconds. It forgets the
  oldest and removes any other in constant time now.
- `SsfEventHandler.ForEvents<T>` and `AddHandlerForEvents<T>` took a type of the application's
  own that implements `ISsfEvent`, as their documentation said they would, and then never called
  the handler: the receiver makes the events of a SET as the types of the families and as
  `SsfGenericEvent`. Such a type is refused where the handler is made, and by
  `SsfEventContext.EventsOf<T>`; an event type of the application is handled as an
  `SsfGenericEvent`, by its `EventType`.
- **The receiver names no URL of its transmitter, and quotes no text of somebody else, in what
  is logged, stored or shown.** A URL the transmitter provides, the poll endpoint, a stream
  endpoint or the JWK Set location, may hold a token in its query or as user information, and a
  failed poll named its endpoint in the exception, the log, `SsfPoller.LastPollError` and the
  `pollError` detail of the health check. Such a URL is not named any more: a failed poll
  ("Poll request failed ..."), a failed stream management request ("Stream management request
  (GET) failed ..."), an endpoint the policy refuses and keys that cannot be retrieved are said by
  what failed, the health check has no `jwksUri`, and the line about the stream a registrar uses
  has no endpoint. A URL of the configuration of the application is still named, cut to scheme,
  host, port and path (`SsfUris.ForMessage`): the issuer, the metadata location derived from it,
  the token endpoint.
  - Where a message is made of an exception, `SsfUris.ReasonOf` takes its message if easyssf
    threw it, and the name of its type otherwise: the message of an HTTP handler, a store, a
    token provider or an event handler of the application is its text, which may quote a URL as it
    is. An `HttpRequestException` is named with its `HttpRequestError`. What an integration has
    to say itself it marks with `SsfUris.InOwnWords`.
  - `SsfPoller.LastPollError` and the registrar's `LastError` are what the poller and the stream
    client say themselves, or the name of a type. A token provider other than
    `ClientCredentialsSsfTransmitterTokenProvider` is named by the type of what it threw
    (`SsfTransmitterTokenProviders.ReasonOf`).
  - Of an error response of the transmitter the error code is taken, if it is one that is known
    (`SsfDeliveryProtocol.KnownErrorCode`), and not the description, which the message of an
    `SsfStreamException` quoted up to 300 characters of.
  - An event handler, a listener of a stream registration and a SET of a poll that failed are
    logged by the type of what was thrown and without a stack trace; the exception of a handler
    is still the cause of the `SsfEventHandlingException`.
  - `SsfStreamIssuerMismatchException` no longer quotes the issuer the transmitter returned, which
    is at its `Stream`.
- **An issuer and an endpoint of a transmitter with user information are refused**
  (`SsfTransmitterUriPolicy`), with any policy: nothing of SSF logs in with a password in a URL,
  and it would end up where URLs do.
- An HTTP handler of the application that fails with another exception than
  `HttpRequestException` while the keys of a transmitter are read no longer gets past the
  verifier as an error nobody expected: it is a call that failed, the SET is left for a redelivery
  (503), and so it is for a stream management request.
- `MapSsfPush()` mapped the push endpoints of a receiver that was switched off
  (`EasySsf:Receiver:Enabled=false`), which then verified SETs, ran the handlers and recorded
  revocations. A receiver that is switched off has no push endpoint now.
- `DbSsfTokenRevocationStore` could keep an older time for a subject when several instances
  learned of revocations of it at the same moment: an instance that found no row and then met the
  row another one had just inserted took that row for the more recent revocation, whatever its
  time. Tokens issued between the two times were accepted. Each update says which row it is for
  now, and a revocation another instance got in the way of is tried again, ten times at most:
  after that it fails with an `SsfDbException` that says so, its handler with it, and the SET is
  delivered again.
- Of two instances that recorded a revocation of the same session or subject, the one that began
  earlier could set the time until which the row of the other is kept to its own, earlier one, so
  a token the more recent revocation covers was accepted that much sooner. Both statements keep
  the later of the two times now. And a revocation that changes nothing, one that is there
  already or a more recent one, is known for recorded by reading the row
  (`SsfReceiverDbStatements.RevocationSelectRow`) and no longer by the number of rows an update
  changed: with a driver that counts the rows whose values changed (MySqlConnector with
  `UseAffectedRows=true`) the store took such a row for none, failed to insert it and gave up.
  `RevocationUpdate` and `RevocationExtend` have one parameter more each, which an installation
  that overrides them has to follow.
- A polled SET that a transmitter lists under an empty key was never reported and came again with
  every poll: an acknowledgement refused an empty `jti`, so the report was not made. It is kept
  by the poller itself now, as the report of any other key a database does not keep; Oracle
  Database takes an empty string for NULL, which the column of the `jti` does not allow. As in
  easyssf for Java, which found it there.
- `DbSsfTokenRevocationStore` failed on the id of a session or a subject, or an issuer, longer than
  255 characters on a database that enforces the column, and on PostgreSQL on one with U+0000: the
  revocation did not take effect, the handler failed and the SET was delivered again for good. Such
  a value is now kept as its SHA-256 and revoked like any other. The column `KIND` says what a row
  keeps that way (`SESSION/ID`, `SESSION/ISS`, `SESSION/ISS+ID`, the same for `SUBJECT`), so a
  literal id can never match the encoded value of another id. See Breaking changes.
- The database stores for processed SETs and for poll acknowledgements keep the issuer, or the
  poll endpoint a poller is known by, in a column of 255 characters. A longer one was refused by
  the database with an error that names neither the limit nor the issuer, or cut where a database
  is not strict. The stores say it themselves now (`DbSsfSchema.RequireStorableIssuerAsync`), with
  a message that names the table and the lengths and quotes nothing: for a poller the issuer may
  be its poll endpoint, with a secret in its query. Characters are counted as the database counts
  them, so an issuer of 255 characters with one outside of the Basic Multilingual Plane is kept on
  PostgreSQL, MySQL and MariaDB.
  `ISsfJtiDedupStore.RequireStorableIssuerAsync` and `ISsfPollAckStore.RequireStorableIssuerAsync`,
  which do nothing unless a store implements them, let an integration ask when it starts: the
  hosting package does for the issuer of every transmitter, of the stores that are used for it,
  and fails the start with the setting that names the issuer.
- `DbSsfKeys.OfText` gave two texts that differ only in a surrogate without its pair, and the text
  with a question mark in that place, one key. Such a surrogate is now written as the three bytes
  its number would have, which no text that is Unicode has, as easyssf for Java writes it. Keys of
  text that is Unicode are what they were.
- `DbSsfPollAckStore` could not keep an error description with U+0000 on PostgreSQL, and could cut
  one of more than 1024 characters in the middle of a surrogate pair. Both become U+FFFD.
- `InMemorySsfJtiDedupStore` kept a SET under `SsfEventToken.IdempotencyKey`, the issuer and the
  `jti` joined with `::`, which is the same text for the issuer `https://a` with the `jti` `b::c`
  and the issuer `https://a::b` with the `jti` `c`: with both as transmitters of one receiver the
  second SET was skipped as a duplicate. The store keeps the two apart now, as the database store
  does. The key itself is unchanged, its documentation says what it cannot tell apart; a handler
  that takes SETs of several transmitters whose issuers it does not choose keys by `Iss` and `Jti`.
- A polled SET whose `jti` holds U+0000 was delivered again for good with the stores on PostgreSQL,
  which keeps that character in no text column. It is rejected now, see Changed, and the poller
  keeps the report in memory like the one of a `jti` that is too long: whatever the
  acknowledgement store, for at most 100 SETs and a `jti` of up to 8192 characters, until a request
  carried it.
- A poll response with a SET listed under a `jti` that is not Unicode, an escaped surrogate without
  its pair, failed the poll as a whole, with every poll: the SETs that came with it were never
  handled. The response is now read member by member: such a SET is rejected and reported under the
  `jti` it came with, escaped in the request, and the others are handled.
- A polled SET listed under another key than its `jti` was delivered again for good with the stores
  on PostgreSQL if that `jti` holds U+0000: the report of the rejection quotes the `jti` in its
  description, which the acknowledgement table could not keep. The poller now replaces U+0000 and
  surrogates without their pair by U+FFFD in the description of every report. Log messages and
  error descriptions show the first 64 characters of a `jti`.
- The reports the poller keeps in memory were sent to whatever endpoint it polled next. A poller
  without `SsfPollerOptions.Transmitter` whose endpoint changed, as a stream that was created anew
  at another transmitter does it, reported the SETs of the first endpoint to the second. They are
  now kept under the key the acknowledgement store uses, the transmitter or the endpoint, and wait
  for it. The bound of 100 holds for all keys together: when it is reached, a report for the
  endpoint polled now takes the place of the oldest one that waits for another. The hosting package
  sets the transmitter and was not affected.
- A poller that stops does not send its pending acknowledgements while the transmitter asked it to
  wait with `Retry-After` (RFC 9110, section 10.2.3); they stay pending, as after any flush that
  does not get through.

## [0.9.0] - 2026-12-21

A release for receivers with several transmitters, and for authorization servers that take no
client secret, matching easyssf for Java 0.9.0. The events of a transmitter only take effect on the
sessions and access tokens of the issuers it is responsible for: **a transmitter that is not the
issuer of the tokens and sessions has to be given that issuer with `SubjectIssuers`, its events are
ignored otherwise.** Every transmitter can have a push endpoint of its own. The receiver
authenticates at the token endpoint with `private_key_jwt`, with a client assertion of its platform
or with its TLS client certificate, and with a certificate credential as Microsoft Entra ID asks
for it. SETs may be signed with more algorithms than `RS256` by default, and a poll response has to
be one (RFC 8936, section 2.3). Most of Fixed comes from the code reviews of the Java receiver and
from a review of this port: stopping, timeouts and acknowledgements of the poller, verification
requests that were never answered, an `Authorization` header that could reach the log, and a
revocation the in-memory store could lose.

Not in this release, as .NET has no counterpart: the session terminator for Spring Session and the
index of the HTTP session terminator of the Java Spring Boot starter. Java's fixes for the timeout
of its HTTP client and for SETs rejected with `invalid_key` during an outage of the JWK Set needed
none either; tests pin both.

### Security

- The events of a transmitter only take effect on the sessions and access tokens of the issuers it
  is responsible for: its own, the `iss` of its SETs, and the ones the receiver is told besides. The
  signature of a SET proves who sent it, not that the sender is responsible for the subject, and
  before a transmitter was trusted for every subject it named. Where an application has several
  transmitters, the identity providers of its tenants for instance, the one of a tenant could end
  the sessions and revoke the tokens of the users of another: with an `iss_sub` identifier that
  names the other issuer, or, for sessions an `ISsfSessionTerminator` ends, with an identifier that
  names none (`email`, `phone_number`, `opaque`, `scim`, a session without issuer). As in easyssf
  for Java 0.9.0.
  - `SsfSessionTerminationEventHandler` and `SsfTokenRevocationEventHandler` ignore an event whose
    subject names an issuer the transmitter is not responsible for, with a warning.
  - Subjects that name no issuer are matched within the issuers of the transmitter: the
    `ISsfSessionTerminator` is given them, and `SsfSubjectClaimsMatcher.Matches` with `issuers`
    only matches claims whose `iss` is one of them.
  - **Changed behaviour:** a transmitter that is not the issuer of the tokens and sessions, an SSF
    service next to the identity provider for instance, has to be given that issuer:
    `EasySsf:Receiver:SubjectIssuers` (`EasySsf:Receiver:Transmitters:<name>:SubjectIssuers`),
    `SsfTransmitterBuilder.SubjectIssuers` or `SsfSetProcessorOptions.SubjectIssuers`. Its events
    were applied without before and are ignored otherwise.
  - New API: `SsfEventContext.SubjectIssuers` and a constructor parameter for the further issuers,
    `SsfSetProcessorOptions.SubjectIssuers`, `SsfTransmitter.SubjectIssuers`,
    `SsfTransmitters.SubjectIssuers(issuer)`, the default interface method
    `ISsfSessionTerminator.TerminateSessionsAsync(subject, issuers, cancellationToken)`, which
    `SsfSessionTerminationEventHandler` calls now, and the parameter `issuers` of
    `SsfSubjectClaimsMatcher.Matches`. An `ISsfSessionTerminator` that implements only
    `TerminateSessionsAsync(subject, cancellationToken)` keeps working and is protected against
    subjects that name another issuer, but still matches subjects without issuer across issuers; it
    should implement the new method and pass the issuers to the matcher. The new optional
    parameters are source compatible; code compiled against 0.8.0 has to be recompiled.

- `InMemorySsfTokenRevocationStore` could remove a revocation that had just been made. The removal
  of expired revocations looked for the expired ones and then removed them by their key: a session
  or subject that was revoked again in between lost its new revocation, and its tokens were
  accepted again. It takes a revocation of the same session or subject at the moment its former one
  is removed, after `Revocation:Ttl`; in versions before this one the removal ran with every
  revocation, not once a minute. The entry is now only removed as it was seen. The database store
  is not affected.
- `EasySsf.Receiver` references `Microsoft.Bcl.Cryptography` 11.0.1 itself.
  `Microsoft.IdentityModel.Tokens` 8.25.0 asks for 10.0.2, which is affected by the .NET denial of
  service vulnerability [GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg);
  an application gets the fixed version with the package instead of an `NU1903` warning at restore.

### Changed

- The default of the JWS algorithms accepted for SETs is `RS256`, `RS384`, `RS512`, `PS256`, `PS384`,
  `PS512`, `ES384` and `ES512` (was `RS256` only): the CAEP Interoperability Profile no longer asks
  for `RS256` and 2048-bit keys, so a transmitter may sign with another algorithm. The keys still
  come from the JWK Set of the transmitter only. The default is
  `SsfSetVerifierOptions.DefaultAcceptedAlgorithms`, now a list in that order (was a set). Set
  `EasySsf:Receiver:SetValidation:AcceptedAlgorithms:0` to `RS256`
  (`SsfSetVerifierOptions.AcceptedAlgorithms`) for the former behaviour. The minimum RSA key size
  stays at 2048 bits.
- `ES256`, on a 256-bit elliptic curve, which draft-jones-jose-update-alg-recommendations deprecates
  for JOSE, still has to be configured and is logged with a warning when the verifier is created.
  `JwtSsfSetVerifier` takes an optional logger for it.
- A SET signed with an ECDSA algorithm is only verified with a key on the curve of that algorithm
  (RFC 7518, section 3.4): `ES384` with P-384, `ES512` with P-521. A key on another curve is no
  key for the SET, `invalid_key`; before, the signature library decided.
- A SET whose `jti` is longer than 255 characters is rejected as `invalid_request`
  (`SsfSetVerifierOptions.MaxJtiLength`), and so is one whose `jti` is blank. The database stores
  keep the `jti` in a column of that length, so such a SET could neither be remembered nor
  acknowledged and was delivered again for good.
- A rejected SET counts in `easyssf.receiver.sets` with the `transmitter` tag `unknown` unless its
  `iss` is a transmitter of the receiver, see Fixed. `ISsfReceiverMetrics.SetReceived` is called
  with `null` for the transmitter then. `ISsfSetVerifier` has a new default interface method
  `KnowsIssuer(string?)`, which `JwtSsfSetVerifier` and `IssuerRoutingSsfSetVerifier` implement; a
  verifier of one's own that wraps one of them should pass it on, or all rejected SETs count as
  `unknown`.
- After two fetches of the JWK Set failed in a row, `JwtSsfSetVerifier` tries again only after
  `SsfSetVerifierOptions.JwkSetRetryInterval`, 5 seconds by default, and leaves the SETs that need
  the keys meanwhile for a redelivery without a request. Every SET made a request to the
  transmitter during an outage before. Java's fix for SETs rejected with `invalid_key` during such
  an outage needed no counterpart, .NET never took a failed fetch for a missing key; tests pin it.
- `SsfTokenRevocationEventHandler` constructed with one list of event types treats every event type
  but `CaepSessionRevoked` as a user event, see Fixed; with `userEventTypes`, an empty list
  included, the two lists are taken apart as before. The hosting package always passes both,
  `Revocation:SessionEventTypes` and `Revocation:UserEventTypes`, and is not affected.
- A user event whose subject names only a session revokes the tokens of that session; it revoked
  nothing before, with a warning.
- `InMemorySsfTokenRevocationStore` is no longer sealed: what the store keeps for a subject that is
  revoked again is decided by the new protected method `Merge`, for a subclass with another rule.
  `Count` tells the number of revocations in memory.
- A stream the receiver manages with PUSH delivery and an `Authorization` header
  (`EasySsf:Receiver:Push:ExpectedAuthHeader`) is updated at the transmitter on every start, unless
  the transmitter returns that very header in the stream configuration, see Fixed. Transmitters keep
  the header to themselves as a rule, so expect one `PATCH` of the stream per start where the stream
  was only looked up before.
- The message of an `SsfStreamException` for a call the transmitter refused no longer ends with the
  response body as it is, only with the error code and description of an error document (`err`,
  `error`, `description`, `error_description`), see Fixed.
- A SET of a poll response that fails for another reason than the expected ones, a store that
  throws for instance, no longer fails the poll: it is logged, left unacknowledged and shown by
  `SsfPoller.LastPollError` (`pollError` in the health data, which stays `Unhealthy` for it), and
  the SETs that came with it are processed. `SsfPoller.PollNowAsync()` no longer throws in that
  case.
- A poll response has to be one: a JSON object with a `sets` member that is a JSON object, empty if
  there are no SETs (RFC 8936, section 2.3), see Fixed. An answer with status `200` and an empty
  body, another document, no `sets` or a `sets` that is an array or a string fails the poll like a
  failed request, where it was taken for "no SETs" before. For a transmitter that answers a poll
  without SETs with an empty body or without `sets`, against the RFC, set
  `EasySsf:Receiver:Poll:AllowEmptyResponse=true` (`SsfPollerOptions.AllowEmptyResponse`); the first
  such answer is logged with a warning. A `sets` that is not a JSON object fails the poll in any
  case.
- The README has a section "Sizing": what limits a receiver under load and which settings change
  those limits, from the throughput of SETs and what a slow handler does to push and poll to the
  memory of the in-memory stores, the cost per request of the revocation check and several
  instances.
- The conformance tests run `release-v5.3.5` of the OpenID conformance suite (was `release-v5.3.2`),
  pinned by digest in `ConformanceSettings` of `EasySsf.Testing.Conformance`. The SSF receiver tests
  of the suite did not change between the two releases.
- A `401` from the stream management or poll endpoint is answered with a second request only when
  `ISsfTransmitterTokenProvider.GetAccessTokenAsync` returns another token after `Invalidate()`. A
  configured access token was sent twice before, to be refused twice.
- `client_secret_basic`: client id and secret are form-urlencoded before they are joined and
  Base64-encoded, as RFC 6749, section 2.3.1 requires, see Fixed. Nothing changes for credentials of
  letters, digits, `-`, `_`, `.`, `!`, `*`, `(` and `)`. An authorization server that does not decode
  the credentials, against the RFC, no longer accepts others; use
  `OAuth2:ClientAuthenticationMethod=Post` there.
- `EasySsf:Receiver:OAuth2:TokenUri` has to pass the URI policy of the transmitter like the other
  endpoints: `https`, or `http` on a loopback address, unless `AllowInsecureHttp` is set. The
  application does not start otherwise. The check is in `SsfTransmitterFactory`.
- `TestTransmitter` answers a token request with another grant than `client_credentials` with
  `400 unsupported_grant_type` (was `401`), and decodes the credentials of `client_secret_basic` as
  an authorization server does.
- `EasySsf.Receiver` and `EasySsf.Receiver.Hosting` depend on the 11.0.1 packages of
  `Microsoft.Extensions` (were 11.0.0), `EasySsf.Receiver.AspNetCore` on
  `Microsoft.AspNetCore.Authentication.JwtBearer` 10.0.16 (was 10.0.15): the patch releases that
  fix the same advisory.

### Added

- The receiver can authenticate at the token endpoint with a JWT signed with its private key,
  `private_key_jwt` (OpenID Connect Core 1.0, section 9; RFC 7523). New API:
  `ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt` for an `RSA` or `ECDsa` key, with
  `SsfClientCredentialsOptions.ClientAssertionAlgorithm` and `ClientAssertionAudience`. In the
  hosting package: `EasySsf:Receiver:OAuth2:ClientAuthenticationMethod=PrivateKeyJwt` and
  `EasySsf:Receiver:OAuth2:PrivateKeyJwt:*` (`PrivateKey`, `PrivateKeyPassword`, `KeyId`,
  `Algorithm`, `Audience`); the key is PEM, as a path or as content. A key of the curve P-256
  signs with `ES256` and is logged with a warning.
- The receiver can authenticate at the token endpoint with a JWT it is given instead of one it signs
  (RFC 7523, section 2.2), for platforms that issue a token for the workload, such as the projected
  service account token of a Kubernetes pod or the federated token of an Azure workload identity.
  New API: `ISsfClientAssertionProvider`, the interface to obtain the assertion,
  `FileSsfClientAssertionProvider`, which reads it from a file for every token request, and
  `ClientCredentialsSsfTransmitterTokenProvider.WithClientAssertion`, where the client id is
  optional. In the hosting package: `OAuth2:ClientAuthenticationMethod=ClientAssertion` with
  `OAuth2:ClientAssertion:File` or an `ISsfClientAssertionProvider` service, and the parameter
  `clientAssertionProvider` of `SsfTransmitterFactory.TokenProvider` and `Builder`.
- The receiver can authenticate at the token endpoint with its TLS client certificate instead of a
  secret, OAuth 2.0 Mutual-TLS Client Authentication (RFC 8705, `tls_client_auth` and
  `self_signed_tls_client_auth`): `ClientCredentialsSsfTransmitterTokenProvider.WithTlsClientAuthentication`
  sends `client_id` and no secret, and `OAuth2:ClientAuthenticationMethod=TlsClientAuth` needs no
  `ClientSecret`. The certificate belongs to the `HttpClient`: with the hosting package, configure
  the primary handler of the named clients `SsfReceiverDefaults.HttpClientName` and
  `PollHttpClientName`, see the README.
- A push endpoint per transmitter, next to the one for all of them.
  `EasySsf:Receiver:Push:Endpoints=PerTransmitter` makes `MapSsfPush()` give every transmitter that
  delivers by push an endpoint at the endpoint path followed by its name, `/ssf/push/default` and
  `/ssf/push/<name>`; `Both` keeps the shared endpoint as well, and `Shared`, the default, changes
  nothing. The endpoint of a transmitter checks the `ExpectedAuthHeader` of that transmitter before
  it reads the body, which the shared endpoint of a receiver with several transmitters cannot, and
  rejects a valid SET of another transmitter of the receiver with `invalid_issuer`. A name that is
  not the one of a transmitter that pushes is answered with `404`. In `EasySsf.Receiver` this is
  `SsfPushHandler.Authenticate(transmitterIssuer, authorizationHeader)` and
  `HandleAsync(transmitterIssuer, authorizationHeader, body)`; `SsfPushEndpoint.HandleForTransmitterAsync`
  is the endpoint of `EasySsf.Receiver.AspNetCore`. `MapSsfPush()` returns a builder whose
  conventions apply to all push endpoints.
- `SsfPushHandler.Authenticate(authorizationHeader)` checks the `Authorization` header of a push
  request before its body is read. The push endpoint of `MapSsfPush()` calls it first, so a caller
  without the expected header no longer makes it read a body of up to 256 KiB. `HandleAsync` checks
  the header as before, nothing changes for an endpoint that does not call the new method. With
  several transmitters the expected header depends on the issuer of the SET and the body is still
  read first.
- `SsfStreamVerification.PendingStateLifetime`, 5 minutes by default: how long the answer to a
  verification request is waited for, see Fixed, and `SsfStreamVerification.TimeProvider`, the clock
  it is measured by. No setting of the hosting package.
- `TestTransmitter.PushAuthorizationHeader(streamId)` returns the `Authorization` header the
  receiver set for a stream, which the stream configurations the test transmitter returns do not
  contain.
- `SsfPollerOptions.FlushTimeout`, 5 seconds by default: how long `SsfPoller.StopAsync` goes on
  sending pending acknowledgements, and the most one of its requests waits for the response, see
  Fixed. No setting of the hosting package.
- `SsfTransmitterBuilder.Logger` and a logger parameter of `SsfTransmitters`, for the warning about
  a part that failed to stop.
- `private_key_jwt` with the certificate of the key, for an authorization server that knows the
  client by a certificate and finds it by its thumbprint, as Microsoft Entra ID does for its
  certificate credentials. Not in easyssf for Java.
  `ClientCredentialsSsfTransmitterTokenProvider.WithCertificateCredential` takes an
  `X509Certificate2` with its private key, which need not be exportable, and sends what Entra ID
  asks for: the header `x5t#S256` with the SHA-256 thumbprint of the certificate (RFC 7515, section
  4.1.8) and `typ`, the claim `nbf`, and `PS256` as the algorithm of an RSA key unless another is
  set. In the hosting package: `OAuth2:PrivateKeyJwt:Certificate`, the certificate of the
  `PrivateKey` in PEM format, or `OAuth2:PrivateKeyJwt:CertificateStore:Thumbprint` (with
  `StoreLocation`, `CurrentUser` by default, and `StoreName`, `My`) for a certificate with its key
  in the certificate store of the operating system. Without a certificate the assertion is as
  before.
- `TestTlsIdentity` in `EasySsf.Testing` makes a key with a self-signed certificate for `localhost`
  and `127.0.0.1`, `TestSigningKey.FromCertificate` the key of a certificate for the
  `TestTransmitter`, and `TestTransmitter.LastClientAssertion` shows the assertion a client sent.
  With them `TlsClientAuth` is tested over TLS from the token request to an acknowledged SET,
  against an authorization server on Kestrel that binds the access token to the certificate
  (RFC 8705, section 3).
- `TestTransmitter` authenticates clients without a secret: `RequirePrivateKeyJwt(keys)` makes the
  token endpoint verify the assertion of `private_key_jwt` (signature, `iss`, `sub`, `aud`, `exp`,
  a `jti` it has not seen), `RequireClientAssertion(issuer, subject, keys)` one the platform issued
  for the client, which `SignClientAssertion` makes, and `ClientAuthenticationFailures` tells why a
  client was refused. With them the receiver is tested from the token request to an acknowledged
  SET with both methods.
- `TestSigningKey.GenerateEc(curve, keyId)` generates a key on P-256, P-384 or P-521, and
  `TestTransmitter.Sign` signs with `ES256`, `ES384` and `ES512`, for tests with a transmitter that
  does not sign with RSA. `TestSigningKey.Rsa` throws for such a key, `Ec` and `Curve` describe it.

### Fixed

- A polled SET whose `jti` is longer than 255 characters was delivered again for good with the
  database stores on PostgreSQL or MySQL: the SET is rejected, but the report of the rejection could
  not be kept in the acknowledgement table, whose column for the `jti` has that length, so the
  transmitter was never told. `SsfPoller` now keeps such a report in memory until a request carried
  it, whatever the acknowledgement store, for at most 100 SETs and a `jti` of up to 8192
  characters; these reports count for `MaxAckBatch` like the others. A SET beyond those bounds is
  not reported and not settled: it is logged with a warning, and a long poll waits the interval
  before it asks for it again. SQLite does not enforce the length of a column and was not affected.
- JSON text that is not Unicode, an escaped surrogate without its pair such as `"\uD800"` or bytes
  that are not UTF-8, is rejected where it is parsed. `System.Text.Json` takes such a document and
  only fails when the string is read: a pushed SET with such an `iss` was answered with `500`
  instead of `400 invalid_request`, one with such text in a claim the verifier does not read was
  accepted and failed in the handler that read it, and a polled one was never acknowledged nor
  reported, so it came back with every poll. `SsfJson.Parse` now throws a `JsonException` for such a
  document, which makes a SET `invalid_request` and fails a poll response as one that is not JSON.
- `InMemorySsfTokenRevocationStore` no longer goes through all revocations with every new one,
  which made a burst of revocations take quadratic time, seconds for some ten thousand. Expired
  revocations are removed at most once a minute, or once per `ttl` if that is shorter; they are no
  longer answered from the moment they expire, as before, and do not count for a revocation of the
  same subject that follows.
- A user event such as `CaepCredentialChange` or `RiscAccountDisabled` given to
  `SsfTokenRevocationEventHandler` in its one list of event types only revoked the access tokens of
  one session when its subject named a session next to the user. It now revokes all tokens of the
  user issued up to the event.
- The `Authorization` header of the push endpoint could end up in the log and in the health data
  (`streamRegistrationError`): the message of an `SsfStreamException` carried the response body of
  the transmitter, and a transmitter that echoes the rejected stream configuration returns the
  `authorization_header` with it.
- A changed `EasySsf:Receiver:Push:ExpectedAuthHeader` did not reach an existing stream: the
  registrar reused a stream with the desired delivery and events without sending the header, the
  transmitter went on sending the former one and every push was answered with `401`.
- A verification SET that was delivered again, after a handler failed on it or as a duplicate, was
  rejected with `invalid_state` when another verification was pending or `RejectUnrequestedState`
  was set: its state was used up by the first delivery. An answered state is now accepted again for
  the lifetime of a verification request.
- A verification request that was never answered made `SsfStreamVerification` reject every later
  verification event with another `state` as `invalid_state`, until the application was restarted.
  With several instances that is the rule rather than the exception, as the answer may be pushed to
  another instance than the one that asked. A request is now forgotten after 5 minutes, and at most
  100 are waited for at a time.
- `SsfPoller.StopAsync()` no longer fails when the acknowledgement store does, a database that is
  shutting down for instance: the flush of the pending acknowledgements is best effort, and the
  first look at the store was outside of what catches its failures. `SsfTransmitter.StopAsync()` and
  `SsfTransmitters.StopAsync()` stop every part and every transmitter whatever the one before did,
  with a warning for one that failed; a poller that failed to stop kept its stream registration and
  the transmitters after it running.
- The requests `SsfPoller.StopAsync()` sends for the pending acknowledgements are given the rest of
  its `FlushTimeout` as their timeout, for the response as a whole. They waited for the timeout of
  the `HttpClient` before, so one request a transmitter did not answer held the shutdown up for as
  long as that is: 45 seconds with the poll client of the hosting package and long polling.
- A poll endpoint that answers with something else than a poll response no longer looks healthy. A
  `200` with `{"sets": []}`, with `{}` or without a body counted as a poll that found no SETs: the
  time of the last successful poll moved on, the health check stayed `Healthy` and the metrics
  counted a success, while the transmitter delivered nothing. Such an answer now fails the poll with
  a message that names RFC 8936, shows in `SsfPoller.LastPollError` and counts as a failure. The
  acknowledgements the request carried stay pending and are sent again, as nothing tells that the
  transmitter took them. See Changed for the setting that accepts an answer without `sets`.
- `SsfPoller.StopAsync()` sends all pending acknowledgements, not only the first batch. A request
  carries at most `MaxAckBatch` of them, 1000 by default, and the flush on stop made one request, so
  with more pending the rest was lost with an in-memory store and the transmitter delivered those
  SETs again. The poller now sends batch after batch, for `FlushTimeout` at most, and stops when a
  request fails or leaves as many pending as before.
- One SET a store failed on ended the poll without an acknowledgement, and as the transmitter
  returned it with every poll, the SETs after it in the response were never handled.
- With long polling, a SET that could not be handled (a failing handler, another instance at work
  on it) made the poller send the next request at once, again and again, as the transmitter returns
  such a SET immediately. The poller now waits the interval unless a SET was acknowledged or
  reported.
- A poll whose response held only SETs that could not be handled asked for more all the same when
  the transmitter said that there was more, up to 100 requests in a row that each returned the
  same SETs. A poll now goes on fetching only after a response of which a SET was acknowledged or
  reported.
- `client_secret_basic` failed with a client id or secret that contains characters form-urlencoding
  changes (`+`, `%`, `/`, `:`, a space, ...) against servers that decode the credentials as RFC 6749
  requires, Keycloak among them.
- The `transmitter` tag of `easyssf.receiver.sets` took the `iss` of a rejected SET as it was, which
  is not verified at that point: whoever could reach the push endpoint could create a time series
  per request with made-up issuers.

## [0.8.0] - 2026-12-05

A release of maintenance, matching easyssf for Java 0.8.0: the dependencies are current, the
protocol behaviour, the API, the options and the database tables are those of 0.7.0. The packages
still target .NET 10.

### Changed

- `EasySsf.Receiver` and `EasySsf.Receiver.Hosting` depend on the 11.0.0 packages of
  `Microsoft.Extensions` (`Logging.Abstractions`, `Hosting.Abstractions`, `Http`,
  `Diagnostics.HealthChecks`, `Options.ConfigurationExtensions`; they were 10.0.14). An application
  on .NET 10 gets these versions with the packages and raises its own references to
  `Microsoft.Extensions` packages to 11.0.0 where it pins lower ones.
- `EasySsf.Receiver.AspNetCore` depends on `Microsoft.AspNetCore.Authentication.JwtBearer` 10.0.15
  (was 10.0.14).
- The ADO.NET stores are tested with Npgsql 11.0.0 and `Microsoft.Data.Sqlite` 11.0.0 (were 10.0.3
  and 10.0.14); the packages reference neither, an application brings its own provider.

## [0.7.0] - 2026-10-30

A release of hardening, matching easyssf for Java 0.7.0. The poll endpoint is held to the URI
policy of the transmitter's metadata endpoints before the access token goes to it, responses from
the transmitter are bounded, 4 MiB by default, and every stream configuration the transmitter
returns has its issuer checked, not only a created one. Stopping and starting the stream registrar
again no longer leaves a stream behind or deletes the wrong one. Java's fixes for a host name like
`127.attacker.example` passing for loopback and for the pending-acks gauge turning `NaN` needed no
counterpart: neither bug occurs in .NET.

### Security

- The poll endpoint is held to the URI policy of the transmitter's metadata endpoints before the
  access token is sent to it, whether it was configured (`EasySsf:Receiver:Poll:EndpointUrl`, checked
  at startup) or taken from the stream configuration the transmitter returned: `https`, or `http` on
  loopback addresses only, unless `AllowInsecureHttp` is set. The acknowledgements sent on stop pass
  the same check. New API: `SsfPollerOptions.UriPolicy`.
- Response bodies the receiver reads from the transmitter (metadata, JWK Set, token, stream
  configurations, poll responses) are bounded, 4 MiB by default; a larger response fails the call as
  if the transmitter were unavailable instead of being buffered. The hosting integration sets the
  limit as `MaxResponseContentBufferSize` of its HTTP clients from the new setting
  `EasySsf:Receiver:Http:MaxResponseSize`; a framework-free receiver sets it on its `HttpClient`.

### Changed

- `SsfStreamClient` checks the issuer of every stream configuration the transmitter returns, not only
  of a created one: `GetStreamAsync`, `GetStreamsAsync`, `UpdateStreamAsync` and `ReplaceStreamAsync`
  throw `SsfStreamIssuerMismatchException` as `CreateStreamAsync` did, as the SETs of a stream with
  another issuer would not verify. `SsfStreamRegistrar` deletes a stream it created with the wrong
  issuer, as before, and leaves an existing one alone; it fails without retrying either way.

### Fixed

- A SET the poll response lists under a key other than its `jti` (RFC 8936, section 2.4) is reported
  to the transmitter as `invalid_request` under that key instead of being handled and acknowledged
  under a key that is not its own. New API: `SsfSetClaims.UnverifiedJti`.
- `SsfStreamRegistrar.StopAsync()` and `Start()` no longer leave a stream behind or delete the wrong
  one. A registration that completes after `StopAsync()`, because its `HttpMessageHandler` did not
  observe the cancellation, publishes nothing and deletes a stream it created on the way if the
  registrar deletes on shutdown; if the registrar was started again meanwhile, it leaves that stream
  to the new registration, which adopts it if it finds it and deletes it once it publishes another
  one; a stream whose deletion is under way is not adopted. A publication in progress completes
  before `StopAsync()` goes on, and `StopAsync()` deletes only a stream published since the last
  stop, not again the one a previous stop deleted. `StopAsync()` logs a warning when the
  registration is still running after `StopTimeout` (new, 5 seconds by default).
- The conformance tests start again on GitHub's current Ubuntu runners: their MongoDB is 9.0.4 now,
  pinned by digest. MongoDB 8.0 and newer exit at startup on a Linux kernel from 6.19 up to 7.0.13,
  and before 9.0.4 they took Ubuntu's 7.0 kernels for 7.0.0 (SERVER-121912, SERVER-131779), so the
  suite found no database and the conformance run failed since the runner image of 2026-10-18.

## [0.6.0] - 2026-10-12

The release of 0.6.0-alpha.1 under the version of the Java library it matches; the code is the
same. The README shows the `PackageReference` of every package.

## [0.6.0-alpha.1] - 2026-10-12

The first release: a receiver for the OpenID Shared Signals Framework 1.0 with CAEP, RISC and SCIM
Events, as a framework-free .NET library with hosting, ASP.NET Core and ADO.NET integrations and
an in-process test transmitter. Six packages under the reserved prefix `EasySsf`, targeting
`net10.0`, trim- and AOT-safe except where noted. Experimental: a minor version may break the API.

### Added

- `EasySsf.Core`: the vocabulary of the protocol. Security Event Tokens, the event types of SSF,
  CAEP, RISC and SCIM Events (RFC 9967) by URI and by alias (and your own), subjects with every
  RFC 9493 identifier format, the members of complex subjects and the `scim` format, transmitter
  metadata and stream configurations, and the typed `SsfCaepEvent`, `SsfRiscEvent` and
  `SsfScimEvent`, all as immutable records over `System.Text.Json` elements, with no
  reflection-based serialization.
- `EasySsf.Receiver`: SET verification with `Microsoft.IdentityModel.JsonWebTokens` (`RS256` by
  default, any asymmetric algorithm by configuration, RSA keys of at least 2048 bits), a JWK Set
  cache that refetches on an unknown key, rate limited; push delivery (RFC 8935) with the error
  codes of the specification, polling (RFC 8936) with short and long polling, acknowledgements
  kept until delivered and `Retry-After` backoff; stream management with discovery from
  `.well-known/ssf-configuration` and a background registrar with retries; de-duplication by `jti`
  with a lease that an instance renews while its handlers run, so a handler may take longer than
  the lease; issuer-scoped token revocation and session termination; several transmitters routed
  by issuer; handlers, generic and per event family; metrics with `System.Diagnostics.Metrics`
  under the Java library's names.
- Strict by default: the top-level `sub_id` of SSF 1.0 is required
  (`SubjectCompatibilityMode.Legacy` accepts transmitters following earlier drafts), verification
  events must name the stream, subject members a transmitter declares critical must be understood
  by the application, transmitter issuers and endpoints must use `https` (`AllowInsecureHttp` for
  development), and a receiver has to know the audience of its SETs: without `ExpectedAudience`
  and without a stream of its own it refuses to start unless `SetValidation:AllowAnyAudience` says
  so, and a SET that arrives before the stream is known is left for redelivery.
- `EasySsf.Receiver.Hosting`: options bound from `EasySsf:Receiver` with the configuration binding
  source generator, `AddSsfReceiver()`, `SsfTransmitterFactory`, options validation on startup,
  the hosted service that registers the stream and polls, and a health check.
- `EasySsf.Receiver.AspNetCore`: `MapSsfPush()`, the push endpoint; `AddSsfTokenRevocation()`,
  which rejects the access tokens of a revoked session or user in a JwtBearer scheme, and
  `AddSsfSessionRevocation()`, which signs such a principal out of a cookie scheme on its next
  request. Revocations are remembered for `Revocation:Ttl`, a day by default, and the cookie hook
  refuses a cookie lifetime longer than that.
- `EasySsf.Receiver.Data`: the processed-SET, revocation and poll-acknowledgement stores on
  ADO.NET, plain SQL over `ISsfDbOperations` with the tables of the Java library, migrations, a
  cleanup service; tested on SQLite and PostgreSQL.
- `EasySsf.Testing`: `TestTransmitter`, an in-process transmitter that signs SETs, serves its JWK
  Set and metadata, issues tokens and emulates stream management and polling through an
  `HttpMessageHandler`, for the tests of a receiver.
- Examples against Keycloak (a resource server and an OIDC client) and a SCIM provisioning
  example; the conformance harness and the receiver under test, with which the receiver passes the
  SSF 1.0 and CAEP Interoperability Profile receiver plans of release 5.3.2 of the OpenID
  conformance suite with push and poll delivery. Both are built with the solution and not
  published.

[Unreleased]: https://github.com/easyssf/easyssf-dotnet/compare/v0.9.0...HEAD
[0.9.0]: https://github.com/easyssf/easyssf-dotnet/compare/v0.8.0...v0.9.0
[0.8.0]: https://github.com/easyssf/easyssf-dotnet/compare/v0.7.0...v0.8.0
[0.7.0]: https://github.com/easyssf/easyssf-dotnet/compare/v0.6.0...v0.7.0
[0.6.0]: https://github.com/easyssf/easyssf-dotnet/compare/v0.6.0-alpha.1...v0.6.0
[0.6.0-alpha.1]: https://github.com/easyssf/easyssf-dotnet/releases/tag/v0.6.0-alpha.1
