namespace Squid.Core.Services.Deployments.Certificates.Exceptions;

/// <summary>What was given is no certificate, or none can be made from it. The message is for whoever sent it; what the library said is inside, for the log.</summary>
public sealed class CertificateUnusableException : InvalidOperationException
{
    private CertificateUnusableException(string message, Exception inner) : base(message, inner) { }

    public static CertificateUnusableException NotBase64(Exception inner) => new("The certificate data is not valid base64.", inner);

    public static CertificateUnusableException NotReadable(Exception inner) => new("The file could not be read as a certificate. Check the file and its password.", inner);

    public static CertificateUnusableException NotMakeable(Exception inner) => new("No certificate could be made from these values. Check the name, the alternative names and the number of days.", inner);
}
