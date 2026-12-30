using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using EpisodeAlert.Infrastructure.Notifications;
using MailKit.Security;
using MimeKit;
using MailKitSmtpClient = MailKit.Net.Smtp.SmtpClient;

namespace EpisodeAlert.Tests.Helpers;

/// <summary>
/// Ephemeral, in-memory X.509 test PKI helper for deterministic loopback TLS testing.
/// Never writes certificates or private keys to disk and never weakens production certificate validation.
/// </summary>
internal sealed class EphemeralTlsPki : IDisposable
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    public X509Certificate2 TrustedRootCa { get; }
    public X509Certificate2 UntrustedRootCa { get; }
    public X509Certificate2 ValidLoopbackServerCert { get; }
    public X509Certificate2 UntrustedServerCert { get; }
    public X509Certificate2 HostnameMismatchServerCert { get; }
    public X509Certificate2 ExpiredServerCert { get; }

    public EphemeralTlsPki()
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            TrustedRootCa = CreateRootCa("CN=EpisodeAlert-Test-Root-CA", now.AddDays(-30), now.AddDays(30));
            UntrustedRootCa = CreateRootCa("CN=EpisodeAlert-Untrusted-Root-CA", now.AddDays(-30), now.AddDays(30));

            ValidLoopbackServerCert = CreateServerCert(
                TrustedRootCa,
                "CN=127.0.0.1",
                now.AddDays(-1),
                now.AddDays(7),
                includeLoopbackIp: true,
                dnsNames: ["localhost"]);

            UntrustedServerCert = CreateServerCert(
                UntrustedRootCa,
                "CN=127.0.0.1",
                now.AddDays(-1),
                now.AddDays(7),
                includeLoopbackIp: true,
                dnsNames: ["localhost"]);

            HostnameMismatchServerCert = CreateServerCert(
                TrustedRootCa,
                "CN=wrong-host.invalid",
                now.AddDays(-1),
                now.AddDays(7),
                includeLoopbackIp: false,
                dnsNames: ["wrong-host.invalid"]);

            ExpiredServerCert = CreateServerCert(
                TrustedRootCa,
                "CN=127.0.0.1",
                now.AddDays(-10),
                now.AddDays(-1),
                includeLoopbackIp: true,
                dnsNames: ["localhost"]);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates a test-only <see cref="IMailKitSmtpClientFactory"/> that validates server certificates strictly
    /// against <see cref="TrustedRootCa"/> (chain trust, validity period, hostname/SAN match, and serverAuth EKU).
    /// </summary>
    public IMailKitSmtpClientFactory CreateTrustedClientFactory() =>
        new TrustedCaMailKitSmtpClientFactory(TrustedRootCa);

    private static X509Certificate2 CreateRootCa(string subjectName, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            subjectName,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: true,
            hasPathLengthConstraint: true,
            pathLengthConstraint: 1,
            critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature,
            critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        using var created = request.CreateSelfSigned(notBefore, notAfter);
        return ReloadInMemoryPkcs12(created);
    }

    private static X509Certificate2 CreateServerCert(
        X509Certificate2 issuerCa,
        string subjectName,
        DateTimeOffset notBefore,
        DateTimeOffset notAfter,
        bool includeLoopbackIp,
        string[] dnsNames)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            subjectName,
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: false,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(ServerAuthOid)],
            critical: false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        var san = new SubjectAlternativeNameBuilder();
        if (includeLoopbackIp)
        {
            san.AddIpAddress(IPAddress.Loopback);
        }

        foreach (var dns in dnsNames)
        {
            san.AddDnsName(dns);
        }

        request.CertificateExtensions.Add(san.Build());

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F; // Ensure positive ASN.1 integer.
        using var signed = request.Create(issuerCa, notBefore, notAfter, serial);
        using var withKey = signed.CopyWithPrivateKey(rsa);
        return ReloadInMemoryPkcs12(withKey);
    }

    private static X509Certificate2 ReloadInMemoryPkcs12(X509Certificate2 cert)
    {
        var ephemeralPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var pfxBytes = cert.Export(X509ContentType.Pfx, ephemeralPassword);
        var flags = OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.Exportable
            : X509KeyStorageFlags.EphemeralKeySet;
        return X509CertificateLoader.LoadPkcs12(pfxBytes, ephemeralPassword, flags);
    }

    internal static bool ValidateServerCertificateAgainstCa(
        X509Certificate2 trustedRootCa,
        X509Certificate? certificate,
        SslPolicyErrors sslPolicyErrors)
    {
        if (certificate is null)
        {
            return false;
        }

        if ((sslPolicyErrors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0)
        {
            return false;
        }

        var ownedCopy = certificate as X509Certificate2;
        var mustDispose = false;
        if (ownedCopy is null)
        {
            ownedCopy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
            mustDispose = true;
        }

        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(trustedRootCa);
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthOid));
            chain.ChainPolicy.VerificationTime = DateTime.UtcNow;
            return chain.Build(ownedCopy);
        }
        finally
        {
            if (mustDispose)
            {
                ownedCopy.Dispose();
            }
        }
    }

    public void Dispose()
    {
        ValidLoopbackServerCert?.Dispose();
        UntrustedServerCert?.Dispose();
        HostnameMismatchServerCert?.Dispose();
        ExpiredServerCert?.Dispose();
        TrustedRootCa?.Dispose();
        UntrustedRootCa?.Dispose();
    }

    private sealed class TrustedCaMailKitSmtpClientFactory(X509Certificate2 trustedRootCa) : IMailKitSmtpClientFactory
    {
        public IMailKitSmtpClient Create() => new TrustedCaMailKitSmtpClientAdapter(trustedRootCa);
    }

    private sealed class TrustedCaMailKitSmtpClientAdapter : IMailKitSmtpClient
    {
        private readonly MailKitSmtpClient _inner = new();

        public TrustedCaMailKitSmtpClientAdapter(X509Certificate2 trustedRootCa)
        {
            // Test-only factory: ephemeral in-memory CA has no CRL/OCSP endpoint.
            // All chain, validity-period, EKU, and hostname checks remain strictly enforced.
            _inner.CheckCertificateRevocation = false;
            _inner.ServerCertificateValidationCallback = (_, certificate, _, sslPolicyErrors) =>
                ValidateServerCertificateAgainstCa(trustedRootCa, certificate, sslPolicyErrors);
        }

        public int Timeout
        {
            get => _inner.Timeout;
            set => _inner.Timeout = value;
        }

        public bool IsConnected => _inner.IsConnected;

        public Task ConnectAsync(string host, int port, SecureSocketOptions options, CancellationToken cancellationToken) =>
            _inner.ConnectAsync(host, port, options, cancellationToken);

        public Task AuthenticateAsync(string userName, string password, CancellationToken cancellationToken) =>
            _inner.AuthenticateAsync(userName, password, cancellationToken);

        public async Task SendAsync(MimeMessage message, CancellationToken cancellationToken) =>
            _ = await _inner.SendAsync(FormatOptions.Default, new MailKit.SendRequest(message), cancellationToken);

        public Task DisconnectAsync(bool quit, CancellationToken cancellationToken) =>
            _inner.DisconnectAsync(quit, cancellationToken);

        public ValueTask DisposeAsync()
        {
            _inner.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
