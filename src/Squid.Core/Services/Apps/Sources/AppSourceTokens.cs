using System.Text.Json;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Git;
using Squid.Core.Services.Security;

namespace Squid.Core.Services.Apps.Sources;

/// <summary>An access token as it is stored: one encrypted text, with its user name.</summary>
public interface IAppSourceTokens : IScopedDependency
{
    /// <summary>The text to store, or null for no token.</summary>
    string Protect(string token, string user);

    /// <summary>What to read <paramref name="repository"/> with; null for no token. Throws <see cref="AppSourceAccessException"/> when the text cannot be read.</summary>
    GitCredential Read(string stored, string repository);
}

public sealed class AppSourceTokens(IAtRestSecretProtector protector) : IAppSourceTokens
{
    internal static readonly EncryptionContext Context = new(EncryptionPurposes.AppSourceToken);

    // A class, not a record: a generated ToString would print the token.
    private sealed class Stored
    {
        public string Token { get; set; }
        public string User { get; set; }
    }

    public string Protect(string token, string user)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;

        var name = string.IsNullOrWhiteSpace(user) ? null : user.Trim();

        return protector.Protect(JsonSerializer.Serialize(new Stored { Token = token.Trim(), User = name }), Context);
    }

    // The errors of decrypting and of parsing can quote the text, so neither the person nor the log gets them.
    public GitCredential Read(string stored, string repository)
    {
        if (stored == null) return null;

        try
        {
            var read = JsonSerializer.Deserialize<Stored>(protector.Unprotect(stored, Context));

            return new GitCredential(read.User ?? GitTokenUsers.For(repository), read.Token);
        }
        catch (Exception ex)
        {
            Log.Error("App source: a stored access token cannot be read ({Error})", ex.GetType().Name);

            throw AppSourceAccessException.Unreadable();
        }
    }
}
