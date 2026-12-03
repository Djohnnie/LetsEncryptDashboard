using Certes;
using Certes.Acme;
using Certes.Acme.Resource;
using LetsEncrypt.Model;
using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;

namespace LetsEncrypt.Worker.Processing;

internal class CertificateProcessor
{
    private static readonly TimeSpan ValidationTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ValidationPollInterval = TimeSpan.FromSeconds(5);

    private readonly IConfiguration _configuration;
    private readonly ILogger<CertificateProcessor> _logger;

    public CertificateProcessor(
        IConfiguration configuration,
        ILogger<CertificateProcessor> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public async Task Process(CertificateEntry certificateEntry)
    {
        var stopwatch = Stopwatch.StartNew();

        _logger.LogInformation(
            "[{Domain}] Start processing (staging: {IsStaging}, email: {Email}, stored expiry: {ExpiresOn}, last renewal: {RenewedOn})",
            certificateEntry.DomainName, certificateEntry.IsStaging, certificateEntry.Email,
            certificateEntry.ExpiresOn?.ToString("u") ?? "<none>", certificateEntry.RenewedOn?.ToString("u") ?? "<never>");

        var notAfter = GetCertificateNotAfter(certificateEntry);

        if (notAfter > DateTime.UtcNow.AddDays(30))
        {
            certificateEntry.ExpiresOn = notAfter;

            _logger.LogInformation(
                "[{Domain}] Certificate on disk is still valid until {NotAfter:u} ({DaysLeft} days left), no renewal needed. Updated stored expiry.",
                certificateEntry.DomainName, notAfter, (int)(notAfter - DateTime.UtcNow).TotalDays);

            return;
        }

        _logger.LogInformation("[{Domain}] Certificate needs to be (re)issued, starting ACME flow...", certificateEntry.DomainName);

        var acmeContext = await LoadAccount(certificateEntry);
        var order = await CreateOrder(acmeContext, certificateEntry);
        await ValidateOrder(order, certificateEntry);
        await GenerateOrder(order, certificateEntry);

        certificateEntry.RenewedOn = DateTime.UtcNow;

        _logger.LogInformation(
            "[{Domain}] Processing completed successfully in {ElapsedSeconds:F1}s",
            certificateEntry.DomainName, stopwatch.Elapsed.TotalSeconds);
    }

    private DateTime GetCertificateNotAfter(CertificateEntry certificateEntry)
    {
        var notAfter = DateTime.MinValue;

        var certificatePath = _configuration.GetValue<string>("CERTIFICATE_PATH");

        var certPath = Path.Combine(certificatePath, $"{certificateEntry.DomainName}.pfx");
        var certPass = _configuration.GetValue<string>("CERTIFICATE_PASSWORD");

        _logger.LogInformation("[{Domain}] Looking for existing certificate at '{CertPath}'", certificateEntry.DomainName, certPath);

        if (File.Exists(certPath))
        {
            var collection = X509CertificateLoader.LoadPkcs12CollectionFromFile(certPath, certPass, X509KeyStorageFlags.PersistKeySet);

            _logger.LogInformation("[{Domain}] Found existing PFX containing {Count} certificate(s)", certificateEntry.DomainName, collection.Count);

            foreach (var cert in collection)
            {
                _logger.LogInformation(
                    "[{Domain}]   - Subject: '{Subject}', Issuer: '{Issuer}', Valid: {NotBefore:u} -> {NotAfter:u}, Thumbprint: {Thumbprint}",
                    certificateEntry.DomainName, cert.Subject, cert.Issuer, cert.NotBefore, cert.NotAfter, cert.Thumbprint);

                notAfter = cert.NotAfter;
            }
        }
        else
        {
            _logger.LogInformation("[{Domain}] No existing certificate found on disk", certificateEntry.DomainName);
        }

        return notAfter;
    }

    private async Task<AcmeContext> LoadAccount(CertificateEntry certificateEntry)
    {
        AcmeContext acme;

        var server = certificateEntry.IsStaging ? WellKnownServers.LetsEncryptStagingV2 : WellKnownServers.LetsEncryptV2;
        _logger.LogInformation(" 1. [{Domain}] Using ACME directory {Server} ({Environment})",
            certificateEntry.DomainName, server, certificateEntry.IsStaging ? "STAGING" : "PRODUCTION");

        if (string.IsNullOrEmpty(certificateEntry.AccountPem))
        {
            _logger.LogInformation(" 2. [{Domain}] No stored account key, creating new ACME account for '{Email}'...",
                certificateEntry.DomainName, certificateEntry.Email);
            acme = new AcmeContext(server);
            var account = await acme.NewAccount(certificateEntry.Email, true);
            certificateEntry.AccountPem = acme.AccountKey.ToPem();

            _logger.LogInformation(" 2. [{Domain}] Created ACME account {AccountLocation} (key algorithm: {Algorithm}). Account key will be stored.",
                certificateEntry.DomainName, account.Location, acme.AccountKey.Algorithm);
        }
        else
        {
            _logger.LogInformation(" 2. [{Domain}] Using existing ACME account key from database...", certificateEntry.DomainName);
            var accountKey = KeyFactory.FromPem(certificateEntry.AccountPem);
            acme = new AcmeContext(server, accountKey);

            var account = await acme.Account();
            var accountResource = await account.Resource();

            _logger.LogInformation(" 2. [{Domain}] Account {AccountLocation} status: {AccountStatus}, contact: {Contact}",
                certificateEntry.DomainName, account.Location, accountResource.Status,
                accountResource.Contact is null ? "<none>" : string.Join(", ", accountResource.Contact));
        }

        return acme;
    }

    private async Task<IOrderContext> CreateOrder(AcmeContext acme, CertificateEntry certificateEntry)
    {
        _logger.LogInformation(" 3. [{Domain}] Creating new order...", certificateEntry.DomainName);

        var order = await acme.NewOrder(new[] { certificateEntry.DomainName });
        var orderResource = await order.Resource();

        _logger.LogInformation(
            " 3. [{Domain}] Order created: {OrderLocation} (status: {OrderStatus}, expires: {Expires:u}, identifiers: {Identifiers}, authorizations: {AuthorizationCount})",
            certificateEntry.DomainName, order.Location, orderResource.Status, orderResource.Expires,
            string.Join(", ", orderResource.Identifiers?.Select(i => $"{i.Type}:{i.Value}") ?? []),
            orderResource.Authorizations?.Count ?? 0);

        return order;
    }

    private async Task ValidateOrder(IOrderContext order, CertificateEntry certificateEntry)
    {
        _logger.LogInformation(" 4. [{Domain}] Validating domain...", certificateEntry.DomainName);

        var authz = (await order.Authorizations()).First();
        var authzResource = await authz.Resource();

        _logger.LogInformation(
            " 4. [{Domain}] Authorization {AuthzLocation} for '{Identifier}' has status {AuthzStatus} (expires: {Expires:u}, wildcard: {Wildcard})",
            certificateEntry.DomainName, authz.Location, authzResource.Identifier?.Value, authzResource.Status,
            authzResource.Expires, authzResource.Wildcard ?? false);

        foreach (var challenge in authzResource.Challenges ?? [])
        {
            _logger.LogInformation(" 4. [{Domain}]   - Challenge {Type}: status {Status}, validated: {Validated}, url: {Url}",
                certificateEntry.DomainName, challenge.Type, challenge.Status, challenge.Validated?.ToString("u") ?? "<no>", challenge.Url);
        }

        // Let's Encrypt reuses valid authorizations (for ~30 days) for the same account and domain.
        // Triggering the challenge again on such an authorization fails with
        // "Unable to update challenge :: authorization must be pending".
        if (authzResource.Status == AuthorizationStatus.Valid)
        {
            _logger.LogInformation(" 6. [{Domain}] Authorization is already VALID (reused from an earlier validation), skipping challenge.",
                certificateEntry.DomainName);
            return;
        }

        if (authzResource.Status != AuthorizationStatus.Pending)
        {
            _logger.LogWarning(" 4. [{Domain}] Authorization is {AuthzStatus} and cannot be validated anymore.",
                certificateEntry.DomainName, authzResource.Status);

            throw new InvalidOperationException(
                $"Authorization for {certificateEntry.DomainName} is '{authzResource.Status}' and cannot be validated. A new order will be created on the next run.");
        }

        var httpChallenge = await authz.Http();
        if (httpChallenge is null)
        {
            throw new InvalidOperationException($"No HTTP-01 challenge offered for {certificateEntry.DomainName}.");
        }

        var keyAuthz = httpChallenge.KeyAuthz;

        var challengePath = _configuration.GetValue<string>("CHALLENGE_PATH");
        var tokens = keyAuthz.Split('.');
        var challengeFile = Path.Combine(challengePath, tokens[0]);

        _logger.LogInformation(" 5. [{Domain}] Writing HTTP-01 challenge file '{ChallengeFile}'", certificateEntry.DomainName, challengeFile);
        _logger.LogInformation(" 5. [{Domain}]   Let's Encrypt will request: http://{Domain}/.well-known/acme-challenge/{Token}",
            certificateEntry.DomainName, certificateEntry.DomainName, httpChallenge.Token);
        _logger.LogInformation(" 5. [{Domain}]   Expected content: {KeyAuthz}", certificateEntry.DomainName, keyAuthz);

        await File.WriteAllTextAsync(challengeFile, keyAuthz);

        // Trigger validation exactly once, unless the challenge was already triggered earlier.
        var chall = await httpChallenge.Resource();
        _logger.LogInformation(" 5. [{Domain}] HTTP-01 challenge {ChallengeLocation} current status: {Status}",
            certificateEntry.DomainName, httpChallenge.Location, chall.Status);

        if (chall.Status == ChallengeStatus.Pending)
        {
            _logger.LogInformation(" 5. [{Domain}] Asking Let's Encrypt to validate the challenge...", certificateEntry.DomainName);
            chall = await httpChallenge.Validate();
            _logger.LogInformation(" 5. [{Domain}] Validation triggered, status is now {Status}", certificateEntry.DomainName, chall.Status);
        }
        else
        {
            _logger.LogInformation(" 5. [{Domain}] Challenge was already triggered, not triggering again.", certificateEntry.DomainName);
        }

        // Poll the status (POST-as-GET) instead of calling Validate() again, which would
        // fail as soon as the authorization is no longer pending.
        var stopwatch = Stopwatch.StartNew();
        var attempt = 0;

        while ((chall.Status == ChallengeStatus.Pending || chall.Status == ChallengeStatus.Processing) && stopwatch.Elapsed < ValidationTimeout)
        {
            attempt++;
            _logger.LogInformation(" 5. [{Domain}] Waiting for validation result (attempt {Attempt}, status {Status}, elapsed {ElapsedSeconds:F0}s / {TimeoutSeconds:F0}s)...",
                certificateEntry.DomainName, attempt, chall.Status, stopwatch.Elapsed.TotalSeconds, ValidationTimeout.TotalSeconds);

            await Task.Delay(ValidationPollInterval);
            chall = await httpChallenge.Resource();
        }

        switch (chall.Status)
        {
            case ChallengeStatus.Valid:
                _logger.LogInformation(" 6. [{Domain}] Domain is VALID! (validated at {Validated:u}, took {ElapsedSeconds:F1}s)",
                    certificateEntry.DomainName, chall.Validated, stopwatch.Elapsed.TotalSeconds);
                break;

            case ChallengeStatus.Invalid:
                _logger.LogError(" 6. [{Domain}] Domain is NOT valid! Error type: {ErrorType}, status: {ErrorStatus}, detail: {ErrorDetail}",
                    certificateEntry.DomainName, chall.Error?.Type, chall.Error?.Status, chall.Error?.Detail);

                foreach (var subproblem in chall.Error?.Subproblems ?? [])
                {
                    _logger.LogError(" 6. [{Domain}]   - Subproblem {ErrorType} for {Identifier}: {ErrorDetail}",
                        certificateEntry.DomainName, subproblem.Type, subproblem.Identifier?.Value, subproblem.Detail);
                }

                throw new InvalidOperationException(
                    $"Domain {certificateEntry.DomainName} is NOT valid! {chall.Error?.Detail}");

            default:
                _logger.LogError(" 6. [{Domain}] Validation did not complete within {TimeoutSeconds:F0}s, last status: {Status}",
                    certificateEntry.DomainName, ValidationTimeout.TotalSeconds, chall.Status);

                throw new TimeoutException(
                    $"Validation of domain {certificateEntry.DomainName} did not complete in time (status '{chall.Status}').");
        }
    }

    private async Task GenerateOrder(IOrderContext order, CertificateEntry certificateEntry)
    {
        var orderResource = await order.Resource();
        _logger.LogInformation(" 7. [{Domain}] Order status before finalizing: {OrderStatus}", certificateEntry.DomainName, orderResource.Status);

        _logger.LogInformation(" 7. [{Domain}] Generating new {Algorithm} private key and CSR (O: '{Organization}', OU: '{OrganizationUnit}', C: '{Country}', ST: '{State}', L: '{Locality}')...",
            certificateEntry.DomainName, KeyAlgorithm.ES256, certificateEntry.Organization, certificateEntry.OrganizationUnit,
            certificateEntry.CountryName, certificateEntry.State, certificateEntry.Locality);
        var privateKey = KeyFactory.NewKey(KeyAlgorithm.ES256);

        var certificatePassword = _configuration.GetValue<string>("CERTIFICATE_PASSWORD");
        var certificatePath = _configuration.GetValue<string>("CERTIFICATE_PATH");

        _logger.LogInformation(" 7. [{Domain}] Finalizing order and downloading certificate...", certificateEntry.DomainName);
        var stopwatch = Stopwatch.StartNew();

        var cert = await order.Generate(new CsrInfo
        {
            CommonName = certificateEntry.DomainName,
            Organization = certificateEntry.Organization,
            OrganizationUnit = certificateEntry.OrganizationUnit,
            CountryName = certificateEntry.CountryName,
            State = certificateEntry.State,
            Locality = certificateEntry.Locality
        }, privateKey);

        _logger.LogInformation(" 7. [{Domain}] Certificate downloaded in {ElapsedSeconds:F1}s ({IssuerCount} issuer certificate(s) in chain)",
            certificateEntry.DomainName, stopwatch.Elapsed.TotalSeconds, cert.Issuers?.Count ?? 0);

        _logger.LogInformation(" 8. [{Domain}] Building PFX...", certificateEntry.DomainName);
        var pfxBuilder = cert.ToPfx(privateKey);
        var pfx = pfxBuilder.Build(certificateEntry.DomainName, certificatePassword);

        var pfxPath = Path.Combine(certificatePath, $"{certificateEntry.DomainName}.pfx");
        await File.WriteAllBytesAsync(pfxPath, pfx);
        _logger.LogInformation(" 8. [{Domain}] Wrote '{Path}' ({Size} bytes)", certificateEntry.DomainName, pfxPath, pfx.Length);

        var x509Cert = X509CertificateLoader.LoadPkcs12(pfx, certificatePassword, X509KeyStorageFlags.Exportable);
        _logger.LogInformation(" 8. [{Domain}] New certificate - Subject: '{Subject}', Issuer: '{Issuer}', Valid: {NotBefore:u} -> {NotAfter:u}, Serial: {Serial}, Thumbprint: {Thumbprint}",
            certificateEntry.DomainName, x509Cert.Subject, x509Cert.Issuer, x509Cert.NotBefore, x509Cert.NotAfter, x509Cert.SerialNumber, x509Cert.Thumbprint);

        var x509CertRawData = x509Cert.GetRawCertData();
        var cerPath = Path.Combine(certificatePath, $"{certificateEntry.DomainName}.cer");
        await File.WriteAllBytesAsync(cerPath, x509CertRawData);
        _logger.LogInformation(" 8. [{Domain}] Wrote '{Path}' ({Size} bytes)", certificateEntry.DomainName, cerPath, x509CertRawData.Length);

        var x509CertPrivateKey = x509Cert.GetECDsaPrivateKey();
        var x509CertPrivateKeyPem = x509CertPrivateKey.ExportECPrivateKeyPem();
        var keyPath = Path.Combine(certificatePath, $"{certificateEntry.DomainName}.key");
        await File.WriteAllTextAsync(keyPath, x509CertPrivateKeyPem);
        _logger.LogInformation(" 8. [{Domain}] Wrote '{Path}' (private key PEM)", certificateEntry.DomainName, keyPath);
    }
}
