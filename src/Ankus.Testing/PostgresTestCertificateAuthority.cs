using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Ankus.PgConfig;

namespace Ankus.Testing;

/// <summary>
/// A certificate authority that test clusters and their clients trust. It issues each cluster's server certificate and
/// client certificates for <c>cert</c> authentication, and writes them as PEM files to a directory it owns.
/// </summary>
/// <remarks>
/// Set <see cref="PostgresTestClusterOptions.CertificateAuthority"/> to serve TLS with a certificate this authority issues.
/// Clients that trust <see cref="CertificatePath"/> can connect with <c>sslmode=verify-full</c>. Keys are 2048-bit RSA,
/// and every certificate is valid from an hour before the authority was created until 30 days after.
/// </remarks>
public sealed class PostgresTestCertificateAuthority : IDisposable
{
    /// <summary>
    /// The extended key usage of a TLS server certificate.
    /// </summary>
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    /// <summary>
    /// The extended key usage of a TLS client certificate.
    /// </summary>
    private const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";

    private readonly RSA _key;
    private readonly DateTimeOffset _notBefore;
    private readonly DateTimeOffset _notAfter;
    private readonly Lock _issueLock = new();
    private int _issued;
    private int _disposed;

    private PostgresTestCertificateAuthority(string directoryPath, RSA key, X509Certificate2 certificate,
        DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        DirectoryPath = directoryPath;
        _key = key;
        Certificate = certificate;
        _notBefore = notBefore;
        _notAfter = notAfter;
        CertificatePath = Path.Join(directoryPath, "root.crt");
    }

    /// <summary>
    /// Gets the directory this authority owns, which holds its certificate and the client certificates it issues.
    /// </summary>
    public string DirectoryPath { get; }

    /// <summary>
    /// Gets the PEM file of this authority's certificate, which clients name as <c>sslrootcert</c> or Npgsql's
    /// <c>Root Certificate</c>.
    /// </summary>
    public string CertificatePath { get; }

    /// <summary>
    /// Gets this authority's certificate, without its private key.
    /// </summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>
    /// Creates a certificate authority and writes its certificate to <c>root.crt</c> in a directory it then owns.
    /// </summary>
    /// <param name="directory">An empty or missing directory, or null for a new one in the temporary directory.</param>
    /// <returns>The certificate authority, which deletes its directory when disposed.</returns>
    /// <exception cref="IOException">The directory is not empty.</exception>
    public static PostgresTestCertificateAuthority Create(string? directory = null)
    {
        string path = Path.GetFullPath(directory ?? Path.Join(Path.GetTempPath(), "ankus-ca-" + Guid.NewGuid().ToString("N")));
        if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
        {
            throw new IOException($"The certificate authority directory is not empty: {path}");
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset notBefore = now.AddHours(-1);
        DateTimeOffset notAfter = now.AddDays(30);
        RSA key = RSA.Create(2048);
        X509Certificate2? certificate = null;
        try
        {
            var name = new X500DistinguishedName("CN=Ankus.Testing CA " + Guid.NewGuid().ToString("N")[..12]);
            var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            // Signing with the key object keeps the certificate free of a private key, which macOS would put in a keychain.
            certificate = request.Create(name, X509SignatureGenerator.CreateForRSA(key, RSASignaturePadding.Pkcs1), notBefore, notAfter,
                CreateSerialNumber());
            Directory.CreateDirectory(path);
            var authority = new PostgresTestCertificateAuthority(path, key, certificate, notBefore, notAfter);
            File.WriteAllText(authority.CertificatePath, certificate.ExportCertificatePem() + "\n");
            return authority;
        }
        catch
        {
            certificate?.Dispose();
            key.Dispose();
            PostgresServerStorage.Delete(path);
            throw;
        }
    }

    /// <summary>
    /// Issues a client certificate for <c>cert</c> authentication, whose subject's common name is the role, and writes it
    /// and its key to this authority's directory. Only the current account can read the key, as libpq requires on Unix.
    /// </summary>
    /// <remarks>
    /// Npgsql and libpq clients in the test process can use these files. A cluster's own server processes, which run as
    /// <see cref="PostgresTestClusterOptions.RunAs"/> when it is set, use the copy that
    /// <see cref="PostgresTestCluster.InstallClientCertificateAsync(PostgresTestClientCertificate, System.Threading.CancellationToken)"/>
    /// makes.
    /// </remarks>
    /// <param name="userName">The role the certificate logs in as.</param>
    /// <returns>The certificate's files.</returns>
    public PostgresTestClientCertificate CreateClientCertificate(string userName)
    {
        ArgumentException.ThrowIfNullOrEmpty(userName);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        (string certificate, string key) = Issue(BuildCommonName(userName), null, ClientAuthentication);
        int index = Interlocked.Increment(ref _issued);
        string certificatePath = Path.Join(DirectoryPath, $"client-{index}.crt");
        string keyPath = Path.Join(DirectoryPath, $"client-{index}.key");
        File.WriteAllText(certificatePath, certificate);
        PrivateFile.Write(keyPath, key);
        return new PostgresTestClientCertificate(userName, certificatePath, keyPath, CertificatePath);
    }

    /// <summary>
    /// Issues a server certificate for a loopback address, whose common name and only subject alternative name are the
    /// address. Clients connecting with <c>sslmode=verify-full</c> to that address accept it: libpq 15 and later and
    /// .NET match the address entry, and earlier libpq the common name.
    /// </summary>
    /// <param name="address">The address the server listens on.</param>
    /// <returns>The certificate and its private key in PEM form.</returns>
    internal (string Certificate, string Key) CreateServerCertificate(IPAddress address)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        return Issue(BuildCommonName(address.ToString()), names.Build(), ServerAuthentication);
    }

    /// <summary>
    /// Gets this authority's certificate in PEM form.
    /// </summary>
    /// <returns>The PEM text.</returns>
    internal string ExportCertificatePem() => Certificate.ExportCertificatePem() + "\n";

    /// <summary>
    /// Deletes this authority's directory and releases its key. Files that clusters copied stay with those clusters.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_issueLock)
        {
            _key.Dispose();
        }

        Certificate.Dispose();
        PostgresServerStorage.Delete(DirectoryPath);
    }

    private (string Certificate, string Key) Issue(X500DistinguishedName subject, X509Extension? alternativeNames, string usage)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(usage)], false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Certificate, true, false));
        if (alternativeNames is not null)
        {
            request.CertificateExtensions.Add(alternativeNames);
        }

        lock (_issueLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            using X509Certificate2 certificate = request.Create(Certificate.SubjectName,
                X509SignatureGenerator.CreateForRSA(_key, RSASignaturePadding.Pkcs1), _notBefore, _notAfter, CreateSerialNumber());
            return (certificate.ExportCertificatePem() + "\n", key.ExportPkcs8PrivateKeyPem() + "\n");
        }
    }

    private static X500DistinguishedName BuildCommonName(string commonName)
    {
        var builder = new X500DistinguishedNameBuilder();
        builder.AddCommonName(commonName);
        return builder.Build();
    }

    /// <summary>
    /// Creates a random positive serial number, as RFC 5280 requires, with no leading zero byte.
    /// </summary>
    private static byte[] CreateSerialNumber()
    {
        byte[] serial = RandomNumberGenerator.GetBytes(16);
        serial[0] = (byte)((serial[0] & 0x7F) | 0x40);
        return serial;
    }
}
