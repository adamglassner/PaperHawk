using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PaperHawk.Services;

/// <summary>
/// Digital IDs (certificates with a private key) for certificate signatures: the ones in your Windows certificate store,
/// ones imported from a .pfx/.p12 file, and self-signed IDs PaperHawk makes for you.
/// </summary>
public static class DigitalIds
{
    private const string DocumentSigningOid = "1.3.6.1.4.1.311.10.3.12";
    private const string EmailProtectionOid = "1.3.6.1.5.5.7.3.4";

    /// <summary>Your digital IDs that can sign: in your personal certificate store, with a private key, still valid.</summary>
    public static List<X509Certificate2> List()
    {
        var result = new List<X509Certificate2>();
        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            foreach (var c in store.Certificates)
            {
                if (!c.HasPrivateKey || c.NotAfter < DateTime.Now || c.NotBefore > DateTime.Now) continue;
                if (!CanSign(c)) continue;
                result.Add(c);
            }
        }
        catch (CryptographicException) { /* no store yet */ }
        return [.. result.OrderByDescending(c => c.NotBefore)];
    }

    /// <summary>True for certificates whose key usage allows signing documents (or that don't restrict it).</summary>
    public static bool CanSign(X509Certificate2 c)
    {
        foreach (var ext in c.Extensions)
        {
            if (ext is X509KeyUsageExtension ku && (ku.KeyUsages & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation)) == 0) return false;
            if (ext is X509EnhancedKeyUsageExtension eku && eku.EnhancedKeyUsages.Count > 0)
            {
                bool ok = false;
                foreach (var oid in eku.EnhancedKeyUsages)
                    if (oid.Value is DocumentSigningOid or EmailProtectionOid or "1.3.6.1.5.5.7.3.2" or "1.3.6.1.4.1.311.10.3.12" or "1.2.840.113583.1.1.5" || oid.Value == "2.5.29.37.0") ok = true;
                if (!ok) return false;
            }
        }
        return true;
    }

    public static X509Certificate2? Find(string? thumbprint) => thumbprint == null ? null : List().FirstOrDefault(c => string.Equals(c.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase));

    /// <summary>Makes a self-signed digital ID (RSA 2048, valid 5 years). Kept in your Windows certificate store unless
    /// <paramref name="keep"/> is false (the self-test).</summary>
    public static X509Certificate2 Create(string name, string email, string organization, bool keep = true)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Enter your name.");
        var parts = new List<string> { "CN=" + Escape(name.Trim()) };
        if (!string.IsNullOrWhiteSpace(organization)) parts.Add("O=" + Escape(organization.Trim()));
        if (!string.IsNullOrWhiteSpace(email)) parts.Add("E=" + Escape(email.Trim()));
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(string.Join(", ", parts), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.NonRepudiation, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(DocumentSigningOid), new Oid(EmailProtectionOid)], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        if (!string.IsNullOrWhiteSpace(email))
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddEmailAddress(email.Trim());
            req.CertificateExtensions.Add(san.Build());
        }
        using var cert = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(5));
        // Round-trip through PFX so the private key is persisted with the certificate.
        var pfx = cert.Export(X509ContentType.Pfx);
        var flags = keep ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet : X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable;
        var result = new X509Certificate2(pfx, (string?)null, flags);
        if (keep) AddToStore(result);
        return result;
    }

    private static string Escape(string s) => s.Contains(',') || s.Contains('"') || s.Contains('+') || s.Contains('=') ? "\"" + s.Replace("\"", "\\\"") + "\"" : s;

    /// <summary>Imports a digital ID from a .pfx/.p12 file into your Windows certificate store.</summary>
    public static X509Certificate2 Import(string path, string password)
    {
        X509Certificate2 cert;
        try
        {
            cert = new X509Certificate2(path, password, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException("That password isn't right, or the file isn't a digital ID. " + ex.Message);
        }
        if (!cert.HasPrivateKey) throw new InvalidOperationException("That file has a certificate but no private key, so it can't be used to sign.");
        AddToStore(cert);
        return cert;
    }

    private static void AddToStore(X509Certificate2 cert)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(cert);
    }

    /// <summary>Removes a digital ID from your Windows certificate store.</summary>
    public static void Remove(X509Certificate2 cert)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Remove(cert);
    }

    /// <summary>Saves the public part of a digital ID (a .cer file) for others to trust.</summary>
    public static void ExportPublic(X509Certificate2 cert, string path) => File.WriteAllBytes(path, cert.Export(X509ContentType.Cert));

    public static string Describe(X509Certificate2 c)
    {
        string email = c.GetNameInfo(X509NameType.EmailName, false);
        string issuer = c.Subject == c.Issuer ? "self-signed" : "issued by " + c.GetNameInfo(X509NameType.SimpleName, true);
        return (email.Length > 0 ? email + " · " : "") + issuer + " · valid until " + c.NotAfter.ToString("MMM d, yyyy");
    }
}
