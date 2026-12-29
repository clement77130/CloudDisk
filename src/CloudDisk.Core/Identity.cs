using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CloudDisk.Core;

/// <summary>Certificat propre à ce PC, protégé par DPAPI pour l'utilisateur Windows courant.</summary>
public static class Identity
{
    public static X509Certificate2 LoadOrCreate(string folder)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "identity.bin");
        byte[] pfx;
        if (File.Exists(file))
            pfx = ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser);
        else
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=CloudDisk", key, HashAlgorithmName.SHA256);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(30));
            pfx = cert.Export(X509ContentType.Pfx);
            File.WriteAllBytes(file, ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser));
        }
        // Schannel refuse les clés éphémères : UserKeySet est nécessaire.
        var loaded = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
        CryptographicOperations.ZeroMemory(pfx);
        return loaded;
    }

    public static string Fingerprint(X509Certificate cert) => Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
}