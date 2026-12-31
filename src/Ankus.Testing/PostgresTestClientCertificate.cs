namespace Ankus.Testing;

/// <summary>
/// The PEM files a TLS client presents to log in as a role through <c>cert</c> authentication: libpq's <c>sslcert</c>,
/// <c>sslkey</c> and <c>sslrootcert</c>, or Npgsql's <c>SSL Certificate</c>, <c>SSL Key</c> and <c>Root Certificate</c>.
/// </summary>
/// <remarks>
/// <see cref="PostgresTestCertificateAuthority.CreateClientCertificate(string)"/> writes files the test process can use.
/// <see cref="PostgresTestCluster.InstallClientCertificateAsync(PostgresTestClientCertificate, System.Threading.CancellationToken)"/>
/// copies them for a cluster's own server processes.
/// </remarks>
public sealed class PostgresTestClientCertificate
{
    internal PostgresTestClientCertificate(string userName, string certificatePath, string keyPath, string rootCertificatePath)
    {
        UserName = userName;
        CertificatePath = certificatePath;
        KeyPath = keyPath;
        RootCertificatePath = rootCertificatePath;
    }

    /// <summary>
    /// Gets the role named by the certificate's common name.
    /// </summary>
    public string UserName { get; }

    /// <summary>
    /// Gets the certificate's PEM file.
    /// </summary>
    public string CertificatePath { get; }

    /// <summary>
    /// Gets the private key's PEM file, which only the owning account can read.
    /// </summary>
    public string KeyPath { get; }

    /// <summary>
    /// Gets the PEM file of the issuing authority's certificate, which also verifies the servers that authority serves,
    /// so a connection that logs in with a password can use it alone.
    /// </summary>
    public string RootCertificatePath { get; }
}
