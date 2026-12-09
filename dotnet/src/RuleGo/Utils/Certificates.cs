using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
namespace RuleGo.Utils;

public static class Certificates
{
    /// <summary>
    /// Loads a PEM certificate and key. On Windows the key is re-imported through PKCS#12, because SChannel
    /// cannot use the ephemeral key that PEM loading produces.
    /// </summary>
    public static X509Certificate2 LoadPem(string certFile, string keyFile)
    {
        var cert = X509Certificate2.CreateFromPemFile(certFile, keyFile);
        if (!OperatingSystem.IsWindows()) return cert;
        using (cert) return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null);
    }
}

public static class Tls
{
    /// <summary>
    /// The server-certificate check for a client connection: <c>null</c> keeps the platform's validation, and only a
    /// user who set <c>insecureSkipVerify</c> gets a callback that accepts any certificate. This is the one place
    /// certificate validation can be turned off.
    /// </summary>
    public static RemoteCertificateValidationCallback? ServerCertificateCheck(bool insecureSkipVerify) =>
#pragma warning disable CA5359 // Deliberate: the node's insecureSkipVerify option asks for exactly this.
        insecureSkipVerify ? static (_, _, _, _) => true : null;
#pragma warning restore CA5359
}
