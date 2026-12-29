using Squid.Core.Services.Publishing.AppVariables;

namespace Squid.Core.Services.Publishing.Exceptions;

/// <summary>Something is wrong with one of the app's variables in the request. The reason may name it, so it is for whoever sent the request and not for everybody who sees the app.</summary>
public sealed class AppVariableRefusedException(string reason) : RecipeInputInvalidException(AppVariableService.Field, reason);
