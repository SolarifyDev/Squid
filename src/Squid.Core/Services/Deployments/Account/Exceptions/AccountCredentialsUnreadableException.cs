using System.Text.Json;
using Squid.Message.Enums;

namespace Squid.Core.Services.Deployments.Account.Exceptions;

/// <summary>The credentials sent with a request do not have the shape of the account's type. Names the field and never its value.</summary>
public sealed class AccountCredentialsUnreadableException(AccountType accountType, JsonException inner) : InvalidOperationException(Describe(accountType, inner.Path), inner)
{
    private static string Describe(AccountType accountType, string path)
        => path is { Length: > 2 } ? $"The credentials do not fit an account of the type {accountType}. Check the value of '{path[2..]}'." : $"The credentials do not fit an account of the type {accountType}. They have to be an object with its fields.";
}
