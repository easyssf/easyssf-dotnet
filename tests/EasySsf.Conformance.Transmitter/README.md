# The transmitter under test

Runs the transmitter plans of the [OpenID conformance suite](https://gitlab.com/openid/conformance-suite)
against the experimental transmitter of this repository. In these plans the suite plays the
receiver. Three projects take part, as for the
[receiver plans](../EasySsf.Conformance.Receiver/README.md):

- **`src/EasySsf.Testing.Conformance`**, the harness: it starts the suite, knows the transmitter
  plans (`TransmitterConformancePlan`) and runs a plan module by module
  (`TransmitterConformancePlanRunner`). It knows nothing of `EasySsf.Transmitter`: a transmitter in
  another framework runs the same plans with it.
- **`tests/EasySsf.Conformance.Transmitter`** (this project), the **transmitter under test**: an
  ASP.NET Core application with `AddSsfTransmitter()` and `MapSsfTransmitter()`, configured with
  `EasySsf:Transmitter` alone (`CtsTransmitterApplication`).
- **`tests/EasySsf.Conformance.Tests`**, the plan tests: four classes of a few lines, and
  `TransmitterConformanceLocalTests`, which need no Docker and run with every build.

## What the application adds

Two things the suite needs and an application would not have:

- **Trust in the certificate of the suite** for the pushes: the HTTP client that pushes
  (`EasySsf.Transmitter.Push`) accepts the certificate of the suite (`CtsTransmitter:Suite:CertificateFile`),
  or any certificate (`CtsTransmitter:Suite:TrustAllCertificates`) for a suite that runs locally.
- **CAEP events nobody triggers.** The module of the CAEP Interoperability Profile asks for a
  verification event and then waits for somebody to trigger events at the transmitter. Nobody is
  there, so the verification request does: an `ISsfVerificationListener` publishes one
  session-revoked, credential-change, device-compliance-change and risk-level-change event.

And one thing a real application has to do as well: it serves **TLS 1.2 or later**. The CAEP
Interoperability Profile 1.0 requires that (section 2.1), and what a Kestrel server takes without
being told is the default of its operating system; macOS takes TLS 1.0 and 1.1 too. The library
has no part in this, the application says it where it configures its server
(`HttpsConnectionAdapterOptions.SslProtocols`).

## The plans

The plan tests are skipped unless `EASYSSF_CONFORMANCE_TESTS` is set; a plan takes a few minutes.

```sh
# one plan
EASYSSF_CONFORMANCE_TESTS=true dotnet test tests/EasySsf.Conformance.Tests --filter "FullyQualifiedName~Ssf10PollTransmitterConformanceTests"
# all four transmitter plans
EASYSSF_CONFORMANCE_TESTS=true dotnet test tests/EasySsf.Conformance.Tests --filter "FullyQualifiedName~TransmitterConformanceTests"
```

| Test class | Plan | Variant | Modules |
|---|---|---|---|
| `Ssf10PollTransmitterConformanceTests` | `openid-ssf-transmitter-test-plan` | `ssf_delivery_mode=poll`, `ssf_profile=default` | 33 |
| `Ssf10PushTransmitterConformanceTests` | `openid-ssf-transmitter-test-plan` | `ssf_delivery_mode=push`, `ssf_profile=default` | 27 |
| `CaepInterop10PollTransmitterConformanceTests` | `openid-ssf-transmitter-caep-test-plan` | `ssf_delivery_mode=poll` | 25 |
| `CaepInterop10PushTransmitterConformanceTests` | `openid-ssf-transmitter-caep-test-plan` | `ssf_delivery_mode=push` | 19 |

All plans use a fixed access token (`ssf_auth_mode=static`) and find the metadata from the issuer
(`ssf_server_metadata=discovery`). The cases of a class are the modules of the pinned suite
release (`TransmitterConformancePlans.KnownModules`), so that collecting the tests needs no
suite; a further test per plan fails, with the list the suite has, when it has other modules.

- **A transmitter without streams for every module.** The application is started anew for each
  module, on the port of the harness (`CTS_TRANSMITTER_PORT`, 9445) and with its TLS identity,
  which the suite accepts as it accepts any. The issuer is the same every time,
  `https://host.docker.internal:9445`, which is how the suite in its container reaches the host,
  and so is the signing key, a file all starts share.
- **What a module may end with.** `PASSED`. The module that asks for a second stream,
  `openid-ssf-transmitter-poll-endpoint-url-unique-per-stream`, may end as `SKIPPED`: a receiver
  has one stream here, and the second is answered with 409.
- **TLS 1.3 on macOS.** The suite warns when the transmitter takes no connection with TLS 1.3
  (RFC 9325, section 3.1.1), and a module with a warning has not passed. A .NET server cannot take
  one on macOS, where the TLS of the operating system has none for a server. There, and only
  there, a module that ends with that warning alone is accepted
  (`TransmitterConformancePlanRunner.Accepts`); on Linux, where the CI runs the plans, the
  warning fails the module like any other.

The suite is started as for the receiver plans, see
[The suite](../EasySsf.Conformance.Receiver/README.md#the-suite) for its images, its ports and
what to do when a conformance run of the Java repository next door has them.

## By hand

The application runs by itself against a suite on the same machine:

```sh
dotnet run --project tests/EasySsf.Conformance.Transmitter
```

It listens on `https://0.0.0.0:9445` with the TLS identity of the harness, trusts any certificate
for its pushes, and knows the suite by the access token
`easyssf-dotnet-transmitter-access-token`. In the suite, create a plan
`openid-ssf-transmitter-test-plan` with `ssf_auth_mode=static` and
`ssf_server_metadata=discovery`, and name the issuer `https://host.docker.internal:9445` and that
token in its configuration (`ssf.transmitter.issuer`, `ssf.transmitter.access_token`). Streams
stay from one module to the next then: restart the application between modules.
