# easyssf-dotnet for coding agents

Read this first. This file holds what is not obvious from the code: what the repository is, how
it relates to the Java original, the conventions it follows, and the commands that matter. A
project with rules of its own has an `AGENTS.md` of its own; the closest one applies.

## What this is

.NET building blocks for the OpenID Shared Signals Framework (SSF 1.0) with CAEP, RISC and SCIM
Events (RFC 9967): a framework independent **receiver** library with its hosting, ASP.NET Core
and database integrations, and an experimental **transmitter** that is not published. A receiver
verifies Security Event Tokens (SETs, RFC 8417) a transmitter
pushes (RFC 8935) or it polls (RFC 8936), de-duplicates them, manages its stream at the
transmitter and hands the events to handlers. The code sits in the authentication path of its
users, so correctness of verification beats convenience everywhere. Only the receiver is
released. Apache-2.0. Status: experimental, on NuGet.org since `0.6.0`; the version follows
the Java library (`0.7.0-alpha.N` while Java is at `0.7.0-SNAPSHOT`, see `Directory.Build.props`),
and below 1.0 a minor version may break the API.

This is a port of [easyssf for Java](https://github.com/easyssf/easyssf). The Java code is the
reference for protocol behaviour, names and tests; a local checkout is expected at `../easyssf`.
Its `AGENTS.md` conventions apply here unless this file says otherwise. Do not use the source of
`Abblix.SharedSignals` as a reference: its license forbids using the source to build a competing
product. Work from the Java code and the specifications.

SDK 10.0.401 (`global.json`), target `net10.0`, solution `EasySsf.slnx`. Projects, in dependency
order:

| Project | Holds | Depends on |
|---|---|---|
| `src/EasySsf.Core` | The vocabulary: SETs, subjects, event types, the typed CAEP, RISC and SCIM events, stream configuration, transmitter metadata, as immutable records over `JsonElement`; and in `EasySsf.Core.Data` what the database stores of both sides run on: `ISsfDbOperations`, `DataSourceSsfDbOperations`, `DbSsfMigrator` with the version table, `DbSsfScripts`, `DbSsfKeys` | BCL only |
| `src/EasySsf.Testing` | `TestTransmitter`, an in-process transmitter that signs SETs, serves its JWK Set and metadata, issues tokens (to a client with a secret, a signed assertion or an assertion of its platform) and emulates stream management and polling through an `HttpMessageHandler`; `TestSigningKey` and `TestTlsIdentity` for keys and self-signed certificates | Core |
| `src/EasySsf.Receiver` | The receiver without a framework: verification, de-duplication, push and poll, stream management, transmitter assembly, handlers (generic and per event family), the revocation store and session termination, metrics | Core, `Microsoft.IdentityModel.JsonWebTokens`, `Microsoft.Extensions.Logging.Abstractions` |
| `src/EasySsf.Receiver.Hosting` | Options bound from `EasySsf:Receiver`, `AddSsfReceiver()`, `SsfTransmitterFactory`, options validation, the hosted service and the health check | Receiver, `Microsoft.Extensions.Hosting.Abstractions`, `.Http`, `.Options.ConfigurationExtensions`, `.Diagnostics.HealthChecks` |
| `src/EasySsf.Receiver.AspNetCore` | `MapSsfPush()`, the push endpoints, shared and per transmitter; `AddSsfTokenRevocation()` and `AddSsfSessionRevocation()`, the JwtBearer and cookie hooks | Hosting, `Microsoft.AspNetCore.App`, `Microsoft.AspNetCore.Authentication.JwtBearer` |
| `src/EasySsf.Receiver.Data` | The database stores (processed SETs, revocations, poll acknowledgements) in plain SQL over `ISsfDbOperations`, `DbSsfSchema` with the SQL and the numbered migrations, `AddDatabaseStores()`, the cleanup hosted service | Hosting, `System.Data.Common` |
| `src/EasySsf.Transmitter` | EXPERIMENTAL, a proof of concept as in the Java repository, `IsPackable=false`: a transmitter in memory (metadata, stream management, fixed token and RFC 9068 access tokens, signing, outbox with push and poll, stream generations, subject registrations asked from the subject, receiver registrations, secret store, metrics, tracing, outbox and stream administration, inactivity timeouts, the legacy profile of the drafts), its own `README.md` says what it does and does not; neither the receiver nor the core may depend on it | Core, `Microsoft.Extensions.Logging.Abstractions` |
| `src/EasySsf.Transmitter.Hosting` | EXPERIMENTAL, `IsPackable=false`: options bound from `EasySsf:Transmitter`, `AddSsfTransmitter()`, options validation, the hosted service that delivers and registers the receivers of the configuration, metrics, the health check; no web stack, for a worker as well | Transmitter, `Microsoft.Extensions.Hosting.Abstractions`, `.Http`, `.Options.ConfigurationExtensions`, `.Diagnostics.HealthChecks` |
| `src/EasySsf.Transmitter.AspNetCore` | EXPERIMENTAL, `IsPackable=false`: `MapSsfTransmitter()`, `MapSsfTransmitterOutbox()` for operators, the secret store on Data Protection | Transmitter.Hosting, `Microsoft.AspNetCore.App` |
| `src/EasySsf.Transmitter.Data` | EXPERIMENTAL, `IsPackable=false`: the stores of the transmitter in plain SQL (`DbSsfStreamStore`, `DbSsfStreamSubjectStore`, `DbSsfReceiverRegistrationStore`, `DbSsfOutboxStore`, `DbSsfTransmitterLock`), every statement a member of `SsfTransmitterDbStatements` with what differs between databases in `SsfDbDialect`, `DbSsfTransmitterSchema` with the scripts of the Java `easyssf-transmitter-jdbc` and their migrations in `schema/` | Transmitter (Core has `ISsfDbOperations` and the migrator) |
| `src/EasySsf.Testing.Conformance` | The conformance harness: the suite in Testcontainers, its API client, the receiver plans, the scenarios a receiver plays (`ConformanceRun`), the expected outcome per module and `ConformancePlanRunner` | Receiver, Testcontainers |
| `tests/EasySsf.Conformance.Receiver` | The receiver under test for the suite, an ASP.NET Core application (`CtsApplication`) with the `/cts/*` control endpoints and `/ssf/push`; also runs by hand against a local suite | Testing.Conformance, ASP.NET Core |
| `tests/EasySsf.Conformance.Transmitter` | The transmitter under test for the transmitter plans of the suite, an ASP.NET Core application (`CtsTransmitterApplication`) with `AddSsfTransmitter()` and `MapSsfTransmitter()`, trust in the certificate of the suite for its pushes and CAEP events it publishes when a verification is asked for | Testing.Conformance, Transmitter.AspNetCore |
| `examples-receiver/` | A resource server and an OIDC client against Keycloak (`keycloak/compose.yaml`, realm `ssf-demo`) and a SCIM provisioning example with the in-process `TestTransmitter`; not published, built with the solution | AspNetCore, Hosting, Testing |
| `examples-transmitter/` | A transmitter on its own (SQLite stores, a signing key that is kept, push headers encrypted), a relay that is a receiver of it and a transmitter for its services, and a transmitter for the events of a draft profile (OpenID WISE) that the library has no constants for; no Docker; not published, built with the solution | Transmitter.AspNetCore, Transmitter.Data, Receiver.Hosting |
| `tests/EasySsf.*.Tests` | xUnit tests, ported from the Java modules; the AspNetCore tests start Kestrel on a random port, the Data tests run on SQLite files and, opted in, PostgreSQL, MySQL and MariaDB in Docker | the project under test, Testing |

New protocol behaviour goes into `EasySsf.Receiver`, new vocabulary into `EasySsf.Core`, framework
code only into the Hosting, AspNetCore and Data projects. The transmitter is split the same way:
what a host needs without a web stack goes into `EasySsf.Transmitter.Hosting`, which must not
reference ASP.NET Core (`HostingPackageBringsNoWebStack`), and only what maps endpoints or needs
the framework into `EasySsf.Transmitter.AspNetCore`.

## Porting

- The Java module maps to the project, the Java package to the namespace: `org.easyssf.core.event`
  is `EasySsf.Core.Event`, `org.easyssf.receiver.set` is `EasySsf.Receiver.Set`. Folders follow
  namespaces (`dotnet_style_namespace_match_folder`).
- Port a Java type with its tests, the negative tests (the SET that must be rejected) before the
  positive ones, and keep the test names as sentences so that the two suites can be compared.
- When the Java code and this file disagree on a .NET matter (naming, async, JSON model), this
  file wins; on a protocol matter, the Java code and the specification win.

## Build and test

```sh
dotnet build                                    # warnings are errors in src/, AOT analysis on
dotnet test                                     # all tests
dotnet test tests/EasySsf.Receiver.Tests        # one project
dotnet test --filter "FullyQualifiedName~JwtSsfSetVerifierTests"
dotnet format --verify-no-changes               # formatting per .editorconfig
```

- Package versions live in `Directory.Packages.props` (central package management): a
  `PackageReference` names no version, a new package gets a `PackageVersion` entry there, and the
  `Microsoft.Extensions.*` and `Microsoft.AspNetCore.*` packages move together to the same patch.
- `src/Directory.Build.props` sets `TreatWarningsAsErrors`, `IsAotCompatible`, XML documentation
  and the NuGet metadata (project and repository URL, tags, the README, symbols with Source Link)
  for the libraries; every library project sets its own `Description`. An `IL2026`/`IL3050` error means a reflection-based or
  dynamic-code path crept in; fix the code, do not suppress the warning.
- The tests need no network and no Docker: `TestTransmitter` answers in-process and the Data
  tests use SQLite files. `EASYSSF_DATABASE_TESTS=true dotnet test tests/EasySsf.Receiver.Data.Tests`
  runs them on PostgreSQL, MySQL and MariaDB as well, in Testcontainers containers (Docker required;
  CI does this in the `database` job). The database tests are `[Theory]`s over `TestDatabase.All`,
  which lists these cases only when the variable is set, so nothing is skipped or filtered. Run them when the
  SQL or the schema changes, and say so.
- The conformance plans (`tests/EasySsf.Conformance.Tests`, the four `...ReceiverConformanceTests`
  classes) are `[ConformanceTheory]`s, skipped unless `EASYSSF_CONFORMANCE_TESTS` is set; with it,
  the suite starts in Docker at `https://localhost:18443` and the modules of a plan are discovered
  from it when the tests are collected. Minutes per plan, and more than the ten minutes of a single
  command for all four: run only the plan that covers the behaviour
  you changed (`--filter "FullyQualifiedName~CaepInterop10PushReceiverConformanceTests"`) and report
  the suite's result, not only the xUnit outcome. The suite images are named in one place,
  `ConformanceSettings`, pinned by digest; a module that fails prints the suite's failures and
  warnings, the receiver's log and a link to the suite's log page. Start from the suite log, the
  receiver is usually right. The tests of the harness against the `TestTransmitter`
  (`ConformanceRunLocalTransmitterTests`) need no Docker and run always.
- **The transmitter plans** (the four `...TransmitterConformanceTests` classes, same variable) run
  the suite as the receiver against `tests/EasySsf.Conformance.Transmitter`, which is started anew
  for every module on `CTS_TRANSMITTER_PORT` (9445). Run the plan of the delivery you changed
  (`--filter "FullyQualifiedName~Ssf10PollTransmitterConformanceTests"`). A module has to end
  `PASSED`; on macOS alone the warning that the transmitter takes no connection with TLS 1.3 is
  accepted, as a .NET server cannot there (`TransmitterConformancePlanRunner.Accepts`), so a run
  on macOS says less than one on Linux: say which it was. `TransmitterConformanceLocalTests` need
  no Docker and run always. The harness (`EasySsf.Testing.Conformance`) does not reference
  `EasySsf.Transmitter`; only the transmitter under test does.
- **Options bind from configuration with the binding source generator**
  (`EnableConfigurationBindingGenerator`), so the Hosting package stays AOT-safe. Binding adds to
  a list instead of replacing it, so a list setting with a default starts empty and an
  `Effective...` property resolves the default (`EffectiveAcceptedAlgorithms`,
  `EffectiveEventsRequested`, `EffectiveUnderstoodSubjectMembers`). Never give a bound list a
  non-empty default. Configuration keys are PascalCase with colons (`EasySsf:Receiver:Poll:Interval`)
  and messages name them that way; `SsfTransmitterFactory.Prefix(name)` builds the prefix.
- **Services registered before `AddSsfReceiver()` win** (`TryAdd`): a store, metrics or ack store
  of the application replaces the default. An integration that brings stores of its own, like the
  Data project, uses `SsfReceiverBuilder.ReplaceDefaultStore`, which replaces only the stores the
  receiver registered by default. The parts of a transmitter are not services; replace them with
  an `ISsfTransmitterCustomizer`.
- **No store has SQL of its own.** Every statement of the stores of the receiver is a virtual
  member of `SsfReceiverDbStatements`, with its parameters documented in order, as
  `SsfReceiverJdbcStatements` of the Java library; a store is given the statements and runs
  nothing else (`StoresRunTheStatementsOfAnInstallationAndNoOther`). A new statement is a new
  member there, never a string in a store. What creates and checks the tables is `DbSsfSchema`.
- **The database stores are plain SQL** over `ISsfDbOperations`: `?` placeholders in the order of
  the arguments, `VARCHAR`/`BIGINT`, timestamps as milliseconds since the epoch, no vendor syntax;
  a result limit goes through `QueryAsync(sql, maxRows, ...)` (the reader stops), never `LIMIT`,
  `TOP` or `FETCH FIRST`. `schema.sql` is the current schema and has to run unchanged on SQLite,
  PostgreSQL, MySQL and MariaDB (the Java library shares the tables and the version table, keep
  them and the scripts identical). The schema has numbered versions since 0.10.0: a schema change
  ships `migration/V<n>__<topic>.sql`, with a variant `V<n>__<topic>.<database>.sql` where the SQL
  of a database differs (`mysql`, `mariadb`, see `DbSsfScripts.Database`), and its name at the end
  of `DbSsfSchema.VersionedMigrationScripts`; a script is never changed once it is released, what
  changes later is one more. `DbSsfSchema.MigrateAsync` applies them and notes them in
  `EASYSSF_SCHEMA_VERSION` under the component `receiver`; what depends on the tables a node finds
  belongs into the applier of `DbSsfMigrator.MigrateAsync`, never before the call, or two nodes
  that start together take each other's new tables for old ones. `V0_1_0` to `V0_4_0`
  (`DbSsfSchema.Migrations`) and the `*Upgrades` lists are the way from the first release to
  version 1 and get no new entries. `MigrationsAreReadFromTheNumberedScriptsAndAreWhatTheStoresCreate`
  and `MigrationScriptsLeadToTheCurrentSchema` check that the scripts end at the current schema.
- **Identifiers in a table are compared exactly**: case, accents, trailing spaces, code point for
  code point (RFC 7519, section 4.1.7). MySQL and MariaDB do not by default, so a table of the
  stores gets `DbSsfSchema.ExactIdentifierStatements` when it is created, a store checks its table
  in `PrepareTableAsync` (`RequireExactIdentifiersAsync`) and refuses one that does not, and a
  table that exists is reported, never rebuilt on the side. A new table with an identifier column
  joins `ExactIdentifierStatements`, `schema-mysql.sql`, `schema-mariadb.sql` and the probe, and a
  test of it runs on MySQL and MariaDB (`EASYSSF_DATABASE_TESTS`). An identifier a column cannot
  keep is kept as a SHA-256 under a `KIND` of its own (`DbSsfTokenRevocationStore`), text for a
  person goes through `SsfUnicode.Storable`. `DbSharedReceiversTests` is the place for
  multi-instance scenarios (two pollers, one database). Microsoft SQL Server ignores trailing
  spaces in every collation: there a store writes an identifier through `DbSsfIdentifiers.Stored`,
  with `|` behind it, and reads one through `Read`; a new statement with an identifier does the
  same. Oracle Database and SQL Server are two more cases of `TestDatabase.All`, for the stores of
  both sides, on a database somebody started (`EASYSSF_EXTERNAL_DATABASE_TESTS=true` builds the
  tests with the drivers, `EASYSSF_TEST_SQLSERVER` and `EASYSSF_TEST_ORACLE` say where); never
  start those databases without being asked to, running them takes accepting a license. A test
  that reads a table itself writes an identifier with `TestDatabase.Stored` and reads one with
  `Read`, creates a table with `Create...Table(prefix, productName)`, and returns early where
  `HadTablesBeforeTheSchemaHadVersionsOn` says the database had no tables of an earlier release.
  A change of the SQL or of the schema is run on these two as well when they are at hand, and
  the report says whether it was.
- **A transmitter speaks for its own issuer only**, and for the `SubjectIssuers` it is given: a
  handler that acts on users, sessions or tokens checks `SsfEventContext.SubjectIssuers` and ignores
  a subject of another issuer. The signature of a SET proves who sent it, not that the sender is
  responsible for the subject. The issuer of a SET that was rejected is not verified either: it
  only becomes a metric tag or anything else that is kept if `ISsfSetVerifier.KnowsIssuer` says so.
- **JSON from outside is parsed with `SsfJson.Parse`**, never with `JsonDocument.Parse`: it rejects
  text that is not Unicode (an escaped surrogate without its pair, bytes that are not UTF-8), which
  `System.Text.Json` only notices when the string is read, with an `InvalidOperationException`
  wherever that is. What `SsfJson.Parse` returned can be read without that. The one place that
  reads such text on purpose is the poller: a SET listed under a `jti` that is not Unicode has to
  be reported under that `jti`, so the poll response is read member by member with
  `SsfUnicode.ReadText` and the request is written with `SsfUnicode.ToJsonString`. Text for a
  person that goes to a store or a log goes through `SsfUnicode.Storable`.
- **What a receiver asks of a stream is an `SsfStreamRequest`**, what a transmitter answers an
  `SsfStreamConfiguration`. Members a transmitter defines for itself are additional properties of
  the request and of its delivery, held as `JsonElement`s; a property that is `null`, in C# or
  in JSON, is one that is not there, as SSF gives JSON `null` no meaning. `Satisfies` decides whether an existing stream will do.
- **What a receiver demands of a SET beyond its validity is an `ISsfSetPolicy`.** The hosting
  package applies the policies to the verifier a transmitter ends up with, after the customizers
  (`SsfSetPolicies.Apply`); a verifier never loses a policy by that.
- **A configuration key cannot hold a URI** (`:` separates its parts). Settings keyed by event type
  (`EventActions`, `SetValidation:EventMaxAge`) take aliases and families, read with
  `SsfEventTypes.ResolveName` so that the case an environment variable loses does not matter, and
  a key that is no event type fails the start.
- **A statement of the outbox is checked against a large outbox.** `OutboxQueryPlanTests`
  (`EASYSSF_DATABASE_PERFORMANCE_TESTS=true`, Docker, about two minutes, run by no build) loads
  200000 entries and fails if a statement a look through the outbox runs reads the whole table on
  PostgreSQL, MySQL or MariaDB, or is expected to read more than a fifth of it on the latter two. Run it when such a statement or an index changes, add a new
  statement of a look to it, and say so. Every index of the outbox begins with `KIND`: a
  statement names the kind, and a value that is compared with a `*_KEY` column goes through
  `SsfDbDialect.KeyParameter`, or PostgreSQL uses no index for it.
- **A statement that looks through the outbox does not wait for a transaction of the
  application.** A SET that was queued in a `TransactionScope` is a row that is locked until the
  scope ends. A query for entries of a kind, a stream or a status names its table with
  `SsfTransmitterDbStatements.OutboxRead`, which passes over locked rows on SQL Server, and a look
  changes entries it found by their `ID`, never by an `UPDATE` or `DELETE` that searches for the
  ones that wait, which stops at such a row on MySQL and MariaDB.
  `SetPublishedInATransactionOfTheApplicationIsQueuedWithIt` holds a look to that on every
  database.
- **The SQL of the transmitter stores lives in one place**, `SsfTransmitterDbStatements`: a store
  holds no statement of its own, a new statement is a virtual member there with its parameters
  documented in order, and what differs between databases goes through `SsfDbDialect`. An insert
  that may meet its row goes through `InsertIgnoringDuplicates`, and the store takes "no row
  changed" and `SsfDbDuplicateKeyException` for the same: PostgreSQL gives up the transaction of
  the caller on a statement it refuses. A store in memory and its store on a database are tested
  as one contract, in one theory over `TestDatabase.All`.
- **When a receiver was seen is written on its own.** `ISsfStreamStore.TouchAsync` writes
  `SsfEventStream.LastActivityAt` and nothing else, and `SaveAsync` of a stream that is there
  never sets it back (`DbSsfStreamStore` does not write the column in `StreamUpdate`): a change of
  a stream and a poll of its receiver at the same moment must not undo each other. What counts
  as activity goes through `SsfTransmitter.StreamOfAsync`, which every call of a receiver for its
  stream passes; what the application does with a stream (`StreamAdministration`) is none.
- **The endpoints that need a token permit no other origin.** Only the metadata and the JWK Set
  answer CORS (`SsfTransmitterEndpoints.PublicDocument`), with `*` and never with credentials. A
  new endpoint a receiver authenticates for gets no CORS header, and in ASP.NET Core no mark of a
  public document, so that `IsolateFromApplicationCors()` shuts it off from a policy of the
  application.
- **A push tells its receiver nothing of a trace.** `HttpClient` puts `traceparent` of
  `Activity.Current` on every request, so `SsfTransmitter.SendAsync` calls the pusher with no
  current activity unless the registration of the receiver says `TracePropagation`. A new call
  out of the transmitter to a receiver goes the same way. The activities are those of
  `SsfTransmitterTracing`; a test that listens (`ActivityListener`) listens for the whole process,
  so it looks at the activities of an issuer of its own, and the tests that listen are in one
  class.
- **A test class disposes with `IAsyncLifetime`.** xUnit 2 does not call `DisposeAsync` of a
  class that is only `IAsyncDisposable`.
- **The transmitter is a proof of concept** (`src/EasySsf.Transmitter`, `IsPackable=false`).
  Nothing in `EasySsf.Core`, the receiver packages or `EasySsf.Testing` references it; its tests
  may reference the receiver. Keep its README's "Limits" true when it changes.
- **A transmitter is one issuer, and so is each of its stores.** Several transmitters, one per
  tenant, go into `SsfTransmitters` and behind one `SsfTransmitterEndpoints`, which reads the
  issuer off the URL of a request and asks the `ISsfTransmitterResolver` for that one. Other than
  in Java, a store does not take the issuer with every call: it is made for one
  (`new DbSsfStreamStore(db, issuer)`), so nothing that serves several tenants hands two
  transmitters the same store. Whoever calls an authenticator names the transmitter that is
  called (`SsfAuthenticationRequest.Issuer`). The hosting package registers the transmitter of
  the configuration in an `SsfTransmitters` and binds the receivers of the configuration to its
  issuer (`ForIssuer`); `UseSsfTransmitters()` answers for whatever transmitter is known when a
  request comes, and adds no route per tenant.
- **The outbox is one for entries of any kind, and the SETs are two of them.** An
  `SsfOutboxDrainer` delivers the entries of one kind with its `ISsfOutboxDeliveryHandler` and
  records what the `SsfOutboxResult` says; the push of the transmitter is the handler of
  `SsfOutboxKinds.Push`, and nothing of the delivery loop is in `SsfTransmitter`. What is about
  the SETs of a stream in `ISsfOutboxStore` (waiting, pending, hold, release, retarget, discard,
  the counts) passes over an entry of another kind, in every store, and a path a receiver reaches
  asks for `IsSet`: a receiver is never handed or lets go of an entry of the application.
  `EntryOfTheApplicationIsNoneOfTheSetsOfAStream` holds the stores to that. A handler that throws
  is an attempt that failed, quoted by its type only. A kind is kept in lower case
  however it is written, and is letters of ASCII, digits and `. _ -` (`SsfOutboxKinds.Of`), as a
  database may compare `KIND` without regard to case, accents or trailing spaces: everything that
  takes a kind goes through there, a store for every kind it is given or asked for. An entry a look was handed is that
  look's until it writes it back: a pause, a change of the delivery, a poll and the age limit
  leave it alone, in the store in memory as on a database
  (`EntryALookHoldsIsLeftToThatLookWhenItsStreamIsPausedOrPolled`).
- **A Java collection idiom is not its .NET look-alike.** `ConcurrentHashMap.values().removeIf`
  removes the entry it tested; finding keys in a `ConcurrentDictionary` and removing them by key
  removes whatever is there by then. Remove the entry that was seen
  (`TryRemove(KeyValuePair)`), or hold a lock. A store that several threads write gets a test with
  several threads.
- **What a store cannot keep still has to be answered.** The database tables bound what they keep
  (`JTI VARCHAR(255)`), SQLite does not enforce it and PostgreSQL does: a test of such a limit runs
  on PostgreSQL (`EASYSSF_DATABASE_TESTS`), and a SET beyond the limit is rejected and reported, not
  left to be delivered again.
- **Secrets stay out of messages**: an exception message, a log line or a health detail never
  carries a response body of the transmitter as it is, a private key or an `Authorization` header;
  `SsfReceiverConfigurationException` takes `null` as the value of a setting that is a secret.
- **The `TestTransmitter` sees no TLS handshake**, it is an `HttpMessageHandler`. What needs one, the
  client certificate of `TlsClientAuth`, is tested with Kestrel in front of it
  (`MutualTlsClientAuthenticationTests`). A test that writes to the certificate store of the
  operating system returns early on macOS, where that is the keychain of the user; it runs on Linux
  and Windows in CI.
- **Authentication hooks are options extensions** (`UseSsfTokenRevocation()` on `JwtBearerOptions`,
  `UseSsfSessionRevocation()` on `CookieAuthenticationOptions`) that chain the existing event
  handler, plus `AddSsf...()` service extensions that apply them with `PostConfigure` so the
  application's own configuration runs first. Cookies are stateless: the cookie hook rejects a
  revoked principal when it is presented; `ISsfSessionTerminator` is for server-side sessions.
  Tests that log in several users must use an `HttpClient` with `UseCookies = false`, or the
  cookie container sends the last cookie with every request.
- **Background work is `Task`-based.** Poller and registrar run on `Task.Run` with a
  `CancellationTokenSource`; `Start()` is synchronous, `StopAsync()` cancels and awaits. Tests of
  background behaviour use `Eventually.UntilAsync` / `DuringAsync` (the Awaitility of this repo)
  and keep waits short. A `TimeProvider` paces delays where a test needs to control time.
- Formatting follows `.editorconfig` (4 spaces, file-scoped namespaces, braces on their own line,
  `System` usings first, usings grouped). Run `dotnet format` rather than formatting by hand.

## Code conventions

- **Names.** Public types keep the `Ssf` prefix of the Java code (`SsfSubject`, `SsfEventToken`),
  interfaces get `I` (`ISsfSetVerifier`, `ISsfEventHandler`). Vendor names of the Java code are
  replaced by what the type does (`NimbusSsfSetVerifier` is `JwtSsfSetVerifier`). Tests are
  `<Type>Tests`, methods are sentences in PascalCase (`RejectsSetSignedWithUnknownKey`).
- **Value objects are `sealed record`s**, immutable. Raw claims, event payloads and subjects are
  `JsonElement`s, cloned so that they outlive their document; typed accessors sit on top.
  Collections are copied and exposed read-only, in the order received. Equality compares
  `JsonElement`s with `JsonElement.DeepEquals`. Builders (`SsfSubjectIdentifiers`) return
  `JsonObject`s and deep-clone nodes they compose, because a node has one parent.
- **No reflection-based serialization.** `System.Text.Json` through `JsonDocument`,
  `Utf8JsonWriter` and `JsonNode` only; no `JsonSerializer.Serialize<T>` over user types. The
  libraries must stay trim- and AOT-safe.
- **Async everywhere.** Verifier, handlers, stores and HTTP are `...Async(..., CancellationToken)`.
  `TimeProvider` replaces `Clock`; tests drive it by hand.
- **Configuration objects, not setters.** Java setters become options types
  (`SsfSetVerifierOptions`), read when the work is done, so a change takes effect for the next
  SET.
- **HTTP** takes an `HttpClient`; tests swap the `HttpMessageHandler`. Logging is `ILogger`,
  metrics are `System.Diagnostics.Metrics` with the Java names (`easyssf.receiver.sets`,
  `.events`, `.poll`).
- **Nullable reference types are on.** A lenient Java `from(...)` that returns `null` returns a
  nullable here; argument checks use the BCL throw helpers (`ArgumentNullException.ThrowIfNull`,
  `ArgumentException.ThrowIfNullOrWhiteSpace`).
- **Protocol facts carry their source.** XML docs and comments cite the specification and section
  (`SSF 1.0 8.1.4.1`, `RFC 9967, section 2.4`) and name the real-world deviation they tolerate
  (`// CAEP defines seconds since epoch, some transmitters send milliseconds`). A reader must be
  able to check a rule against the spec.
- **Event types are URIs; aliases are a convenience.** `SsfEventTypes` maps aliases such as
  `CaepSessionRevoked` to URIs and back; everything that takes an event type accepts both and
  resolves with `SsfEventTypes.Resolve`. A new event family gets constants, aliases registered in
  the static constructor, and a mention in the class documentation. A new event of CAEP or RISC
  also gets a member of `SsfCaepEventKind`/`SsfRiscEventKind` (before `Other`), a row in the
  `...Kinds` static class, an `On...Async` method of the handler, and a line in the two
  `DispatchesEveryKindToItsMethod` tests.
- **A list of event types an application writes takes the name of a family**
  (`SsfEventTypes.ResolveAll`: `EventsRequested` of a request that is built, `EventsSupported`,
  the `Events` of a registration); what a peer sent is event types and is read with `Resolve`
  (`SsfStreamRequest.Parse`). `EasySsf:EventFamilies` is read, not bound, as a family is its
  namespace or a section: a `//` comment does not go into that section.
- **A family of event types is registered, not enumerated.** `SsfEventFamily` has constants for
  the specifications that are final and `Register(name, namespace)` for any other; a profile that
  is a draft (OpenID WISE) gets no constant, as its namespace may change. Families and aliases are
  static state of the process: a test registers under a name of its own, never under one another
  test uses, and never expects one to be absent that it did not make up. What both sides of an
  application share is in `SsfSettings`, which each hosting package binds from `EasySsf` with an
  `SsfOptions` of its own, as neither depends on the other.
- **Enums carry no data.** Where a Java enum has fields (`SsfCaepEventKind.eventType()`), the C#
  enum is plain and a static class of the plural name (`SsfCaepEventKinds`) holds the extension
  methods and the `Of(...)` lookup.
- **Strict by default, lenient by configuration.** The receiver rejects what the specification
  forbids (`invalid_request`) and tolerates older drafts or known transmitter quirks only behind
  an explicit mode (`SubjectCompatibilityMode.Legacy`), each documented. The SSF error codes
  (`invalid_request`, `invalid_key`, `invalid_issuer`, `invalid_audience`) are decided by our
  code, not by the JWT library; a key that is unknown is `invalid_key`, keys that cannot be
  fetched are `SsfTransmitterUnavailableException`.
- **Handlers are idempotent** and a SET that any handler fails on is delivered again. State that
  must survive a restart belongs in a store interface with an in-memory and an ADO.NET
  implementation.
- Every public type and member of `src/` has an XML documentation comment that says what it is
  for, not what it is named. No new package references in `EasySsf.Core` and `EasySsf.Receiver`
  without discussion.

## Documentation that changes with the code

- `README.md` is the user document of the receiver and the entry for both sides: a new alias,
  subject format or handler is documented there in the same change. Keep its examples compiling
  against the current API. Its `PackageReference` snippets, those of `doc/receiver.md`, and the
  status row name the released version; a release updates them.
- `doc/` has what a reader who is new needs first, as the Java repository has it: `overview.md`
  with the concepts, `receiver.md` and `transmitter.md` as a tour of each side with links to where
  the detail is, and `receiver-settings.md` and `transmitter-settings.md` with every setting and
  its default, grouped by what it is for. A setting is described in one place, its settings page:
  a new option gets its row there in the same change, and the READMEs link to it. The three
  figures in `doc/img/` are those of the Java repository with the names of the .NET types; a type
  that is renamed is renamed there too.
- `src/EasySsf.Transmitter/README.md` is the reference of the transmitter.
- `CHANGELOG.md` follows Keep a Changelog: a user-visible change gets a line under `Unreleased` in
  the same change, and a release turns that section into the section of its version. The release
  workflow publishes the section of the released version as the release notes and fails without
  it. The file's introduction says why the version line starts at 0.6.0.
- `SECURITY.md` is the vulnerability reporting policy; do not change it as part of a feature.

## Releasing

Releases go to [NuGet.org](https://www.nuget.org) under the ID prefix `EasySsf`, which is reserved
for the NuGet.org account `easyssf` (reserved on 2026-10-12); only that account can push these IDs.
`release.yml` runs on a pushed tag `v<version>`: it checks that the tagged commit is on `main` (a
job of its own, before the environment is asked), that the tag matches `<Version>` in
`Directory.Build.props`, takes the release notes from the `CHANGELOG.md` section of that version,
builds, tests and packs the six libraries of `src/` with their symbol packages (the tests, the
examples and `EasySsf.Testing.Conformance` are `IsPackable=false`; the conformance harness stays
unpublished for now), checks that every package is under the prefix, pushes them and
creates the GitHub release with the packages attached, marked as a prerelease when the version has
a label (`0.6.0-alpha.1`).

The push uses [trusted publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing):
no API key is stored, the job (`permissions: id-token: write`) exchanges its GitHub OIDC token with
`NuGet/login` for an API key that lives one hour. The policy on NuGet.org (account menu, "Trusted
Publishing") is owned by the organization `easyssf` and names repository owner `easyssf`,
repository `easyssf-dotnet`, workflow file `release.yml`, the environment `release`, which is the
GitHub environment the job runs in, and the glob `EasySsf.*`. The exchange names the member of
the organization who created the policy, not the organization: the repository secret `NUGET_USER`
holds that NuGet.org profile name, and the policy has to be recreated by the new creator when it
changes hands. A required reviewer on the environment holds a release until approved. A policy of
a private repository starts out temporarily active for seven days until the first successful push
binds it to the repository.

A release goes through a pull request like every other change: set `<Version>` in
`Directory.Build.props`, turn the `Unreleased` section of the changelog into the section of the
version with the date, merge, then push the tag on the merge's version commit and watch the
workflow. A rerun after a partial push is safe, `--skip-duplicate` leaves the versions already on
NuGet.org alone.

## Working practice

- `scratch/` is ignored by git: put plans, notes and throwaway scripts there, not into the tree.
- Do not commit, push, tag or publish unless asked. Commits have a short imperative subject, a
  wrapped body that says what and why, and are signed off (`git commit -s`); the CI checks the
  `Signed-off-by` trailer of every pull request commit.
- CI (`.github/workflows/ci.yml`) runs the cheap checks first: sign-off, then a link and spell
  check of the Markdown files for documentation changes, then formatting, build and tests on
  Ubuntu; Windows and macOS follow only when that passes. A change that touches only `.md` files
  runs no build at all. `etc/check-links.sh` and `etc/check-spelling.sh` run the two checks of the
  docs job locally, with the same configuration (`.lychee.toml`, `_typos.toml`), for all Markdown
  files or the ones named; run them when a `.md` file changes. `status` is the required check. `conformance.yml` runs the eight conformance
  plans on demand (`workflow_dispatch`), one job per plan. `release.yml` publishes a release, see
  "Releasing".
- When a change touches verification, push handling or de-duplication, add the negative test
  before the positive one, and run the full test suite, not only the new test.
- The Keycloak examples contain no SSF code apart from configuration (and a logging handler). Keep
  them that way: a feature that needs code in an example is a feature the hosting integration is
  missing. The SCIM example's handler is application logic (what to do with a provisioning event),
  that is fine. `tests/EasySsf.Examples.ScimProvisioning.Tests` are the only tests among the
  examples; they start the application against a `TestTransmitter` on a random port and poll every
  200 ms. The realm `ssf-demo` is imported from `examples-receiver/keycloak/`, the same files as in the Java
  repository; change the realm export there, not in a running Keycloak. Changing the ports (8080
  Keycloak, 8081 resource server, 8082 OIDC client, 8083 SCIM provisioning) means changing the
  realm export, the `appsettings.json` files and the README together.
- The examples of the transmitter (`examples-transmitter/`, ports 9003 transmitter, 9004 relay and
  9005 the transmitter for the events of the OpenID WISE profile, as in the Java repository) keep their files under `examples-transmitter/data/`, which git
  ignores. `tests/EasySsf.Examples.Transmitter.Tests` start them on free ports with their files in
  a temporary directory and with `--contentRoot` set to the directory of the example: both have an
  `appsettings.json`, and only one of the two ends up next to the tests. The relay is the place
  where a receiver and a transmitter meet in one application; `SsfTransmitterOptions` and
  `SsfTransmitter` exist on both sides, in different namespaces.
- Do not start Docker containers or the examples' Keycloak without checking for an existing
  compose project of the same name (`docker ps -a --filter label=com.docker.compose.project=easyssf-dotnet-examples`);
  the compose file sets `name: easyssf-dotnet-examples` for that reason, never remove the `name`,
  and never run `down -v` or delete volumes you did not create. A conformance run of the Java repository next door binds the
  same ports (suite 18443, receiver 9444); check `docker ps` first and move with `CTS_SUITE_PORT`
  and `CTS_RECEIVER_PORT` rather than stopping containers you did not start.
