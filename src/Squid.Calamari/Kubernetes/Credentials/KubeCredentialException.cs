namespace Squid.Calamari.Kubernetes.Credentials;

/// <summary>A credential could not be produced; the message names the cause and what to fix, and never a secret.</summary>
public sealed class KubeCredentialException(string message) : Exception(message);
