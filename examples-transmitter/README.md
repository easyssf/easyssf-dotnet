# Examples of the transmitter

An application that is an SSF transmitter and nothing else, and one that is a receiver and a
transmitter at once: it hears from the first and tells the services behind it. No Docker, no
Keycloak: two ASP.NET Core applications on one machine. Not published, like the
[transmitter](../src/EasySsf.Transmitter) they show, which is experimental and a proof of concept.
The examples of the receiver are in [`examples-receiver/`](../examples-receiver).

| | Port | |
|---|---|---|
| [`EasySsf.Examples.Transmitter/`](EasySsf.Examples.Transmitter) | 9003 | The place to start: `AddSsfTransmitter()` and `MapSsfTransmitter()`, two receivers, streams and SETs in a SQLite file, the header of a push encrypted. Stands on its own, see [Just a transmitter](#just-a-transmitter). |
| [`EasySsf.Examples.Relay/`](EasySsf.Examples.Relay) | 9004 | A receiver and a transmitter in one application: it polls the transmitter above and passes the events on as SETs of its own. See [Receiver and transmitter in one](#receiver-and-transmitter-in-one). |

```
 curl ── something happens to a user ──▶ EasySsf.Examples.Transmitter :9003
                                              ▲            │
              creates its stream, polls ──────┘            └── SETs of http://localhost:9003
                                              │
                                    EasySsf.Examples.Relay :9004 ── SETs of http://localhost:9004 ──▶ a service
```

## Just a transmitter

`EasySsf.Examples.Transmitter` is what the hosting package makes of an application: an issuer, the
events it supports and its receivers under `EasySsf:Transmitter` in
[`appsettings.json`](EasySsf.Examples.Transmitter/appsettings.json), and one class,
[`UserEndpoints`](EasySsf.Examples.Transmitter/UserEndpoints.cs), which stands for whatever in an
application knows that something happened to a user and calls `SsfTransmitter.PublishAsync`.
[`TransmitterApplication`](EasySsf.Examples.Transmitter/TransmitterApplication.cs) registers what
has to survive a restart, in `examples-transmitter/data/example-transmitter`, which git ignores:

- the streams, their subjects and the SETs that were not delivered, in a SQLite file
  (`DbSsfStreamStore`, `DbSsfOutboxStore`, `DbSsfTransmitterLock` of
  [`EasySsf.Transmitter.Data`](../src/EasySsf.Transmitter.Data)), with the tables created by
  `DbSsfTransmitterSchema.MigrateAsync`;
- the key the SETs are signed with, made on the first start, on the curve P-384: a receiver of
  this library rejects `ES256`, the algorithm of a P-256 key, unless it is
  [told to accept it](../README.md#accepting-es256). A real application is given its key;
- the key ring of ASP.NET Core Data Protection, with which the `Authorization` header a receiver
  wants on its pushes is encrypted in the database (`AddSsfTransmitterSecretProtection()`).

In the root of the repository:

```sh
dotnet run --project examples-transmitter/EasySsf.Examples.Transmitter
```

A receiver finds the transmitter, creates a stream it will poll, and fetches what happens
([`example-transmitter.http`](EasySsf.Examples.Transmitter/example-transmitter.http) has the same
requests):

```sh
T=http://localhost:9003
curl -s $T/.well-known/ssf-configuration | jq '{issuer, configuration_endpoint, delivery_methods_supported}'

# the receiver "demo" of the configuration, with its token
STREAM=$(curl -s -X POST $T/streams -H 'Authorization: Bearer demo-token' -H 'Content-Type: application/json' \
  -d '{"delivery":{"method":"urn:ietf:rfc:8936"},"events_requested":["https://schemas.openid.net/secevent/caep/event-type/session-revoked"]}')
POLL=$(echo "$STREAM" | jq -r .delivery.endpoint_url)

# something happens to a user
curl -s -X POST $T/users/alice/revoke-sessions | jq

# the receiver fetches the SET and looks into it
SETS=$(curl -s -X POST "$POLL" -H 'Authorization: Bearer demo-token' -H 'Content-Type: application/json' -d '{}')
echo "$SETS" | jq -r '.sets[]' | cut -d. -f2 | jq -R 'gsub("-";"+") | gsub("_";"/") | @base64d | fromjson'

# and acknowledges it
JTI=$(echo "$SETS" | jq -r '.sets | keys[0]')
curl -s -X POST "$POLL" -H 'Authorization: Bearer demo-token' -H 'Content-Type: application/json' \
  -d "{\"ack\":[\"$JTI\"]}" | jq
```

What the application says about its transmitter: `/health` answers `Healthy` while the outbox
can be read, and the meter `EasySsf.Transmitter` counts what happens. With the .NET diagnostics
tools installed:

```sh
curl -s $T/health
dotnet-counters monitor --name EasySsf.Examples.Transmitter --counters EasySsf.Transmitter
```

Stop the application and start it again: the stream is still there
(`curl -s $T/streams -H 'Authorization: Bearer demo-token' | jq`), and so is a SET that was not
fetched yet, signed with the key of before. A receiver has one stream; delete it before you create
another (`curl -X DELETE "$T/streams?stream_id=..." -H 'Authorization: Bearer demo-token'`).

For a stream that is pushed to, give `delivery` the method `urn:ietf:rfc:8935`, an `endpoint_url`
and, if the receiver wants one, an `authorization_header`. A transmitter pushes over https only;
this example lets it push to any `http` URL (`InsecurePushEndpointUrls: http://*`), which is for
trying things out. The header is a secret of the receiver: it is not returned with the stream, and
the table holds it encrypted:

```sh
sqlite3 examples-transmitter/data/example-transmitter/transmitter.db 'SELECT REQUEST FROM EASYSSF_STREAM'
```

## Receiver and transmitter in one

`EasySsf.Examples.Relay` is an application between an identity provider and the services it
calls. Towards the transmitter of the first example it is a receiver, the one named `relay` there:
it creates a stream when it starts and polls it every two seconds (`EasySsf:Receiver` in its
[`appsettings.json`](EasySsf.Examples.Relay/appsettings.json)). Towards its services it is a
transmitter of its own (`EasySsf:Transmitter`), with its own issuer, its own key and its own
receivers. [`RelayHandler`](EasySsf.Examples.Relay/RelayHandler.cs) is all the code between the
two: an event that was received and verified is published again, with the `txn` of the SET it came
in and under a key that queues it once, also when the SET is delivered a second time. A service
trusts the relay, and need not know the identity provider or be known there.

Start the transmitter first, then, in a second terminal:

```sh
dotnet run --project examples-transmitter/EasySsf.Examples.Relay
```

```sh
T=http://localhost:9003
R=http://localhost:9004

# a service behind the relay, the receiver "service" of its configuration
STREAM=$(curl -s -X POST $R/streams -H 'Authorization: Bearer service-token' -H 'Content-Type: application/json' \
  -d '{"delivery":{"method":"urn:ietf:rfc:8936"}}')
POLL=$(echo "$STREAM" | jq -r .delivery.endpoint_url)

# something happens at the first application
curl -s -X POST $T/users/alice/change-password | jq

# a moment later the service has it from the relay: "iss" is the relay, "aud" the service
sleep 3
curl -s -X POST "$POLL" -H 'Authorization: Bearer service-token' -H 'Content-Type: application/json' -d '{}' \
  | jq -r '.sets[]' | cut -d. -f2 | jq -R 'gsub("-";"+") | gsub("_";"/") | @base64d | fromjson'
```

```
relay   Passed CaepCredentialChange of SET 5f0c… on to 1 stream(s)
```

The relay keeps everything in memory: after a restart it finds its stream at the transmitter
again, and its services create theirs anew. It takes the subject of an event as it came; an
application that tells its services about users under other identifiers than its identity
provider uses registers an `ISsfSubjectMapper`.

## What is not here

The Java repository has three more examples, which have no counterpart yet: an authorization
server that is a transmitter and a client that logs in with it (there is no authorization server
in ASP.NET Core itself; the receiver side of that pair is
[`EasySsf.Examples.OidcClient`](../examples-receiver/EasySsf.Examples.OidcClient) against
Keycloak), and an application with a transmitter for each of its tenants.
