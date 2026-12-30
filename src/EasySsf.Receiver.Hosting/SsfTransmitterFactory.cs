using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using EasySsf.Core;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;
using EasySsf.Receiver.Metrics;
using EasySsf.Receiver.Poll;
using EasySsf.Receiver.Set;
using EasySsf.Receiver.Stream;
using EasySsf.Receiver.Transmitter;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace EasySsf.Receiver.Hosting;

/// <summary>
/// Builds the parts of a transmitter from its <see cref="SsfTransmitterOptions"/>. The hosting
/// integration uses it for every configured transmitter; an application that assembles a receiver
/// by hand can use it for the parts it does not want to build itself.
/// </summary>
public static class SsfTransmitterFactory
{
    /// <summary>
    /// The configuration prefix of the transmitter, for messages.
    /// </summary>
    public static string Prefix(string name)
    {
        return (name == SsfTransmitter.DefaultName) ? SsfReceiverDefaults.ConfigurationSection + ":"
            : SsfReceiverDefaults.ConfigurationSection + ":Transmitters:" + name + ":";
    }

    /// <exception cref="SsfReceiverConfigurationException">if no issuer is configured</exception>
    public static string Issuer(string name, SsfTransmitterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string? issuer = options.TransmitterIssuer;
        if (string.IsNullOrWhiteSpace(issuer))
        {
            throw new SsfReceiverConfigurationException(Prefix(name) + "TransmitterIssuer", issuer,
                "The issuer of the SSF transmitter must be configured");
        }
        return issuer;
    }

    public static SsfTransmitterUriPolicy UriPolicy(SsfTransmitterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.AllowInsecureHttp ? SsfTransmitterUriPolicy.Insecure : SsfTransmitterUriPolicy.Default;
    }

    /// <exception cref="SsfReceiverConfigurationException">if the issuer or the metadata URL is not acceptable</exception>
    public static SsfTransmitterMetadataResolver MetadataResolver(string name, SsfTransmitterOptions options, HttpClient httpClient,
            ILoggerFactory? loggerFactory = null)
    {
        string issuer = Issuer(name, options);
        ILoggerFactory loggers = loggerFactory ?? NullLoggerFactory.Instance;
        SsfTransmitterMetadataResolver resolver;
        try
        {
            resolver = new SsfTransmitterMetadataResolver(issuer, options.TransmitterMetadataUrl, httpClient, UriPolicy(options),
                loggers.CreateLogger<SsfTransmitterMetadataResolver>());
        }
        catch (ArgumentException ex)
        {
            throw new SsfReceiverConfigurationException(Prefix(name) + "TransmitterIssuer", SsfUris.ForMessage(issuer), ex.Message);
        }
        ILogger logger = loggers.CreateLogger(typeof(SsfTransmitterFactory));
        logger.LogInformation("SSF transmitter {Transmitter}: metadata is resolved from {MetadataUris}", Describe(name, issuer),
            string.Join(", ", resolver.MetadataUris.Select(SsfUris.ForMessage)));
        if (options.AllowInsecureHttp)
        {
            List<Uri> insecure = new Uri?[] { new(issuer), options.TransmitterJwksUrl }.Concat(resolver.MetadataUris)
                .OfType<Uri>()
                .Where(uri => SsfTransmitterUriPolicy.IsInsecure(uri) && !SsfTransmitterUriPolicy.IsLoopback(uri))
                .ToList();
            logger.LogWarning("{Prefix}AllowInsecureHttp is on, the SSF transmitter {Transmitter} is used without TLS. For development only{Insecure}",
                Prefix(name), Describe(name, issuer), (insecure.Count == 0) ? "." : ": " + string.Join(", ", insecure.Select(SsfUris.ForMessage)));
        }
        return resolver;
    }

    /// <summary>
    /// The verifier of the transmitter. The audience is the configured one; without one, the
    /// audience of the stream once it is registered, and SETs are left unverified
    /// (<see cref="SsfTransmitterUnavailableException"/>) until it is; without a registered stream,
    /// any, which the validation allows only with <c>SetValidation:AllowAnyAudience</c>.
    /// </summary>
    /// <exception cref="SsfReceiverConfigurationException">if an algorithm or the JWK Set URL is not acceptable</exception>
    public static JwtSsfSetVerifier Verifier(string name, SsfTransmitterOptions options, HttpClient httpClient,
            SsfTransmitterMetadataResolver metadataResolver, SsfReceiverStream receiverStream, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(metadataResolver);
        ArgumentNullException.ThrowIfNull(receiverStream);
        SsfSetValidationOptions validation = options.SetValidation;
        SsfSetVerifierOptions verifierOptions = new()
        {
            MinRsaKeySize = validation.MinRsaKeySize,
            RequireTypeHeader = validation.RequireTypeHeader,
            SubjectCompatibility = validation.SubjectCompatibility,
            ClockSkew = validation.ClockSkew,
        };
        verifierOptions.AcceptedAlgorithms.Clear();
        foreach (string algorithm in validation.EffectiveAcceptedAlgorithms)
        {
            verifierOptions.AcceptedAlgorithms.Add(algorithm);
        }
        if (!string.IsNullOrWhiteSpace(options.ExpectedAudience))
        {
            verifierOptions.ExpectedAudiences.Add(options.ExpectedAudience);
        }
        else if (RegistersStream(options))
        {
            // the transmitter tells the audience of the stream; until the stream is known a SET
            // cannot be checked, so it is left to the redelivery instead of being accepted blindly
            bool anyAudience = options.SetValidation.AllowAnyAudience;
            string transmitter = Describe(name, options.TransmitterIssuer ?? "");
            verifierOptions.ExpectedAudiencesProvider = () =>
            {
                if (receiverStream.Configuration is null)
                {
                    throw new SsfTransmitterUnavailableException("The stream at " + transmitter + " is not registered yet, so the audience of SETs cannot be checked");
                }
                IReadOnlyList<string> audience = receiverStream.Audience;
                if (audience.Count == 0 && !anyAudience)
                {
                    throw new SsfSetVerificationException(SsfSetVerificationException.InvalidAudience,
                        "The stream at " + transmitter + " has no audience (aud), set " + Prefix(name) + "ExpectedAudience or SetValidation:AllowAnyAudience");
                }
                return audience;
            };
        }
        else
        {
            // allowed by the validation only with SetValidation:AllowAnyAudience
            (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger(typeof(SsfTransmitterFactory)).LogWarning(
                "{Prefix}ExpectedAudience is not set, SETs that the transmitter {Transmitter} issued for other receivers are accepted as well",
                Prefix(name), Describe(name, options.TransmitterIssuer ?? ""));
        }
        SsfSetMaxAgePolicy? maxAge = ConfiguredMaxAge(name, validation);
        JwtSsfSetVerifier verifier;
        try
        {
            verifier = new JwtSsfSetVerifier(Issuer(name, options), JwkSetUri(name, options, metadataResolver), httpClient, verifierOptions,
                loggerFactory?.CreateLogger<JwtSsfSetVerifier>());
        }
        catch (ArgumentException ex)
        {
            throw new SsfReceiverConfigurationException(Prefix(name) + "SetValidation:AcceptedAlgorithms",
                string.Join(", ", validation.EffectiveAcceptedAlgorithms), ex.Message);
        }
        if (maxAge is not null)
        {
            verifier.AddPolicy(maxAge);
        }
        return verifier;
    }

    /// <summary>
    /// The policy for the age of a SET that the settings <c>SetValidation:MaxAge</c> and
    /// <c>SetValidation:EventMaxAge</c> of a transmitter say. <see cref="Verifier"/> gives it to
    /// the verifier it makes; whoever replaces that verifier gives it to the new one with
    /// <see cref="SsfSetPolicies.Apply"/>, which adds it where it is not there yet: two policies
    /// with the same limits are equal.
    /// </summary>
    /// <returns>the policy, <see langword="null"/> if the settings say nothing</returns>
    /// <exception cref="SsfReceiverConfigurationException">
    /// if an age is not positive, or a key of <c>EventMaxAge</c> is no event type, family or
    /// namespace: a limit for nothing
    /// </exception>
    public static SsfSetMaxAgePolicy? ConfiguredMaxAge(string name, SsfSetValidationOptions validation)
    {
        ArgumentNullException.ThrowIfNull(validation);
        SsfSetMaxAgePolicy.Builder policy = SsfSetMaxAgePolicy.CreateBuilder();
        try
        {
            policy.MaxAge(validation.MaxAge);
        }
        catch (ArgumentException ex)
        {
            throw new SsfReceiverConfigurationException(Prefix(name) + "SetValidation:MaxAge", validation.MaxAge?.ToString(), ex.Message);
        }
        foreach ((string eventName, TimeSpan maxAge) in validation.EventMaxAge)
        {
            try
            {
                policy.MaxAgeOf(eventName, maxAge);
            }
            catch (ArgumentException ex)
            {
                throw new SsfReceiverConfigurationException(Prefix(name) + "SetValidation:EventMaxAge:" + eventName, maxAge.ToString(), ex.Message);
            }
        }
        SsfSetMaxAgePolicy built = policy.Build();
        return built.IsEmpty ? null : built;
    }

    /// <param name="name">the name of the transmitter</param>
    /// <param name="options">the settings of the transmitter</param>
    /// <param name="httpClient">calls the token endpoint; with <c>TlsClientAuth</c> it presents the client certificate</param>
    /// <param name="clientAssertionProvider">provides the JWT for the client authentication method <c>ClientAssertion</c> when no file is configured</param>
    /// <param name="loggerFactory">for the warning about a client assertion signed with <c>ES256</c></param>
    /// <exception cref="SsfReceiverConfigurationException">if the token endpoint does not pass the URI policy, or the client is not configured completely for its authentication method</exception>
    public static ISsfTransmitterTokenProvider TokenProvider(string name, SsfTransmitterOptions options, HttpClient httpClient,
            ISsfClientAssertionProvider? clientAssertionProvider = null, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrWhiteSpace(options.TransmitterAccessToken))
        {
            return SsfTransmitterTokenProviders.Fixed(options.TransmitterAccessToken);
        }
        SsfOAuth2Options oauth2 = options.OAuth2;
        if (oauth2.TokenUri is null)
        {
            return SsfTransmitterTokenProviders.None;
        }
        string prefix = Prefix(name);
        try
        {
            // the client secret or assertion goes there, RFC 6749, section 3.2: the token endpoint
            // is held to the policy of the endpoints the access token goes to
            UriPolicy(options).CheckEndpoint(oauth2.TokenUri, "The token endpoint");
        }
        catch (ArgumentException ex)
        {
            throw new SsfReceiverConfigurationException(prefix + "OAuth2:TokenUri", SsfUris.ForMessage(oauth2.TokenUri), ex.Message);
        }
        if (MissingClientCredentials(prefix, oauth2) is { } missing)
        {
            throw new SsfReceiverConfigurationException(prefix + "OAuth2:ClientId", oauth2.ClientId, missing);
        }
        SsfClientCredentialsOptions credentials = new()
        {
            AuthenticateWithRequestBody = oauth2.ClientAuthenticationMethod == SsfClientAuthenticationMethod.Post,
            ExpirySafetyWindow = oauth2.ExpirySafetyWindow,
            ClientAssertionAudience = oauth2.PrivateKeyJwt.Audience,
        };
        foreach (string scope in oauth2.Scopes)
        {
            credentials.Scopes.Add(scope);
        }
        foreach ((string parameter, string value) in oauth2.AdditionalParameters)
        {
            credentials.AdditionalParameters[parameter] = value;
        }
        switch (oauth2.ClientAuthenticationMethod)
        {
            case SsfClientAuthenticationMethod.TlsClientAuth:
                return ClientCredentialsSsfTransmitterTokenProvider.WithTlsClientAuthentication(httpClient, oauth2.TokenUri, oauth2.ClientId!, credentials);
            case SsfClientAuthenticationMethod.PrivateKeyJwt:
                return PrivateKeyJwtTokenProvider(prefix, oauth2, httpClient, credentials, loggerFactory);
            case SsfClientAuthenticationMethod.ClientAssertion:
                if (!string.IsNullOrWhiteSpace(oauth2.ClientAssertion.File))
                {
                    // the file may appear later, it is read with every token request
                    clientAssertionProvider = new FileSsfClientAssertionProvider(oauth2.ClientAssertion.File);
                }
                if (clientAssertionProvider is null)
                {
                    throw new SsfReceiverConfigurationException(prefix + "OAuth2:ClientAssertion:File", null,
                        "The file with the client assertion or an ISsfClientAssertionProvider service is required for "
                            + prefix + "OAuth2:ClientAuthenticationMethod=ClientAssertion");
                }
                return ClientCredentialsSsfTransmitterTokenProvider.WithClientAssertion(httpClient, oauth2.TokenUri, oauth2.ClientId,
                    clientAssertionProvider, credentials);
            default:
                return new ClientCredentialsSsfTransmitterTokenProvider(httpClient, oauth2.TokenUri, oauth2.ClientId!, oauth2.ClientSecret!, credentials);
        }
    }

    /// <summary>
    /// What the client lacks for its authentication method, <see langword="null"/> if nothing. RFC
    /// 8705, section 2: the certificate of the HTTP client authenticates; RFC 7523, section 2.2: a
    /// JWT does, which may tell the client as well. No secret in either case.
    /// </summary>
    private static string? MissingClientCredentials(string prefix, SsfOAuth2Options oauth2)
    {
        SsfClientAuthenticationMethod method = oauth2.ClientAuthenticationMethod;
        bool assertion = method == SsfClientAuthenticationMethod.ClientAssertion;
        bool secret = method is SsfClientAuthenticationMethod.Basic or SsfClientAuthenticationMethod.Post;
        if ((!assertion && string.IsNullOrWhiteSpace(oauth2.ClientId)) || (secret && string.IsNullOrWhiteSpace(oauth2.ClientSecret)))
        {
            return $"{prefix}OAuth2:ClientId and {prefix}OAuth2:ClientSecret are required to obtain access tokens from {prefix}OAuth2:TokenUri"
                + $" (no secret with {prefix}OAuth2:ClientAuthenticationMethod=TlsClientAuth, PrivateKeyJwt or ClientAssertion)";
        }
        return null;
    }

    private static ClientCredentialsSsfTransmitterTokenProvider PrivateKeyJwtTokenProvider(string prefix, SsfOAuth2Options oauth2,
            HttpClient httpClient, SsfClientCredentialsOptions credentials, ILoggerFactory? loggerFactory)
    {
        SsfPrivateKeyJwtOptions jwt = oauth2.PrivateKeyJwt;
        string setting = prefix + "OAuth2:PrivateKeyJwt:";
        if (MissingPrivateKey(prefix, jwt) is { } missing)
        {
            throw new SsfReceiverConfigurationException(setting + missing.Setting, null, missing.Reason);
        }
        credentials.ClientAssertionAlgorithm = string.IsNullOrWhiteSpace(jwt.Algorithm) ? null : jwt.Algorithm;
        ILogger<ClientCredentialsSsfTransmitterTokenProvider>? logger = loggerFactory?.CreateLogger<ClientCredentialsSsfTransmitterTokenProvider>();
        // the provider lives as long as the application, and so do the key and the certificate
        X509Certificate2? certificate = null;
        AsymmetricAlgorithm? privateKey = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(jwt.CertificateStore.Thumbprint))
            {
                certificate = FindCertificate(setting, jwt.CertificateStore);
            }
            else
            {
                try
                {
                    // a path or the PEM content itself
                    privateKey = ReadPrivateKey(ReadPem(jwt.PrivateKey!), jwt.PrivateKeyPassword);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
                {
                    // never the value: it may be the key itself
                    throw new SsfReceiverConfigurationException(setting + "PrivateKey", null, "The private key could not be read: " + ex.Message);
                }
                if (!string.IsNullOrWhiteSpace(jwt.Certificate))
                {
                    certificate = ReadCertificate(setting, jwt.Certificate, privateKey);
                    privateKey.Dispose();
                    privateKey = null;
                }
            }
            try
            {
                return (certificate is not null)
                    ? ClientCredentialsSsfTransmitterTokenProvider.WithCertificateCredential(httpClient, oauth2.TokenUri!, oauth2.ClientId!,
                        certificate, jwt.KeyId, credentials, logger)
                    : ClientCredentialsSsfTransmitterTokenProvider.WithPrivateKeyJwt(httpClient, oauth2.TokenUri!, oauth2.ClientId!, privateKey!,
                        jwt.KeyId, credentials, logger);
            }
            catch (ArgumentException ex)
            {
                throw new SsfReceiverConfigurationException(setting + (string.IsNullOrWhiteSpace(jwt.Algorithm) ? "PrivateKey" : "Algorithm"),
                    jwt.Algorithm, ex.Message);
            }
        }
        catch
        {
            certificate?.Dispose();
            privateKey?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Which setting a client that signs its assertion lacks or has too much of, <see langword="null"/>
    /// if the key is configured in one way: as PEM, or as a certificate of the certificate store.
    /// </summary>
    private static (string Setting, string Reason)? MissingPrivateKey(string prefix, SsfPrivateKeyJwtOptions jwt)
    {
        bool store = !string.IsNullOrWhiteSpace(jwt.CertificateStore.Thumbprint);
        bool pem = !string.IsNullOrWhiteSpace(jwt.PrivateKey);
        if (!store && !pem)
        {
            return ("PrivateKey", "The private key to sign the client assertion with is required for " + prefix
                + "OAuth2:ClientAuthenticationMethod=PrivateKeyJwt: " + prefix + "OAuth2:PrivateKeyJwt:PrivateKey, or the certificate with its key"
                + " in the certificate store, " + prefix + "OAuth2:PrivateKeyJwt:CertificateStore:Thumbprint");
        }
        if (store && (pem || !string.IsNullOrWhiteSpace(jwt.Certificate)))
        {
            return ("CertificateStore:Thumbprint", "The key comes from the certificate store or from " + prefix
                + "OAuth2:PrivateKeyJwt:PrivateKey and Certificate, not from both");
        }
        return null;
    }

    private static string ReadPem(string pathOrContent)
    {
        return pathOrContent.Contains("-----BEGIN", StringComparison.Ordinal) ? pathOrContent : File.ReadAllText(pathOrContent);
    }

    /// <summary>
    /// The certificate of the configured private key, with that key.
    /// </summary>
    private static X509Certificate2 ReadCertificate(string setting, string pathOrContent, AsymmetricAlgorithm privateKey)
    {
        try
        {
            using X509Certificate2 certificate = X509Certificate2.CreateFromPem(ReadPem(pathOrContent));
            return privateKey switch
            {
                RSA rsa => certificate.CopyWithPrivateKey(rsa),
                ECDsa ec => certificate.CopyWithPrivateKey(ec),
                _ => throw new ArgumentException("Not an RSA or EC key"),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            throw new SsfReceiverConfigurationException(setting + "Certificate", null,
                "The certificate could not be read, or it is not the one of the private key: " + ex.Message);
        }
    }

    /// <summary>
    /// The newest certificate with the thumbprint and a private key in the certificate store.
    /// </summary>
    private static X509Certificate2 FindCertificate(string setting, SsfCertificateStoreOptions options)
    {
        // as the certificate store shows it: with spaces or colons, in either case
        string thumbprint = new(options.Thumbprint!.Where(char.IsAsciiHexDigit).ToArray());
        string where = options.StoreLocation + "\\" + options.StoreName;
        try
        {
            using X509Store store = new(options.StoreName, options.StoreLocation);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            // not only valid ones: whether the certificate is trusted is for the authorization server to say
            X509Certificate2Collection found = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            X509Certificate2? certificate = found.Where(candidate => candidate.HasPrivateKey).OrderByDescending(candidate => candidate.NotBefore).FirstOrDefault();
            foreach (X509Certificate2 other in found)
            {
                if (!ReferenceEquals(other, certificate))
                {
                    other.Dispose();
                }
            }
            return certificate ?? throw new SsfReceiverConfigurationException(setting + "CertificateStore:Thumbprint", options.Thumbprint,
                (found.Count == 0) ? "The certificate store " + where + " has no certificate with this thumbprint"
                    : "The certificate with this thumbprint in the certificate store " + where + " has no private key");
        }
        catch (CryptographicException ex)
        {
            throw new SsfReceiverConfigurationException(setting + "CertificateStore:Thumbprint", options.Thumbprint,
                "The certificate store " + where + " could not be read: " + ex.Message);
        }
    }

    /// <summary>
    /// An RSA or EC private key in PEM format: PKCS #8, encrypted or not, PKCS #1 (<c>RSA PRIVATE
    /// KEY</c>) or SEC 1 (<c>EC PRIVATE KEY</c>).
    /// </summary>
    private static AsymmetricAlgorithm ReadPrivateKey(string pem, string? password)
    {
        bool encrypted = pem.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal);
        if (encrypted && string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("The key is encrypted and no password is set");
        }
        RSA rsa = RSA.Create();
        try
        {
            Import(rsa, pem, encrypted ? password : null);
            return rsa;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            rsa.Dispose();
        }
        ECDsa ec = ECDsa.Create();
        try
        {
            Import(ec, pem, encrypted ? password : null);
            return ec;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            ec.Dispose();
            throw new ArgumentException("It holds no RSA or EC private key, or the password is wrong");
        }
    }

    private static void Import(AsymmetricAlgorithm key, string pem, string? password)
    {
        if (password is not null)
        {
            key.ImportFromEncryptedPem(pem, password);
        }
        else
        {
            key.ImportFromPem(pem);
        }
    }

    public static SsfStreamClient StreamClient(HttpClient httpClient, ISsfTransmitterTokenProvider tokenProvider,
            SsfTransmitterMetadataResolver metadataResolver)
    {
        return new SsfStreamClient(httpClient, tokenProvider, metadataResolver);
    }

    public static SsfStreamVerification StreamVerification(SsfReceiverStream receiverStream, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(receiverStream);
        return new SsfStreamVerification((loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<SsfStreamVerification>())
        {
            StreamId = () => receiverStream.StreamId,
        };
    }

    /// <returns>the registrar, <see langword="null"/> if the stream is neither looked up nor managed</returns>
    /// <exception cref="SsfReceiverConfigurationException">if a managed stream is not configured completely</exception>
    public static SsfStreamRegistrar? StreamRegistrar(string name, SsfTransmitterOptions options, SsfStreamClient streamClient,
            SsfReceiverStream receiverStream, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!RegistersStream(options))
        {
            return null;
        }
        ILogger<SsfStreamRegistrar> logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<SsfStreamRegistrar>();
        SsfStreamOptions stream = options.Stream;
        if (stream.Management != SsfStreamManagement.Receiver)
        {
            return Stream.SsfStreamRegistrar.ForExistingStream(streamClient, receiverStream, stream.Id!, logger: logger);
        }
        SsfStreamRegistrar registrar = Stream.SsfStreamRegistrar.ForManagedStream(streamClient, receiverStream, DesiredStream(name, options),
            logger: logger);
        registrar.DeleteOnShutdown = stream.DeleteOnShutdown;
        return registrar;
    }

    /// <returns>the poller, <see langword="null"/> with PUSH delivery</returns>
    /// <exception cref="SsfReceiverConfigurationException">if the poll endpoint cannot be known</exception>
    public static SsfPoller? Poller(string name, SsfTransmitterOptions options, HttpClient httpClient, ISsfTransmitterTokenProvider tokenProvider,
            SsfSetProcessor processor, SsfReceiverStream receiverStream, ISsfReceiverMetrics? metrics = null, ISsfPollAckStore? ackStore = null,
            ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.DeliveryMethod != SsfDeliveryMethod.Poll)
        {
            return null;
        }
        SsfPollOptions poll = options.Poll;
        SsfPollerOptions pollerOptions = new()
        {
            Transmitter = options.TransmitterIssuer,
            Metrics = metrics ?? NullSsfReceiverMetrics.Instance,
            Interval = poll.Interval,
            InitialDelay = poll.InitialDelay,
            MaxEvents = poll.MaxEvents,
            LongPollingHold = poll.LongPolling ? poll.LongPollingHold : null,
            AllowEmptyResponse = poll.AllowEmptyResponse,
            RateLimitFallback = poll.RateLimit.FallbackBackoff,
            MaxPause = poll.RateLimit.MaxBackoff,
            UriPolicy = UriPolicy(options),
        };
        if (ackStore is not null)
        {
            pollerOptions.AckStore = ackStore;
        }
        try
        {
            return new SsfPoller(httpClient, tokenProvider, PollEndpoint(name, options, receiverStream), processor, pollerOptions,
                (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<SsfPoller>());
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new SsfReceiverConfigurationException(Prefix(name) + "Poll", null, ex.Message);
        }
    }

    /// <summary>
    /// The timeout the poll client of a transmitter needs: the hold time plus a margin when long
    /// polling, else the regular one.
    /// </summary>
    public static TimeSpan PollHttpClientTimeout(SsfTransmitterOptions options, TimeSpan regularTimeout)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.DeliveryMethod != SsfDeliveryMethod.Poll || !options.Poll.LongPolling)
        {
            return regularTimeout;
        }
        TimeSpan longPoll = options.Poll.LongPollingHold + TimeSpan.FromSeconds(15);
        return (longPoll > regularTimeout) ? longPoll : regularTimeout;
    }

    /// <summary>
    /// A builder with every part of the transmitter built from its options.
    /// </summary>
    /// <param name="name">the name of the transmitter</param>
    /// <param name="options">its options</param>
    /// <param name="httpClient">calls the transmitter for metadata, keys, tokens and stream management</param>
    /// <param name="pollHttpClient">calls the poll endpoint; its timeout has to allow for a long poll</param>
    /// <param name="processor">processes the polled SETs</param>
    /// <param name="metrics">records what the poller does, nothing if <see langword="null"/></param>
    /// <param name="ackStore">keeps the acknowledgements a poller owes the transmitter, the in-memory default if <see langword="null"/></param>
    /// <param name="loggerFactory">creates the loggers of the parts, none if <see langword="null"/></param>
    /// <param name="clientAssertionProvider">provides the JWT for the client authentication method <c>ClientAssertion</c> when no file is configured</param>
    public static SsfTransmitterBuilder Builder(string name, SsfTransmitterOptions options, HttpClient httpClient, HttpClient pollHttpClient,
            SsfSetProcessor processor, ISsfReceiverMetrics? metrics = null, ISsfPollAckStore? ackStore = null, ILoggerFactory? loggerFactory = null,
            ISsfClientAssertionProvider? clientAssertionProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(pollHttpClient);
        ArgumentNullException.ThrowIfNull(processor);
        SsfReceiverStream receiverStream = new();
        SsfTransmitterMetadataResolver metadataResolver = MetadataResolver(name, options, httpClient, loggerFactory);
        ISsfTransmitterTokenProvider tokenProvider = TokenProvider(name, options, httpClient, clientAssertionProvider, loggerFactory);
        SsfStreamClient streamClient = StreamClient(httpClient, tokenProvider, metadataResolver);
        return new SsfTransmitterBuilder(name, Issuer(name, options))
        {
            MetadataResolver = metadataResolver,
            Verifier = Verifier(name, options, httpClient, metadataResolver, receiverStream, loggerFactory),
            TokenProvider = tokenProvider,
            StreamClient = streamClient,
            ReceiverStream = receiverStream,
            StreamVerification = StreamVerification(receiverStream, loggerFactory),
            StreamRegistrar = StreamRegistrar(name, options, streamClient, receiverStream, loggerFactory),
            Poller = Poller(name, options, pollHttpClient, tokenProvider, processor, receiverStream, metrics, ackStore, loggerFactory),
            AutoStartPolling = options.Poll.AutoStartup,
            PushAuthorizationHeader = options.Push.ExpectedAuthHeader,
            SubjectIssuers = options.SubjectIssuers,
            Logger = loggerFactory?.CreateLogger<SsfTransmitter>(),
        };
    }

    /// <summary>
    /// Whether the stream of the transmitter is looked up or managed on startup.
    /// </summary>
    public static bool RegistersStream(SsfTransmitterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Stream.Management == SsfStreamManagement.Receiver || !string.IsNullOrWhiteSpace(options.Stream.Id);
    }

    /// <summary>
    /// Checks the options of a transmitter the way the factory does when it builds the parts.
    /// </summary>
    /// <returns>what is wrong, empty if the options are usable</returns>
    public static IReadOnlyList<string> Validate(string name, SsfTransmitterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        List<string> failures = [];
        string prefix = Prefix(name);
        if (string.IsNullOrWhiteSpace(options.TransmitterIssuer))
        {
            failures.Add(prefix + "TransmitterIssuer: The issuer of the SSF transmitter must be configured");
            return failures;
        }
        SsfTransmitterUriPolicy policy = UriPolicy(options);
        Check(failures, prefix + "TransmitterIssuer", () => policy.CheckIssuer(options.TransmitterIssuer));
        if (options.TransmitterMetadataUrl is not null)
        {
            Check(failures, prefix + "TransmitterMetadataUrl", () => policy.CheckEndpoint(options.TransmitterMetadataUrl, "Transmitter metadata URL"));
        }
        if (options.TransmitterJwksUrl is not null)
        {
            Check(failures, prefix + "TransmitterJwksUrl", () => policy.CheckEndpoint(options.TransmitterJwksUrl, "The JWK Set URL"));
        }
        foreach (string algorithm in options.SetValidation.EffectiveAcceptedAlgorithms)
        {
            if (!SsfSetVerifierOptions.SupportedAlgorithms.Contains(algorithm.Trim()))
            {
                failures.Add(prefix + "SetValidation:AcceptedAlgorithms: Not an asymmetric signature algorithm: " + algorithm);
            }
        }
        try
        {
            ConfiguredMaxAge(name, options.SetValidation);
        }
        catch (SsfReceiverConfigurationException ex)
        {
            failures.Add(ex.Message);
        }
        if (string.IsNullOrWhiteSpace(options.ExpectedAudience) && !RegistersStream(options) && !options.SetValidation.AllowAnyAudience)
        {
            failures.Add($"{prefix}ExpectedAudience: The audience of the SETs must be known: set {prefix}ExpectedAudience, or let the receiver look the"
                + $" stream up ({prefix}Stream:Management=Receiver or {prefix}Stream:Id), or set {prefix}SetValidation:AllowAnyAudience=true to accept"
                + " SETs the transmitter issued for other receivers as well");
        }
        if (string.IsNullOrWhiteSpace(options.TransmitterAccessToken) && options.OAuth2.TokenUri is not null)
        {
            Check(failures, prefix + "OAuth2:TokenUri", () => policy.CheckEndpoint(options.OAuth2.TokenUri, "The token endpoint"));
            if (MissingClientCredentials(prefix, options.OAuth2) is { } missing)
            {
                failures.Add($"{prefix}OAuth2:ClientId: {missing}");
            }
            if (options.OAuth2.ClientAuthenticationMethod == SsfClientAuthenticationMethod.PrivateKeyJwt
                    && MissingPrivateKey(prefix, options.OAuth2.PrivateKeyJwt) is { } missingKey)
            {
                failures.Add($"{prefix}OAuth2:PrivateKeyJwt:{missingKey.Setting}: {missingKey.Reason}");
            }
        }
        if (options.Stream.Management == SsfStreamManagement.Receiver)
        {
            if (options.DeliveryMethod == SsfDeliveryMethod.Push && options.Push.DeliveryEndpointUrl is null)
            {
                failures.Add(prefix + "Push:DeliveryEndpointUrl: A stream managed by the receiver needs the URL under which the transmitter"
                    + " reaches the push endpoint of this application");
            }
        }
        if (options.DeliveryMethod == SsfDeliveryMethod.Poll && options.Poll.EndpointUrl is not null)
        {
            Check(failures, prefix + "Poll:EndpointUrl", () => policy.CheckEndpoint(options.Poll.EndpointUrl, "The poll endpoint"));
        }
        if (options.DeliveryMethod == SsfDeliveryMethod.Poll && options.Poll.EndpointUrl is null && !RegistersStream(options))
        {
            failures.Add($"{prefix}Poll:EndpointUrl: POLL delivery needs the poll endpoint of the stream: set {prefix}Poll:EndpointUrl,"
                + $" {prefix}Stream:Id or {prefix}Stream:Management=Receiver");
        }
        if (options.DeliveryMethod == SsfDeliveryMethod.Poll)
        {
            SsfPollOptions poll = options.Poll;
            if (poll.Interval <= TimeSpan.Zero || poll.InitialDelay < TimeSpan.Zero || poll.MaxEvents <= 0 || poll.RateLimit.MaxBackoff <= TimeSpan.Zero
                    || (poll.LongPolling && poll.LongPollingHold <= TimeSpan.Zero) || poll.RateLimit.FallbackBackoff is { } fallback && fallback < TimeSpan.Zero)
            {
                failures.Add(prefix + "Poll: Interval, LongPollingHold and RateLimit:MaxBackoff must be positive, InitialDelay and"
                    + " RateLimit:FallbackBackoff not negative, MaxEvents at least 1");
            }
        }
        return failures;
    }

    private static void Check(List<string> failures, string key, Action check)
    {
        try
        {
            check();
        }
        catch (ArgumentException ex)
        {
            failures.Add(key + ": " + ex.Message);
        }
    }

    private static SsfStreamRequest DesiredStream(string name, SsfTransmitterOptions options)
    {
        SsfStreamOptions stream = options.Stream;
        if (options.DeliveryMethod == SsfDeliveryMethod.Poll)
        {
            return SsfStreamRequest.Poll(stream.EffectiveEventsRequested, stream.Description);
        }
        Uri? deliveryEndpointUrl = options.Push.DeliveryEndpointUrl;
        if (deliveryEndpointUrl is null)
        {
            throw new SsfReceiverConfigurationException(Prefix(name) + "Push:DeliveryEndpointUrl", null,
                "A stream managed by the receiver needs the URL under which the transmitter reaches the push endpoint of this application");
        }
        string? authorizationHeader = options.Push.ExpectedAuthHeader;
        return SsfStreamRequest.Push(deliveryEndpointUrl, string.IsNullOrWhiteSpace(authorizationHeader) ? null : authorizationHeader,
            stream.EffectiveEventsRequested, stream.Description);
    }

    private static Func<Uri?> PollEndpoint(string name, SsfTransmitterOptions options, SsfReceiverStream receiverStream)
    {
        Uri? configured = options.Poll.EndpointUrl;
        if (configured is not null)
        {
            try
            {
                UriPolicy(options).CheckEndpoint(configured, "The poll endpoint");
            }
            catch (ArgumentException ex)
            {
                throw new SsfReceiverConfigurationException(Prefix(name) + "Poll:EndpointUrl", SsfUris.ForMessage(configured), ex.Message);
            }
            return () => configured;
        }
        if (!RegistersStream(options))
        {
            throw new SsfReceiverConfigurationException(Prefix(name) + "Poll:EndpointUrl", null,
                $"POLL delivery needs the poll endpoint of the stream: set {Prefix(name)}Poll:EndpointUrl, {Prefix(name)}Stream:Id or"
                    + $" {Prefix(name)}Stream:Management=Receiver");
        }
        return () =>
        {
            SsfStreamConfiguration? stream = receiverStream.Configuration;
            return (stream is not null && stream.DeliveryMethod == SsfDeliveryMethod.Poll.Uri()) ? stream.DeliveryEndpointUrl : null;
        };
    }

    private static Func<CancellationToken, ValueTask<Uri>> JwkSetUri(string name, SsfTransmitterOptions options,
            SsfTransmitterMetadataResolver metadataResolver)
    {
        Uri? configured = options.TransmitterJwksUrl;
        if (configured is not null)
        {
            try
            {
                UriPolicy(options).CheckEndpoint(configured, "The JWK Set URL");
            }
            catch (ArgumentException ex)
            {
                throw new SsfReceiverConfigurationException(Prefix(name) + "TransmitterJwksUrl", SsfUris.ForMessage(configured), ex.Message);
            }
            return _ => ValueTask.FromResult(configured);
        }
        return async cancellationToken =>
        {
            Uri? discovered = (await metadataResolver.ResolveAsync(cancellationToken).ConfigureAwait(false)).JwksUri;
            return discovered ?? throw new SsfTransmitterUnavailableException(
                "The SSF transmitter metadata has no jwks_uri, configure " + Prefix(name) + "TransmitterJwksUrl");
        };
    }

    private static string Describe(string name, string issuer)
    {
        string shown = SsfUris.ForMessage(issuer);
        return (name == SsfTransmitter.DefaultName) ? shown : $"'{name}' ({shown})";
    }
}
