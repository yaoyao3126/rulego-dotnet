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
