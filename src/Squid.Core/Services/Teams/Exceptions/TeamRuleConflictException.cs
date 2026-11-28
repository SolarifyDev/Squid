namespace Squid.Core.Services.Teams.Exceptions;

public class TeamRuleConflictException(string message)
    : InvalidOperationException(message);
